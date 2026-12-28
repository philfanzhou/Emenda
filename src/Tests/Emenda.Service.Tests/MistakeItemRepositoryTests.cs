using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Database.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

public sealed class MistakeItemRepositoryTests
{
    private static MistakeDbContext CreateContext() => new(new DbContextOptionsBuilder<MistakeDbContext>()
        .UseInMemoryDatabase("mistake-repository-" + Guid.NewGuid().ToString("N")).Options);

    private static MistakeItemEntity Item(string upload, DateTimeOffset created, string path, (int X1, int Y1, int X2, int Y2)? box)
        => new()
        {
            Id = Guid.NewGuid(), StudentId = "student-a", Subject = 2, Grade = 4, SourceUploadId = upload,
            SourceRegions = [new() { SourceImagePath = path,
                BoundingBox = box is { } b ? new() { X1 = b.X1, Y1 = b.Y1, X2 = b.X2, Y2 = b.Y2 } : null }],
            ReviewStatus = 2, ReviewerId = "reviewer", ReviewedAt = created, RootCause = "cause",
            Content = "{\"version\":1,\"images\":[]}", SourceDetail = "{\"jobId\":\"synthetic\"}",
            QuestionId = "question-1", CreatedAt = created, UpdatedAt = created
        };

    [Fact]
    public async Task ByUploadOrdersInTheStoreMapsRegionsAndDoesNotTrackRows()
    {
        await using var db = CreateContext();
        var created = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var earlier = Item("upload-1", created, "mistakes/a.png", (1, 2, 3, 4));
        var later = Item("upload-1", created.AddMinutes(5), "mistakes/b.png", null);
        var other = Item("upload-2", created.AddDays(-1), "mistakes/c.png", null);
        db.MistakeItems.AddRange(earlier, later, other);
        await db.SaveChangesAsync();
        var storedContent = earlier.Content;
        var storedDetail = earlier.SourceDetail;
        db.ChangeTracker.Clear();

        var repository = new MistakeItemRepository(db);
        var items = await repository.GetBySourceUploadIdAsync("upload-1");

        Assert.Equal([earlier.Id, later.Id], items.Select(item => item.Id));
        Assert.Empty(db.ChangeTracker.Entries());
        var first = items[0];
        Assert.Equal(("student-a", 2, 4, "upload-1", 2, "reviewer", "cause", "question-1"),
            (first.StudentId, first.Subject, first.Grade, first.SourceUploadId, first.ReviewStatus,
                first.ReviewerId, first.RootCause, first.QuestionId));
        Assert.Equal(storedContent, first.Content);
        Assert.Equal(storedDetail, first.SourceDetail);
        var region = Assert.Single(first.SourceRegions);
        Assert.Equal("mistakes/a.png", region.SourceImagePath);
        Assert.Equal((1, 2, 3, 4), (region.BoundingBox!.X1, region.BoundingBox.Y1, region.BoundingBox.X2, region.BoundingBox.Y2));
        Assert.Null(Assert.Single(items[1].SourceRegions).BoundingBox);
    }

    [Fact]
    public async Task ListOrdersProjectsAndPagesInTheStore()
    {
        await using var db = CreateContext();
        var created = new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.Zero);
        var first = Item("upload-a", created, "mistakes/a.png", (10, 20, 30, 40));
        var second = Item("upload-b", created.AddMinutes(1), "mistakes/b.png", null);
        var third = Item("upload-c", created.AddMinutes(2), "mistakes/c.png", null);
        var foreign = Item("upload-d", created.AddMinutes(3), "mistakes/d.png", null);
        foreign.StudentId = "student-b";
        db.MistakeItems.AddRange(first, second, third, foreign);
        await db.SaveChangesAsync();
        var storedContent = third.Content;
        db.ChangeTracker.Clear();

        var repository = new MistakeItemRepository(db);
        var (page1, total1) = await repository.GetListAsync("student-a", 2, 4, 0, 1, 2);
        var (page2, total2) = await repository.GetListAsync("student-a", 2, 4, 0, 2, 2);

        Assert.Equal(3, total1);
        Assert.Equal(3, total2);
        Assert.Equal([third.Id, second.Id], page1.Select(item => item.Id));
        Assert.Equal([first.Id], page2.Select(item => item.Id));
        Assert.Empty(db.ChangeTracker.Entries());
        var region = Assert.Single(page2[0].SourceRegions);
        Assert.Equal((10, 20, 30, 40), (region.BoundingBox!.X1, region.BoundingBox.Y1, region.BoundingBox.X2, region.BoundingBox.Y2));
        Assert.Equal(storedContent, page1[0].Content);
    }
}
