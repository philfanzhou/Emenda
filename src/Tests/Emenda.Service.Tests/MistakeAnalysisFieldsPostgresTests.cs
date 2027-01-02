using Emenda.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Emenda.Service.Tests;

public sealed class MistakeAnalysisFieldsPostgresTests
{
    private const string Previous = "20270102020000_ArchiveReadiness";

    [Fact]
    public async Task UpgradeAddsNullableAnalysisColumnsWithObjectChecksAndDownRemovesThem()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        var item = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO mistake_item(id,student_id,subject,grade,source_upload_id,source_regions,created_at,source_kind,content,source_detail) " +
            "VALUES ({0},'s',2,9,{1},'[]'::jsonb,now(),'legacy','{{}}'::jsonb,null)",
            item, $"legacy:{item:N}");
        Assert.Equal(0, await CountColumnsAsync(db));

        await migrator.MigrateAsync();
        Assert.Equal(3, await CountColumnsAsync(db));
        Assert.Equal("null|null|null", await ReadVerdictsAsync(db, item));

        var invalid = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(
            "UPDATE mistake_item SET review_verdict = '[]'::jsonb WHERE id = {0}", item));
        Assert.Equal(PostgresErrorCodes.CheckViolation, invalid.SqlState);

        await db.Database.ExecuteSqlRawAsync(
            "UPDATE mistake_item SET review_verdict = jsonb_build_object('verdict','misjudged','decision','withdrawn'), " +
            "crop_verdict = jsonb_build_object('ok',false,'issues',jsonb_build_array('missing_answer')), " +
            "crop_recipe = jsonb_build_object('version',1,'parts',jsonb_build_array()) WHERE id = {0}", item);
        var values = await ReadVerdictsAsync(db, item);
        Assert.Contains("misjudged", values);
        Assert.Contains("missing_answer", values);

        await migrator.MigrateAsync(Previous);
        Assert.Equal(0, await CountColumnsAsync(db));

        await migrator.MigrateAsync();
        Assert.Equal(3, await CountColumnsAsync(db));
        Assert.Equal("null|null|null", await ReadVerdictsAsync(db, item));
    }

    private static async Task<int> CountColumnsAsync(MistakeDbContext db)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*)::int FROM information_schema.columns " +
            "WHERE table_schema='public' AND table_name='mistake_item' " +
            "AND column_name IN ('review_verdict','crop_verdict','crop_recipe')", connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> ReadVerdictsAsync(MistakeDbContext db, Guid id)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT coalesce(review_verdict::text,'null')||'|'||coalesce(crop_verdict::text,'null')||'|'||coalesce(crop_recipe::text,'null') " +
            "FROM mistake_item WHERE id=$1", connection);
        command.Parameters.AddWithValue(id);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
