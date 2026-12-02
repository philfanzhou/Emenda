using System.Text.Json;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Database.Repositories;
using Emenda.Domain.Models;
using Emenda.Domain.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Emenda.Service.Tests;

public sealed class LegacyImageEvidencePostgresTests
{
    [Fact]
    public async Task MigratedCompletedReceiptIsEvidenceForTheExactVerifiedOriginalOnly()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync(IdleAnalysisRemovalSchema.Migration);
        var key = new string('a', 64);
        var original = $"mistakes/intake/{key}/00.jpg";
        var response = JsonSerializer.Serialize(new { success = true, sourceId = key,
            items = new[] { new { id = Guid.NewGuid(), imagePaths = new[] { original } } } });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO product_intake_request(request_id,caller,student_id,payload_hash,response,created_at)
            VALUES ({key},'portal','test',repeat('b',64),{response}::jsonb,now())
            """);
        await DatabaseInitializer.UpgradeToTargetAsync(db);
        Assert.Equal((true, 0L, 0L), await Evidence(db, original));
        foreach (var path in ThumbnailHelper.GetAllThumbnailPaths(original).Append(original.Replace("00.jpg", "01.jpg")))
            Assert.Equal((false, 0L, 0L), await Evidence(db, path));
    }

    [Fact]
    public async Task ReplacementRollbackReviewAndDeletionChangeOnlyTheCommittedItemReferences()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await using var reader = database.CreateContext();
        var a = $"mistakes/intake/{new string('a', 64)}/00.jpg";
        const string b = "uploads/test/b.jpg", c = "mistakes/test/c.png";
        var first = Item(a, a, b);
        var second = Item(a);
        db.AddRange(first, second);
        await db.SaveChangesAsync();
        var service = Domain(db);
        Assert.Equal((false, 2L, 0L), await Evidence(reader, a));
        await service.UpdateMistakeItemPartialAsync(second.Id, sourceRegions: [new() { SourceImagePath = a,
            BoundingBox = new() { X1 = 1, Y1 = 2, X2 = 30, Y2 = 40 } }]);
        await service.ReviewMistakeItemAsync(second.Id, (int)ReviewStatus.Rejected, "test", null);
        Assert.Equal((false, 2L, 0L), await Evidence(reader, a));
        List<SourceRegionModel> replacement = [new() { SourceImagePath = b }, new() { SourceImagePath = c }];
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await service.UpdateMistakeItemPartialAsync(first.Id, sourceRegions: replacement);
            Assert.Equal((false, 2L, 0L), await Evidence(reader, a));
            await tx.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        Assert.Equal((false, 2L, 0L), await Evidence(reader, a));
        Assert.Equal((false, 0L, 0L), await Evidence(reader, c));
        await service.UpdateMistakeItemPartialAsync(first.Id, sourceRegions: replacement);
        Assert.Equal((false, 1L, 0L), await Evidence(reader, a));
        Assert.Equal((false, 1L, 0L), await Evidence(reader, b));
        Assert.Equal((false, 1L, 0L), await Evidence(reader, c));
        Assert.True(await service.DeleteMistakeItemAsync(second.Id));
        Assert.Equal((false, 0L, 0L), await Evidence(reader, a));
    }

    [Fact]
    public async Task APathLockAndZeroExactReferencesDoNotProtectAnOrdinaryLegacyImageFamily()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var observer = database.CreateContext();
        await using var writer = database.CreateContext();
        const string original = "mistakes/test/page.jpg", sibling = "mistakes/test/page.png";
        var item = Item(sibling);
        writer.Add(item);
        await writer.SaveChangesAsync();
        Assert.Equal(ThumbnailHelper.GetAllThumbnailPaths(original), ThumbnailHelper.GetAllThumbnailPaths(sibling));
        // Hold the same kind of key lock the extraction collector uses, without invoking any collector.
        await using var tx = await observer.Database.BeginTransactionAsync();
        await observer.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({original},0))");
        Assert.Equal((false, 0L, 1L), await Evidence(observer, original));
        writer.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        await Domain(writer).UpdateMistakeItemPartialAsync(item.Id, sourceRegions: [new() { SourceImagePath = original }]);
        Assert.Equal((false, 1L, 0L), await Evidence(observer, original));
    }

    [Fact]
    public async Task CountsRetainedOriginalAndDistinctItemsSharingDisplayPaths()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        const string original = "mistakes/old.dir/page.1.jpg";
        var variants = ThumbnailHelper.GetAllThumbnailPaths(original);
        var retained = Item();
        retained.SourceUploadId = $"extract:{Guid.NewGuid():N}";
        MistakeSource.SetAnalysis(retained, JsonSerializer.Serialize(new
        {
            sourceVersion = 1, retainedFiles = new[] { new { path = original } }
        }));
        db.AddRange(retained, Item(original, variants[0]), Item(variants.ToArray()),
            Item("mistakes/old.dir/page.1.png"), Item("mistakes/other/page.1.png",
                "mistakes/old.dir/page.10.png", "mistakes/old.dir/Page.1.png"));
        await db.SaveChangesAsync();

        Assert.Equal((false, 2L, 3L), await Evidence(db, original));
    }

    private static MistakeItemEntity Item(params string[] paths) => new()
    {
        StudentId = "test", SourceUploadId = "legacy-test", Subject = 2, Grade = 4, ReviewStatus = (int)ReviewStatus.PendingReview,
        SourceRegions = paths.Select(path => new SourceRegionEntry { SourceImagePath = path }).ToList()
    };

    private static MistakeDomainService Domain(MistakeDbContext db) =>
        new(new MistakeItemRepository(db), new ProcessLogRepository(db), new UnitOfWork(db));

    private static async Task<(bool Receipt, long ExactItems, long RelatedItems)> Evidence(MistakeDbContext db, string path)
    {
        // Bind psql's quoted variable through the driver; run the actual verification query on the caller's connection.
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy-image-evidence.sql"));
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = new NpgsqlCommand(sql.Replace(":'image_path'", "@path"), (NpgsqlConnection)db.Database.GetDbConnection());
            cmd.Parameters.AddWithValue("path", path);
            await using var rows = await cmd.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            return (rows.GetBoolean(0), rows.GetInt64(1), rows.GetInt64(2));
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
