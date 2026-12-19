using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Host;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Emenda.Service.Tests;

public class RepracticeSourcePostgresTests
{
    [Fact]
    public async Task PostgresCursorReturnsRemainingSourceAndPreservesZeroOverlap()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var student = Guid.NewGuid().ToString();
        var question = Guid.NewGuid().ToString();
        var exam = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,admission_hash,analysis_job)
            VALUES({student},{exam},ARRAY[]::uuid[],'saved',{Guid.NewGuid()})
            """);
        db.MistakeItems.AddRange(Enumerable.Range(0,202).Select(i => new MistakeItemEntity
        {
            SourceUploadId = Guid.NewGuid().ToString(), StudentId = student, Subject = 2, Grade = 6,
            SourceExamId = exam, ReviewStatus = 2, QuestionId = question, RootCause = "test"
        }));
        await db.SaveChangesAsync();
        db.CallerScope = "school";
        var query = new RepracticeSources.Query(student,[2], ExamId:exam);
        var first = await RepracticeSources.PageAsync(db,query,default);
        Assert.Equal(201, first.Count);
        var rest = await RepracticeSources.PageAsync(db,query with { After = first[199].Id, QuestionIds = [question] }, default);
        Assert.Equal(2, rest.Count);
        Assert.Equal(202,first.Take(200).Concat(rest).Select(x => x.Id).Distinct().Count());
        Assert.All(rest, x => Assert.Equal("test", x.RootCause));
    }
}

public class RepracticeSourceTests
{
    [Fact]
    public async Task ScopeVisibilityAndHistoryAreIndependent()
    {
        await using var db = new MistakeDbContext(new DbContextOptionsBuilder<MistakeDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var student = Guid.NewGuid().ToString();
        var q = Guid.NewGuid().ToString();
        MistakeItemEntity Item() => new() { StudentId = student, Subject = 2, ReviewStatus = 2,
            SourceCaller = "school", QuestionId = q, RootCause = "cause" };
        var foreign = Item(); foreign.StudentId = Guid.NewGuid().ToString();
        var pending = Item(); pending.ReviewStatus = 1;
        var other = Item(); other.Subject = 1;
        var unlinked = Item(); unlinked.QuestionId = null;
        db.AddRange(Item(), Item(), foreign, pending, other, unlinked);
        await db.SaveChangesAsync();
        db.CallerScope = "school";
        var query = new RepracticeSources.Query(student, [2]);
        var page = await RepracticeSources.PageAsync(db, query, default);
        Assert.Equal(3, page.Count);
        Assert.All(page, x => Assert.Null(x.RootCause));
        var history = await RepracticeSources.PageAsync(db, query with { QuestionIds = [q] }, default);
        Assert.Equal(2, history.Count);
        Assert.All(history, x => Assert.Equal("cause", x.RootCause));
    }
}
