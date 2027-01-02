using Emenda.Database;
using Emenda.Database.Entities;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Emenda.Database.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

public sealed class MistakeListPostgresTests
{
    [Fact]
    public async Task UpgradeRemovesDecisionsAndNeverRestoresRejectedMistakes()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync("20261231020000_MaterialOrigins");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO mistake_item(id,student_id,subject,grade,source_upload_id,source_regions,review_status,
                reviewer_id,reviewed_at,created_at,source_kind,content,root_cause)
            SELECT gen_random_uuid(),'learner',2,7,'source','[]'::jsonb,n,'actor',now(),now(),'legacy',
                jsonb_build_object('version',1,'images','[]'::jsonb), n::text FROM generate_series(0,3) n
            """);
        Assert.Equal(61, (await DatabaseInitializer.UpgradeToTargetAsync(db)).ToVersion);
        Assert.False((await DatabaseInitializer.UpgradeToTargetAsync(db)).Upgraded);
        Assert.Equal(4, await db.MistakeItems.CountAsync());
        var repository = new MistakeItemRepository(db);
        var page = await repository.GetListAsync("learner", 0, 0, 1, 20);
        Assert.Equal(new[] { "1", "2" }, page.Items.Select(i => i.RootCause).Order());
        foreach (var id in await db.MistakeItems.Where(m => m.WithdrawnAt != null).Select(m => m.Id).ToListAsync())
            Assert.Null(await repository.GetByIdAsync(id));
    }

    [Fact]
    public async Task MaterialCountsAndPagesUseTheSameStudentAndParent()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var material = Guid.NewGuid();
        var empty = Guid.NewGuid();
        var rows = Enumerable.Range(0, 6).Select(i => new MistakeItemEntity
        {
            StudentId = i == 4 ? "other" : "student", SourceUploadId = $"unrelated-{i}",
            MaterialKind = i == 5 ? "exam" : "worksheet", MaterialId = material, MaterialQuestionId = Guid.NewGuid(),
            Subject = 2, Grade = 9, WithdrawnAt = i == 3 ? DateTimeOffset.UtcNow : null
        }).ToArray();
        db.MistakeItems.AddRange(rows);
        await db.SaveChangesAsync();
        var repository = new MistakeItemRepository(db);
        var counts = await repository.CountMaterialsAsync("student", "worksheet", [material, empty], default);
        Assert.Equal(0, counts[empty]);
        Assert.Equal(3, counts[material]);
        var (page, total) = await repository.GetListAsync("student", 2, 9, 1, 1, null, "worksheet", material);
        Assert.Equal(counts[material], total);
        Assert.Contains(Assert.Single(page).MaterialQuestionId, rows.Take(3).Select(m => m.MaterialQuestionId));
        Assert.Empty((await repository.GetListAsync("student", 2, 9, 1, 5, null, "homework", material)).Items);
    }

    [Fact]
    public async Task PagingBreaksTimestampTiesAndDoesNotTrackReadOnlyRows()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var created = DateTimeOffset.UtcNow;
        var rows = Enumerable.Range(1, 3).Select(index => new MistakeItemEntity
        {
            StudentId = "student-a", SourceUploadId = $"upload-{index}", CreatedAt = created,
            Subject = 1, Grade = 2,
        }).ToArray();
        db.MistakeItems.AddRange(rows);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var repository = new MistakeItemRepository(db);
        var first = await repository.GetListAsync("student-a", 1, 2, 1, 2);
        var second = await repository.GetListAsync("student-a", 1, 2, 2, 2);
        Assert.Equal(3, first.TotalCount);
        Assert.Equal(rows.Select(row => row.Id).OrderDescending(),
            first.Items.Concat(second.Items).Select(item => item.Id));
        Assert.Empty(db.ChangeTracker.Entries());
        var beyond = await repository.GetListAsync("student-a", 1, 2, int.MaxValue, 100);
        Assert.Empty(beyond.Items);
        Assert.Equal(3, beyond.TotalCount);
    }
}
