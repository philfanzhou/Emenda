using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Emenda.Common.Oss;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Emenda.Service.Tests;

public sealed partial class ExtractionQuestionRevisionHttpPostgresTests
{
    [Fact]
    public async Task SixQuestions_RemovalRestorationCollectionAndReplay()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var host = new ExtractionHostFixture(database.Connection, analyzer: new SixQuestionAnalyzer());
        using var student = Caller(host);
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        var files = scope.ServiceProvider.GetRequiredService<IOssService>();
        var queued = await service.SubmitAsync(new("http-tests", "student"), new("student", 4, "six-questions",
            [new() { ContentType = "image/png", Content = ExtractionTestImages.Png() }]));
        await service.RunQueuedAsync(default);
        var root = $"/api/intake/extractions/{queued.Id}";
        async Task<ExtractionJobView> Check(int total, params string[] expectedQuestions)
        {
            var summary = await DataAsync<JsonElement>(await student.GetAsync(root + "/summary"));
            var group = Assert.Single(summary.GetProperty("groups").EnumerateArray());
            var counts = group.GetProperty("summary");
            Assert.Equal(total, counts.GetProperty("total").GetInt32());
            Assert.Equal(expectedQuestions.Length, counts.GetProperty("mistakeCount").GetInt32());
            Assert.Equal(expectedQuestions.Select(n => $"Question {n}"), group.GetProperty("mistakes").EnumerateArray()
                .Select(q => q.GetProperty("statement").GetString()).ToArray());
            return await DataAsync<ExtractionJobView>(await student.GetAsync(root));
        }
        async Task Hint(int version, string text) =>
            await DataAsync<ExtractionReanalysisView>(await student.PostAsJsonAsync(root + "/reanalyze",
                new ExtractionReanalysisRequest(Guid.NewGuid(), version, text, [2])));
        static ExtractionQuestionView Q(ExtractionJobView j, string number) =>
            j.Questions.Single(q => q.Question.Statement == $"Question {number}");
        Task<HttpResponseMessage> Withdraw(ExtractionQuestionView q, int version) => student.PostAsJsonAsync(
            $"{root}/questions/{q.Question.Id}/remove-mistake", new ExtractionMistakeRemovalRequest(version, q.ItemId!.Value));

        var job = await Check(6, "2", "5");
        var q5 = Q(job, "5");
        var neighbor = Q(job, "2");
        var source = Assert.Single(job.Sources);
        (await Withdraw(q5, job.Version)).EnsureSuccessStatusCode();
        Assert.True(await files.ObjectExistsAsync(q5.Picture().Path));
        job = await Check(6, "2");
        await Hint(job.Version, "第5题也是错题");
        job = await Check(6, "2", "5");
        var restored = Q(job, "5");
        Assert.Equal(q5.Question.Id, restored.Question.Id);
        Assert.NotEqual(q5.ItemId, restored.ItemId);
        Assert.True(await files.ObjectExistsAsync(restored.Picture().Path));

        const string collect = "第6题做对了，我也想收录";
        await Hint(job.Version, collect);
        job = await Check(6, "2", "5", "6");
        var q6 = Q(job, "6");
        Assert.Equal(("correct", true), (q6.Question.Outcome, q6.Question.IncludedByRequest));
        await Hint(job.Version, collect);
        Assert.Equal(job.Version, (await Check(6, "2", "5", "6")).Version);

        (await Withdraw(q6, job.Version)).EnsureSuccessStatusCode();
        var cancelled = await Check(6, "2", "5");
        var correct = Q(cancelled, "6");
        Assert.Equal(q6.Question.Id, correct.Question.Id);
        Assert.Equal("correct", correct.Question.Outcome);
        Assert.False(correct.Question.IncludedByRequest);
        Assert.Null(correct.ItemId);
        Assert.False(correct.HasImage());
        Assert.True(await files.ObjectExistsAsync(q6.Picture().Path));
        await Hint(cancelled.Version, collect);
        var recollected = await Check(6, "2", "5", "6");
        var current = Q(recollected, "6");
        Assert.NotEqual(q6.ItemId, current.ItemId);
        (await Withdraw(q6, job.Version)).EnsureSuccessStatusCode(); // replay the lost cancellation receipt
        job = await Check(6, "2", "5", "6");
        using var oldRoute = await student.PutAsJsonAsync($"{root}/questions/{current.Question.Id}",
            new { question = current.Question with { IncludedByRequest = false } });
        Assert.Equal(HttpStatusCode.NotFound, oldRoute.StatusCode);
        Assert.True(await files.ObjectExistsAsync(current.Picture().Path));
        Assert.True(await files.ObjectExistsAsync(source.Path));
        Assert.Equal(neighbor.ItemId, Q(job, "2").ItemId);
        await using var db = database.CreateContext();
        var confirmed = await db.MistakeItems.AsNoTracking().SingleAsync(i => i.Id == current.ItemId);
        Assert.Null(confirmed.WithdrawnAt);
        Assert.False(await db.MistakeItems.AnyAsync(i => i.Id == q5.ItemId || i.Id == q6.ItemId));
        await Hint(job.Version, "还漏了第7题");
        await Check(7, "2", "5", "6", "7");
    }

    private sealed class SixQuestionAnalyzer : IQuestionAnalysisClient
    {
        public Task<QuestionAnalysisResult> AnalyzeAsync(QuestionAnalysisRequest request, CancellationToken ct = default)
        {
            ExtractionQuestionDraft Question(int n) => new()
            {
                Subject = 2, Grade = 4, Statement = $"Question {n}",
                Outcome = n is 2 or 5 or 7 ? "incorrect" : "correct",
                StudentAnswer = n is 2 or 5 or 7 ? "3" : "2", ReferenceAnswer = "2", Evidence = "Written on the page",
                Regions = [new(request.Images[0].SourceId, 0, (n-1)/7d, 1, n/7d)]
            };
            var revision = request.Revision;
            var count = revision?.Instruction.EndsWith("还漏了第7题") == true ? 7 : 6;
            if (revision is not null) Assert.Empty(revision.Questions);
            var questions = Enumerable.Range(1, count).Select(Question).Select(q =>
                q.Statement == "Question 6" && revision?.Instruction.EndsWith("第6题做对了，我也想收录") == true
                    ? q with { IncludedByRequest = true } : q).ToList();
            return Task.FromResult(new QuestionAnalysisResult("controlled", questions));
        }
    }
}
