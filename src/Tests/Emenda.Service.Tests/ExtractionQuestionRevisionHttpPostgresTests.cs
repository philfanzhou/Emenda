using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.HttpContracts;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Emenda.Service.Tests;

public sealed partial class ExtractionQuestionRevisionHttpPostgresTests
{
    // Crop URLs contain the job version, even when a revision preserves all of a question's stored data.
    private static string QuestionState(IEnumerable<ExtractionQuestionView> questions) =>
        JsonSerializer.Serialize(questions.Select(q => q with
        {
            Images = q.Images.Select(crop => crop with { Links = null }).ToList(),
            PrimaryImage = q.PrimaryImage is { } picture ? picture with { Links = null } : null
        }));

    [Fact]
    public async Task WithdrawalThenConfirmation_PreservesOperatorEvidenceAndIndependentItemImages()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var host = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(host);
        using var admin = host.CreateClient(new() { AllowAutoRedirect = false });
        await host.SeedSessionAsync(admin);
        var job = await SeedAsync(host, database);
        var withdrawn = job.Questions[0];
        var kept = job.Questions[1];
        var root = $"/api/intake/extractions/{job.Id}";
        var adminRoot = $"/admin/api/extractions/{job.Id}";
        var withdrawnImage = $"/api/mistakes/{withdrawn.ItemId}/images/0";
        var keptImage = $"/api/mistakes/{kept.ItemId}/images/0";
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        var original = await caller.GetByteArrayAsync(withdrawnImage);
        var corrected = withdrawn.Question with { Statement = "Corrected before withdrawal",
            Regions = [withdrawn.Question.Regions[0] with { X1 = .5 }] };
        var changed = await database.AdoptQuestionAsync(service, new("http-tests", "http-tests"), job.Id, corrected.Id,
            new(Guid.NewGuid(), job.Version, "Correct the crop", corrected));
        job = await DataAsync<ExtractionJobView>(await caller.GetAsync(root));
        withdrawn = job.Questions.Single(q => q.ItemId == withdrawn.ItemId);
        Assert.Equal(changed.Version, job.Version);
        var before = await caller.GetByteArrayAsync(withdrawnImage);
        Assert.False(original.SequenceEqual(before));
        var keptBytes = await caller.GetByteArrayAsync(keptImage);
        var request = new ExtractionMistakeRemovalRequest(job.Version, withdrawn.ItemId!.Value, 1);
        var remove = root + $"/questions/{withdrawn.Question.Id}/remove-mistake";
        var receipt = await DataAsync<ExtractionMistakeRemovalView>(await caller.PostAsJsonAsync(remove, request));
        Assert.False(receipt.JobArchived);
        Assert.Equal(HttpStatusCode.NotFound, (await caller.GetAsync(withdrawnImage)).StatusCode);
        var open = await DataAsync<ExtractionJobView>(await caller.GetAsync(root));
        Assert.Null(open.Withdrawals);
        Assert.Single(open.Questions);
        var review = new ExtractionReviewRequest(receipt.Version, kept.ItemId!.Value, 2, "teacher", null);
        var decision = await DataAsync<JsonElement>(await caller.PostAsJsonAsync(root + $"/questions/{kept.Question.Id}/review", review));
        Assert.True(decision.GetProperty("jobArchived").GetBoolean());
        Assert.False(decision.GetProperty("jobDeleted").GetBoolean());
        Assert.Equal(receipt, await DataAsync<ExtractionMistakeRemovalView>(await caller.PostAsJsonAsync(remove, request)));
        Assert.Empty(await DataAsync<List<ExtractionJobView>>(await caller.GetAsync("/api/intake/extractions")));
        foreach (var suffix in new[] { "", "/summary", $"/versions/{receipt.Version}", $"/sources/{job.Sources[0].Id}",
            $"/questions/{kept.Question.Id}/images/{receipt.Version}/0" })
            Assert.Equal(HttpStatusCode.NotFound, (await caller.GetAsync(root + suffix)).StatusCode);

        await service.RunCleanupAsync();
        Assert.Equal(keptBytes, await caller.GetByteArrayAsync(keptImage));
        var archived = await DataAsync<ExtractionJobView>(await admin.GetAsync(adminRoot));
        Assert.Equal("Archived", archived.Status);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(adminRoot + "/proposals")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(adminRoot + $"/sources/{job.Sources[0].Id}")).StatusCode);
        var blocked = await Assert.ThrowsAsync<ExtractionException>(() => service.RetryAsync(
            new("admin", "operator", true), job.Id, new(Guid.NewGuid())));
        Assert.Equal((409, "job_archived"), (blocked.Status, blocked.Code));
        var entry = Assert.Single(archived.Withdrawals!);
        Assert.Equal((job.Version, withdrawn.ItemId, withdrawn.Question.Statement),
            (entry.Version, entry.Previous.ItemId, entry.Previous.Question.Statement));
        var evidence = entry.Previous.Picture().Links!;
        Assert.Equal(before, await admin.GetByteArrayAsync(evidence.OriginalUrl));
        Assert.False((await caller.GetAsync(evidence.OriginalUrl)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await caller.GetAsync(root + $"/withdrawals/{entry.RequestKey}/images/0")).StatusCode);

        // The exact same photos can start a new images-only upload after archiving.
        var resubmitted = await service.SubmitImagesAsync(new("http-tests", "http-tests"), job.StudentId,
            [new() { ContentType = "image/png", Content = ExtractionTestImages.Png() }]);
        Assert.NotEqual(job.Id, resubmitted.Id);
        Assert.Equal(resubmitted.Id, Assert.Single(await DataAsync<List<ExtractionJobView>>(
            await caller.GetAsync("/api/intake/extractions"))).Id);
    }

    [Fact]
    public async Task AllCorrectAnalysisLeavesUploadVisibleForMissedQuestions()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var host = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(host);
        var job = await SeedAsync(host, database);
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        var correct = job.Questions.Select(q => q.Question with { Outcome = "correct", StudentAnswer = q.Question.ReferenceAnswer }).ToList();
        await database.AdoptWorksheetAsync(service, new("http-tests", "http-tests"), job.Id,
            new(Guid.NewGuid(), job.Version, "All answers match", correct));
        var visible = Assert.Single(await DataAsync<List<ExtractionJobView>>(await caller.GetAsync("/api/intake/extractions")));
        Assert.Equal("Succeeded", visible.Status);
        Assert.All(visible.Questions, q => Assert.Equal("correct", q.Question.Outcome));
    }

    [Fact]
    public async Task ConcurrentConfirmationsArchiveOnceAndKeepBothMistakes()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var host = new ExtractionHostFixture(database.Connection);
        using var family = Caller(host);
        var job = await SeedAsync(host, database);
        var root = $"/api/intake/extractions/{job.Id}";
        var receipts = await Task.WhenAll(job.Questions.Select(async question =>
        {
            using var response = await family.PostAsJsonAsync($"{root}/questions/{question.Question.Id}/review",
                new ExtractionReviewRequest(job.Version, question.ItemId!.Value, 2, "parent", null));
            return (await DataAsync<JsonElement>(response)).GetProperty("jobArchived").GetBoolean();
        }));
        Assert.Equal(2, receipts.Length);
        Assert.Single(receipts, deleted => deleted);
        Assert.Equal(HttpStatusCode.NotFound, (await family.GetAsync(root)).StatusCode);
        foreach (var question in job.Questions)
        {
            var item = await DataAsync<JsonElement>(await family.GetAsync($"/api/mistakes/{question.ItemId}"));
            Assert.Equal(2, item.GetProperty("reviewStatus").GetInt32());
        }
    }

    [Fact]
    public async Task AddingMissedQuestion33_RequiresOnlyOneConfirmationAndReplaysWithoutDuplicates()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        var job = await SeedAsync(factory, database);
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        var access = new ExtractionAccess("http-tests", "http-tests");
        var questions = job.Questions.Select(q => q.Question).Concat(Enumerable.Range(3, 30).Select(n =>
            job.Questions[0].Question with { Id = Guid.NewGuid(),
                Statement = $"Question {n}", Outcome = "correct", StudentAnswer = "2" })).ToList();
        var route = $"/api/intake/extractions/{job.Id}/questions";
        var baseline = await database.AdoptWorksheetAsync(service, access, job.Id,
            new StoredCandidate<List<ExtractionQuestionDraft>>(Guid.NewGuid(), job.Version, "32 question baseline", questions));
        var missed = questions[0] with { Id = Guid.NewGuid(), Statement = "Missed question 33" };
        var request = new StoredCandidate<List<ExtractionQuestionDraft>>(Guid.NewGuid(), baseline.Version, "Add missed question 33", [.. questions, missed]);
        var added = await database.AdoptWorksheetAsync(service, access, job.Id, request);
        var item = added.Questions.Single(q => q.Question.Id == missed.Id).ItemId!.Value;
        Assert.Equal(33, added.Questions.Count);
        Assert.Equal(baseline.Questions.Select(q => (q.Question.Id, q.ItemId)),
            added.Questions.Take(32).Select(q => (q.Question.Id, q.ItemId)));
        using var reviewed = await caller.PostAsJsonAsync($"{route}/{missed.Id}/review",
            new ExtractionReviewRequest(added.Version, item, (int)ReviewStatus.Confirmed, "teacher", null));
        Assert.Equal(HttpStatusCode.OK, reviewed.StatusCode);
        var replay = await database.AdoptWorksheetAsync(service, access, job.Id, request);
        Assert.Equal(added.Version, replay.Version);
        Assert.Equal(item, replay.Questions.Single(q => q.Question.Id == missed.Id).ItemId);
        await using var db = database.CreateContext();
        Assert.Equal((int)ReviewStatus.Confirmed, (await db.MistakeItems.SingleAsync(i => i.Id == item)).ReviewStatus);
        Assert.Equal(3, await db.MistakeItems.CountAsync());
        var retiredSnapshot = """{"questions":[]}""";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE extraction_revision SET snapshot_json={retiredSnapshot}::jsonb
            WHERE job_id={job.Id} AND version={added.Version}
            """);
        var archived = await DataAsync<JsonElement>(await caller.GetAsync($"/api/mistakes/{item}"));
        Assert.Equal((int)ReviewStatus.Confirmed, archived.GetProperty("reviewStatus").GetInt32());
        AssertAnalysis(archived.GetProperty("content"), "Missed question 33", "3", "2",
            "Add one and one", "Actual attempt is 3 rather than 2");
        await AssertAnalysisVersionAsync(database, item, added.Version);
    }

    [Fact]
    public async Task GroupedResult_ListsMistakesAndUnknownJudgmentsByGrade()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        var job = await SeedAsync(factory, database);
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        var access = new ExtractionAccess("http-tests", "http-tests");
        var first = job.Questions[0].Question with { Grade = 6 };
        var second = job.Questions[1].Question with { Subject = first.Subject, Grade = 8 };
        var correct = first with { Id = Guid.NewGuid(), Statement = "Answered correctly", Outcome = "correct" };
        var unknown = first with { Id = Guid.NewGuid(), Statement = "No student answer", Outcome = "unknown", StudentAnswer = null };
        var root = $"/api/intake/extractions/{job.Id}";
        var revised = await database.AdoptWorksheetAsync(service, access, job.Id,
            new StoredCandidate<List<ExtractionQuestionDraft>>(Guid.NewGuid(), job.Version, "Mixed grades", [first, correct, unknown, second]));
        var math = revised.Questions.Single(q => q.Question.Id == first.Id);
        var response = await DataAsync<JsonElement>(await caller.GetAsync(root + "/summary"));
        var groups = response.GetProperty("groups").EnumerateArray().ToArray();
        Assert.Equal(new[] { 6, 8 }, groups.Select(g => g.GetProperty("summary").GetProperty("grade").GetInt32()));
        Assert.Equal(3, groups[0].GetProperty("summary").GetProperty("total").GetInt32());
        Assert.Equal(1, groups[0].GetProperty("summary").GetProperty("incorrect").GetInt32());
        // An unknown judgment is listed as an ordinary mistake with its item and crop; only the correct one is left out.
        var mistakes = groups[0].GetProperty("mistakes").EnumerateArray().ToArray();
        Assert.All(mistakes, m => Assert.False(m.TryGetProperty("questionNumber", out _)));
        Assert.Equal(new[] { first.Id, unknown.Id }, mistakes.Select(m => m.GetProperty("questionId").GetGuid()));
        Assert.All(mistakes, m => Assert.Equal(JsonValueKind.String, m.GetProperty("itemId").ValueKind));
        Assert.Equal(JsonValueKind.Null, mistakes[1].GetProperty("studentAnswer").ValueKind);
        foreach (var mistake in mistakes)
        {
            var image = Assert.Single(mistake.GetProperty("images").EnumerateArray()).GetString();
            var links = Assert.Single(mistake.GetProperty("imageLinks").EnumerateArray());
            Assert.Equal(image, links.GetProperty("displayUrl").GetString());
            Assert.EndsWith("?size=thumbnail", image);
            Assert.EndsWith("?size=medium", links.GetProperty("fullscreenUrl").GetString());
            Assert.Equal(HttpStatusCode.OK, (await caller.GetAsync(image)).StatusCode);
        }
        await using var db = database.CreateContext();
        Assert.Equal(6, (await db.MistakeItems.SingleAsync(i => i.Id == math.ItemId)).Grade);
    }

    [Theory]
    [InlineData(1, "语文")]
    [InlineData(2, "数学")]
    [InlineData(3, "英语")]
    [InlineData(4, "物理")]
    [InlineData(5, "化学")]
    [InlineData(6, "生物")]
    [InlineData(7, "历史")]
    [InlineData(8, "地理")]
    [InlineData(9, "政治")]
    public async Task GroupedResult_UsesPortalSubjectTaxonomy(int subject, string subjectName)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        var job = await SeedAsync(factory, database);
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        var access = new ExtractionAccess("http-tests", "http-tests");
        var drafts = job.Questions.Select(q => q.Question with { Subject = subject }).ToList();
        var revised = await database.AdoptWorksheetAsync(service, access, job.Id,
            new StoredCandidate<List<ExtractionQuestionDraft>>(Guid.NewGuid(), job.Version, "Set canonical curriculum subject", drafts));
        var grouped = await DataAsync<JsonElement>(await caller.GetAsync($"/api/intake/extractions/{job.Id}/summary"));
        var summary = Assert.Single(grouped.GetProperty("groups").EnumerateArray()).GetProperty("summary");
        Assert.Equal(subject, summary.GetProperty("subject").GetInt32());
        Assert.Equal(subjectName, summary.GetProperty("subjectName").GetString());
        await using var db = database.CreateContext();
        var itemIds = revised.Questions.Select(q => q.ItemId!.Value).ToArray();
        Assert.All(await db.MistakeItems.Where(item => itemIds.Contains(item.Id)).ToListAsync(),
            item => Assert.Equal(subject, item.Subject));
    }

    [Fact]
    public async Task RemovedCorrectionRoute_PreservesConfirmedContentAndOtherSubjects()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        var job = await SeedAsync(factory, database);
        var target = job.Questions[0];
        var other = job.Questions[1];
        var detailRoute = $"/api/mistakes/{target.ItemId}";
        using var anonymous = factory.CreateClient();
        using var denied = await anonymous.GetAsync(detailRoute);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var pendingResponse = await caller.GetAsync(detailRoute);
        var pending = await DataAsync<JsonElement>(pendingResponse);
        using var pendingEnvelope = JsonDocument.Parse(await pendingResponse.Content.ReadAsStringAsync());
        MistakeHttpContract.ValidateResponse("GET", detailRoute, (int)pendingResponse.StatusCode, pendingEnvelope.RootElement);
        Assert.Equal((int)ReviewStatus.PendingReview, pending.GetProperty("reviewStatus").GetInt32());
        Assert.Equal($"extract:{job.Id:N}", pending.GetProperty("sourceUploadId").GetString());
        Assert.Equal(string.Empty, pending.GetProperty("questionId").GetString());
        AssertAnalysis(pending.GetProperty("content"), "1 + 1 = ?", "3", "2",
            "Add one and one", "Actual attempt is 3 rather than 2");
        await AssertAnalysisVersionAsync(database, target.ItemId!.Value, 1);
        var otherBefore = (await DataAsync<JsonElement>(await caller.GetAsync($"/api/mistakes/{other.ItemId}")))
            .GetProperty("content").GetRawText();
        await using (var db = database.CreateContext())
        {
            var item = await db.MistakeItems.SingleAsync(i => i.Id == other.ItemId);
            item.ReviewStatus = (int)ReviewStatus.Confirmed;
            item.ReviewerId = "other-teacher";
            item.RootCause = "keep other subject review";
            await db.SaveChangesAsync();
        }
        var route = $"/api/intake/extractions/{job.Id}/questions/{target.Question.Id}";
        var catalogId = Guid.NewGuid().ToString("D");
        var linked = await DataAsync<JsonElement>(await caller.PutAsJsonAsync(detailRoute, new { questionId = catalogId }));
        Assert.Equal(catalogId, linked.GetProperty("questionId").GetString());
        var originalReview = new ExtractionReviewRequest(job.Version, target.ItemId!.Value,
            (int)ReviewStatus.Confirmed, "teacher", null);
        using var reviewed = await caller.PostAsJsonAsync(route + "/review", originalReview);
        Assert.Equal(HttpStatusCode.OK, reviewed.StatusCode);
        var confirmed = await DataAsync<JsonElement>(await caller.GetAsync(detailRoute));
        Assert.Equal(catalogId, confirmed.GetProperty("questionId").GetString());
        Assert.Equal((int)ReviewStatus.Confirmed, confirmed.GetProperty("reviewStatus").GetInt32());
        Assert.Equal("", confirmed.GetProperty("rootCause").GetString());
        Assert.Equal(pending.GetProperty("content").GetRawText(), confirmed.GetProperty("content").GetRawText());
        using var retired = await caller.PutAsJsonAsync(route, new { question = target.Question with { StudentAnswer = "4" } });
        Assert.Equal(HttpStatusCode.NotFound, retired.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await caller.GetAsync($"/api/intake/extractions/{job.Id}")).StatusCode);
        Assert.Equal(otherBefore, (await DataAsync<JsonElement>(await caller.GetAsync($"/api/mistakes/{other.ItemId}")))
            .GetProperty("content").GetRawText());
    }

    [Fact]
    public async Task SuggestionsAndSupplementRoutesEnforceAuthCsrfVersionAndOriginalIdentity()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        using var anonymous = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var admin = factory.CreateClient(new() { AllowAutoRedirect = false });
        var session = await factory.SeedSessionAsync(admin);
        var job = await SeedAsync(factory, database);
        var target = job.Questions[0];
        var detail = $"/api/mistakes/{target.ItemId}";
        var originalAnalysis = (await DataAsync<JsonElement>(await caller.GetAsync(detail))).GetProperty("content").GetRawText();
        var root = $"/api/intake/extractions/{job.Id}";
        var request = new ExtractionProposalRequest(Guid.NewGuid(), job.Version, "Check the missing margin", "questions", [target.Question.Id], [], []);
        using var denied = await anonymous.PostAsJsonAsync(root + "/proposals", request);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var csrf = await admin.PostAsJsonAsync($"/admin/api/extractions/{job.Id}/proposals", request);
        Assert.Equal(HttpStatusCode.Forbidden, csrf.StatusCode);
        var candidate = await DataAsync<ExtractionProposalView>(await caller.PostAsJsonAsync(root + "/proposals", request));
        Assert.Equal("Pending", candidate.Status);
        Assert.Equal(originalAnalysis, (await DataAsync<JsonElement>(await caller.GetAsync(detail))).GetProperty("content").GetRawText());
        var candidates = await DataAsync<List<ExtractionProposalView>>(await caller.GetAsync(root + "/proposals"));
        Assert.Contains(candidates, p => p.Id == candidate.Id);
        var supplement = await DataAsync<ExtractionSupplementView>(await caller.PostAsJsonAsync(
            root + $"/questions/{target.Question.Id}/supplements", new ExtractionSupplementRequest(Guid.NewGuid(), job.Version, target.ItemId!.Value, "Please add the second page")));
        Assert.Equal(target.ItemId, supplement.ItemId);
        Assert.Equal(target.Question.Id, supplement.QuestionId);
        Assert.Equal(job.Version + 1, supplement.Version);
        using var stale = await caller.PostAsJsonAsync(root + $"/proposals/{candidate.Id}/adopt", new ExtractionProposalAdoptionRequest(Guid.NewGuid(), job.Version));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var data = new MultipartFormDataContent();
        data.Add(new StringContent(Guid.NewGuid().ToString()), "requestKey");
        data.Add(new StringContent(supplement.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)), "expectedVersion");
        data.Add(new StringContent(target.ItemId.Value.ToString()), "itemId");
        var image = new ByteArrayContent(ExtractionTestImages.Png());
        image.Headers.ContentType = new("image/png"); data.Add(image, "images", "page.png");
        var accepted = await DataAsync<ExtractionSupplementView>(await caller.PostAsync(root + $"/questions/{target.Question.Id}/supplements/{supplement.Id}/images", data));
        Assert.Equal("Completed", accepted.Status);
        var addedSource = Assert.Single(accepted.Sources);
        Assert.Equal($"{root}/sources/{addedSource.Id}?size=small", addedSource.Links?.DisplayUrl);
        Assert.Equal($"{root}/sources/{addedSource.Id}?size=medium", addedSource.Links?.FullscreenUrl);
        var current = await DataAsync<ExtractionJobView>(await caller.GetAsync(root));
        Assert.Equal(job.Id, current.Id);
        Assert.Equal(target.ItemId, current.Questions[0].ItemId);
        Assert.Null(current.Questions[0].Supplement);
        Assert.Equal(JsonSerializer.Serialize(job.Questions[1].Question), JsonSerializer.Serialize(current.Questions[1].Question));
        Assert.Equal(originalAnalysis, (await DataAsync<JsonElement>(await caller.GetAsync(detail))).GetProperty("content").GetRawText());

        using var reviewed = await caller.PostAsJsonAsync(root + $"/questions/{target.Question.Id}/review",
            new ExtractionReviewRequest(current.Version, target.ItemId.Value, (int)ReviewStatus.Confirmed, "teacher", null));
        Assert.Equal(HttpStatusCode.OK, reviewed.StatusCode);
    }

    private static void AssertAnalysis(JsonElement content, string statement, string attempt, string answer,
        string explanation, string evidence)
    {
        Assert.Equal(statement, content.GetProperty("statement").GetString());
        Assert.Equal(attempt, content.GetProperty("studentAnswer").GetString());
        Assert.Equal(answer, content.GetProperty("referenceAnswer").GetString());
        Assert.Equal(explanation, content.GetProperty("explanation").GetString());
        Assert.Equal(evidence, content.GetProperty("evidence").GetString());
    }

    // The revision an analysis came from is not on the wire since mistake-http-v8; it stays in source_detail.
    private static async Task AssertAnalysisVersionAsync(PostgresTestDatabase database, Guid item, int version)
    {
        await using var db = database.CreateContext();
        var stored = await db.MistakeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == item);
        using var analysis = JsonDocument.Parse(MistakeSource.Analysis(stored)!);
        Assert.Equal(version, analysis.RootElement.GetProperty("sourceVersion").GetInt32());
    }

    [Fact]
    public async Task AdjustRoute_ReturnsStableErrorEnvelopes_AndLeavesTheQuestionUnchanged()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        var job = await SeedAsync(factory, database);
        var target = job.Questions[0];
        var route = $"/api/intake/extractions/{job.Id}/questions/{target.Question.Id}/adjust";
        var request = new ExtractionAdjustmentRequest(Guid.NewGuid(), job.Version, target.ItemId!.Value, "请把验算也裁进来");
        async Task<(HttpStatusCode, string?)> Post(HttpContent content)
        {
            using var response = await caller.PostAsync(route, content);
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.False(body.GetProperty("success").GetBoolean());
            return (response.StatusCode, body.GetProperty("errorCode").GetString());
        }

        // The controlled model answers with a new, unidentified question instead of the selected one.
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "adjustment_out_of_scope"), await Post(JsonContent.Create(request)));
        Assert.Equal((HttpStatusCode.Conflict, "version_conflict"),
            await Post(JsonContent.Create(request with { RequestKey = Guid.NewGuid(), ExpectedVersion = job.Version + 1 })));
        Assert.Equal((HttpStatusCode.UnsupportedMediaType, "json_required"),
            await Post(new StringContent(JsonSerializer.Serialize(request), System.Text.Encoding.UTF8, "text/plain")));
        var read = await DataAsync<ExtractionJobView>(await caller.GetAsync($"/api/intake/extractions/{job.Id}"));
        Assert.Equal(job.Version, read.Version);
        Assert.Equal(QuestionState(job.Questions), QuestionState(read.Questions));
    }

    [Fact]
    public async Task ConfirmationClosesUploadWithPreviouslyRejectedItem()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        var job = await SeedAsync(factory, database);
        var root = $"/api/intake/extractions/{job.Id}";
        async Task<bool> ReviewAsync(ExtractionQuestionView view, ReviewStatus status)
        {
            using var response = await caller.PostAsJsonAsync($"{root}/questions/{view.Question.Id}/review",
                new ExtractionReviewRequest(job.Version, view.ItemId!.Value, (int)status, "teacher", status == ReviewStatus.Rejected ? "Already corrected" : null));
            return (await DataAsync<JsonElement>(response)).GetProperty("jobArchived").GetBoolean();
        }

        Assert.False(await ReviewAsync(job.Questions[0], ReviewStatus.Rejected));
        Assert.True(await ReviewAsync(job.Questions[1], ReviewStatus.Confirmed));
        Assert.Equal(HttpStatusCode.NotFound, (await caller.GetAsync(root)).StatusCode);
        await using var check = database.CreateContext();
        Assert.Equal(2, await check.MistakeItems.CountAsync());
        Assert.Equal((int)ReviewStatus.Rejected, (await check.MistakeItems.SingleAsync(i => i.Id == job.Questions[0].ItemId)).ReviewStatus);
    }

    [Fact]
    public async Task RemoveMistakeRoute_ReturnsTheReceipt_AndALaterConfirmationFindsNoQuestion()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        var job = await SeedAsync(factory, database);
        var (target, other) = (job.Questions[0], job.Questions[1]);
        var root = $"/api/intake/extractions/{job.Id}/questions/{target.Question.Id}";
        var request = new ExtractionMistakeRemovalRequest(job.Version, target.ItemId!.Value, (int)ReviewStatus.PendingReview);
        async Task<(HttpStatusCode, string?)> Fail(HttpResponseMessage response)
        {
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.False(body.GetProperty("success").GetBoolean());
            return (response.StatusCode, body.GetProperty("errorCode").GetString());
        }

        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"),
            await Fail(await caller.PostAsJsonAsync(root + "/remove-mistake", request with { ExpectedReviewStatus = 2 })));
        Assert.Equal((HttpStatusCode.Conflict, "item_binding_conflict"),
            await Fail(await caller.PostAsJsonAsync(root + "/remove-mistake", request with { ItemId = other.ItemId!.Value })));
        using var removed = await caller.PostAsJsonAsync(root + "/remove-mistake", request);
        var receipt = JsonDocument.Parse(await removed.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.True(receipt.GetProperty("success").GetBoolean());
        var data = receipt.GetProperty("data");
        Assert.Equal(new[] { "jobId", "studentId", "questionId", "itemId", "version", "cleanupComplete", "jobDeleted", "jobArchived" },
            data.EnumerateObject().Select(p => p.Name));
        Assert.Equal((job.Id, job.StudentId, target.Question.Id, target.ItemId.Value, job.Version + 1, true),
            (data.GetProperty("jobId").GetGuid(), data.GetProperty("studentId").GetString(), data.GetProperty("questionId").GetGuid(),
                data.GetProperty("itemId").GetGuid(), data.GetProperty("version").GetInt32(), data.GetProperty("cleanupComplete").GetBoolean()));

        Assert.Equal((HttpStatusCode.NotFound, "question_not_found"), await Fail(await caller.PostAsJsonAsync(root + "/review",
            new ExtractionReviewRequest(job.Version + 1, target.ItemId.Value, (int)ReviewStatus.Confirmed, "teacher", null))));
        var read = await DataAsync<ExtractionJobView>(await caller.GetAsync($"/api/intake/extractions/{job.Id}"));
        Assert.Equal(job.Version + 1, read.Version);
        Assert.Equal(QuestionState([other]), QuestionState(read.Questions));
    }

    [Fact]
    public async Task CorrectQuestionCollectedOnRequest_IsListedAndConfirmed_ButStillCountsAsCorrect()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        var job = await SeedAsync(factory, database);
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        var access = new ExtractionAccess("http-tests", "http-tests");
        var math = job.Questions[0];
        var root = $"/api/intake/extractions/{job.Id}";
        var correct = math.Question with { Outcome = "correct", StudentAnswer = "2", Evidence = "Visible answer 2 matches" };

        var collected = await database.AdoptQuestionAsync(service, access, job.Id, math.Question.Id,
            new(Guid.NewGuid(), job.Version, "Seed collected question", correct with { IncludedByRequest = true }));

        Assert.Equal(math.ItemId, collected.Question!.ItemId);
        var raw = JsonDocument.Parse(await (await caller.GetAsync(root)).Content.ReadAsStringAsync()).RootElement.GetProperty("data");
        Assert.True(raw.GetProperty("questions")[0].GetProperty("question").GetProperty("includedByRequest").GetBoolean());
        Assert.False(raw.GetProperty("questions")[1].GetProperty("question").TryGetProperty("includedByRequest", out _));
        var summary = await DataAsync<JsonElement>(await caller.GetAsync(root + "/summary"));
        var group = summary.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("summary").GetProperty("subject").GetInt32() == 2);
        Assert.Equal((1, 0), (group.GetProperty("summary").GetProperty("total").GetInt32(), group.GetProperty("summary").GetProperty("incorrect").GetInt32()));
        var listed = Assert.Single(group.GetProperty("mistakes").EnumerateArray());
        Assert.True(listed.GetProperty("includedByRequest").GetBoolean());
        Assert.Single(listed.GetProperty("images").EnumerateArray());
        var other = summary.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("summary").GetProperty("subject").GetInt32() == 3);
        Assert.False(Assert.Single(other.GetProperty("mistakes").EnumerateArray()).TryGetProperty("includedByRequest", out _));

        using var confirmed = await caller.PostAsJsonAsync(root + $"/questions/{math.Question.Id}/review",
            new ExtractionReviewRequest(collected.Version, math.ItemId!.Value, (int)ReviewStatus.Confirmed, "teacher", null));
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        await using var context = database.CreateContext();
        Assert.Equal((int)ReviewStatus.Confirmed, (await context.MistakeItems.SingleAsync(i => i.Id == math.ItemId)).ReviewStatus);
    }

    [Fact]
    public async Task ReanalyzeRoute_ReturnsTheReceiptAndRetainsOtherSubjects()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        var job = await SeedAsync(factory, database);
        var route = $"/api/intake/extractions/{job.Id}/reanalyze";
        var request = new ExtractionReanalysisRequest(Guid.NewGuid(), job.Version,
            "第二页没有新题，" + ExtractionHostFixture.ControlledAnalysis.NothingToChange, [2]);
        async Task<(HttpStatusCode, string?)> Fail(HttpResponseMessage response)
        {
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.False(body.GetProperty("success").GetBoolean());
            return (response.StatusCode, body.GetProperty("errorCode").GetString());
        }

        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"),
            await Fail(await caller.PostAsJsonAsync(route, request with { AllowedSubjects = [] })));
        Assert.Equal((HttpStatusCode.Conflict, "version_conflict"),
            await Fail(await caller.PostAsJsonAsync(route, request with { ExpectedVersion = job.Version + 1 })));
        using var unchanged = await caller.PostAsJsonAsync(route, request);
        var receipt = JsonDocument.Parse(await unchanged.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
        Assert.True(receipt.GetProperty("success").GetBoolean());
        var data = receipt.GetProperty("data");
        Assert.Equal(new[] { "jobId", "studentId", "requestKey", "version" }, data.EnumerateObject().Select(p => p.Name));
        Assert.Equal((job.Id, job.StudentId, request.RequestKey, job.Version),
            (data.GetProperty("jobId").GetGuid(), data.GetProperty("studentId").GetString(), data.GetProperty("requestKey").GetGuid(),
                data.GetProperty("version").GetInt32()));
        var read = await DataAsync<ExtractionJobView>(await caller.GetAsync($"/api/intake/extractions/{job.Id}"));
        Assert.Equal(job.Version, read.Version);
        Assert.Equal(QuestionState(job.Questions), QuestionState(read.Questions));
    }

    [Fact]
    public async Task ReanalysisAdmissionRouteReturns202AndListTracksTheOriginalUpload()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        var job = await SeedAsync(factory, database);
        var route = $"/api/intake/extractions/{job.Id}/reanalysis-requests";
        var request = new ExtractionReanalysisRequest(Guid.NewGuid(), job.Version, ExtractionHostFixture.ControlledAnalysis.NothingToChange, [2]);
        using var invalid = await caller.PostAsJsonAsync(route, request with { Instruction = new string('a', 2001) });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var accepted = await caller.PostAsJsonAsync(route, request);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var receipt = await DataAsync<ExtractionReanalysisAdmission>(accepted);
        Assert.Equal(new(job.Id, job.StudentId, request.RequestKey, "Queued"), receipt);
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ExtractionService>().RunQueuedReanalysisAsync(default);
        var list = await DataAsync<List<ExtractionJobView>>(await caller.GetAsync($"/api/intake/extractions?studentId={job.StudentId}"));
        var row = Assert.Single(list);
        Assert.Equal((job.Id, job.Version, "Succeeded"), (row.Id, row.Version, row.ReanalysisStatus));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedAdjustmentLocksSiblingActionsUntilWorkerFinishes(bool succeed)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = Caller(factory);
        var job = await SeedAsync(factory, database);
        var target = job.Questions[0];
        var other = job.Questions[1];
        var root = $"/api/intake/extractions/{job.Id}";
        var route = $"{root}/questions/{target.Question.Id}/adjustment-requests";
        var request = new ExtractionAdjustmentRequest(Guid.NewGuid(), job.Version, target.ItemId!.Value, succeed ? ExtractionHostFixture.ControlledAnalysis.AdjustAnswer : "Invalid model output");
        using var accepted = await caller.PostAsJsonAsync(route, request);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var admission = await DataAsync<ExtractionAdjustmentAdmission>(accepted);
        Assert.Equal(new(job.Id, job.StudentId, target.Question.Id, target.ItemId.Value, request.RequestKey, "Queued"), admission);
        Assert.Equal(admission, await DataAsync<ExtractionAdjustmentAdmission>(await caller.PostAsJsonAsync(route, request)));

        var sibling = $"{root}/questions/{other.Question.Id}";
        var review = new ExtractionReviewRequest(job.Version, other.ItemId!.Value, (int)ReviewStatus.Confirmed, "teacher", null);
        foreach (var denied in new[]
        {
            await caller.PostAsJsonAsync(sibling + "/review", review),
            await caller.PostAsJsonAsync(sibling + "/remove-mistake", new ExtractionMistakeRemovalRequest(job.Version, other.ItemId.Value, 1)),
            await caller.PostAsJsonAsync(sibling + "/adjustment-requests", request with { RequestKey = Guid.NewGuid(), ItemId = other.ItemId.Value }),
            await caller.PostAsJsonAsync(root + "/reanalysis-requests", new ExtractionReanalysisRequest(Guid.NewGuid(), job.Version, "Review both pages.", [2, 3]))
        })
        {
            Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
            Assert.Contains("processing_in_progress", await denied.Content.ReadAsStringAsync());
        }
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ExtractionService>().RunQueuedReanalysisAsync(default);
        var latest = await DataAsync<ExtractionJobView>(await caller.GetAsync(root));
        Assert.Equal("question", latest.ReanalysisScope);
        Assert.Equal(succeed ? "Succeeded" : "Failed", latest.ReanalysisStatus);
        Assert.Equal(succeed ? job.Version + 1 : job.Version, latest.Version);
        Assert.Equal(other.Question.Statement, latest.Questions[1].Question.Statement);
        Assert.Equal(HttpStatusCode.OK, (await caller.PostAsJsonAsync(sibling + "/review", review with { ExpectedVersion = latest.Version })).StatusCode);
    }

    private static HttpClient Caller(ExtractionHostFixture factory)
    {
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        return client;
    }

    private static async Task<ExtractionJobView> SeedAsync(ExtractionHostFixture factory, PostgresTestDatabase database)
    {
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        var access = new ExtractionAccess("http-tests", "http-tests");
        var queued = await service.SubmitAsync(access, new("student-partial", 4, "mixed-subjects",
            [new() { ContentType = "image/png", Content = ExtractionTestImages.Png() }]));
        await service.RunQueuedAsync(default);
        var job = await service.GetAsync(access, queued.Id);
        return await database.AdoptWorksheetAsync(service, access, job.Id, new(Guid.NewGuid(), job.Version, "Add another subject",
            [job.Questions[0].Question, job.Questions[0].Question with { Id = Guid.NewGuid(), Subject = 3, Statement = "Private other-subject question" }]));
    }

    private static async Task<T> DataAsync<T>(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("data").Deserialize<T>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
}
