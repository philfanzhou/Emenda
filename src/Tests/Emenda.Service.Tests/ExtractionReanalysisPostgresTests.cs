using System.Text.Json;
using Emenda.Database;
using Emenda.Common.Oss;
using Emenda.Domain.Models;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Layout;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Emenda.Service.Tests;

/// <summary>
/// Two pages. Question 12 (incorrect, math) is the top half of page 1, question 14 (correct, math) the third quarter of
/// page 1, question 13 (incorrect, math) the top half of page 2. The bottom of both pages is free.
/// </summary>
public sealed class ExtractionReanalysisPostgresTests
{
    private static readonly ExtractionAccess Caller = new("reanalysis-tests", "learner");
    private static readonly List<int> Math = [2];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdmissionSurvivesRestartAndPublishesOneOutcome(bool succeed)
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer();
        var intake = Service(db, analyzer);
        var job = await Completed(intake);
        var request = new ExtractionReanalysisRequest(Guid.NewGuid(), job.Version, "Check the first answer.", Math);
        var admitted = await intake.QueueReanalysisAsync(Caller, job.Id, request);
        Assert.Equal("Queued", admitted.Status);
        Assert.Equal(admitted, await intake.QueueReanalysisAsync(Caller, job.Id, request));
        Assert.Empty(analyzer.Requests);
        Assert.Equal("Queued", (await intake.ListAsync(Caller, job.StudentId)).Single().ReanalysisStatus);
        Assert.Equal(409, (await Assert.ThrowsAsync<ExtractionException>(() => intake.QueueReanalysisAsync(Caller, job.Id,
            request with { RequestKey = Guid.NewGuid() }))).Status);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        analyzer.BeforeRevision = () => { started.TrySetResult(); return finish.Task; };
        analyzer.Revise = questions => succeed ? [questions[0] with { StudentAnswer = "Updated answer" }]
            : throw new ExtractionException("clarification_required", 422);
        var worker = Service(db, analyzer);
        var running = worker.RunQueuedReanalysisAsync(default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("Running", (await intake.GetAsync(Caller, job.Id)).ReanalysisStatus);
            await intake.RunQueuedReanalysisAsync(default);
        }
        finally { finish.TrySetResult(); }
        await running;
        var result = await intake.GetAsync(Caller, job.Id);
        Assert.Equal(succeed ? "Succeeded" : "Failed", result.ReanalysisStatus);
        Assert.Equal(result.ReanalysisStatus, (await intake.QueueReanalysisAsync(Caller, job.Id, request)).Status);
        Assert.Equal("Succeeded", result.Status);
        Assert.Equal(succeed ? job.Version + 1 : job.Version, result.Version);
        Assert.Equal(succeed ? "Updated answer" : job.Questions[0].Question.StudentAnswer, result.Questions[0].Question.StudentAnswer);
        Assert.Single(analyzer.Requests);
    }

    [Fact]
    public async Task RunningQuestionAdjustmentRejectsSiblingRemovalAndUnlocksOnCompletion()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var analyzer = new Analyzer
        {
            BeforeRevision = () => { started.TrySetResult(); return finish.Task; },
            Revise = questions => [questions.Single() with { Evidence = "Checked the original answer" }]
        };
        var service = Service(db, analyzer);
        var job = await Completed(service);
        var target = job.Questions[0];
        var sibling = job.Questions[2];
        var request = new ExtractionAdjustmentRequest(Guid.NewGuid(), job.Version, target.ItemId!.Value, "Check the answer.");
        await service.QueueAdjustmentAsync(Caller, job.Id, target.Question.Id, request);
        var worker = Service(db, analyzer).RunQueuedReanalysisAsync(default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var current = (await service.ListAsync(Caller, job.StudentId)).Single();
            Assert.Equal(("question", "Running"), (current.ReanalysisScope, current.ReanalysisStatus));
            var denied = await Assert.ThrowsAsync<ExtractionException>(() => service.RemoveMistakeAsync(Caller, job.Id, sibling.Question.Id,
                new(job.Version, sibling.ItemId!.Value, (int)ReviewStatus.PendingReview)));
            Assert.Equal("processing_in_progress", denied.Code);
            Assert.Equal("Running", (await service.QueueAdjustmentAsync(Caller, job.Id, target.Question.Id, request)).Status);
        }
        finally { finish.TrySetResult(); }
        await worker;
        Assert.Equal("Succeeded", (await service.QueueAdjustmentAsync(Caller, job.Id, target.Question.Id, request)).Status);
        Assert.Single(analyzer.Requests);
    }

    [Fact]
    public async Task InterruptedWorkerReplaysPublicationBeforeCompletingTheAdmission()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer { Revise = questions => [questions[0] with { StudentAnswer = "Already published" }] };
        var service = Service(db, analyzer);
        var job = await Completed(service);
        var request = new ExtractionReanalysisRequest(Guid.NewGuid(), job.Version, "Read the first answer again.", Math);
        await service.QueueReanalysisAsync(Caller, job.Id, request);
        await using (var state = db.CreateContext())
        {
            var row = await state.ExtractionProposals.SingleAsync(p => p.RequestKey == request.RequestKey);
            row.Status = "ReanalysisRunning";
            await state.SaveChangesAsync();
            // Simulate loss of the worker after the revision commit and before its final status update.
            await service.ReanalyzeCoreAsync(Caller, job.Id, request with { RequestKey = row.Id }, row.Id, default);
        }
        await Service(db, analyzer).RunQueuedReanalysisAsync(default);
        var result = await service.GetAsync(Caller, job.Id);
        Assert.Equal(("Succeeded", job.Version + 1), (result.ReanalysisStatus, result.Version));
        Assert.Single(analyzer.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  Check page two.  ")]
    public async Task WholeWorksheetUsesOnlyOriginalsAndCurrentHintAndPreservesConfirmation(string hint)
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        // Another pending question keeps the worksheet open after withdrawal.
        var analyzer = new Analyzer { Initial = pages =>
            [Question("12", pages[0], 0, .5), Question("14", pages[0], .5, .75), Question("13", pages[1], 0, .5)] };
        var service = Service(db, analyzer);
        var job = await Completed(service);
        var confirmed = job.Questions[0];
        await Confirm(db, confirmed.ItemId!.Value);
        var removed = job.Questions[2];
        await service.RemoveMistakeAsync(Caller, job.Id, removed.Question.Id,
            new(job.Version, removed.ItemId!.Value, (int)ReviewStatus.PendingReview));
        var before = await service.GetAsync(Caller, job.Id);
        analyzer.Revise = originals => [originals[0] with { Statement = "New transcription" }, originals[2]];
        var request = new ExtractionReanalysisRequest(Guid.NewGuid(), before.Version, hint, Math);
        var receipt = await service.ReanalyzeAsync(Caller, job.Id, request);

        var sent = Assert.Single(analyzer.Requests);
        Assert.Equal("worksheet", sent.Revision!.Scope);
        Assert.Empty(sent.Revision.Questions);
        Assert.Equal(hint.Trim(), sent.Revision.Instruction);
        Assert.Equal(job.Sources.Select(s => s.Id), sent.Images.Select(i => i.SourceId));
        var read = await service.GetAsync(Caller, job.Id);
        Assert.Equal(2, read.Questions.Count);
        Assert.Equal(JsonSerializer.Serialize(confirmed), JsonSerializer.Serialize(read.Questions[0]));
        Assert.Equal("Question 13", read.Questions[1].Question.Statement);
        Assert.NotNull(read.Questions[1].ItemId);
        Assert.NotEqual(removed.ItemId, read.Questions[1].ItemId);
        Assert.Empty(read.DismissedQuestions);
        await using var data = db.CreateContext();
        var item = await data.MistakeItems.SingleAsync(i => i.Id == confirmed.ItemId);
        Assert.Equal(((int)ReviewStatus.Confirmed, "teacher cause"), (item.ReviewStatus, item.RootCause));
        Assert.Equal(receipt, await service.ReanalyzeAsync(Caller, job.Id, request));
        Assert.Single(analyzer.Requests);
    }

    [Theory]
    [InlineData("id", "invalid_analysis_response")]
    [InlineData("bounds", "invalid_analysis_response")]
    [InlineData("duplicate", "invalid_analysis_response")]
    [InlineData("merge", "clarification_required")]
    public async Task InvalidFreshResultKeepsThePreviousWorksheet(string output, string errorCode)
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer();
        var service = Service(db, analyzer);
        var job = await Completed(service);
        await Confirm(db, job.Questions[0].ItemId!.Value);
        analyzer.Revise = pages => output switch
        {
            "id" => [pages[0] with { Id = Guid.NewGuid() }],
            "bounds" => [pages[0] with { Regions = [pages[0].Regions[0] with { X1 = 2 }] }],
            "duplicate" => [pages[0], pages[0]],
            _ => [pages[0] with { Regions = [.. pages[0].Regions, .. pages[2].Regions] }]
        };
        var error = await Assert.ThrowsAsync<ExtractionException>(() =>
            service.ReanalyzeAsync(Caller, job.Id, new(Guid.NewGuid(), job.Version, "", Math)));
        Assert.Equal(errorCode, error.Code);
        var after = await service.GetAsync(Caller, job.Id);
        Assert.Equal(job.Version, after.Version);
        Assert.Equal(JsonSerializer.Serialize(job.Questions), JsonSerializer.Serialize(after.Questions));
    }

    [Fact]
    public async Task ConfirmedQuestionRedetectedInAnotherSubjectIsRetainedOnce()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer();
        var service = Service(db, analyzer);
        var job = await Completed(service);
        var confirmed = job.Questions[0];
        await Confirm(db, confirmed.ItemId!.Value);
        analyzer.Revise = originals => [originals[0] with { Subject = 3 }];
        await service.ReanalyzeAsync(Caller, job.Id, new(Guid.NewGuid(), job.Version, "", [3]));
        var result = await service.GetAsync(Caller, job.Id);
        Assert.Equal(job.Version, result.Version);
        Assert.Equal(JsonSerializer.Serialize(job.Questions), JsonSerializer.Serialize(result.Questions));
    }

    [Fact]
    public async Task OmittedConfirmedAndUnauthorizedQuestionsSurviveWhilePendingOnesRetire()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer();
        var service = Service(db, analyzer);
        var job = await Completed(service);
        await Confirm(db, job.Questions[0].ItemId!.Value);
        await service.ReanalyzeAsync(Caller, job.Id, new(Guid.NewGuid(), job.Version, "", [3]));
        Assert.Equal(job.Version, (await service.GetAsync(Caller, job.Id)).Version);
        await service.ReanalyzeAsync(Caller, job.Id, new(Guid.NewGuid(), job.Version, "", Math));
        var read = await service.GetAsync(Caller, job.Id);
        Assert.Equal(job.Questions[0].Question.Id, Assert.Single(read.Questions).Question.Id);
        await using var data = db.CreateContext();
        Assert.Equal((int)ReviewStatus.Rejected, (await data.MistakeItems.SingleAsync(i => i.Id == job.Questions[2].ItemId)).ReviewStatus);
    }

    [Theory]
    [InlineData("confirmed", "review_conflict")]
    [InlineData("removed", "version_conflict")]
    public async Task ConfirmationOrRemovalWhileTheModelRuns_RejectsWithoutWriting(string change, string code)
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer();
        var service = Service(db, analyzer);
        var job = await Completed(service);
        var target = job.Questions[0];
        analyzer.Revise = context => [context[0] with { Regions = [context[0].Regions[0] with { Y1 = .45 }] }];
        analyzer.BeforeRevision = change == "confirmed" ? () => Confirm(db, target.ItemId!.Value)
            : () => service.RemoveMistakeAsync(Caller, job.Id, job.Questions[2].Question.Id,
                new(job.Version, job.Questions[2].ItemId!.Value, (int)ReviewStatus.PendingReview));

        var key = Guid.NewGuid();
        var error = await Assert.ThrowsAsync<ExtractionException>(() =>
            service.ReanalyzeAsync(Caller, job.Id, new(key, job.Version, "第 12 题裁小一点", Math)));

        Assert.Equal((409, code), (error.Status, error.Code));
        await using var context = db.CreateContext();
        Assert.False(await context.ExtractionRevisions.AnyAsync(r => r.RequestKey == key));
        Assert.False(await context.ExtractionObjects.AnyAsync(o => o.Path.Contains(key.ToString("N"))),
            "crops stored for the rejected publication are reclaimed at once");
        var item = await context.MistakeItems.SingleAsync(i => i.Id == target.ItemId);
        Assert.Equal(target.Images.Select(i => i.Path), item.SourceRegions.Select(r => r.SourceImagePath));
        if (change == "confirmed") Assert.Equal((int)ReviewStatus.Confirmed, item.ReviewStatus);
    }

    [Fact]
    public async Task UploadWithNoMistakes_CanGainOne()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer { Initial = page => [Question("14", page[0], .5, .75) with { Outcome = "correct" },
            Question("16", page[1], 0, .5) with { Outcome = "correct" }] };
        var service = Service(db, analyzer);
        var job = await Completed(service, expected: 2);
        analyzer.Revise = _ => [Question("15", job.Sources[0].Id, .8, 1) with { Id = Guid.Empty }];

        var receipt = await service.ReanalyzeAsync(Caller, job.Id, new(Guid.NewGuid(), job.Version, "第 15 题也是错题", Math));

        Assert.Equal(job.Version + 1, receipt.Version);
        await using var context = db.CreateContext();
        Assert.Equal(1, await context.MistakeItems.CountAsync(i => i.ReviewStatus == (int)ReviewStatus.PendingReview));
    }

    [Fact]
    public async Task InvalidStaleOrForeignRequests_AreRejectedBeforeInference()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer();
        var service = Service(db, analyzer);
        var job = await Completed(service);
        var valid = new ExtractionReanalysisRequest(Guid.NewGuid(), job.Version, "第 15 题也是错题", Math);
        async Task<(int, string)> Reject(ExtractionReanalysisRequest request, ExtractionAccess? access = null)
        {
            var error = await Assert.ThrowsAsync<ExtractionException>(() => service.ReanalyzeAsync(access ?? Caller, job.Id, request));
            return (error.Status, error.Code);
        }

        Assert.Equal((400, "invalid_request"), await Reject(valid with { Instruction = new string('题', 2001) }));
        Assert.Equal((400, "invalid_request"), await Reject(valid with { RequestKey = Guid.Empty }));
        Assert.Equal((400, "invalid_request"), await Reject(valid with { ExpectedVersion = 0 }));
        Assert.Equal((400, "invalid_request"), await Reject(valid with { AllowedSubjects = [] }));
        Assert.Equal((400, "invalid_request"), await Reject(valid with { AllowedSubjects = [10] }));
        Assert.Equal((400, "invalid_request"), await Reject(valid with { AllowedSubjects = null! }));
        Assert.Equal((409, "version_conflict"), await Reject(valid with { ExpectedVersion = job.Version + 1 }));
        Assert.Equal((404, "not_found"), await Reject(valid, new("foreign", "foreign")));
        Assert.Empty(analyzer.Requests);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task QueuedRevisionRechecksStoredPagesAndStopsOnConflictingLayout(bool singleQuestion, bool conflict)
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var analyzer = new Analyzer();
        var layout = new LayoutClient();
        var service = Service(db, analyzer, layout);
        var job = await Completed(service);
        var first = job.Sources[0];
        var target = job.Questions[0];
        var key = Guid.NewGuid();
        await using (var edit = db.CreateContext())
        {
            var row = await edit.ExtractionJobs.SingleAsync(j => j.Id == job.Id);
            // The stored page already has a prior correction and no unfinished turn.
            row.SourcesJson = Payload.Serialize(job.Sources.Select(s => s.Id != first.Id ? s : s with {
                OrientationChecked = true, UploadRotation = new(first.Sha256, first.ContentType, 90) }));
            await edit.SaveChangesAsync();
        }
        var checkedPages = new List<string>();
        service = Service(db, analyzer, layout, (bytes, _) =>
        {
            var digest = Payload.HashBytes(bytes);
            checkedPages.Add(digest);
            return Task.FromResult(digest == first.Sha256 ? 270 : 0);
        });
        layout.Calls = 0;
        layout.ReportConflict = conflict;
        analyzer.Revise = questions => [questions[0] with { Explanation = "Rechecked upright page" }];
        async Task<string> Submit() => singleQuestion
            ? (await service.QueueAdjustmentAsync(Caller, job.Id, target.Question.Id,
                new(key, job.Version, target.ItemId!.Value, "Check this answer."))).Status
            : (await service.QueueReanalysisAsync(Caller, job.Id, new(key, job.Version, "Check this answer.", Math))).Status;

        Assert.Equal("Queued", await Submit());
        Assert.Empty(checkedPages);
        Assert.Equal(0, layout.Calls);
        await service.RunQueuedReanalysisAsync(default);
        var result = await service.GetAsync(Caller, job.Id);
        Assert.Equal(conflict ? "Failed" : "Succeeded", result.ReanalysisStatus);
        Assert.Equal(job.Sources.Select(s => s.Sha256), checkedPages);
        Assert.Equal(conflict ? 1 : job.Sources.Count, layout.Calls);
        Assert.Equal((first.Height, first.Width), (result.Sources[0].Width, result.Sources[0].Height));
        Assert.Equal(job.Sources[1].Sha256, result.Sources[1].Sha256);
        Assert.False(await db.Files.ObjectExistsAsync(first.Path));
        if (singleQuestion || conflict) Assert.Equal(target.ItemId, result.Questions[0].ItemId);
        else Assert.NotNull(result.Questions[0].ItemId);
        Assert.Equal(conflict ? target.Question.Explanation : "Rechecked upright page", result.Questions[0].Question.Explanation);
        if (conflict)
        {
            Assert.Empty(analyzer.Requests);
            await using var read = db.CreateContext();
            Assert.Equal("layout_geometry_conflict", (await read.ExtractionProposals.SingleAsync(p => p.RequestKey == key)).ErrorCode);
        }
        else
        {
            var ai = Assert.Single(analyzer.Requests);
            Assert.Equal((first.Height, first.Width), (ai.Images[0].Width, ai.Images[0].Height));
            Assert.All(ai.Images, image => Assert.Single(image.Regions));
        }
        Assert.Equal(result.ReanalysisStatus, await Submit());
        Assert.Equal(result.Version, (await service.GetAsync(Caller, job.Id)).Version);
    }

    private static async Task Confirm(PostgresTestDatabase db, Guid itemId)
    {
        await using var context = db.CreateContext();
        var item = await context.MistakeItems.SingleAsync(i => i.Id == itemId);
        item.ReviewStatus = (int)ReviewStatus.Confirmed;
        item.ReviewerId = "teacher";
        item.RootCause = "teacher cause";
        await context.SaveChangesAsync();
    }

    private static ExtractionService Service(PostgresTestDatabase db, Analyzer analyzer, LayoutClient? layout = null,
        Func<byte[], CancellationToken, Task<int>>? detector = null) => new(
        new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(db.Connection).Options, db.Oss.Object, analyzer,
        layout ?? new LayoutClient(), Options.Create(new ExtractionOptions { Enabled = true }), NullLogger<ExtractionService>.Instance)
        { DetectWorksheetTurnAsync = detector ?? WorksheetOrientation.DetectAsync };

    private static async Task<ExtractionJobView> Completed(ExtractionService service, int expected = 3)
    {
        var queued = await service.SubmitAsync(Caller, new("student", 4, "two-pages", [ExtractionTestImages.Page(1), ExtractionTestImages.Page(2)]));
        await service.RunQueuedAsync(default);
        var job = await service.GetAsync(Caller, queued.Id);
        Assert.Equal(("Succeeded", null), (job.Status, job.ErrorCode));
        Assert.Equal(expected, job.Questions.Count);
        return job;
    }

    private static ExtractionQuestionDraft Question(string number, Guid source, double y0, double y1) => new()
    {
        Subject = 2, Grade = 4, Statement = "Question " + number, StudentAnswer = "3", ReferenceAnswer = "2",
        Explanation = "2 is correct", Evidence = "Visible answer 3 differs from 2", Outcome = "incorrect",
        Regions = [new(source, 0, y0, 1, y1)]
    };

    private sealed class Analyzer : IQuestionAnalysisClient
    {
        public Func<List<Guid>, List<ExtractionQuestionDraft>> Initial { get; init; } = pages =>
            [Question("12", pages[0], 0, .5), Question("14", pages[0], .5, .75) with { Outcome = "correct" }, Question("13", pages[1], 0, .5)];
        public Func<List<ExtractionQuestionDraft>, List<ExtractionQuestionDraft>> Revise { get; set; } = _ => [];
        public Func<Task>? BeforeRevision { get; set; }
        public List<QuestionAnalysisRequest> Requests { get; } = [];

        public async Task<QuestionAnalysisResult> AnalyzeAsync(QuestionAnalysisRequest request, CancellationToken ct = default)
        {
            if (request.Revision is not { } revision)
                return new("controlled", Initial(request.Images.Select(i => i.SourceId).ToList()));
            Requests.Add(request);
            if (BeforeRevision is not null) await BeforeRevision();
            if (revision.Scope == "worksheet")
            {
                Assert.Empty(revision.Questions);
                return new("controlled", Revise(Initial(request.Images.Select(i => i.SourceId).ToList())));
            }
            return new("controlled", Revise(revision.Questions));
        }
    }

    private sealed class LayoutClient : ILayoutDetectionClient
    {
        public int Calls { get; set; }
        public bool ReportConflict { get; set; }

        public Task<LayoutDetectionResult> DetectLayoutAsync(LayoutDetectionImage image, CancellationToken cancellationToken = default)
        {
            Calls++;
            var info = QuestionImage.Inspect(image.Bytes, image.DeclaredMediaType!);
            return Task.FromResult(new LayoutDetectionResult { RequestId = "controlled", Width = ReportConflict ? info.Width + 1 : info.Width, Height = info.Height,
                Orientation = info.Orientation, Regions = [new(0, "question", new(0, 0, 1, 1))] });
        }
    }
}
