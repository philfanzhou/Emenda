using Emenda.Database.Entities;
using Emenda.Database.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

public sealed class MistakeListPostgresTests
{
    [Fact]
    public async Task PagingBreaksTimestampTiesAndDoesNotTrackReadOnlyRows()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var created = DateTimeOffset.UtcNow;
        var rows = Enumerable.Range(1, 3).Select(index => new MistakeItemEntity
        {
            StudentId = "student-a", SourceUploadId = $"upload-{index}", CreatedAt = created,
            Subject = 1, Grade = 2, ReviewStatus = 1
        }).ToArray();
        db.MistakeItems.AddRange(rows);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var repository = new MistakeItemRepository(db);
        var first = await repository.GetListAsync("student-a", 1, 2, 1, 1, 2);
        var second = await repository.GetListAsync("student-a", 1, 2, 1, 2, 2);
        Assert.Equal(3, first.TotalCount);
        Assert.Equal(rows.Select(row => row.Id).OrderDescending(),
            first.Items.Concat(second.Items).Select(item => item.Id));
        Assert.Empty(db.ChangeTracker.Entries());
        var beyond = await repository.GetListAsync("student-a", 1, 2, 1, int.MaxValue, 100);
        Assert.Empty(beyond.Items);
        Assert.Equal(3, beyond.TotalCount);
    }
}
