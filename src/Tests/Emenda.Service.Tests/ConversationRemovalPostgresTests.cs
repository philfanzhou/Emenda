using Emenda.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Emenda.Service.Tests;

/// <summary>
/// Schema v31 retires conversation collection: both collection tables, mistake_item.conversation_active and every
/// conversation mistake with its process logs are copied unchanged into legacy_archive and removed; source_kind then
/// allows only extraction and legacy. Extraction and legacy rows are untouched. v31 is forward-only.
/// </summary>
public sealed class ConversationRemovalPostgresTests
{
    // Schema v30, the last version with conversation collection (ReleaseQuestionBinding.MigrationId is internal).
    private const string V30 = "20261202000000_ReleaseQuestionBinding";

    [Fact]
    public async Task UpgradeArchivesEveryConversationRowUnchangedAndRemovesIt()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync(V30);
        var conversation = await InsertItemAsync(db, "conversation", "tutor", """{"version":1,"statement":"s"}""",
            "mistakes/conversation/a/b/c/evidence.jpg", active: true);
        var legacy = await InsertItemAsync(db, "legacy", null, null, "mistakes/2026/06/08/upload_0.jpg", active: false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO process_log(id,mistake_item_id,student_id,action,details,created_at)
            VALUES ({Guid.NewGuid()},{conversation},'s',1,'collected',now()), ({Guid.NewGuid()},{conversation},'s',2,'reviewed',now()),
                   ({Guid.NewGuid()},{legacy},'s',1,'kept',now())
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO conversation_collection_job(id,caller_name,actor_id,student_id,owner_id,grade,status,attempt,next_attempt_at,
                staged_regions,created_at,updated_at)
            VALUES ({Guid.NewGuid()},'tutor','actor','s','owner',3,'failed',2,now(),
                jsonb_build_array(jsonb_build_object('sourceImagePath','mistakes/conversation/a/b/c/staged.jpg')),now(),now())
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO conversation_mistake_receipt(event_id,source_key,student_id,item_id,position,content_hash,observation,status,created_at)
            VALUES ('event-1','key','s',{conversation},4,repeat('a',64),jsonb_build_object(),'collected',now())
            """);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO image_variant_task(path,attempts,next_attempt)
            VALUES ('mistakes/conversation/a/b/c/evidence.jpg',0,now()), ('mistakes/2026/06/08/upload_0.jpg',0,now())
            """);
        var jobs = await RowsAsync(db, "SELECT to_jsonb(t)::text AS \"Value\" FROM conversation_collection_job t ORDER BY id");
        var receipts = await RowsAsync(db, "SELECT to_jsonb(t)::text AS \"Value\" FROM conversation_mistake_receipt t ORDER BY event_id");
        var items = await RowsAsync(db, "SELECT to_jsonb(t)::text AS \"Value\" FROM mistake_item t WHERE source_kind='conversation' ORDER BY id");
        var logs = await LogsAsync(db, conversation);
        var kept = await RowsAsync(db, "SELECT (to_jsonb(t)-'conversation_active'-'review_status'-'reviewer_id'-'reviewed_at' || jsonb_build_object('withdrawn_at',NULL))::text AS \"Value\" FROM mistake_item t WHERE source_kind<>'conversation' ORDER BY id");
        var keptLogs = await LogsAsync(db, legacy);

        var upgraded = await DatabaseInitializer.UpgradeToTargetAsync(db);
        Assert.Equal(30, upgraded.FromVersion);
        Assert.Equal(61, upgraded.ToVersion);
        Assert.False(await TableAsync(db, "conversation_collection_job"));
        Assert.False(await TableAsync(db, "conversation_mistake_receipt"));
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM information_schema.columns
            WHERE table_schema='public' AND table_name='mistake_item' AND column_name='conversation_active'
            """).SingleAsync());
        Assert.Equal(jobs, await ArchivedAsync(db, "conversation_collection_job", ConversationRemovalSchema.JobReason));
        Assert.Equal(receipts, await ArchivedAsync(db, "conversation_mistake_receipt", ConversationRemovalSchema.ReceiptReason));
        Assert.Equal(items, await ArchivedAsync(db, "mistake_item", ConversationRemovalSchema.ItemReason));
        Assert.Equal(logs.Order(StringComparer.Ordinal), (await ArchivedAsync(db, "process_log", ConversationRemovalSchema.LogReason)).Order(StringComparer.Ordinal));
        Assert.Equal(kept, await RowsAsync(db, "SELECT (to_jsonb(t)-'source_exam_id'-'material_kind'-'material_id'-'material_question_id'-'review_verdict'-'crop_verdict'-'crop_recipe')::text AS \"Value\" FROM mistake_item_images t ORDER BY id"));
        Assert.Equal(keptLogs, await RowsAsync(db, "SELECT to_jsonb(t)::text AS \"Value\" FROM process_log t ORDER BY id"));
        Assert.Equal(new[] { "mistakes/2026/06/08/upload_0.jpg" },
            await RowsAsync(db, "SELECT path AS \"Value\" FROM image_variant_task ORDER BY path"));
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.False((await DatabaseInitializer.UpgradeToTargetAsync(db)).Upgraded);

        // No writer can create a conversation mistake again.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE mistake_item SET source_kind='conversation', source_detail=jsonb_build_object() WHERE id={legacy}
            """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
    }

    [Fact]
    public async Task EmptyTablesAreDroppedWithoutArchiving()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync(V30);
        await InsertItemAsync(db, "legacy", null, null, "mistakes/2026/06/08/upload_0.jpg", active: false);

        Assert.Equal(30, (await DatabaseInitializer.UpgradeToTargetAsync(db)).FromVersion);
        Assert.False(await TableAsync(db, "conversation_collection_job"));
        Assert.False(await TableAsync(db, "conversation_mistake_receipt"));
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM legacy_archive").SingleAsync());
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM mistake_item").SingleAsync());
    }

    [Fact]
    public async Task DowngradeIsRefusedWithoutChangingTheDatabase()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync(ConversationRemovalSchema.Migration);
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => db.GetService<IMigrator>().MigrateAsync(V30));
        Assert.Contains("conversation_collection_retirement_irreversible", exception.ToString());
        Assert.False(await TableAsync(db, "conversation_collection_job"));
        Assert.Equal(31, (await DatabaseInitializer.UpgradeToTargetAsync(db)).FromVersion);
    }

    private static async Task<Guid> InsertItemAsync(MistakeDbContext db, string kind, string? caller, string? detail, string path, bool active)
    {
        var item = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mistake_item(id,student_id,subject,grade,source_upload_id,source_regions,review_status,root_cause,created_at,
                conversation_active,source_kind,source_caller,source_detail,content)
            VALUES ({item},'s',2,3,'',jsonb_build_array(jsonb_build_object('sourceImagePath',{path})),1,'kept',now(),
                {active},{kind},{caller},{detail}::jsonb,
                jsonb_build_object('version',1,'images',jsonb_build_array(jsonb_build_object('path',{path},'role','source'))))
            """);
        return item;
    }

    private static Task<List<string>> LogsAsync(MistakeDbContext db, Guid item) => db.Database.SqlQuery<string>(
        $"SELECT to_jsonb(t)::text AS \"Value\" FROM process_log t WHERE mistake_item_id={item} ORDER BY id").ToListAsync();

    private static Task<List<string>> RowsAsync(MistakeDbContext db, string sql) =>
        db.Database.SqlQueryRaw<string>(sql).ToListAsync();

    private static Task<List<string>> ArchivedAsync(MistakeDbContext db, string table, string reason) => db.Database.SqlQuery<string>($"""
        SELECT payload::text AS "Value" FROM legacy_archive
        WHERE source_table={table} AND kind='row' AND reason={reason} ORDER BY source_key
        """).ToListAsync();

    private static async Task<bool> TableAsync(MistakeDbContext db, string table) => await db.Database
        .SqlQuery<bool>($"SELECT to_regclass('public.' || {table}) IS NOT NULL AS \"Value\"").SingleAsync();
}
