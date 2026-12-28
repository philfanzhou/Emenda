using System.Data.Common;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Layout;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;

namespace Emenda.Service.Tests;

public sealed class ExtractionListPostgresTests
{
    private static readonly ExtractionAccess Caller = new("synthetic-school", "synthetic-teacher");

    [Fact]
    public async Task ListMatchesGetWithSupplementsDeletedItemsReanalysisAndBoundedQueries()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var counter = new CommandCounter();
        var service = Service(database, counter);
        var jobA = await SubmitAsync(service, "student-a");
        var jobB = await SubmitAsync(service, "student-b");
        var jobC = await SubmitAsync(service, "student-c");

        var questionB = Assert.Single(jobB.Questions);
        var supplement = await service.RequestSupplementAsync(Caller, jobB.Id, questionB.Question.Id,
            new ExtractionSupplementRequest(Guid.NewGuid(), jobB.Version, questionB.ItemId!.Value, "Add the next page"));
        await service.QueueReanalysisAsync(Caller, jobA.Id,
            new ExtractionReanalysisRequest(Guid.NewGuid(), jobA.Version, "Review again", [2]));
        var itemC = Assert.Single(jobC.Questions).ItemId!.Value;
        await using (var db = database.CreateContext())
            await db.MistakeItems.Where(item => item.Id == itemC).ExecuteDeleteAsync();

        var expected = new[] { jobA.Id, jobB.Id, jobC.Id };
        counter.Reset();
        var listed = await service.ListAsync(Caller, null, 1, default);

        Assert.True(counter.Count <= 10, $"ListAsync issued {counter.Count} commands for {listed.Count} jobs.");
        Assert.Equal(expected.Order(), listed.Select(view => view.Id).Order());
        foreach (var view in listed)
        {
            var single = await service.GetAsync(Caller, view.Id, default);
            Assert.Equal(Payload.Serialize(single), Payload.Serialize(view));
        }
        var reanalyzed = listed.Single(view => view.Id == jobA.Id);
        Assert.Equal(("Queued", "upload"), (reanalyzed.ReanalysisStatus, reanalyzed.ReanalysisScope));
        var supplemented = listed.Single(view => view.Id == jobB.Id);
        Assert.Equal(supplement.Id, Assert.Single(supplemented.Questions).Supplement!.Id);
        Assert.True(supplemented.Questions.Single().Supplement!.Status == "Requested");
        var deleted = Assert.Single(listed.Single(view => view.Id == jobC.Id).Questions);
        Assert.True(deleted.ItemDeleted);
        Assert.Empty(deleted.Images);
        Assert.Null(deleted.PrimaryImage);
    }

    [Fact]
    public async Task ListHidesOtherCallersJobs()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var service = Service(database);
        await SubmitAsync(service, "student-a");
        var other = new ExtractionAccess("synthetic-other", "synthetic-other");
        Assert.Empty(await service.ListAsync(other, null, 1, default));
    }

    private static ExtractionService Service(PostgresTestDatabase db, DbCommandInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(db.Connection);
        if (interceptor is not null) builder.AddInterceptors(interceptor);
        return new(builder.Options, db.Oss.Object, new Analyzer(), new LayoutClient(),
            Options.Create(TestExtraction.Configured()), NullLogger<ExtractionService>.Instance);
    }

    private static async Task<ExtractionJobView> SubmitAsync(ExtractionService service, string student)
    {
        var image = new ExtractionImage { ContentType = "image/png", Content = ExtractionTestImages.Png() };
        var staged = await service.SubmitImagesAsync(Caller, student, [image]);
        await service.RunQueuedAsync(default);
        return await service.GetAsync(Caller, staged.Id);
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Reset() => Interlocked.Exchange(ref _count, 0);
        private void Record() => Interlocked.Increment(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Analyzer : IQuestionAnalysisClient
    {
        public Task<QuestionAnalysisResult> AnalyzeAsync(QuestionAnalysisRequest request, CancellationToken ct = default) =>
            Task.FromResult(new QuestionAnalysisResult("synthetic", [new ExtractionQuestionDraft
            {
                Subject = 2, Grade = 5, Statement = "Synthetic question", StudentAnswer = "3", ReferenceAnswer = "2",
                Evidence = "Visible answer differs", Explanation = "Add one and one", Outcome = "incorrect",
                Regions = [new(request.Images[0].SourceId, 0, 0, 1, 1)]
            }]));
    }

    private sealed class LayoutClient : ILayoutDetectionClient
    {
        public Task<LayoutDetectionResult> DetectLayoutAsync(LayoutDetectionImage image, CancellationToken cancellationToken = default)
        {
            var metadata = QuestionImage.Inspect(image.Bytes, image.DeclaredMediaType!);
            return Task.FromResult(new LayoutDetectionResult { RequestId = "synthetic", Width = metadata.DisplayWidth,
                Height = metadata.DisplayHeight, Regions = [new(0, "question", new(0, 0, 1, 1))] });
        }
    }
}
