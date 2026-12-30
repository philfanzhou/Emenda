using System.Text;
using System.Text.Json.Nodes;
using Emenda.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit.Abstractions;

namespace Emenda.Service.Tests;

/// <summary>
/// Private paper record revisions (schema 50). Revision allocation and the duplicate-key check below
/// describe the storage protocol this table supports; the provider save boundary and its validation
/// belong to E04 and E10. The table itself has no surrogate identifier: a revision is addressable only
/// through its archived-exam scope and its revision number.
/// </summary>
public sealed class ExamRecordPostgresTests(ITestOutputHelper output)
{
    private const string Student = "synthetic-learner-a";
    private const string OtherStudent = "synthetic-learner-b";
    private const string Writer = "agent:reader-01";
    private const string Teacher = "teacher:demo-01";
    private const string Schema49 = "20261227040000_ExamExports";

    // Agreed review threshold before rollout (docs/database/paper-record-revision.md).
    internal const int MaxRevisionBytes = 4 * 1024 * 1024;
    internal const int ReviewRevisionBytes = 2 * 1024 * 1024;
    internal const int ReviewBytesPerPosition = 8 * 1024;
    internal const long ReviewSeriesGrowthBytes = 8L * 1024 * 1024;

    [Fact]
    public async Task SnapshotsRoundTripWithinScopeAndUniquenessRejectsConflicts()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var exam = await SeedExamAsync(db, Student, 72);
        var partialExam = await SeedExamAsync(db, Student, 41);
        var emptyExam = await SeedExamAsync(db, OtherStudent, 90);

        var full = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 0);
        var correction = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 1);
        var secondCorrection = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 2);
        var partial = PaperRecordDocuments.Build(PaperRecordDocuments.Partial, 0);
        var partialCorrection = PaperRecordDocuments.Build(PaperRecordDocuments.Partial, 1);

        var firstKey = Guid.NewGuid();
        Assert.Equal(new Stored(1, true),
            await WriteAsync(db, Student, exam, firstKey, full, PaperRecordDocuments.CreatedAt(0), Writer));
        var info = await RevisionAsync(db, Student, exam, 1);
        Assert.Equal(1, info.Revision);
        Assert.Equal((short)1, info.FormatVersion);
        Assert.Equal(firstKey, info.RequestKey);
        Assert.Equal(PaperRecordDocuments.Digest(full), info.RequestDigest);
        Assert.Equal(Writer, info.Actor);
        Assert.Equal(PaperRecordDocuments.CreatedAt(0).UtcDateTime, info.CreatedAt);
        Assert.Equal("object", await TextAsync(db, $"""
            SELECT jsonb_typeof(body) AS "Value" FROM paper_record_revision
            WHERE student_id={Student} AND exam_id={exam} AND revision=1
            """));
        var stored = await BodyAsync(db, Student, exam, 1);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(full), JsonNode.Parse(stored)));
        Assert.Contains("√", stored); // UTF-8 survives storage unchanged
        Assert.Contains("₂", stored);
        Assert.Equal("1", await TextAsync(db, $"""
            SELECT body->>'formatVersion' AS "Value" FROM paper_record_revision
            WHERE student_id={Student} AND exam_id={exam} AND revision=1
            """));

        // A correction is a new immutable snapshot; replaying the same key and digest and resubmitting
        // unchanged content under a fresh key create no revision.
        var correctionKey = Guid.NewGuid();
        Assert.Equal(new Stored(2, true),
            await WriteAsync(db, Student, exam, correctionKey, correction, PaperRecordDocuments.CreatedAt(1), Teacher));
        Assert.Equal(new Stored(2, false),
            await WriteAsync(db, Student, exam, correctionKey, correction, PaperRecordDocuments.CreatedAt(1), Teacher));
        Assert.Equal(new Stored(2, false),
            await WriteAsync(db, Student, exam, Guid.NewGuid(), correction, PaperRecordDocuments.CreatedAt(1), Teacher));
        Assert.Equal(2, await RevisionCountAsync(db, Student, exam));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(full), JsonNode.Parse(await BodyAsync(db, Student, exam, 1))));
        Assert.Equal(new Stored(3, true),
            await WriteAsync(db, Student, exam, Guid.NewGuid(), secondCorrection, PaperRecordDocuments.CreatedAt(2), Teacher));
        Assert.Equal(3, await RevisionCountAsync(db, Student, exam));

        // A partial capture is stored and read independently; declared but uncaptured containers stay empty.
        Assert.Equal(new Stored(1, true),
            await WriteAsync(db, Student, partialExam, Guid.NewGuid(), partial, PaperRecordDocuments.CreatedAt(0), Writer));
        var partialStored = JsonNode.Parse(await BodyAsync(db, Student, partialExam, 1))!.AsObject();
        Assert.True(partialStored.ContainsKey("guidance"));
        Assert.Null(partialStored["guidance"]);
        Assert.Equal(6, partialStored["questions"]!.AsArray().Count);
        Assert.Equal(3, partialStored["coverage"]!["pages"]!["covered"]!.GetValue<int>());
        Assert.Contains(partialStored["questions"]!.AsArray(), question => question!["statement"] is null);

        // Request keys are unique per scope, not across the database.
        Assert.Equal(new Stored(2, true),
            await WriteAsync(db, Student, partialExam, firstKey, partialCorrection, PaperRecordDocuments.CreatedAt(1), Teacher));
        Assert.Equal(2, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision WHERE request_key={firstKey}
            """));

        // Scope isolation: a read scoped to another learner or exam returns no revision, and revision
        // numbers are per scope. This is the storage boundary the authorized read of E08/E09 relies on.
        Assert.Equal(0, await RevisionCountAsync(db, OtherStudent, exam));
        Assert.Equal(0, await RevisionCountAsync(db, Student, emptyExam));
        Assert.Equal(0, await RevisionCountAsync(db, OtherStudent, emptyExam));
        Assert.Equal(2, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision WHERE revision=1
            """));

        // An existing exam with no record stays readable.
        Assert.Equal(1, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM student_exam e
            LEFT JOIN paper_record_revision r ON r.student_id=e.student_id AND r.exam_id=e.id
            WHERE e.id={emptyExam} AND r.revision IS NULL
            """));
        Assert.Equal(90, await ScalarIntAsync(db, $"""
            SELECT score::int AS "Value" FROM student_exam WHERE id={emptyExam}
            """));
        var unchanged = await DatabaseInitializer.UpgradeToTargetAsync(db);
        Assert.Equal(52, unchanged.ToVersion);
        Assert.False(unchanged.Upgraded);

        // The only row identity is the scope and revision columns.
        Assert.Equal(9, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM information_schema.columns
            WHERE table_schema='public' AND table_name='paper_record_revision'
            """));
        Assert.Equal(0, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM information_schema.columns
            WHERE table_schema='public' AND table_name='paper_record_revision' AND column_name='id'
            """));

        var small = """{"formatVersion":1}""";
        var smallDigest = PaperRecordDocuments.Digest(small);
        await RejectAsync(db, "23505", "paper_record_revision_pkey", $"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({Student},{exam},1,1,{Guid.NewGuid()},{smallDigest},{Writer},now(),CAST({small} AS jsonb))
            """);
        await RejectAsync(db, "23505", "paper_record_revision_request_idx", $"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({Student},{exam},4,1,{firstKey},{smallDigest},{Writer},now(),CAST({small} AS jsonb))
            """);
        await RejectAsync(db, "23514", "paper_record_revision_revision_check", $"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({Student},{exam},0,1,{Guid.NewGuid()},{smallDigest},{Writer},now(),CAST({small} AS jsonb))
            """);
        await RejectAsync(db, "23514", "paper_record_revision_format_check", $"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({Student},{exam},4,CAST(0 AS smallint),{Guid.NewGuid()},{smallDigest},{Writer},now(),CAST({small} AS jsonb))
            """);
        await RejectAsync(db, "23514", "paper_record_revision_digest_check", $"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({Student},{exam},4,1,{Guid.NewGuid()},{new string('A', 64)},{Writer},now(),CAST({small} AS jsonb))
            """);
        await RejectAsync(db, "23514", "paper_record_revision_actor_check", $"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({Student},{exam},4,1,{Guid.NewGuid()},{smallDigest},'',now(),CAST({small} AS jsonb))
            """);
        await RejectAsync(db, "23514", "paper_record_revision_body_check", $"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({Student},{exam},4,1,{Guid.NewGuid()},{smallDigest},{Writer},now(),CAST('[]' AS jsonb))
            """);
        await RejectAsync(db, "23514", "paper_record_revision_body_check", $"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({Student},{exam},4,1,{Guid.NewGuid()},{smallDigest},{Writer},now(),CAST('null' AS jsonb))
            """);
        await RejectAsync(db, "23503", "paper_record_revision_exam_fk", $"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({Student},{Guid.NewGuid()},1,1,{Guid.NewGuid()},{smallDigest},{Writer},now(),CAST({small} AS jsonb))
            """);
        Assert.Equal(3, await RevisionCountAsync(db, Student, exam));
    }

    [Fact]
    public async Task ArchiveCleanupRemovesEveryRevisionAndLeavesNoDetachedPayload()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var exam = await SeedExamAsync(db, Student, 51);
        var kept = await SeedExamAsync(db, OtherStudent, 77);
        var body = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 0);
        var correction = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 1);
        await WriteAsync(db, Student, exam, Guid.NewGuid(), body, PaperRecordDocuments.CreatedAt(0), Writer);
        await WriteAsync(db, Student, exam, Guid.NewGuid(), correction, PaperRecordDocuments.CreatedAt(1), Teacher);
        await WriteAsync(db, OtherStudent, kept, Guid.NewGuid(),
            PaperRecordDocuments.Build(PaperRecordDocuments.Partial, 0), PaperRecordDocuments.CreatedAt(0), Writer);
        Assert.Equal(2, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(1, await RevisionCountAsync(db, OtherStudent, kept));

        // Without the authorized scope no read returns a revision, even for a revision number that
        // exists in another scope.
        Assert.Equal(0, await RevisionCountAsync(db, OtherStudent, exam));
        Assert.Equal(0, await RevisionCountAsync(db, Student, kept));
        Assert.Equal(2, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision WHERE revision=1
            """));
        Assert.Equal(1, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision
            WHERE student_id={Student} AND exam_id={exam} AND revision=2
              AND body::text LIKE '%corrected-answer-1%'
            """));

        // Archive cleanup deletes the archived exam; every revision follows by cascade and no answer
        // payload remains anywhere in the table.
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM student_exam WHERE student_id={Student} AND id={exam}");
        Assert.Equal(0, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision WHERE exam_id={exam}
            """));
        Assert.Equal(0, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision WHERE body::text LIKE '%corrected-answer-1%'
            """));
        Assert.Equal(1, await TotalRevisionCountAsync(db));
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM student_exam WHERE id={kept}");
        Assert.Equal(0, await TotalRevisionCountAsync(db));
        Assert.Equal(0, await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM student_exam"""));
        Assert.Equal("paper_record_revision", await TextAsync(db, $"""
            SELECT COALESCE(to_regclass('public.paper_record_revision')::text,'') AS "Value"
            """));
    }

    [Fact]
    public async Task RevisionsSurviveMistakeCandidateAndSourceRemovalAndFollowTheArchive()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var dimensions = PaperRecordDocuments.TypicalSmall;
        var pages = PaperRecordDocuments.PageIds(dimensions);
        var exam = Guid.NewGuid();
        var linked = Guid.NewGuid();
        var operation = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            SELECT {Student}, page, repeat('a',64), 'image/png', 64, 1240, 1754 FROM unnest({pages}::uuid[]) AS page;
            INSERT INTO student_exam(student_id,id,pages,subject,score,admission_hash)
            VALUES({Student},{exam},{pages},2,64,'synthetic');
            INSERT INTO mistake_item(id,student_id,subject,grade,source_exam_id,source_upload_id,source_regions,
                review_status,question_id,created_at,source_kind,content)
            VALUES({linked},{Student},2,7,{exam},'synthetic','[]'::jsonb,2,'catalog:example-question-01',now(),'legacy',
                jsonb_build_object('version',1,'images','[]'::jsonb,'statement','Synthetic','referenceAnswer','A'));
            INSERT INTO exam_operation(caller,request_id,student_id,exam_id,scope_hash,base_version,digest,length,expires_at,receipt)
            VALUES('portal',{operation},{Student},{exam},'scope',NULL,{new string('d', 64)},24,now()+interval '1 hour',NULL);
            """);
        var first = PaperRecordDocuments.Build(dimensions, 0);
        var correction = PaperRecordDocuments.Build(dimensions, 1);
        await WriteAsync(db, Student, exam, Guid.NewGuid(), first, PaperRecordDocuments.CreatedAt(0), Writer);
        await WriteAsync(db, Student, exam, Guid.NewGuid(), correction, PaperRecordDocuments.CreatedAt(1), Teacher);
        var baseline = await RecordsAsync(db, Student, exam);
        Assert.Equal(2, await RevisionCountAsync(db, Student, exam));

        // Removing the mistake link, the candidate and a catalog-only link leaves every revision intact.
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM mistake_item WHERE id={linked}");
        var catalogOnly = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mistake_item(id,student_id,subject,grade,source_upload_id,source_regions,review_status,
                question_id,created_at,source_kind,content)
            VALUES({catalogOnly},{Student},2,7,'synthetic','[]'::jsonb,2,'catalog:example-question-02',now(),'legacy',
                jsonb_build_object('version',1,'images','[]'::jsonb,'statement','Synthetic','referenceAnswer','B'));
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM mistake_item WHERE id={catalogOnly}");
        var pendingCandidate = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mistake_item(id,student_id,subject,grade,source_upload_id,source_regions,review_status,
                created_at,source_kind,content)
            VALUES({pendingCandidate},{Student},2,7,'synthetic','[]'::jsonb,1,now(),'legacy',
                jsonb_build_object('version',1,'images','[]'::jsonb,'statement','Synthetic','referenceAnswer','C'));
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM mistake_item WHERE id={pendingCandidate}");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE exam_operation SET receipt='rejected' WHERE request_id={operation};
            DELETE FROM exam_operation WHERE request_id={operation};
            """);
        Assert.Equal(0, await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM mistake_item"""));
        Assert.Equal(0, await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM exam_operation"""));
        Assert.Equal(baseline, await RecordsAsync(db, Student, exam));

        // Removing permitted sources leaves the snapshot unchanged: every archive page except the first is removed, and the body keeps the declared page
        // descriptor and digest and is never rewritten or orphaned.
        var removedPage = pages[1];
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM worksheet_page WHERE student_id={Student} AND id = ANY({pages[1..]});
            UPDATE student_exam SET pages=ARRAY[{pages[0]}] WHERE student_id={Student} AND id={exam};
            """);
        Assert.Equal(1, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM worksheet_page WHERE student_id={Student}
            """));
        Assert.Equal(baseline, await RecordsAsync(db, Student, exam));
        Assert.Equal(dimensions.Pages, await ScalarIntAsync(db, $"""
            SELECT jsonb_array_length(body->'pages') AS "Value" FROM paper_record_revision
            WHERE student_id={Student} AND exam_id={exam} AND revision=1
            """));
        Assert.Equal(2, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision
            WHERE student_id={Student} AND exam_id={exam} AND body::text LIKE {("%" + removedPage + "%")}
            """));

        // An existing mistake link still blocks deleting the archived exam (unchanged NO ACTION rule).
        var blocker = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mistake_item(id,student_id,subject,grade,source_exam_id,source_upload_id,source_regions,
                review_status,created_at,source_kind,content)
            VALUES({blocker},{Student},2,7,{exam},'synthetic','[]'::jsonb,2,now(),'legacy',
                jsonb_build_object('version',1,'images','[]'::jsonb,'statement','Synthetic','referenceAnswer','D'));
            """);
        await RejectAsync(db, "23503", "mistake_item_source_exam_fk",
            $"DELETE FROM student_exam WHERE student_id={Student} AND id={exam}");
        Assert.Equal(baseline, await RecordsAsync(db, Student, exam));

        // Once the link is removed, the archive owns its revisions and deletion cascades to all of them.
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM mistake_item WHERE id={blocker}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM student_exam WHERE student_id={Student} AND id={exam}");
        Assert.Equal(0, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(0, await TotalRevisionCountAsync(db));
        Assert.Equal(0, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision WHERE body::text LIKE '%corrected-answer-1%'
            """));
    }

    [Fact]
    public async Task MigrationOrderRollbackAndPreviousScoresMistakesReportsSurvive()
    {
        await using (var database = await PostgresTestDatabase.CreateAsync(initialize: false))
        await using (var db = database.CreateContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(Schema49);
            var seeded = await SeedPublishedArchiveAsync(db);
            var before = await PublishedAsync(db, seeded);
            var upgrade = await DatabaseInitializer.UpgradeToTargetAsync(db);
            Assert.Equal(49, upgrade.FromVersion);
            Assert.Equal(52, upgrade.ToVersion);
            Assert.True(upgrade.Upgraded);
            Assert.Equal(before, await PublishedAsync(db, seeded));
            Assert.Equal(0, await TotalRevisionCountAsync(db));
            Assert.Equal("paper_record_revision", await TextAsync(db, $"""
                SELECT COALESCE(to_regclass('public.paper_record_revision')::text,'') AS "Value"
                """));
            var repeated = await DatabaseInitializer.UpgradeToTargetAsync(db);
            Assert.Equal(52, repeated.ToVersion);
            Assert.False(repeated.Upgraded);

            await WriteAsync(db, Student, seeded.Exam, Guid.NewGuid(),
                PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 0), PaperRecordDocuments.CreatedAt(0), Writer);
            await WriteAsync(db, Student, seeded.Exam, Guid.NewGuid(),
                PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 1), PaperRecordDocuments.CreatedAt(1), Teacher);
            Assert.Equal(2, await RevisionCountAsync(db, Student, seeded.Exam));

            // Empty overlay storage rolls back first. Schema 50 then protects private revisions.
            var blocked = await Assert.ThrowsAnyAsync<Exception>(() => db.GetService<IMigrator>().MigrateAsync(Schema49));
            Assert.Contains("Retain private paper revisions during recovery", blocked.ToString());
            Assert.Equal(2, await RevisionCountAsync(db, Student, seeded.Exam));
            Assert.Equal(before, await PublishedAsync(db, seeded));
            Assert.Equal(50, await ScalarIntAsync(db, $"""
                SELECT count(*)::int AS "Value" FROM "__EFMigrationsHistory"
                """));
        }

        await using (var fresh = await PostgresTestDatabase.CreateAsync(initialize: false))
        await using (var db = fresh.CreateContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(Schema49);
            var seeded = await SeedPublishedArchiveAsync(db);
            var before = await PublishedAsync(db, seeded);
            Assert.Equal(52, (await DatabaseInitializer.UpgradeToTargetAsync(db)).ToVersion);
            Assert.Equal(0, await TotalRevisionCountAsync(db));

            // An empty table rolls back cleanly; scores, mistake references and published reports survive.
            await db.GetService<IMigrator>().MigrateAsync(Schema49);
            Assert.Equal("", await TextAsync(db, $"""
                SELECT COALESCE(to_regclass('public.paper_record_revision')::text,'') AS "Value"
                """));
            Assert.Equal(before, await PublishedAsync(db, seeded));
            var reapplied = await DatabaseInitializer.UpgradeToTargetAsync(db);
            Assert.Equal(52, reapplied.ToVersion);
            Assert.True(reapplied.Upgraded);
            Assert.Equal(0, await TotalRevisionCountAsync(db));
        }
    }

    [Fact]
    public async Task StorageSizingStaysWithinTheReviewThresholdAcrossCaptureNoOpsAndCorrections()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        foreach (var (name, dimensions) in new[]
        {
            ("typical-large", PaperRecordDocuments.TypicalLarge),
            ("typical-small", PaperRecordDocuments.TypicalSmall),
            ("long-60-page", PaperRecordDocuments.Long),
        })
        {
            var exam = await SeedExamAsync(db, Student);
            var before = await SizesAsync(db);
            var firstBody = PaperRecordDocuments.Build(dimensions, 0);
            var firstBytes = Encoding.UTF8.GetByteCount(firstBody);
            var firstKey = Guid.NewGuid();
            Assert.Equal(new Stored(1, true),
                await WriteAsync(db, Student, exam, firstKey, firstBody, PaperRecordDocuments.CreatedAt(0), Writer));
            var afterFirst = await SizesAsync(db);
            var firstColumn = await ColumnBytesAsync(db, Student, exam, 1);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(firstBody), JsonNode.Parse(await BodyAsync(db, Student, exam, 1))));
            Assert.True(firstBytes <= MaxRevisionBytes, $"{name} revision exceeds the hard ceiling: {firstBytes} bytes");
            Assert.True(firstBytes <= ReviewRevisionBytes, $"{name} first capture triggers the review threshold: {firstBytes} bytes");
            Assert.True(firstBytes / dimensions.Positions <= ReviewBytesPerPosition,
                $"{name} exceeds the per-position review threshold: {firstBytes / dimensions.Positions} bytes");
            output.WriteLine($"sizing paper={name} pages={dimensions.Pages} questions={dimensions.Questions} " +
                $"positions={dimensions.Positions} firstCapture serialized={firstBytes} column={firstColumn} " +
                $"bytesPerPosition={firstBytes / dimensions.Positions} table={afterFirst.Table - before.Table} " +
                $"index={afterFirst.Index - before.Index} total={afterFirst.Total - before.Total}");

            // Repeated no-op runs (same key and digest, and fresh keys with unchanged content) add
            // neither a revision nor bytes.
            for (var run = 0; run < 5; run++)
            {
                var key = run < 3 ? firstKey : Guid.NewGuid();
                Assert.Equal(new Stored(1, false),
                    await WriteAsync(db, Student, exam, key, firstBody, PaperRecordDocuments.CreatedAt(0), Writer));
            }
            var afterNoOps = await SizesAsync(db);
            Assert.Equal(1, await RevisionCountAsync(db, Student, exam));
            Assert.Equal(afterFirst.Total, afterNoOps.Total);
            Assert.Equal(afterFirst.Table, afterNoOps.Table);
            Assert.Equal(afterFirst.Index, afterNoOps.Index);

            // Successive factual corrections each add exactly one complete snapshot.
            long correctedBytes = 0;
            long correctedColumns = 0;
            for (var variant = 1; variant <= 3; variant++)
            {
                var body = PaperRecordDocuments.Build(dimensions, variant);
                var bytes = Encoding.UTF8.GetByteCount(body);
                var previous = await SizesAsync(db);
                Assert.Equal(new Stored(variant + 1, true),
                    await WriteAsync(db, Student, exam, Guid.NewGuid(), body, PaperRecordDocuments.CreatedAt(variant), Teacher));
                var current = await SizesAsync(db);
                var column = await ColumnBytesAsync(db, Student, exam, variant + 1);
                correctedBytes += bytes;
                correctedColumns += column;
                Assert.True(bytes <= ReviewRevisionBytes, $"{name} correction revision triggers the review threshold: {bytes} bytes");
                output.WriteLine($"sizing paper={name} correction={variant} revision={variant + 1} serialized={bytes} " +
                    $"column={column} tableDelta={current.Table - previous.Table} indexDelta={current.Index - previous.Index} " +
                    $"totalDelta={current.Total - previous.Total}");
            }
            Assert.Equal(4, await RevisionCountAsync(db, Student, exam));
            var afterCorrections = await SizesAsync(db);
            var growth = afterCorrections.Total - before.Total;
            Assert.True(growth <= ReviewSeriesGrowthBytes,
                $"{name} series growth triggers the review threshold: {growth} bytes");
            Assert.True(afterCorrections.Table >= afterFirst.Table);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(firstBody), JsonNode.Parse(await BodyAsync(db, Student, exam, 1))));
            Assert.Equal(correctedColumns, await ScalarLongAsync(db, $"""
                SELECT COALESCE(sum(pg_column_size(body)), 0)::bigint AS "Value" FROM paper_record_revision
                WHERE student_id={Student} AND exam_id={exam} AND revision > 1
                """));
            output.WriteLine($"sizing paper={name} series revisions=4 firstSerialized={firstBytes} " +
                $"correctionsSerialized={correctedBytes} storedColumns={firstColumn + correctedColumns} " +
                $"tableGrowth={growth - (afterCorrections.Index - before.Index)} indexGrowth={afterCorrections.Index - before.Index} " +
                $"totalGrowth={growth} rows={await RevisionCountAsync(db, Student, exam)}");
        }
    }

    private sealed record Stored(int Revision, bool Changed);
    private sealed record Latest(int Revision, bool Same);
    private sealed record Existing(int Revision, string Digest);
    private sealed record RevisionInfo(int Revision, short FormatVersion, Guid RequestKey, string RequestDigest, string Actor, DateTime CreatedAt);
    private sealed record RelationSizes(long Table, long Index, long Total);
    private sealed record Seeded(Guid Exam, Guid Page, Guid Mistake, Guid Report);

    // The storage protocol E04 owns: allocate the next revision per archived exam under the archive row
    // lock, return the original revision for an identical key and digest, add no revision for equivalent
    // content, and reject changed content under a reused key.
    private static async Task<Stored> WriteAsync(MistakeDbContext db, string student, Guid exam, Guid requestKey,
        string body, DateTimeOffset createdAt, string actor, CancellationToken ct = default)
    {
        var digest = PaperRecordDocuments.Digest(body);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var locked = await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM student_exam WHERE student_id={student} AND id={exam} FOR UPDATE
            """).ToListAsync(ct);
        if (locked.Count == 0) throw new InvalidOperationException("archived exam scope is missing");
        var existing = await db.Database.SqlQuery<Existing>($"""
            SELECT revision AS "Revision", request_digest AS "Digest" FROM paper_record_revision
            WHERE student_id={student} AND exam_id={exam} AND request_key={requestKey}
            """).SingleOrDefaultAsync(ct);
        if (existing is not null)
        {
            if (!string.Equals(existing.Digest, digest, StringComparison.Ordinal))
                throw new InvalidOperationException("request_conflict");
            await transaction.CommitAsync(ct);
            return new(existing.Revision, false);
        }
        var latest = await db.Database.SqlQuery<Latest>($"""
            SELECT revision AS "Revision", (body = CAST({body} AS jsonb)) AS "Same" FROM paper_record_revision
            WHERE student_id={student} AND exam_id={exam} ORDER BY revision DESC LIMIT 1
            """).SingleOrDefaultAsync(ct);
        if (latest is { Same: true })
        {
            await transaction.CommitAsync(ct);
            return new(latest.Revision, false);
        }
        var revision = (latest?.Revision ?? 0) + 1;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({student},{exam},{revision},1,{requestKey},{digest},{actor},{createdAt.UtcDateTime},CAST({body} AS jsonb))
            """, ct);
        await transaction.CommitAsync(ct);
        return new(revision, true);
    }

    private static async Task<Guid> SeedExamAsync(MistakeDbContext db, string student, int? score = null)
    {
        var exam = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,subject,score,admission_hash)
            VALUES({student},{exam},ARRAY[]::uuid[],2,{score},'synthetic')
            """);
        return exam;
    }

    private static async Task<Seeded> SeedPublishedArchiveAsync(MistakeDbContext db)
    {
        var page = Guid.NewGuid();
        var exam = Guid.NewGuid();
        var mistake = Guid.NewGuid();
        var report = Guid.NewGuid();
        var scoreToken = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            VALUES({Student},{page},{new string('a', 64)},'image/png',64,1240,1754);
            INSERT INTO student_exam(student_id,id,title,subject,exam_date,score,max_score,score_a,max_score_a,score_b,max_score_b,
                score_token,pages,admission_hash)
            VALUES({Student},{exam},'Synthetic paper',2,DATE '2026-06-10',58,100,30,50,28,50,{scoreToken},ARRAY[{page}],'synthetic');
            INSERT INTO mistake_item(id,student_id,subject,grade,source_exam_id,source_upload_id,source_regions,
                review_status,question_id,created_at,source_kind,content)
            VALUES({mistake},{Student},2,7,{exam},'synthetic','[]'::jsonb,2,'catalog:example-question-01',now(),'legacy',
                jsonb_build_object('version',1,'images','[]'::jsonb,'statement','Synthetic','referenceAnswer','A'));
            INSERT INTO exam_report(id,student_id,exam_id,latest_revision,published_revision,created_at,updated_at)
            VALUES({report},{Student},{exam},1,1,now(),now());
            INSERT INTO exam_report_revision(report_id,revision,body,format_version,author,reason,created_at,digest,request_key,subject)
            VALUES({report},1,'# Synthetic report',1,'editor','synthetic',now(),{new string('b', 64)},{Guid.NewGuid()},2);
            INSERT INTO exam_publication(report_id,revision,previous_revision,fingerprint,snapshot_json,published_at,request_key,actor,caller)
            VALUES({report},1,NULL,{new string('c', 64)},'[]',now(),{Guid.NewGuid()},'editor','portal');
            """);
        return new(exam, page, mistake, report);
    }

    private static Task<string> PublishedAsync(MistakeDbContext db, Seeded seeded) => TextAsync(db, $"""
        SELECT e.score::int||'|'||e.max_score::int||'|'||e.score_a::int||'|'||e.score_b::int||'|'||e.score_token||'|'||e.pages[1]||'|'||
               (SELECT question_id||'|'||source_exam_id FROM mistake_item m WHERE m.id={seeded.Mistake})||'|'||
               (SELECT r.body||'|'||r.digest FROM exam_report_revision r WHERE r.report_id={seeded.Report} AND r.revision=1)||'|'||
               (SELECT p.fingerprint||'|'||p.actor FROM exam_publication p WHERE p.report_id={seeded.Report} AND p.revision=1)||'|'||
               (SELECT h.published_revision FROM exam_report h WHERE h.id={seeded.Report}) AS "Value"
        FROM student_exam e WHERE e.student_id={Student} AND e.id={seeded.Exam}
        """);

    private static Task<string> BodyAsync(MistakeDbContext db, string student, Guid exam, int revision) =>
        TextAsync(db, $"""
            SELECT body::text AS "Value" FROM paper_record_revision
            WHERE student_id={student} AND exam_id={exam} AND revision={revision}
            """);

    private static Task<RevisionInfo> RevisionAsync(MistakeDbContext db, string student, Guid exam, int revision) =>
        db.Database.SqlQuery<RevisionInfo>($"""
            SELECT revision AS "Revision", format_version AS "FormatVersion", request_key AS "RequestKey",
                   request_digest AS "RequestDigest", actor AS "Actor", created_at AS "CreatedAt"
            FROM paper_record_revision WHERE student_id={student} AND exam_id={exam} AND revision={revision}
            """).SingleAsync();

    private static Task<int> ColumnBytesAsync(MistakeDbContext db, string student, Guid exam, int revision) =>
        db.Database.SqlQuery<int>($"""
            SELECT pg_column_size(body) AS "Value" FROM paper_record_revision
            WHERE student_id={student} AND exam_id={exam} AND revision={revision}
            """).SingleAsync();

    private static Task<RelationSizes> SizesAsync(MistakeDbContext db) =>
        db.Database.SqlQuery<RelationSizes>($"""
            SELECT pg_table_size('public.paper_record_revision') AS "Table",
                   pg_indexes_size('public.paper_record_revision') AS "Index",
                   pg_total_relation_size('public.paper_record_revision') AS "Total"
            """).SingleAsync();

    private static Task<int> RevisionCountAsync(MistakeDbContext db, string student, Guid exam) =>
        ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision WHERE student_id={student} AND exam_id={exam}
            """);

    private static Task<int> TotalRevisionCountAsync(MistakeDbContext db) =>
        ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision
            """);

    private static Task<string> RecordsAsync(MistakeDbContext db, string student, Guid exam) => TextAsync(db, $"""
        SELECT COALESCE(string_agg(revision||'|'||request_key||'|'||request_digest||'|'||actor||'|'||md5(body::text), ';' ORDER BY revision), '') AS "Value"
        FROM paper_record_revision WHERE student_id={student} AND exam_id={exam}
        """);

    private static Task<string> TextAsync(MistakeDbContext db, FormattableString sql) =>
        db.Database.SqlQuery<string>(sql).SingleAsync();

    private static Task<int> ScalarIntAsync(MistakeDbContext db, FormattableString sql) =>
        db.Database.SqlQuery<int>(sql).SingleAsync();

    private static Task<long> ScalarLongAsync(MistakeDbContext db, FormattableString sql) =>
        db.Database.SqlQuery<long>(sql).SingleAsync();

    private static async Task RejectAsync(MistakeDbContext db, string state, string constraint, FormattableString sql)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(sql));
        Assert.Equal(state, error.SqlState);
        Assert.Equal(constraint, error.ConstraintName);
    }
}
