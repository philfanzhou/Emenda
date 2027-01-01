using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Emenda.TestFixtures;
using Microsoft.Extensions.DependencyInjection;

namespace Emenda.Service.Tests;

public sealed class ExtractionReviewHttpPostgresTests
{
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
            using var retry = Upload("image-count", pages);
            using var replay = await caller.PostAsync("/api/intake/extractions", retry);
            replay.EnsureSuccessStatusCode();
            Assert.Single(await Data<List<ExtractionJobView>>(await caller.GetAsync("/api/intake/extractions")));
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectExtractionAuditUsesTheSavedPictureWithoutAMarkingParent(bool dispute)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        const string key = "direct-extraction-material-review-fixture";
        using var factory = new ExtractionHostFixture(database.Connection);
        using var app = factory.WithWebHostBuilder(b => b.UseSetting("MaterialReview:Key", key));
        using var caller = app.CreateClient();
        caller.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var student = Guid.NewGuid();
        var grant = Guid.NewGuid();
        var actor = Guid.NewGuid();
        using var image = RasterFixture.Solid(ImageMagick.MagickColors.Red, 80, 30);
        using var upload = Upload("direct-audit", [image.ToByteArray(ImageMagick.MagickFormat.Png)], student.ToString());
        var job = await Data<ExtractionJobView>(await caller.PostAsync("/api/intake/extractions", upload));
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ExtractionService>().RunQueuedAsync(default);
        var ready = await Data<ExtractionJobView>(await caller.GetAsync($"/api/intake/extractions/{job.Id}"));
        var question = Assert.Single(ready.Questions);
        var id = question.ItemId!.Value;
        var imageBytes = await caller.GetByteArrayAsync($"/api/mistakes/{id}/images/0");
        caller.DefaultRequestHeaders.Add("X-Material-Review", key);
        async Task<JsonElement> Audit(string operation, object work)
        {
            using var result = await caller.PostAsJsonAsync("/api/repractice/review/" + operation,
                new { student, grant, actor, id, kind = "mistake", subjects = Enumerable.Range(1, 9).ToArray(), work });
            var json = await result.Content.ReadAsStringAsync();
            Assert.True(result.IsSuccessStatusCode, $"{result.StatusCode}: {json}");
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
        var task = Assert.Single((await Audit("tasks", new { })).GetProperty("tasks").EnumerateArray());
        var taskId = task.GetProperty("taskId").GetGuid();
        var lease = (await Audit("claim", new { taskId })).GetProperty("data").GetProperty("lease").GetGuid();
        var evidence = await Audit("feedback-context", new { taskId, lease });
        Assert.Equal(imageBytes, Assert.Single(evidence.GetProperty("images").EnumerateArray()).GetBytesFromBase64());
        var data = evidence.GetProperty("data");
        Assert.Equal(question.Question.Id, data.GetProperty("target").GetProperty("question").GetGuid());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("context").GetProperty("marking").ValueKind);
        if (dispute)
        {
            var uncertain = await Audit("resolve", new { taskId, lease, decision = "insufficient_evidence",
                reason = "Unclear evidence" });
            Assert.Equal("waiting_evidence", uncertain.GetProperty("data").GetProperty("state").GetString());
            var issue = (await Audit("feedback", new { category = "misjudged", note = "Check extraction" }))
                .GetProperty("data").GetProperty("taskId").GetGuid();
            var holder = (await Audit("claim", new { taskId = issue })).GetProperty("data").GetProperty("lease").GetGuid();
            var rejection = new { taskId = issue, lease = holder, decision = "reject", reason = "Incorrect extraction" };
            Assert.Equal("completed", (await Audit("resolve", rejection)).GetProperty("data").GetProperty("state").GetString());
            Assert.Empty((await Audit("tasks", new { })).GetProperty("tasks").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await caller.GetAsync($"/api/mistakes/{id}/images/0")).StatusCode);
            await using var db = database.CreateContext();
            Assert.Equal("rejected", await db.Database.SqlQuery<string>($"""
                SELECT result->>'outcome' AS "Value" FROM review_task WHERE id={taskId} AND lease IS NULL
                """).SingleAsync());
            return;
        }
        var proof = new { taskId, lease, decision = "confirmed", reason = "Picture verified", body = "fixture",
            fragment = data.GetProperty("version").GetString(), revision = ready.Version };
        for (var attempt = 0; attempt < 2; attempt++)
            Assert.Equal("passed", (await Audit("resolve", proof)).GetProperty("data").GetProperty("outcome").GetString());
        Assert.Empty((await Audit("tasks", new { })).GetProperty("tasks").EnumerateArray());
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
            using var image = RasterFixture.Solid(i switch { 0 => ImageMagick.MagickColors.Red, 1 => ImageMagick.MagickColors.Blue, _ => ImageMagick.MagickColors.Green }, 80, 30);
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
        await using (var db = database.CreateContext())
            Assert.Equal(0, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM review_task WHERE source_id={itemId}
                """).SingleAsync());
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

        Assert.False(item.TryGetProperty("reviewStatus", out _));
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
    [InlineData(3, false)]  // 18032px tall: about 0.45, below the legible floor, so it is drawn with a warning
    public async Task TallQuestionIsScaledToFitAndWarnsBelowHalfWithoutStoringSeveralPictures(int count, bool published)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = factory.CreateClient();
        caller.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var pages = Enumerable.Range(0, count).Select(i =>
        {
            // Distinct pages: identical bytes would be one source.
            using var image = RasterFixture.Solid(i switch { 0 => ImageMagick.MagickColors.Red, 1 => ImageMagick.MagickColors.Blue, _ => ImageMagick.MagickColors.Green }, 40, 6000);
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
            // Still one picture and one mistake, never a gallery or a failed task; the reduction is surfaced.
            Assert.Equal("Succeeded", result.Status);
            var question = Assert.Single(result.Questions);
            var picture = question.Picture();
            Assert.Equal("question_image_reduced", question.ImageWarning);
            Assert.InRange(picture.Height, 8000, 8192);
            Assert.NotNull(question.ItemId);
            Assert.Equal([picture.Path], stored);
            var summary = await Data<JsonElement>(await caller.GetAsync($"/api/intake/extractions/{job.Id}/summary"));
            var mistake = Assert.Single(Assert.Single(summary.GetProperty("groups").EnumerateArray()).GetProperty("mistakes").EnumerateArray());
            Assert.Equal(question.ItemId.ToString(), mistake.GetProperty("itemId").GetString());

            // Recropping it to parts that fit redraws a legible picture on the same pending mistake.
            var admin = new ExtractionAccess("admin", "teacher", true);
            var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
            var recropped = await database.AdoptQuestionAsync(service, admin, job.Id, question.Question.Id, new(Guid.NewGuid(),
                result.Version, "只保留前两页", question.Question with { Regions = question.Question.Regions.Take(2).ToList() }));
            var fixedQuestion = Assert.IsType<ExtractionQuestionView>(recropped.Question);
            Assert.Null(fixedQuestion.ImageWarning);
            Assert.NotEqual(picture.Path, fixedQuestion.Picture().Path);
            Assert.Equal(question.ItemId, fixedQuestion.ItemId);
        }
    }

    [Fact]
    public async Task PageWhoseRecordedSizeIsWrongIsDrawnFromItsDecodedSize_WithoutFailingARevision()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = factory.CreateClient();
        caller.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var pages = new[] { ImageMagick.MagickColors.Red, ImageMagick.MagickColors.Blue }.Select(color =>
        {
            using var image = RasterFixture.Solid(color, 80, 30);
            return image.ToByteArray(ImageMagick.MagickFormat.Png);
        }).ToArray();
        using var upload = Upload("wrong-page-size", pages);
        var job = await Data<ExtractionJobView>(await caller.PostAsync("/api/intake/extractions", upload));
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        await service.RunQueuedAsync(default);
        var admin = new ExtractionAccess("admin", "teacher", true);
        var ready = await service.GetAsync(admin, job.Id);
        var question = Assert.Single(ready.Questions);
        await using (var context = database.CreateContext())
        {
            // First analysis cross-checks page sizes; a record that drifts afterwards claims twice the real size.
            var row = await context.ExtractionJobs.SingleAsync(j => j.Id == job.Id);
            var sources = JsonSerializer.Deserialize<List<ExtractionSource>>(row.SourcesJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            sources[0] = sources[0] with { Width = 160, Height = 60 };
            row.SourcesJson = JsonSerializer.Serialize(sources, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await context.SaveChangesAsync();
        }

        var reordered = await database.AdoptQuestionAsync(service, admin, job.Id, question.Question.Id, new(Guid.NewGuid(),
            ready.Version, "调换顺序", question.Question with { Regions = question.Question.Regions.AsEnumerable().Reverse().ToList() }));
        var redrawn = Assert.IsType<ExtractionQuestionView>(reordered.Question);
        Assert.Equal(question.ItemId, redrawn.ItemId);
        Assert.Null(redrawn.ImageWarning);
        Assert.NotEqual(question.Picture().Path, redrawn.Picture().Path);
        // Both parts at their real size, never stretched to the recorded one.
        Assert.Equal((80, 30 + 16 + 30), (redrawn.Picture().Width, redrawn.Picture().Height));
    }

    private static MultipartFormDataContent Upload(string key, byte[][] pages, string student = "student-review")
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(student), "studentId");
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
