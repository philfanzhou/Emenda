using System.Text.Json;
using Emenda.Common.Oss;
using Emenda.Database.Repositories;
using Emenda.Domain.Models;
using Emenda.Domain.Services;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

public sealed partial class ExamCandidatesPostgresTests
{
    [Fact]
    public async Task InterruptedPublicationLeavesOnlyReclaimablePicturesAndTheRetryPublishesOnePendingItem()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        await f.SeedAsync();
        var fingerprint = (await f.Data("get_exam", new { })).GetProperty("fingerprint").GetString()!;
        var request = Guid.NewGuid();
        var q = ExamCandidatesTests.Candidate(f.Pages);
        var input = new ExtractionService.CandidateRequest(0, fingerprint, [q]);
        var access = new ExtractionAccess(f.Call.Caller, f.Call.Actor.ToString());
        var service = f.Service();
        await using (var interrupted = database.CreateContext())
        {
            interrupted.CallerScope = f.Call.Caller;
            await using var tx = await interrupted.Database.BeginTransactionAsync();
            await service.SubmitExamCandidatesAsync(interrupted, access, f.Call.Student, f.Call.Exam, 2, request,
                input, CancellationToken.None);
            await tx.RollbackAsync();
        }
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        Assert.Empty(await db.ExtractionJobs.ToListAsync());
        Assert.Empty(await db.MistakeItems.ToListAsync());
        Assert.True((await db.ExtractionObjects.SingleAsync()).Pending);
        await service.RunCleanupAsync();
        Assert.Empty(await db.ExtractionObjects.AsNoTracking().ToListAsync());
        var stale = (await f.InvokeAsync("submit_exam_mistakes", input with { ExpectedVersion = 1 })).Body;
        Assert.Equal("version_conflict", stale.GetProperty("errorCode").GetString());
        var receipt = await f.Data("submit_exam_mistakes", input, request);
        Assert.Equal(1, receipt.GetProperty("pending").GetInt32());
        Assert.True(JsonElement.DeepEquals(receipt, await f.Data("submit_exam_mistakes", input, request)));
        var job = await db.ExtractionJobs.SingleAsync();
        var item = await db.MistakeItems.AsNoTracking().SingleAsync();
        Assert.Equal((int)ReviewStatus.PendingReview, item.ReviewStatus);
        Assert.Equal(f.Call.Exam, item.SourceExamId);
        Assert.Single(item.SourceRegions);
        var view = Assert.Single((await service.GetAsync(access, job.Id)).Questions);
        Assert.Empty(view.Images);
        Assert.Equal(q.QuestionId, view.Question.Id);
        Assert.Equal(q.StudentAnswer, view.Question.StudentAnswer);
        Assert.Equal(q.ReferenceAnswer, view.Question.ReferenceAnswer);
        Assert.Equal(q.Explanation, view.Question.Explanation);
        Assert.Equal(q.Evidence, view.Question.Evidence);
        var picture = Assert.IsType<ExtractionPrimaryImage>(view.PrimaryImage);
        Assert.Equal(240, picture.Width);
        Assert.Equal(70 + 16 + 120, picture.Height);
        foreach (var (size, _) in ImageVariants.Sizes)
        {
            var variant = await service.ReadCropAsync(access, job.Id, q.QuestionId, 1, 0, size);
            Assert.Equal("image/jpeg", variant.ContentType);
            Assert.NotEmpty(variant.Bytes);
        }
        Assert.Empty((await f.Data("list_exam_mistakes", new { })).GetProperty("items").EnumerateArray());
        var reviewer = new MistakeDomainService(new MistakeItemRepository(db), new ProcessLogRepository(db), new UnitOfWork(db));
        var review = await service.ReviewAsync(access, job.Id, q.QuestionId, new(1, item.Id,
            (int)ReviewStatus.Confirmed, access.Actor, null), access.Actor, db, reviewer, CancellationToken.None);
        Assert.True(review.JobArchived);
        var results = await f.Data("list_exam_mistakes", new { });
        var confirmed = Assert.Single(results.GetProperty("items").EnumerateArray());
        Assert.Equal(item.Id, confirmed.GetProperty("itemId").GetGuid());
        Assert.Equal("5", confirmed.GetProperty("referenceAnswer").GetString());
        Assert.DoesNotContain("path", results.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var other = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,subject,admission_hash)
            VALUES({f.Call.Student},{other},{f.Pages},2,'other')
            """);
        var unrelated = await f.InvokeAsync("list_exam_mistakes", new { }, f.Call with { Exam = other });
        Assert.Empty(unrelated.Body.GetProperty("data").GetProperty("items").EnumerateArray());
    }
}
