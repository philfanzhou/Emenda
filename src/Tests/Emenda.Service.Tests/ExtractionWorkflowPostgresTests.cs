using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Layout;
using Emenda.Service.Intake;
using FluentAssertions;
using ImageMagick;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Emenda.Service.Tests;

public sealed class ExtractionWorkflowPostgresTests
{
    private static readonly ExtractionAccess Caller = new("school", "school");
    private static readonly ExtractionAccess Admin = new("admin", "reviewer", true);

    [Fact]
    public async Task MultiImageQuestionAndSingleImageQuestions_MistakesAndUnknownJudgmentsAreMaterialized()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer(request => new("test-model", [
            Question("incorrect", [new(request.Images[0].SourceId, 0, 0, .5, 1), new(request.Images[1].SourceId, 0, 0, 1, 1)]),
            Question("correct", [new(request.Images[0].SourceId, .5, 0, 1, 1)]) with { Statement = "2+2", StudentAnswer = "4", ReferenceAnswer = "4" },
            Question("unknown", [new(request.Images[1].SourceId, 0, 0, .5, .5)]) with { Statement = "Unreadable attempt", StudentAnswer = null, Evidence = "" }
        ]));
        var service = Service(database, analyzer);
        var upload = Upload(images: 2);
        var queued = await service.SubmitAsync(Caller, upload);
        queued.Status.Should().Be("Queued");
        await service.RunQueuedAsync(default);
        var result = await service.GetAsync(Caller, queued.Id);
        result.Status.Should().Be("Succeeded");
        result.Questions.Select(q => q.Question.Outcome).Should().Equal("incorrect", "correct", "unknown");
        result.Questions[0].Images.Should().HaveCount(2);
        result.Questions[0].Images.Select(i => i.SourceId).Should().Equal(result.Sources.Select(s => s.Id));
        // A correct question gets nothing; an unknown one is an ordinary pending mistake with its crop.
        result.Questions.Select(q => q.ItemId.HasValue).Should().Equal(true, false, true);
        result.Questions[2].Images.Should().ContainSingle();
        var original = await service.ReadSourceAsync(Caller, result.Id, result.Sources[0].Id);
        original.Bytes.Should().Equal(upload.Images[0].Content);
        var crop = await service.ReadCropAsync(Caller, result.Id, result.Questions[0].Question.Id, 1, 0);
        using var decoded = new MagickImage(crop.Bytes);
        decoded.Width.Should().Be(20);
        decoded.Height.Should().Be(20);
        await using var db = database.CreateContext();
        (await db.MistakeItems.CountAsync()).Should().Be(2);
        var item = await db.MistakeItems.SingleAsync(i => i.Id == result.Questions[0].ItemId!.Value);
        item.ReviewStatus.Should().Be(1);
        var unknown = await db.MistakeItems.SingleAsync(i => i.Id == result.Questions[2].ItemId!.Value);
        unknown.ReviewStatus.Should().Be(1);
        unknown.SourceRegions.Select(r => r.SourceImagePath).Should().Equal(result.Questions[2].Images.Select(i => i.Path));
        MistakeSource.Analysis(unknown).Should().Contain("\"studentAnswer\":null");
        var primary = Assert.IsType<ExtractionPrimaryImage>(result.Questions[0].PrimaryImage);
        Assert.Equal(primary.Path, Assert.Single(item.SourceRegions).SourceImagePath);
        Assert.All(result.Questions[0].Images, part => Assert.NotEqual(part.Path, primary.Path));
        Assert.Null(result.Questions[2].PrimaryImage);
        var composed = await service.ReadCropAsync(Caller, result.Id, result.Questions[0].Question.Id, result.Version, 2);
        Assert.Equal(primary.Sha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(composed.Bytes)));
        item.RootCause.Should().BeNull("a comparison explanation is not a proven root cause");
        await Assert.ThrowsAsync<ExtractionException>(() => service.GetAsync(new("other", "other"), result.Id));
    }

    [Fact]
    public async Task FortyQuestionUpload_KeepsAllOutcomesAndCrossPageOrderInPublishedVersion()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer(request => new("test-model", Enumerable.Range(1, 40).Select(n =>
        {
            var source = request.Images[(n - 1) / 20].SourceId;
            List<ExtractionRegion> regions = [new(source, 0, 0, 1, 1)];
            if (n == 20) regions.Add(new(request.Images[1].SourceId, 0, 0, .5, 1));
            var outcome = n is 20 or 40 ? "incorrect" : n == 33 ? "unknown" : "correct";
            return Question(outcome, regions) with { Statement = $"Question {n}" };
        }).ToList()));
        var service = Service(database, analyzer);
        var job = await service.SubmitAsync(Caller, Upload(images: 2));
        await service.RunQueuedAsync(default);

        var result = await service.GetAsync(Caller, job.Id);
        result.Status.Should().Be("Succeeded", result.ErrorCode);
        var statements = Enumerable.Range(1, 40).Select(n => $"Question {n}");
        result.Questions.Select(q => q.Question.Statement).Should().Equal(statements);
        (await service.GetVersionAsync(Caller, job.Id, 1)).Questions.Select(q => q.Question.Statement).Should().Equal(statements);
        result.Questions[19].Question.Regions.Select(r => r.SourceId).Should().Equal(result.Sources.Select(s => s.Id));
        result.Questions[32].Question.Outcome.Should().Be("unknown");
        result.Questions.Where(q => q.ItemId.HasValue).Select(q => q.Question.Statement).Should().Equal("Question 20", "Question 33", "Question 40");
        await using var db = database.CreateContext();
        (await db.MistakeItems.Select(i => i.ReviewStatus).ToListAsync()).Should().Equal(1, 1, 1);
    }

    [Fact]
    public async Task AddingQuestion33_KeepsExistingIdentitiesAndReviewAndDoesNotDuplicateOnReplay()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var service = Service(database, new Analyzer(request => new("test-model", Enumerable.Range(1, 32).Select(n =>
            Question(n == 1 ? "incorrect" : "correct", [new(request.Images[0].SourceId, 0, 0, 1, 1)]) with
            { Statement = $"Question {n}" }).ToList())));
        var job = await Completed(service);
        var existing = job.Questions[0].ItemId!.Value;
        await using (var db = database.CreateContext())
        {
            var item = await db.MistakeItems.SingleAsync();
            item.ReviewStatus = 2;
            item.ReviewerId = "teacher";
            await db.SaveChangesAsync();
        }
        var missed = Question("incorrect", [new(job.Sources[0].Id, .5, 0, 1, 1)]) with
        { Id = Guid.NewGuid(), Statement = "Question 33" };
        var request = new StoredCandidate<List<ExtractionQuestionDraft>>(Guid.NewGuid(), 1, "Mark missed question 33", [.. job.Questions.Select(q => q.Question), missed]);
        var updated = await database.AdoptWorksheetAsync(service, Caller, job.Id, request);
        var replay = await database.AdoptWorksheetAsync(service, Caller, job.Id, request);
        var read = await service.GetAsync(Caller, job.Id);

        updated.Version.Should().Be(2);
        replay.Version.Should().Be(2);
        read.Questions.Should().HaveCount(33);
        read.Questions.Take(32).Select(q => (q.Question.Id, q.ItemId)).Should().Equal(job.Questions.Select(q => (q.Question.Id, q.ItemId)));
        var added = read.Questions[32];
        added.Question.Id.Should().Be(missed.Id);
        replay.Questions[32].ItemId.Should().Be(added.ItemId);
        await using var check = database.CreateContext();
        var items = await check.MistakeItems.ToDictionaryAsync(i => i.Id);
        items.Should().HaveCount(2);
        items[existing].ReviewStatus.Should().Be(2);
        items[added.ItemId!.Value].ReviewStatus.Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentHostsAndReplay_DoNotDuplicateJobsQuestionsOrItems()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var analyzer = DefaultAnalyzer();
        var first = Service(database, analyzer);
        var second = Service(database, analyzer);
        var upload = Upload();
        var receipts = await Task.WhenAll(first.SubmitAsync(Caller, upload), second.SubmitAsync(Caller, upload));
        receipts[0].Id.Should().Be(receipts[1].Id);
        await Task.WhenAll(first.RunQueuedAsync(default), second.RunQueuedAsync(default));
        var replay = await second.SubmitAsync(Caller, upload);
        replay.Version.Should().Be(1);
        analyzer.Calls.Should().Be(1);
        await using var db = database.CreateContext();
        (await db.ExtractionJobs.CountAsync()).Should().Be(1);
        (await db.ExtractionRevisions.CountAsync()).Should().Be(1);
        (await db.MistakeItems.CountAsync()).Should().Be(1);
        var conflict = await Assert.ThrowsAsync<ExtractionException>(() => first.SubmitAsync(Caller, upload with { StudentId = "different" }));
        conflict.Code.Should().Be("source_conflict");
    }

    [Fact]
    public async Task LostOriginalPut_RetainsBindingAndUnchangedRetryRecovers()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var service = Service(database, DefaultAnalyzer());
        database.FailAfterPut = true;
        var upload = Upload();
        await Assert.ThrowsAsync<IOException>(() => service.SubmitAsync(Caller, upload));
        (await service.ListAsync(Caller, null)).Single().Status.Should().Be("Staging");
        var conflict = await Assert.ThrowsAsync<ExtractionException>(() => service.SubmitAsync(Caller, upload with { Grade = 9 }));
        conflict.Code.Should().Be("source_conflict");
        database.FailAfterPut = false;
        var queued = await service.SubmitAsync(Caller, upload);
        await service.RunQueuedAsync(default);
        (await service.GetAsync(Caller, queued.Id)).Status.Should().Be("Succeeded");
    }

    [Fact]
    public async Task CallerCorrection_IsAtomicAndVersioned_RetiresOldImages()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var service = Service(database, DefaultAnalyzer());
        var job = await Completed(service);
        var q = job.Questions.Single();
        var itemId = q.ItemId!.Value;
        await using (var db = database.CreateContext())
        {
            var item = await db.MistakeItems.SingleAsync();
            item.ReviewStatus = 2; item.RootCause = "teacher cause"; item.ReviewerId = "teacher";
            await db.SaveChangesAsync();
        }
        var oldBytes = (await service.ReadCropAsync(Admin, job.Id, q.Question.Id, 1, 0)).Bytes;
        var changed = q.Question with { Regions = [new(job.Sources[0].Id, .5, 0, 1, 1)] };
        var request = new StoredCandidate<List<ExtractionQuestionDraft>>(Guid.NewGuid(), 1, "Fix truncated diagram", [changed]);
        var corrected = await database.AdoptWorksheetAsync(service, Caller, job.Id, request);
        corrected.Version.Should().Be(2);
        corrected.Questions.Single().ItemId.Should().Be(itemId);
        (await database.AdoptWorksheetAsync(service, Caller, job.Id, request)).Version.Should().Be(2);
        (await Assert.ThrowsAsync<ExtractionException>(() => service.ReadCropAsync(Admin, job.Id, q.Question.Id, 1, 0))).Status.Should().Be(410);
        (await service.ReadCropAsync(Admin, job.Id, q.Question.Id, 2, 0)).Bytes.Should().NotEqual(oldBytes);
        (await Assert.ThrowsAsync<ExtractionException>(() => database.AdoptWorksheetAsync(service, Caller, job.Id, request with { RequestKey = Guid.NewGuid() }))).Code.Should().Be("version_conflict");
        await using (var db = database.CreateContext())
        {
            var item = await db.MistakeItems.SingleAsync();
            item.ReviewStatus.Should().Be(1);
            item.RootCause.Should().BeNull();
            (await db.ProcessLogs.AnyAsync(l => l.Details!.Contains("teacher cause"))).Should().BeTrue();
        }
        var removed = await database.AdoptWorksheetAsync(service, Admin, job.Id, new(Guid.NewGuid(), 2, "Merged into another collection", []));
        removed.Questions.Should().BeEmpty();
        (await Assert.ThrowsAsync<ExtractionException>(() => service.GetVersionAsync(Admin, job.Id, 1))).Code.Should().Be("version_retired");
        (await service.AdoptProposalAsync(Admin, job.Id, request.RequestKey, new(request.RequestKey, request.ExpectedVersion))).Version.Should().Be(2, "exact request replay returns its accepted version, not latest state");
    }

    [Fact]
    public async Task DeletedItemIsNotRecreatedByCorrectionOrHistoricalRestore()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var service = Service(database, DefaultAnalyzer());
        var job = await Completed(service);
        var q = job.Questions.Single();
        await using (var db = database.CreateContext())
        {
            db.MistakeItems.Remove(await db.MistakeItems.SingleAsync());
            await db.SaveChangesAsync();
        }
        var corrected = await database.AdoptWorksheetAsync(service, Admin, job.Id, new(Guid.NewGuid(), 1, "Restore crop only", [q.Question with { Explanation = "Updated" }]));
        corrected.Questions.Single().ItemDeleted.Should().BeTrue();
        corrected.Questions.Single().ItemId.Should().Be(q.ItemId);
        await using var check = database.CreateContext();
        (await check.MistakeItems.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task FailedCropResume_ReusesAcceptedLayoutAndModelResult_AndRetryKeyIsIdempotent()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var analyzer = DefaultAnalyzer();
        var layout = new LayoutClient();
        var service = Service(database, analyzer, layout);
        var job = await service.SubmitAsync(Caller, Upload());
        // The source upload precedes the formal crop.
        database.BeforeUpload = attempt => attempt == 2 ? Task.FromException(new IOException("crop store unavailable")) : Task.CompletedTask;
        await service.RunQueuedAsync(default);
        var failed = await service.GetAsync(Caller, job.Id);
        failed.Status.Should().Be("Failed");
        failed.Version.Should().Be(0);
        var retry = new ExtractionRetryRequest(Guid.NewGuid());
        await service.RetryAsync(Caller, job.Id, retry);
        await service.RetryAsync(Caller, job.Id, retry);
        database.BeforeUpload = _ => Task.CompletedTask;
        await service.RunQueuedAsync(default);
        var recovered = await service.GetAsync(Caller, job.Id);
        recovered.Status.Should().Be("Succeeded");
        recovered.Attempt.Should().Be(2);
        analyzer.Calls.Should().Be(1);
        layout.Calls.Should().Be(1);
        (await service.RetryAsync(Caller, job.Id, retry)).Attempt.Should().Be(2);
    }

    [Fact]
    public async Task ExhaustedJobRequiresOneExplicitAdminRetryPerAdditionalAttempt()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var analyzer = DefaultAnalyzer();
        var service = Service(database, analyzer);
        var job = await service.SubmitAsync(Caller, Upload());
        await using var db = database.CreateContext();
        var row = await db.ExtractionJobs.SingleAsync();
        row.Attempt = 5;
        row.Status = "Failed";
        await db.SaveChangesAsync();

        var denied = await Assert.ThrowsAsync<ExtractionException>(() => service.RetryAsync(Caller, job.Id, new(Guid.NewGuid())));
        denied.Code.Should().Be("attempts_exhausted");
        var retry = new ExtractionRetryRequest(Guid.NewGuid());
        await Task.WhenAll(service.RetryAsync(Admin, job.Id, retry), service.RetryAsync(Admin, job.Id, retry));
        (await Assert.ThrowsAsync<ExtractionException>(() => service.RetryAsync(Admin, job.Id, new(Guid.NewGuid())))).Code.Should().Be("retry_not_available");

        // Simulate the first extra attempt losing its lease before it can finish.
        await db.Entry(row).ReloadAsync();
        row.Status.Should().Be("Queued");
        row.Status = "Running";
        row.Attempt = 6;
        row.LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        await service.RunQueuedAsync(default);
        var expired = await service.RetryAsync(Admin, job.Id, retry);
        expired.Status.Should().Be("Failed");
        expired.Attempt.Should().Be(6);
        analyzer.Calls.Should().Be(0);

        await service.RetryAsync(Admin, job.Id, new(Guid.NewGuid()));
        await service.RunQueuedAsync(default);
        var recovered = await service.GetAsync(Caller, job.Id);
        recovered.Status.Should().Be("Succeeded");
        recovered.Attempt.Should().Be(7);
        analyzer.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FourthPageTimeout_RetriesOnceAndPreservesCompletedPages(int timeoutCount)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer(request => new("test-model", request.Images.Select((image, index) =>
            Question("correct", [new(image.SourceId, 0, 0, 1, 1)])).ToList()));
        var layout = new LayoutClient { FailCall = call => call >= 4 && call < 4 + timeoutCount
            ? new LayoutDetectionException(LayoutDetectionFailure.UpstreamTimeout, "upstream timed out")
                { HttpStatusCode = 504, ProblemCode = "layout-timeout" }
            : null };
        var service = Service(database, analyzer, layout);
        var upload = Upload(13);
        var job = await service.SubmitAsync(Caller, upload);
        await service.RunQueuedAsync(default);

        if (timeoutCount == 2)
        {
            var failed = await service.GetAsync(Caller, job.Id);
            failed.Status.Should().Be("Failed");
            failed.ErrorCode.Should().Be("layout_upstreamtimeout");
            layout.Calls.Should().Be(5);
            analyzer.Calls.Should().Be(0);
            await service.RetryAsync(Caller, job.Id, new(Guid.NewGuid()));
            await service.RunQueuedAsync(default);
        }

        var completed = await service.GetAsync(Caller, job.Id);
        completed.Status.Should().Be("Succeeded", completed.ErrorCode);
        completed.Attempt.Should().Be(timeoutCount);
        completed.Version.Should().Be(1);
        completed.Questions.Should().HaveCount(13);
        var expectedImages = upload.Images.Take(3).Select(image => image.Content)
            .Concat(Enumerable.Repeat(upload.Images[3].Content, timeoutCount))
            .Concat(upload.Images.Skip(3).Select(image => image.Content));
        layout.Images.Select(Convert.ToHexString).Should().Equal(expectedImages.Select(Convert.ToHexString));
        analyzer.Calls.Should().Be(1);
    }

    [Fact]
    public async Task LateWorkerCannotPublishAfterItsLeaseWasReplaced()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var analyzer = new Analyzer(async request =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) { entered.SetResult(); await release.Task; }
            return new("test-model", [Question(call == 1 ? "incorrect" : "correct", [new(request.Images[0].SourceId, 0, 0, 1, 1)])]);
        });
        var first = Service(database, analyzer);
        var second = Service(database, analyzer);
        var job = await first.SubmitAsync(Caller, Upload());
        var pending = first.RunQueuedAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await using (var db = database.CreateContext())
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE extraction_job SET lease_until=clock_timestamp()-interval '1 second' WHERE id={job.Id}");
            await second.RunQueuedAsync(default);
        }
        finally { release.TrySetResult(); }
        await pending;
        var result = await first.GetAsync(Caller, job.Id);
        result.Version.Should().Be(1);
        result.Questions.Single().Question.Outcome.Should().Be("correct");
        result.Questions.Single().ItemId.Should().BeNull();
        result.Status.Should().Be("Succeeded");
    }

    [Fact]
    public async Task CrossPageCropsAndReadingOrder_AreVersionedWithoutChangingQuestionIdentity()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer(request => new("test-model", [Question("incorrect",
            [new(request.Images[1].SourceId, .5, 0, 1, 1), new(request.Images[0].SourceId, .5, 0, 1, 1)])]));
        var service = Service(database, analyzer);
        var queued = await service.SubmitAsync(Caller, Upload(images: 2));
        await service.RunQueuedAsync(default);
        var job = await service.GetAsync(Caller, queued.Id);
        job.Status.Should().Be("Succeeded", job.ErrorCode);
        var question = job.Questions.Single();
        question.Images.Select(i => i.SourceId).Should().Equal(job.Sources[1].Id, job.Sources[0].Id);
        var originalParts = new[]
        {
            (await service.ReadCropAsync(Caller, job.Id, question.Question.Id, 1, 0)).Bytes,
            (await service.ReadCropAsync(Caller, job.Id, question.Question.Id, 1, 1)).Bytes
        };
        originalParts[0].Should().NotEqual(originalParts[1]);
        var initialPrimary = Assert.IsType<ExtractionPrimaryImage>(question.PrimaryImage);
        await using (var db = database.CreateContext())
        {
            var item = await db.MistakeItems.SingleAsync();
            item.ReviewStatus = 2; item.RootCause = "confirmed cause"; item.ReviewerId = "teacher";
            await db.SaveChangesAsync();
        }
        var unchanged = new StoredCandidate<List<ExtractionQuestionDraft>>(Guid.NewGuid(), 1, "Confirm existing content",
            [question.Question]);
        var republished = await database.AdoptWorksheetAsync(service, Admin, job.Id, unchanged);
        republished.Questions.Single().Question.Id.Should().Be(question.Question.Id);
        republished.Questions.Single().ItemId.Should().Be(question.ItemId);
        republished.Questions.Single().Images.Select(i => i.Path).Should().Equal(question.Images.Select(i => i.Path));
        Assert.Equal(initialPrimary, republished.Questions.Single().PrimaryImage);
        await using (var db = database.CreateContext())
        {
            var item = await db.MistakeItems.SingleAsync();
            item.ReviewStatus.Should().Be(2, "the question content is unchanged");
            item.RootCause.Should().Be("confirmed cause");
        }
        var reorderKey = Guid.NewGuid();
        var reordered = await database.AdoptWorksheetAsync(service, Admin, job.Id, new(reorderKey, 2, "Reverse reading order",
            [republished.Questions.Single().Question with { Regions = question.Question.Regions.AsEnumerable().Reverse().ToList() }]));
        reordered.Version.Should().Be(3);
        reordered.Questions.Single().Question.Id.Should().Be(question.Question.Id);
        reordered.Questions.Single().ItemId.Should().Be(question.ItemId);
        (await service.ReadCropAsync(Caller, job.Id, question.Question.Id, 3, 0)).Bytes.Should().Equal(originalParts[1]);
        (await service.ReadCropAsync(Caller, job.Id, question.Question.Id, 3, 1)).Bytes.Should().Equal(originalParts[0]);
        // Unchanged raw crop objects are reused, but the reversed composition has a new revision key and bytes.
        var current = reordered.Questions.Single();
        Assert.Equal(question.Images.Select(i => i.Path).Reverse(), current.Images.Select(i => i.Path));
        var newPrimary = Assert.IsType<ExtractionPrimaryImage>(current.PrimaryImage);
        Assert.Contains($"/versions/{reorderKey:N}/", newPrimary.Path);
        Assert.NotEqual(initialPrimary.Path, newPrimary.Path);
        Assert.NotEqual(initialPrimary.Sha256, newPrimary.Sha256);
        var primaryBytes = (await service.ReadCropAsync(Caller, job.Id, question.Question.Id, 3, current.Images.Count)).Bytes;
        Assert.Equal(newPrimary.Sha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(primaryBytes)));
        using var top = new MagickImage(originalParts[1]);
        using var bottom = new MagickImage(originalParts[0]);
        using var primaryImage = new MagickImage(primaryBytes);
        Assert.Equal(PixelAt(top, 0), PixelAt(primaryImage, 0));
        Assert.Equal(PixelAt(bottom, 0), PixelAt(primaryImage, (int)(primaryImage.Height - bottom.Height)));
        static string PixelAt(MagickImage image, int y)
        {
            using var pixels = image.GetPixels();
            return pixels.GetPixel(0, y).ToColor()!.ToHexString();
        }
        (await Assert.ThrowsAsync<ExtractionException>(() => service.GetVersionAsync(Caller, job.Id, 1))).Status.Should().Be(410);
        (await Assert.ThrowsAsync<ExtractionException>(() => service.ReadCropAsync(Caller, job.Id, question.Question.Id, 1, 0))).Status.Should().Be(410);
        (await Assert.ThrowsAsync<ExtractionException>(() => service.GetVersionAsync(Caller, job.Id, 2))).Status.Should().Be(410);
        (await service.AdoptProposalAsync(Admin, job.Id, unchanged.RequestKey, new(unchanged.RequestKey, unchanged.ExpectedVersion))).Version.Should().Be(2);
        await using (var db = database.CreateContext())
        {
            var item = await db.MistakeItems.SingleAsync();
            Assert.Equal(newPrimary.Path, Assert.Single(item.SourceRegions).SourceImagePath);
            item.ReviewStatus.Should().Be(1, "changing content order requires review again");
        }
    }

    [Fact]
    public async Task ProposalMergeAndSplit_PreserveStableQuestionIdentity()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer(request => new("test-model", request.Images.Select((image, index) =>
            Question("unknown", [new(image.SourceId, .5, 0, 1, 1)]) with
            { Statement = "Uncertain page " + index, StudentAnswer = null }).ToList()));
        var service = Service(database, analyzer);
        var queued = await service.SubmitAsync(Caller, Upload(images: 2));
        await service.RunQueuedAsync(default);
        var job = await service.GetAsync(Caller, queued.Id);
        job.Status.Should().Be("Succeeded", job.ErrorCode);
        job.Questions.Should().HaveCount(2);
        job.Questions.Should().OnlyContain(q => q.ItemId != null && q.Images.Count == 1);
        var target = job.Questions[0].Question;
        var joined = target with { Statement = "Complete cross-page question",
            Regions = job.Questions.SelectMany(q => q.Question.Regions).ToList() };
        var merged = await database.AdoptWorksheetAsync(service, Admin, job.Id, new(Guid.NewGuid(), 1, "Confirmed continuation", [joined]));
        merged.Questions.Single().Question.Id.Should().Be(target.Id);
        merged.Questions.Single().Question.Regions.Select(i => i.SourceId).Should().Equal(job.Sources.Select(s => s.Id));
        merged.Questions.Single().Images.Select(i => i.SourceId).Should().Equal(job.Sources.Select(s => s.Id),
            "an unknown cross-page question is a mistake with every part cropped in reading order");
        merged.Questions.Single().ItemId.Should().Be(job.Questions[0].ItemId);
        var splitId = Guid.NewGuid();
        var split = await database.AdoptWorksheetAsync(service, Admin, job.Id, new(Guid.NewGuid(), 2, "Separate unrelated second page",
            [joined with { Regions = [joined.Regions[0]] }, joined with { Id = splitId,
                Statement = "Separate unknown question", Regions = [joined.Regions[1]] }]));
        split.Questions.Select(q => q.Question.Id).Should().Equal(target.Id, splitId);
        (await Assert.ThrowsAsync<ExtractionException>(() => service.GetVersionAsync(Caller, job.Id, 2))).Status.Should().Be(410);
        (await Assert.ThrowsAsync<ExtractionException>(() => service.GetVersionAsync(Caller, job.Id, 1))).Status.Should().Be(410);
    }

    [Fact]
    public async Task AnalysisImages_AreReusedAcrossRetryScopedProposalAdjustmentAndReanalysis()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var calls = new List<QuestionAnalysisRequest>();
        var analyzer = new Analyzer(request =>
        {
            calls.Add(request);
            if (calls.Count == 1) throw new ExtractionException("analysis_provider_unavailable", 503);
            return new QuestionAnalysisResult("controlled", request.Revision?.Questions ??
                request.Images.Select((image, n) => Question(n == 0 ? "incorrect" : "correct", [new(image.SourceId, 0, 0, .5, 1)])).ToList());
        });
        var upload = Upload(5);
        using var large = new MagickImage(upload.Images[0].Content);
        large.Resize(2400, 1200);
        upload.Images[0] = new() { ContentType = "image/png", Content = large.ToByteArray(MagickFormat.Png) };
        var service = Service(db, analyzer);
        var queued = await service.SubmitAsync(Caller, upload);
        await service.RunQueuedAsync(default);
        var failed = await service.GetAsync(Caller, queued.Id);
        Assert.Equal("analysis_provider_unavailable", failed.ErrorCode);
        // New service instance: this must be a durable checkpoint, not an in-memory memo.
        service = Service(db, analyzer);
        await service.RetryAsync(Caller, queued.Id, new(Guid.NewGuid()));
        await service.RunQueuedAsync(default);
        var job = await service.GetAsync(Caller, queued.Id);
        Assert.True(job.Status == "Succeeded", job.ErrorCode);
        var target = Assert.Single(job.Questions, q => q.ItemId.HasValue);
        var page = job.Sources[0];
        var proposal = new ExtractionProposalRequest(Guid.NewGuid(), job.Version, "review", "questions",
            [target.Question.Id], [page.Id], []);
        var first = await service.GenerateProposalAsync(Caller, job.Id, proposal);
        await service.GenerateProposalAsync(Caller, job.Id, proposal with { RequestKey = Guid.NewGuid(), PreviousProposalId = first.Id, Instruction = "more context" });
        var adjusted = await service.AdjustQuestionAsync(Caller, job.Id, target.Question.Id,
            new(Guid.NewGuid(), job.Version, target.ItemId!.Value, "check"));
        await service.ReanalyzeAsync(Caller, job.Id, new(Guid.NewGuid(), adjusted.Version, "check again", [2]));
        Assert.Equal(new[] { 5, 5, 1, 1, 5, 5 }, calls.Select(c => c.Images.Count));
        var originals = job.Sources.Select((source, index) => (source.Id, upload.Images[index].Content)).ToDictionary();
        foreach (var image in calls.SelectMany(c => c.Images))
        {
            var bytes = await image.ReadOriginalAsync(default);
            Assert.Equal(originals[image.SourceId], bytes);
            using var decoded = new MagickImage(bytes);
            Assert.Equal(((int)decoded.Width, (int)decoded.Height), (image.Width, image.Height));
        }
        Assert.DoesNotContain(db.Oss.Invocations, i => i.Method.Name == "UploadAsync" &&
            i.Arguments.Any(a => a is string path && path.Contains("/analysis-v2/")));

    }

    private static ExtractionService Service(PostgresTestDatabase database, Analyzer analyzer, LayoutClient? layout = null) =>
        new(new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(database.Connection).Options,
            database.Oss.Object, analyzer, layout ?? new(), Options.Create(new ExtractionOptions { Enabled = true }), NullLogger<ExtractionService>.Instance);
    private static async Task<ExtractionJobView> Completed(ExtractionService service)
    {
        var job = await service.SubmitAsync(Caller, Upload());
        await service.RunQueuedAsync(default);
        var result = await service.GetAsync(Caller, job.Id);
        result.Status.Should().Be("Succeeded", result.ErrorCode);
        return result;
    }
    private static ExtractionQuestionDraft Question(string outcome, List<ExtractionRegion> regions) => new()
    {
        Subject = 2, Statement = "1+1", StudentAnswer = "3", ReferenceAnswer = "2",
        Evidence = "Student wrote 3; the sum is 2", Explanation = "Add one and one", Outcome = outcome, Regions = regions
    };
    private static Analyzer DefaultAnalyzer() => new(request => new("test-model", [Question("incorrect", [new(request.Images[0].SourceId, 0, 0, .5, 1)])]));
    private static ExtractionUpload Upload(int images = 1) => new("student", 3, "worksheet", Enumerable.Range(0, images).Select(i =>
    {
        var ppm = System.Text.Encoding.ASCII.GetBytes("P6\n40 20\n255\n");
        var raster = new byte[ppm.Length + 40 * 20 * 3];
        ppm.CopyTo(raster, 0);
        for (var y = 0; y < 20; y++)
        for (var x = 0; x < 40; x++)
        {
            var offset = ppm.Length + (y * 40 + x) * 3;
            if (x < 20) raster[offset] = 255;
            else raster[offset + (i == 0 ? 2 : 1)] = (byte)(255 - i);
        }
        using var image = new MagickImage(raster);
        return new ExtractionImage { ContentType = "image/png", Content = image.ToByteArray(MagickFormat.Png) };
    }).ToList());
    private sealed class Analyzer : IQuestionAnalysisClient
    {
        private readonly Func<QuestionAnalysisRequest, Task<QuestionAnalysisResult>> _run;
        public int Calls;
        internal Analyzer(Func<QuestionAnalysisRequest, QuestionAnalysisResult> run) : this(r => Task.FromResult(run(r))) { }
        internal Analyzer(Func<QuestionAnalysisRequest, Task<QuestionAnalysisResult>> run) => _run = run;
        public Task<QuestionAnalysisResult> AnalyzeAsync(QuestionAnalysisRequest request, CancellationToken ct = default)
        { Interlocked.Increment(ref Calls); return _run(request); }
    }
    private sealed class LayoutClient : ILayoutDetectionClient
    {
        public int Calls;
        public Func<int, LayoutDetectionException?>? FailCall { get; init; }
        public List<byte[]> Images { get; } = [];
        public Task<LayoutDetectionResult> DetectLayoutAsync(LayoutDetectionImage image, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref Calls);
            lock (Images) Images.Add(image.Bytes);
            if (FailCall?.Invoke(call) is { } failure) return Task.FromException<LayoutDetectionResult>(failure);
            using var decoded = new MagickImage(image.Bytes);
            return Task.FromResult(new LayoutDetectionResult { RequestId = "test-layout", Width = (int)decoded.Width,
                Height = (int)decoded.Height, Regions = [new(0, "question", new(0, 0, 1, 1))] });
        }
    }
}
