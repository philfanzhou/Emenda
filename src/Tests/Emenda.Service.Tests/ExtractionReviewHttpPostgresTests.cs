using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.Extensions.DependencyInjection;

namespace Emenda.Service.Tests;

public sealed class ExtractionReviewHttpPostgresTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ReviewOfInspectedVersionCannotConfirmRevisedContentOrRepeatTerminalTransition(int reviewStatus)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = factory.CreateClient();
        caller.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        using var upload = Upload("versioned-review", [ExtractionTestImages.Png()]);
        var job = await Data<ExtractionJobView>(await caller.PostAsync("/api/intake/extractions", upload));
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ExtractionService>().RunQueuedAsync(default);
        var initial = await Data<ExtractionJobView>(await caller.GetAsync($"/api/intake/extractions/{job.Id}"));
        var question = initial.Questions.Single();
        var request = new ExtractionReviewRequest(initial.Version, question.ItemId!.Value, reviewStatus, "teacher",
            reviewStatus == 3 ? "Retained rejection reason" : null);
        var route = $"/api/intake/extractions/{job.Id}/questions/{question.Question.Id}/review";
        using var admin = factory.CreateClient(new() { AllowAutoRedirect = false });
        var session = await factory.SeedSessionAsync(admin);
        await factory.AddCsrfAsync(admin, session);
        var current = await Data<ExtractionQuestionRevisionView>(await admin.PostAsJsonAsync(
            $"/admin/api/extractions/{job.Id}/questions/{question.Question.Id}/adjust",
            new ExtractionAdjustmentRequest(Guid.NewGuid(), initial.Version, question.ItemId.Value, ExtractionHostFixture.ControlledAnalysis.AdjustAnswer)));

        using var stale = await caller.PostAsJsonAsync(route, request);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var json = JsonDocument.Parse(await stale.Content.ReadAsStringAsync()))
            Assert.Equal("version_conflict", json.RootElement.GetProperty("errorCode").GetString());
        // The unversioned per-item review route is retired (mistake-http-v12).
        using var legacy = await caller.PostAsJsonAsync($"/api/mistakes/{question.ItemId}/review",
            new { reviewStatus, reviewerId = "teacher", rootCause = "Unversioned decision", returnReason = request.ReturnReason });
        Assert.Equal(HttpStatusCode.NotFound, legacy.StatusCode);
        using var invalidReviewer = await caller.PostAsJsonAsync(route,
            request with { ExpectedVersion = current.Version, ReviewerId = new string('r', 37) });
        Assert.Equal(HttpStatusCode.BadRequest, invalidReviewer.StatusCode);
        const string savedCause = "Missed the second condition";
        await using (var db = database.CreateContext())
        {
            var stored = await db.MistakeItems.SingleAsync(i => i.Id == question.ItemId);
            stored.RootCause = savedCause;
            await db.SaveChangesAsync();
        }
        var pending = await Data<JsonElement>(await caller.GetAsync($"/api/mistakes/{question.ItemId}"));
        Assert.Equal(1, pending.GetProperty("reviewStatus").GetInt32());
        // Older clients could send a stale cause. A review never takes ownership of it.
        using var confirmed = reviewStatus == 2
            ? await caller.PostAsJsonAsync(route, request with { ExpectedVersion = current.Version })
            : await caller.PostAsJsonAsync(route, new { expectedVersion = current.Version, request.ItemId,
                request.ReviewStatus, request.ReviewerId, rootCause = "Stale client value", request.ReturnReason });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var receipt = await Data<JsonElement>(confirmed);
        Assert.False(receipt.GetProperty("jobDeleted").GetBoolean());
        Assert.Equal(reviewStatus == 2, receipt.GetProperty("jobArchived").GetBoolean());
        Assert.True(receipt.GetProperty("success").GetBoolean());
        Assert.Equal("", receipt.GetProperty("errorMessage").GetString());
        Assert.Empty(receipt.GetProperty("removedImagePaths").EnumerateArray());
        var item = await Data<JsonElement>(await caller.GetAsync($"/api/mistakes/{question.ItemId}"));
        Assert.Equal(reviewStatus, item.GetProperty("reviewStatus").GetInt32());
        Assert.Equal("teacher", item.GetProperty("reviewerId").GetString());
        Assert.Equal(savedCause, item.GetProperty("rootCause").GetString());
        if (reviewStatus == 3)
        {
            var visible = await Data<ExtractionJobView>(await caller.GetAsync($"/api/intake/extractions/{job.Id}"));
            Assert.Equal("Succeeded", visible.Status);
            // The rejection reason is kept in the item's process log.
            await using var logs = database.CreateContext();
            Assert.Contains(await logs.ProcessLogs.IgnoreQueryFilters().Where(log => log.MistakeItemId == question.ItemId)
                .Select(log => log.Details).ToListAsync(), details => details != null && details.Contains("Retained rejection reason"));
        }
        using var repeated = await caller.PostAsJsonAsync(route,
            request with { ExpectedVersion = current.Version, ReviewStatus = 3, ReturnReason = "Cannot reject a completed review" });
        Assert.Equal(reviewStatus == 2 ? HttpStatusCode.NotFound : HttpStatusCode.Conflict, repeated.StatusCode);
    }

    [Theory]
    [InlineData(30, HttpStatusCode.Accepted)]
    [InlineData(31, HttpStatusCode.BadRequest)]
    public async Task FullExamPreservesPageOrderThroughRecognitionReviewAndReplay(int count, HttpStatusCode expected)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = factory.CreateClient();
        caller.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var pages = Enumerable.Range(0, count).Select(index =>
        {
            byte[] pixels = [.. "P6\n2 1\n255\n"u8.ToArray(), (byte)index, 0, 0, 0, 0, 255];
            using var page = new ImageMagick.MagickImage(pixels);
            return page.ToByteArray(ImageMagick.MagickFormat.Png);
        }).ToArray();
        using var upload = Upload("image-count", pages);
        using var response = await caller.PostAsync("/api/intake/extractions", upload);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.Accepted)
        {
            var job = await Data<ExtractionJobView>(response);
            Assert.Equal(pages.Select(page => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(page))),
                job.Sources.Select(s => s.Sha256));
            using (var scope = factory.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<ExtractionService>().RunQueuedAsync(default);
            var result = await Data<ExtractionJobView>(await caller.GetAsync($"/api/intake/extractions/{job.Id}"));
            Assert.Equal("Succeeded", result.Status);
            var question = Assert.Single(result.Questions);
            Assert.Equal(job.Sources.Select(s => s.Id), question.Question.Regions.Select(r => r.SourceId));
            using var review = await caller.PostAsJsonAsync($"/api/intake/extractions/{job.Id}/questions/{question.Question.Id}/review",
                new ExtractionReviewRequest(result.Version, question.ItemId!.Value, 2, "teacher", null));
            Assert.Equal(HttpStatusCode.OK, review.StatusCode);
            using var retry = Upload("image-count", pages);
            using var replay = await caller.PostAsync("/api/intake/extractions", retry);
            Assert.Equal(HttpStatusCode.Gone, replay.StatusCode);
            Assert.Empty(await Data<List<ExtractionJobView>>(await caller.GetAsync("/api/intake/extractions")));
            using var cleanup = factory.Services.CreateScope();
            await cleanup.ServiceProvider.GetRequiredService<ExtractionService>().RunCleanupAsync();
            var files = cleanup.ServiceProvider.GetRequiredService<Emenda.Common.Oss.IOssService>();
            foreach (var source in result.Sources) Assert.True(await files.ObjectExistsAsync(source.Path));
            using var crop = await caller.GetAsync($"/api/mistakes/{question.ItemId}/images/0");
            Assert.Equal(HttpStatusCode.OK, crop.StatusCode);
        }
        else
            Assert.Empty(await Data<List<ExtractionJobView>>(await caller.GetAsync("/api/intake/extractions")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task OneQuestionStoresOnePictureThatReviewArchiveAndDeletionKeep(int count)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = factory.CreateClient();
        caller.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var pages = Enumerable.Range(0, count).Select(i =>
        {
            using var image = new ImageMagick.MagickImage(i switch { 0 => ImageMagick.MagickColors.Red, 1 => ImageMagick.MagickColors.Blue, _ => ImageMagick.MagickColors.Green }, 80, 30);
            return image.ToByteArray(ImageMagick.MagickFormat.Png);
        }).ToArray();
        using var upload = Upload("primary-image", pages);
        var job = await Data<ExtractionJobView>(await caller.PostAsync("/api/intake/extractions", upload));
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ExtractionService>().RunQueuedAsync(default);
        var oss = scope.ServiceProvider.GetRequiredService<Emenda.Common.Oss.IOssService>();

        var taskPath = $"/api/intake/extractions/{job.Id}";
        var ready = await Data<ExtractionJobView>(await caller.GetAsync(taskPath));
        Assert.Equal("Succeeded", ready.Status);
        var question = Assert.Single(ready.Questions);
        Assert.Equal(count, question.Question.Regions.Count);
        Assert.Empty(question.Images);
        var picture = Assert.IsType<ExtractionPrimaryImage>(question.PrimaryImage);
        // Regions stack top to bottom, 16px apart; one region is its own crop.
        Assert.Equal((80, count * 30 + (count - 1) * 16), (picture.Width, picture.Height));
        var itemId = question.ItemId!.Value;
        var itemPath = $"/api/mistakes/{itemId}";
        Assert.Equal($"{itemPath}/images/0", picture.Links!.OriginalUrl);
        var before = await caller.GetByteArrayAsync($"{itemPath}/images/0");
        Assert.Equal(picture.Sha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(before)));
        var taskImage = $"{taskPath}/questions/{question.Question.Id}/images/{ready.Version}";
        Assert.Equal(before, await caller.GetByteArrayAsync($"{taskImage}/0"));
        Assert.Equal(HttpStatusCode.NotFound, (await caller.GetAsync($"{taskImage}/1")).StatusCode);

        // The only stored question image is the picture itself (and its display variants), never a per-region crop.
        var versionPrefix = $"mistakes/extractions/{job.Id:N}/versions/";
        var stored = (await oss.ListExtractionObjectsAsync(job.Id)).Select(o => o.ObjectPath)
            .Where(p => p.StartsWith(versionPrefix, StringComparison.Ordinal)).ToList();
        var allowed = Emenda.Common.Oss.ImageVariants.Sizes.Select(s => Emenda.Common.Oss.ImageVariants.PathFor(picture.Path, s.Size))
            .Append(picture.Path).ToHashSet();
        Assert.Contains(picture.Path, stored);
        Assert.All(stored, path => Assert.Contains(path, allowed));

        var summary = await Data<JsonElement>(await caller.GetAsync(taskPath + "/summary"));
        var group = Assert.Single(summary.GetProperty("groups").EnumerateArray());
        var mistake = Assert.Single(group.GetProperty("mistakes").EnumerateArray());
        Assert.Single(mistake.GetProperty("images").EnumerateArray());
        var item = await Data<JsonElement>(await caller.GetAsync(itemPath));
        Assert.Single(item.GetProperty("content").GetProperty("images").EnumerateArray());

        var review = await Data<JsonElement>(await caller.PostAsJsonAsync(
            $"{taskPath}/questions/{question.Question.Id}/review", new ExtractionReviewRequest(ready.Version, itemId, 2, "teacher", null)));
        Assert.True(review.GetProperty("jobArchived").GetBoolean());
        await scope.ServiceProvider.GetRequiredService<ExtractionService>().RunCleanupAsync();
        Assert.Equal(before, await caller.GetByteArrayAsync($"{itemPath}/images/0"));
        using var thumb = await caller.GetAsync($"{itemPath}/images/0?size=thumbnail");
        Assert.Equal(HttpStatusCode.OK, thumb.StatusCode);
        Assert.Equal("image/jpeg", thumb.Content.Headers.ContentType?.MediaType);

        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        var deletion = await service.DeleteAsync(new ExtractionAccess("admin", "teacher", true), job.Id);
        Assert.Equal(1, deletion.RetainedConfirmed);
        await service.RunCleanupAsync();
        Assert.Equal(before, await caller.GetByteArrayAsync($"{itemPath}/images/0"));
        Assert.True(await oss.ObjectExistsAsync(picture.Path));
    }

    [Theory]
    [InlineData(2, true)]   // 12016px tall: scaled to fit at about two thirds, still legible
    [InlineData(3, false)]  // 18032px tall: would need about 0.45, below the legible floor
    public async Task TallQuestionIsScaledToFitOrFlaggedWithoutStoringSeveralPictures(int count, bool published)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = factory.CreateClient();
        caller.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var pages = Enumerable.Range(0, count).Select(i =>
        {
            // Distinct pages: identical bytes would be one source.
            using var image = new ImageMagick.MagickImage(i switch { 0 => ImageMagick.MagickColors.Red, 1 => ImageMagick.MagickColors.Blue, _ => ImageMagick.MagickColors.Green }, 40, 6000);
            return image.ToByteArray(ImageMagick.MagickFormat.Png);
        }).ToArray();
        using var upload = Upload("tall-question", pages);
        var job = await Data<ExtractionJobView>(await caller.PostAsync("/api/intake/extractions", upload));
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ExtractionService>().RunQueuedAsync(default);

        var result = await Data<ExtractionJobView>(await caller.GetAsync($"/api/intake/extractions/{job.Id}"));
        var stored = (await scope.ServiceProvider.GetRequiredService<Emenda.Common.Oss.IOssService>().ListExtractionObjectsAsync(job.Id))
            .Select(o => o.ObjectPath).Where(p => p.Contains("/versions/", StringComparison.Ordinal) && p.EndsWith(".png", StringComparison.Ordinal)).ToList();
        if (published)
        {
            Assert.Equal("Succeeded", result.Status);
            var question = Assert.Single(result.Questions);
            Assert.Empty(question.Images);
            var picture = Assert.IsType<ExtractionPrimaryImage>(question.PrimaryImage);
            Assert.InRange(picture.Height, 8000, 8192);
            Assert.Equal(27, picture.Width);
            Assert.Equal([picture.Path], stored);
        }
        else
        {
            // The worksheet still publishes; the question is flagged instead of becoming a gallery or failing the task.
            Assert.Equal("Succeeded", result.Status);
            var question = Assert.Single(result.Questions);
            Assert.Equal("question_image_too_large", question.ImageError);
            Assert.False(question.HasImage());
            Assert.Null(question.ItemId);
            Assert.Empty(stored);
            var flaggedSummary = await Data<JsonElement>(await caller.GetAsync($"/api/intake/extractions/{job.Id}/summary"));
            Assert.All(flaggedSummary.GetProperty("groups").EnumerateArray(),
                group => Assert.Empty(group.GetProperty("mistakes").EnumerateArray()));

            // Recropping it to parts that fit draws its picture and makes it a pending mistake.
            var admin = new ExtractionAccess("admin", "teacher", true);
            var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
            var recropped = await database.AdoptQuestionAsync(service, admin, job.Id, question.Question.Id, new(Guid.NewGuid(),
                result.Version, "只保留前两页", question.Question with { Regions = question.Question.Regions.Take(2).ToList() }));
            var fixedQuestion = Assert.IsType<ExtractionQuestionView>(recropped.Question);
            Assert.Null(fixedQuestion.ImageError);
            Assert.InRange(fixedQuestion.Picture().Height, 8000, 8192);
            Assert.NotNull(fixedQuestion.ItemId);

            // Correcting that question back to parts that cannot be drawn is refused, and nothing is published.
            var refused = await Assert.ThrowsAsync<ExtractionException>(() => database.AdoptQuestionAsync(service, admin, job.Id,
                question.Question.Id, new(Guid.NewGuid(), recropped.Version, "三页都要", question.Question)));
            Assert.Equal((422, "question_image_too_large"), (refused.Status, refused.Code));
            Assert.Equal(recropped.Version, (await service.GetAsync(admin, job.Id)).Version);

            // A whole-worksheet regrouping that would leave that mistake without its picture is refused as well.
            var regrouped = await Assert.ThrowsAsync<ExtractionException>(() => database.AdoptWorksheetAsync(service, admin, job.Id,
                new(Guid.NewGuid(), recropped.Version, "重新分组", [question.Question])));
            Assert.Equal((422, "question_image_too_large"), (regrouped.Status, regrouped.Code));
            var kept = Assert.Single((await service.GetAsync(admin, job.Id)).Questions);
            Assert.Equal(fixedQuestion.Picture(), kept.Picture());
            Assert.Equal(fixedQuestion.ItemId, kept.ItemId);
        }
    }

    [Fact]
    public async Task TaskWithAFlaggedQuestionIsNotArchivedWhenTheOtherMistakesAreReviewed()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection, analyzer: new FirstPageAloneAnalysis());
        using var caller = factory.CreateClient();
        caller.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var colors = new[] { ImageMagick.MagickColors.Red, ImageMagick.MagickColors.Blue, ImageMagick.MagickColors.Green, ImageMagick.MagickColors.Yellow };
        var pages = colors.Select(color =>
        {
            using var image = new ImageMagick.MagickImage(color, 40, 6000);
            return image.ToByteArray(ImageMagick.MagickFormat.Png);
        }).ToArray();
        using var upload = Upload("flagged-archive", pages);
        var job = await Data<ExtractionJobView>(await caller.PostAsync("/api/intake/extractions", upload));
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ExtractionService>().RunQueuedAsync(default);

        var taskPath = $"/api/intake/extractions/{job.Id}";
        var ready = await Data<ExtractionJobView>(await caller.GetAsync(taskPath));
        Assert.Equal("Succeeded", ready.Status);
        var drawn = Assert.Single(ready.Questions, q => q.ImageError is null);
        var flagged = Assert.Single(ready.Questions, q => q.ImageError is not null);
        Assert.Null(flagged.ItemId);
        var review = await Data<JsonElement>(await caller.PostAsJsonAsync($"{taskPath}/questions/{drawn.Question.Id}/review",
            new ExtractionReviewRequest(ready.Version, drawn.ItemId!.Value, 2, "teacher", null)));
        Assert.False(review.GetProperty("jobArchived").GetBoolean());
        Assert.Equal("Succeeded", (await Data<ExtractionJobView>(await caller.GetAsync(taskPath))).Status);
    }

    // The first page is one question; the remaining three pages are one question too tall to draw legibly.
    private sealed class FirstPageAloneAnalysis : IQuestionAnalysisClient
    {
        public Task<QuestionAnalysisResult> AnalyzeAsync(QuestionAnalysisRequest request, CancellationToken ct = default) =>
            Task.FromResult(new QuestionAnalysisResult("controlled-test-model", [
                Question("1 + 1 = ?", request.Images.Take(1)), Question("2 + 2 = ?", request.Images.Skip(1))]));

        private static ExtractionQuestionDraft Question(string statement, IEnumerable<QuestionAnalysisImage> pages) => new()
        {
            Subject = 2, Statement = statement, StudentAnswer = "3", ReferenceAnswer = "2", Explanation = "Add",
            Evidence = "Actual attempt differs", Outcome = "incorrect",
            Regions = pages.Select(i => new ExtractionRegion(i.SourceId, 0, 0, 1, 1)).ToList()
        };
    }

    private static MultipartFormDataContent Upload(string key, byte[][] pages)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent("student-review"), "studentId");
        form.Add(new StringContent("4"), "grade");
        form.Add(new StringContent(key), "sourceKey");
        for (var index = 0; index < pages.Length; index++)
        {
            var image = new ByteArrayContent(pages[index]);
            image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(image, "images", $"page-{index}.png");
        }
        return form;
    }

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("data").Deserialize<T>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
}
