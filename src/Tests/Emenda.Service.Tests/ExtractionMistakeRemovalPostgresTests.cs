using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Layout;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;

namespace Emenda.Service.Tests;

public sealed class ExtractionMistakeRemovalPostgresTests
{
    private static readonly ExtractionAccess Caller = new("removal-tests", "learner");

    [Fact]
    public async Task RemovingMultipartMistakeKeepsOtherItemsAndEvidence()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var service = Service(db);
        var job = await Completed(service);
        var (q12, q13) = (job.Questions[0], job.Questions[1]);
        var item = q12.ItemId!.Value;
        // Question 12 continues onto page 2, which question 13 also uses; one extra page was supplied for 12 only.
        var multipart = await db.AdoptQuestionAsync(service, Caller, job.Id, q12.Question.Id, new(Guid.NewGuid(), job.Version,
            "continues on page 2", q12.Question with { Regions = [q12.Question.Regions[0], new(job.Sources[1].Id, 0, .5, 1, 1)] }));
        var supplement = await service.RequestSupplementAsync(Caller, job.Id, q12.Question.Id,
            new(Guid.NewGuid(), multipart.Version, item, "请补拍验算"));
        await service.AppendSupplementAsync(Caller, job.Id, q12.Question.Id, supplement.Id,
            new(Guid.NewGuid(), supplement.Version, item, [ExtractionTestImages.Page(3)]));
        await using (var context = db.CreateContext())
        {
            var neighbor = await context.MistakeItems.SingleAsync(i => i.Id == q13.ItemId);
            neighbor.RootCause = "confirmed neighbor";
            await context.SaveChangesAsync();
        }
        var before = await service.GetAsync(Caller, job.Id);
        var target = before.Questions.Single(q => q.Question.Id == q12.Question.Id);
        var extra = Assert.Single(before.Sources.Except(job.Sources));
        // Two regions, one stored picture.
        Assert.Equal(2, target.Question.Regions.Count);
        var picture = target.Picture();
        var owned = new[] { picture.Path, extra.Path }.ToList();
        foreach (var path in owned) await db.Files.CopyObjectAsync(path, ThumbnailHelper.GetAllThumbnailPaths(path).First());
        var request = new ExtractionMistakeRemovalRequest(before.Version, item);

        var receipt = await service.RemoveMistakeAsync(Caller, job.Id, q12.Question.Id, request);

        Assert.Equal(new ExtractionMistakeRemovalView(job.Id, "student", q12.Question.Id, item, before.Version + 1, true, JobArchived: false), receipt);
        Assert.Single((await service.GetAsync(Caller, job.Id)).Questions);
        foreach (var source in job.Sources) Assert.True(await db.Files.ObjectExistsAsync(source.Path));
        Assert.True(await db.Files.ObjectExistsAsync(q13.Picture().Path));
        var admin = new ExtractionAccess("admin", "operator", true);
        var archived = await service.GetAsync(admin, job.Id);
        Assert.Equal("Succeeded", archived.Status);
        Assert.Null(archived.ArchivedAt);
        var withdrawal = Assert.Single(archived.Withdrawals!);
        Assert.Equal((before.Version, Caller.Actor, item), (withdrawal.Version, withdrawal.Actor, withdrawal.Previous.ItemId!.Value));
        Assert.Equal(JsonSerializer.Serialize(target.Question), JsonSerializer.Serialize(withdrawal.Previous.Question));
        Assert.Equal(picture, withdrawal.Previous.Picture() with { Links = null });
        Assert.Equal($"/api/intake/extractions/{job.Id:D}/withdrawals/{withdrawal.RequestKey:D}/images/0",
            new Emenda.Host.ExtractionImageResponses("/api/intake/extractions").Job(archived).Withdrawals![0].Previous.PrimaryImage!.Links!.OriginalUrl);
        Assert.True(await db.Files.ObjectExistsAsync(ThumbnailHelper.GetAllThumbnailPaths(picture.Path).First()));
        var retained = await service.ReadWithdrawalImageAsync(admin, job.Id, withdrawal.RequestKey, 0, null, default);
        Assert.Equal(picture.Sha256, Convert.ToHexStringLower(SHA256.HashData(retained.Bytes)));
        Assert.Equal(404, (await Assert.ThrowsAsync<ExtractionException>(() =>
            service.ReadWithdrawalImageAsync(admin, job.Id, withdrawal.RequestKey, 1, null, default))).Status);
        Assert.False(await db.Files.ObjectExistsAsync(extra.Path));
        await using (var check = db.CreateContext())
        {
            Assert.False(await check.MistakeItems.AnyAsync(i => i.Id == item));
            Assert.False(await check.ProcessLogs.AnyAsync(l => l.MistakeItemId == item));
            Assert.False(await check.ExtractionSupplements.AnyAsync(s => s.QuestionId == q12.Question.Id));
            Assert.False(await check.ExtractionDeletions.AnyAsync());
            var neighbor = await check.MistakeItems.SingleAsync(i => i.Id == q13.ItemId);
            Assert.Equal("confirmed neighbor", neighbor.RootCause);
            Assert.Equal([q13.Picture().Path], neighbor.SourceRegions.Select(r => r.SourceImagePath));
        }

        // A lost response is retried with the same body; the inspected version still identifies this removal.
        Assert.Equal(receipt, await service.RemoveMistakeAsync(Caller, job.Id, q12.Question.Id, request));
        var foreign = await Assert.ThrowsAsync<ExtractionException>(() =>
            service.RemoveMistakeAsync(new("foreign", "learner"), job.Id, q12.Question.Id, request));
        Assert.Equal(404, foreign.Status);
        var again = await Assert.ThrowsAsync<ExtractionException>(() => service.RemoveMistakeAsync(Caller, job.Id,
            q12.Question.Id, request with { ExpectedVersion = receipt.Version }));
        Assert.Equal((409, "item_binding_conflict"), (again.Status, again.Code));
    }

    [Fact]
    public async Task RemovingEveryItem_ReplaysEachReceiptAndRetainsEvidenceUntilExplicitDeletion()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var service = Service(db);
        var job = await Completed(service);
        var first = job.Questions[0];
        var remaining = await service.RemoveMistakeAsync(Caller, job.Id, first.Question.Id,
            new(job.Version, first.ItemId!.Value));
        Assert.False(remaining.JobDeleted);
        var last = job.Questions[1];
        var request = new ExtractionMistakeRemovalRequest(remaining.Version, last.ItemId!.Value);
        var original = job.Sources[0].Path;
        var receipt = await service.RemoveMistakeAsync(Caller, job.Id, last.Question.Id, request);
        Assert.True(receipt.JobArchived && receipt.CleanupComplete);
        Assert.False(receipt.JobDeleted);
        Assert.Equal(receipt, await service.RemoveMistakeAsync(Caller, job.Id, last.Question.Id, request));
        Assert.Equal(remaining, await service.RemoveMistakeAsync(Caller, job.Id, first.Question.Id,
            new(job.Version, first.ItemId.Value)));
        Assert.True(await db.Files.ObjectExistsAsync(original));
        var admin = new ExtractionAccess("admin", "operator", true);
        Assert.Equal(2, (await service.GetAsync(admin, job.Id)).Withdrawals!.Count);
        await service.DeleteAsync(admin, job.Id);
        await service.RunCleanupAsync();
        foreach (var question in job.Questions)
            Assert.False(await db.Files.ObjectExistsAsync(question.Picture().Path));
        Assert.False(await db.Files.ObjectExistsAsync(original));
        await using var check = db.CreateContext();
        Assert.False(await check.ExtractionRevisions.AnyAsync());
    }

    [Fact]
    public async Task InterruptedCleanup_ReportsPending_ThenTheSameRequestCompletesIt()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var service = Service(db);
        var job = await Completed(service);
        var target = job.Questions[0];
        var crop = target.Picture().Path;
        var supplement = await service.RequestSupplementAsync(Caller, job.Id, target.Question.Id,
            new(Guid.NewGuid(), job.Version, target.ItemId!.Value, "extra page"));
        var appended = await service.AppendSupplementAsync(Caller, job.Id, target.Question.Id, supplement.Id,
            new(Guid.NewGuid(), supplement.Version, target.ItemId.Value, [ExtractionTestImages.Page(3)]));
        var extra = Assert.Single(appended.Sources).Path;
        db.Oss.Setup(o => o.DeleteIfExistsAsync(extra)).ReturnsAsync(false);
        var request = new ExtractionMistakeRemovalRequest(appended.Version, target.ItemId.Value);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var pending = await Assert.ThrowsAsync<ExtractionException>(() =>
                service.RemoveMistakeAsync(Caller, job.Id, target.Question.Id, request));
            Assert.Equal((503, "cleanup_pending"), (pending.Status, pending.Code));
        }
        var read = await service.GetAsync(Caller, job.Id);
        Assert.Equal((appended.Version + 1, 1), (read.Version, read.Questions.Count));
        Assert.True(await db.Files.ObjectExistsAsync(extra), "the failed delete stays queued");

        db.Oss.Setup(o => o.DeleteIfExistsAsync(extra)).Returns((string path) => ((IOssService)db.Files).DeleteIfExistsAsync(path));
        var receipt = await service.RemoveMistakeAsync(Caller, job.Id, target.Question.Id, request);

        Assert.Equal((appended.Version + 1, true), (receipt.Version, receipt.CleanupComplete));
        Assert.True(await db.Files.ObjectExistsAsync(crop));
        await using var check = db.CreateContext();
        Assert.False(await check.ExtractionObjects.AnyAsync(o => o.Path == extra));
        Assert.Equal(appended.Version + 1, (await check.ExtractionJobs.SingleAsync()).Version);
    }

    [Fact]
    public async Task UnknownJudgmentKeepsOriginalsWithoutCreatingAMistake()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var service = Service(db, new Analyzer { Unknown13 = true });
        var job = await Completed(service);
        var (q12, q13) = (job.Questions[0], job.Questions[1]);
        Assert.Equal("unknown", q13.Question.Outcome);
        Assert.Null(q13.ItemId);
        foreach (var source in job.Sources) Assert.True(await db.Files.ObjectExistsAsync(source.Path));
        await using var check = db.CreateContext();
        Assert.Equal(q12.ItemId, (await check.MistakeItems.SingleAsync()).Id);
    }

    [Fact]
    public async Task MismatchedStaleForeignOrConfirmedTargets_AreRejectedWithoutChanges()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var service = Service(db);
        var job = await Completed(service);
        var (q12, q13) = (job.Questions[0], job.Questions[1]);
        var valid = new ExtractionMistakeRemovalRequest(job.Version, q12.ItemId!.Value);
        async Task<(int, string)> Reject(ExtractionMistakeRemovalRequest request, ExtractionAccess? access = null, Guid? question = null)
        {
            var error = await Assert.ThrowsAsync<ExtractionException>(() =>
                service.RemoveMistakeAsync(access ?? Caller, job.Id, question ?? q12.Question.Id, request));
            return (error.Status, error.Code);
        }

        Assert.Equal((400, "invalid_request"), await Reject(valid with { ItemId = Guid.Empty }));
        Assert.Equal((404, "not_found"), await Reject(valid, new("someone-else", "learner")));
        Assert.Equal((409, "version_conflict"), await Reject(valid with { ExpectedVersion = job.Version + 1 }));
        Assert.Equal((409, "item_binding_conflict"), await Reject(valid with { ItemId = q13.ItemId!.Value }));
        Assert.Equal((404, "not_found"), await Reject(valid, question: Guid.NewGuid()));
        await using (var context = db.CreateContext())
        {
            var item = await context.MistakeItems.SingleAsync(i => i.Id == q12.ItemId);
            item.WithdrawnAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync();
        }
        Assert.Equal((409, "item_binding_conflict"), await Reject(valid));

        var read = await service.GetAsync(Caller, job.Id);
        Assert.Equal(job.Version, read.Version);
        Assert.True(read.Questions.Single(q => q.ItemId == q12.ItemId).ItemDeleted);
        await using var check = db.CreateContext();
        Assert.Equal(2, await check.MistakeItems.CountAsync());
    }

    private static ExtractionService Service(PostgresTestDatabase db, Analyzer? analyzer = null) => new(
        new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(db.Connection).Options, db.Oss.Object, analyzer ?? new Analyzer(),
        new LayoutClient(), Options.Create(TestExtraction.Configured()), NullLogger<ExtractionService>.Instance);

    private static async Task<ExtractionJobView> Completed(ExtractionService service)
    {
        var queued = await service.SubmitAsync(Caller, new("student", 4, "two-pages", [ExtractionTestImages.Page(1), ExtractionTestImages.Page(2)]));
        await service.RunQueuedAsync(default);
        var job = await service.GetAsync(Caller, queued.Id);
        Assert.Equal("Succeeded", job.Status);
        Assert.All(job.Questions.Where(q => q.ItemId.HasValue), q => q.Picture());
        return job;
    }

    /// <summary>Question 12 sits on the top half of page 1; question 13 on the top half of page 2.</summary>
    private sealed class Analyzer : IQuestionAnalysisClient
    {
        /// <summary>Judges question 13 unknown: the answer could not be read.</summary>
        public bool Unknown13 { get; init; }
        public bool IncludeThird { get; init; }

        public Task<QuestionAnalysisResult> AnalyzeAsync(QuestionAnalysisRequest request, CancellationToken ct = default)
        {
            ExtractionQuestionDraft Question(string number, int page) => new()
            { Subject = 2, Statement = "Question " + number, StudentAnswer = "3", ReferenceAnswer = "2",
                Explanation = "2 is correct", Evidence = "Visible answer 3 differs from 2", Outcome = "incorrect",
                Regions = [new(request.Images[page].SourceId, 0, 0, 1, .5)] };
            var q13 = Question("13", 1);
            if (Unknown13) q13 = q13 with { Outcome = "unknown", StudentAnswer = null, Evidence = "" };
            var questions = new List<ExtractionQuestionDraft> { Question("12", 0), q13 };
            if (IncludeThird) questions.Add(Question("14", 0) with { Regions = [new(request.Images[0].SourceId, 0, .5, 1, 1)] });
            return Task.FromResult(new QuestionAnalysisResult("controlled", questions));
        }
    }

    private sealed class LayoutClient : ILayoutDetectionClient
    {
        public Task<LayoutDetectionResult> DetectLayoutAsync(LayoutDetectionImage image, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LayoutDetectionResult { RequestId = "controlled", Width = 20, Height = 10,
                Regions = [new(0, "question", new(0, 0, 1, 1))] });
    }
}
