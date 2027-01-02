using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Emenda.Common.Oss;
using Emenda.TestFixtures;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Host.Authentication;
using Emenda.Host.Security;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Layout;
using Emenda.Service.Intake;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Emenda.Service.Tests;

public sealed class ExtractionHttpPostgresTests
{
    [Fact]
    public async Task RealHost_AuthenticatesCallersAndCsrf_AndCorrectsWithoutLeakingServiceCredentials()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = factory.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await caller.GetAsync("/api/intake/extractions")).StatusCode);
        caller.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("student-http"), "studentId");
        form.Add(new StringContent("4"), "grade");
        form.Add(new StringContent("worksheet-http"), "sourceKey");
        var originalBytes = ExtractionTestImages.Png();
        var image = new ByteArrayContent(originalBytes);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(image, "images", "page.png");
        using var uploaded = await caller.PostAsync("/api/intake/extractions", form);
        Assert.Equal(HttpStatusCode.Accepted, uploaded.StatusCode);
        var job = await Data<ExtractionJobView>(uploaded);
        Assert.Equal($"/api/intake/extractions/{job.Id}/sources/{job.Sources[0].Id}?size=small", job.Sources[0].Links?.DisplayUrl);
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ExtractionService>().RunQueuedAsync(default);
        var result = await Data<ExtractionJobView>(await caller.GetAsync($"/api/intake/extractions/{job.Id}"));
        Assert.Equal("Succeeded", result.Status);
        Assert.NotNull(result.Questions.Single().ItemId);
        var question = result.Questions.Single().Question;
        var picture = result.Questions.Single().Picture().Links!;
        Assert.Equal($"/api/mistakes/{result.Questions.Single().ItemId}/images/0", picture.OriginalUrl);
        Assert.Equal(picture.DetailUrl, picture.DisplayUrl);
        using var enlarged = await caller.GetAsync(picture.FullscreenUrl);
        Assert.Equal("image/jpeg", enlarged.Content.Headers.ContentType?.MediaType);
        using var anonymousAdmin = factory.CreateClient(new() { AllowAutoRedirect = false });
        var request = new ExtractionAdjustmentRequest(Guid.NewGuid(), result.Version, result.Questions.Single().ItemId!.Value,
            ExtractionHostFixture.ControlledAnalysis.AdjustAnswer);
        var adjust = $"/admin/api/extractions/{job.Id}/questions/{question.Id}/adjust";
        var anonymousResponse = await anonymousAdmin.GetAsync("/admin/api/extractions");
        Assert.NotEqual(HttpStatusCode.OK, anonymousResponse.StatusCode);
        using var admin = factory.CreateClient(new() { AllowAutoRedirect = false });
        var sessionKey = await factory.SeedSessionAsync(admin);
        using var session = await admin.GetAsync("/admin/auth/oidc/session");
        Assert.True(session.IsSuccessStatusCode, $"{session.StatusCode}: {await session.Content.ReadAsStringAsync()}");
        using var adminList = await admin.GetAsync("/admin/api/extractions");
        Assert.True(adminList.StatusCode == HttpStatusCode.OK, $"{adminList.StatusCode}: {await adminList.Content.ReadAsStringAsync()}");
        var listed = Assert.Single(await Data<List<ExtractionJobView>>(adminList));
        Assert.Equal($"/admin/api/extractions/{job.Id}/sources/{job.Sources[0].Id}?size=thumbnail", listed.Sources[0].Links?.DisplayUrl);
        Assert.Equal("thumbnail", listed.Questions.Single().Picture().Links?.DisplaySize);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await admin.PostAsJsonAsync(adjust, request)).StatusCode);
        await factory.AddCsrfAsync(admin, sessionKey);
        using var removedUpload = await admin.PostAsync("/admin/api/extractions", new MultipartFormDataContent());
        Assert.Equal(HttpStatusCode.MethodNotAllowed, removedUpload.StatusCode);
        foreach (var prefix in new[] { "/api/intake/extractions", "/admin/api/extractions" })
        {
            var client = prefix.StartsWith("/admin") ? admin : caller;
            foreach (var suffix in new[] { "questions", $"questions/{question.Id}" })
            {
                using var retired = await client.PutAsJsonAsync($"{prefix}/{job.Id}/{suffix}", new { questions = new[] { question } });
                Assert.Equal(HttpStatusCode.NotFound, retired.StatusCode);
            }
            using var overridden = await client.PostAsJsonAsync($"{prefix}/{job.Id}/proposals/{Guid.NewGuid()}/adopt",
                new { requestKey = Guid.NewGuid(), expectedVersion = result.Version, questions = new[] { question } });
            Assert.Equal(HttpStatusCode.BadRequest, overridden.StatusCode);
            Assert.Contains("invalid_request", await overridden.Content.ReadAsStringAsync());
        }
        var revised = await Data<ExtractionQuestionRevisionView>(await admin.PostAsJsonAsync(adjust, request));
        Assert.Equal(result.Version + 1, revised.Version);
        Assert.Equal(result.Questions.Single().ItemId, revised.Question!.ItemId);
        Assert.Equal("Rechecked answer", revised.Question.Question.Evidence);
        var reanalysis = await Data<ExtractionReanalysisView>(await admin.PostAsJsonAsync($"/admin/api/extractions/{job.Id}/reanalyze",
            new ExtractionReanalysisRequest(Guid.NewGuid(), revised.Version, "", [2])));
        Assert.Equal(revised.Version, reanalysis.Version);
        var history = await admin.GetAsync($"/admin/api/extractions/{job.Id}/versions/1");
        Assert.Equal(HttpStatusCode.Gone, history.StatusCode);
        Assert.Contains("version_retired", await history.Content.ReadAsStringAsync());
        var original = await admin.GetAsync($"/admin/api/extractions/{job.Id}/sources/{job.Sources[0].Id}");
        Assert.Equal(originalBytes, await original.Content.ReadAsByteArrayAsync());
        var query = $"?studentId={job.StudentId}&page=2&job={job.Id}";
        using var legacy = await admin.GetAsync("/admin/extractions" + query);
        Assert.Equal(HttpStatusCode.Redirect, legacy.StatusCode);
        Assert.Equal("/admin" + query, legacy.Headers.Location?.OriginalString);
        using var page = await admin.GetAsync("/admin" + query);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("上传任务详情", html);
        Assert.Contains($"const jobId = '{job.Id:D}'", html);
        Assert.DoesNotContain("id=\"taskList\"", html);
        Assert.DoesNotContain("href=\"/admin/extractions\"", html);
        Assert.DoesNotContain("type=\"file\"", html);
        Assert.DoesNotContain("uploadForm", html);
        Assert.DoesNotContain(ExtractionHostFixture.CallerKey, html);
        await using var db = database.CreateContext();
        Assert.Null((await db.MistakeItems.SingleAsync()).WithdrawnAt);
    }

    [Fact]
    public async Task RealHost_RejectsMalformedEnvelopesAndImageMismatchBeforeCreatingTask()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType,
            (await client.PostAsJsonAsync("/api/intake/extractions", new { studentId = "student" })).StatusCode);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("student"), "studentId");
        form.Add(new StringContent("3"), "grade");
        form.Add(new StringContent("wrong-image"), "sourceKey");
        var image = new ByteArrayContent([1, 2, 3]);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(image, "images", "page.png");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/intake/extractions", form)).StatusCode);
        var list = await Data<List<ExtractionJobView>>(await client.GetAsync("/api/intake/extractions"));
        Assert.Empty(list);
    }

    private sealed class SharedAnalysis(bool correctExam) : IQuestionAnalysisClient
    {
        public async Task<QuestionAnalysisResult> AnalyzeAsync(QuestionAnalysisRequest request, CancellationToken ct = default)
        {
            var result = await new ExtractionHostFixture.ControlledAnalysis().AnalyzeAsync(request, ct);
            if (request.Images.Count == 1) return result;
            var question = result.Questions.Single();
            return result with { Questions = [question with
            {
                Outcome = correctExam ? "correct" : "incorrect",
                Regions = question.Regions.Select(r => r with { X0 = .025 }).ToList()
            }] };
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SharedPageHasIndependentAnalysesAndAtMostOneMistake(bool examFirst, bool correctExam)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var signer = RSA.Create(2048);
        using var root = new ExtractionHostFixture(database.Connection, analyzer: new SharedAnalysis(correctExam));
        const string trust = "Emenda:Security:PortalStudentAssertions:0:";
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [trust + "CallerName"] = "http-tests", [trust + "Issuer"] = "https://portal.example",
                [trust + "Audience"] = "emenda-images", [trust + "PublicKeyPem"] = signer.ExportSubjectPublicKeyInfoPem()
            })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var student = Guid.NewGuid().ToString();
        var rootPath = "/api/intake/extractions/collection/" + student;
        var examId = Guid.NewGuid();
        var examPath = rootPath + "/exams/" + examId;
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? body = null, string? routeClaim = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body };
            var claims = PortalStudentAssertionTests.Claims();
            claims["sub"] = student; claims["caller"] = "http-tests";
            claims["purpose"] = "worksheet-collection:" + method.Method;
            claims["route"] = routeClaim ?? path.Split('?')[0];
            request.Headers.Add(PortalStudentAssertion.HeaderName, PortalStudentAssertionTests.Sign(signer, claims));
            return await client.SendAsync(request);
        }
        var originalBytes = ExtractionTestImages.Png();
        var page = new ByteArrayContent(originalBytes);
        page.Headers.ContentType = new("image/png");
        var receipt = await Data<JsonElement>(await Send(HttpMethod.Put, rootPath + "/worksheet-pages", page));
        var image = receipt.GetProperty("imageId").GetGuid();
        var worksheetId = Guid.NewGuid();
        var sheet = rootPath + "/worksheets/" + worksheetId;
        using var second = RasterFixture.Solid(ImageMagick.MagickColors.White, 480, 320);
        using var extra = new ByteArrayContent(second.ToByteArray(ImageMagick.MagickFormat.Png));
        extra.Headers.ContentType = new("image/png");
        var next = await Data<JsonElement>(await Send(HttpMethod.Put, rootPath + "/worksheet-pages", extra));
        var secondId = next.GetProperty("imageId").GetGuid();
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        await using var db = database.CreateContext();
        Guid? original = null;
        foreach (var path in new[] { examFirst ? examPath : sheet, examFirst ? sheet : examPath })
        {
            Guid[] pages = path == sheet ? [image] : [image, secondId];
            (await Send(HttpMethod.Put, path, JsonContent.Create(new { pages }))).EnsureSuccessStatusCode();
            var analysis = await Data<JsonElement>(await Send(HttpMethod.Post, path + "/analysis"));
            var id = analysis.GetProperty("id").GetGuid();
            (await client.PostAsync($"/api/intake/extractions/{id}/start", null)).EnsureSuccessStatusCode();
            await service.RunQueuedAsync(default);
            var job = await db.ExtractionJobs.AsNoTracking().SingleAsync(j => j.Id == id);
            Assert.Equal("Succeeded", job.Status.ToString());
            if (correctExam && (examFirst || path == examPath))
            {
                Assert.Empty(await db.ActiveMistakes.AsNoTracking().ToListAsync());
                continue;
            }
            var row = Assert.Single(await db.ActiveMistakes.AsNoTracking().ToListAsync());
            original ??= row.Id;
            Assert.Equal(original, row.Id);
        }
        Assert.Equal(2, await db.ExtractionJobs.CountAsync());
        if (correctExam) return;
        var shared = await db.ActiveMistakes.AsNoTracking().SingleAsync();
        Assert.Equal(examId, shared.MaterialId);
        var audit = await db.Database.SqlQuery<Guid>($"""
            SELECT (payload->>'job')::uuid AS "Value" FROM review_task
            WHERE student_id={student} AND source_id={shared.Id} AND payload->>'category'='mistakeAudit'
            """).SingleAsync();
        Assert.Equal(MistakeSource.ExtractionJobId(shared), audit);
        Assert.Equal(2, await db.ExtractionQuestions.CountAsync(q => q.Active && q.ItemId == shared.Id));
        var repository = new Database.Repositories.MistakeItemRepository(db);
        foreach (var (kind, archive) in new[] { ("exam", examId), ("worksheet", worksheetId) })
        {
            Assert.Equal(1, (await repository.CountMaterialsAsync(student, kind, [archive], default))[archive]);
            var list = await repository.GetListAsync(student, 0, 0, 1, 10, materialKind: kind, materialId: archive);
            var item = Assert.Single(list.Items);
            Assert.Equal(shared.Id, item.Id);
            Assert.Equal(archive, item.MaterialId);
        }
    }

    [Fact]
    public async Task CollectionSavesAndAnalyzesOrderedPagesWithScopedAssertions()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var signer = RSA.Create(2048);
        using var root = new ExtractionHostFixture(database.Connection);
        const string trust = "Emenda:Security:PortalStudentAssertions:0:";
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [trust + "CallerName"] = "http-tests", [trust + "Issuer"] = "https://portal.example",
                [trust + "Audience"] = "emenda-images", [trust + "PublicKeyPem"] = signer.ExportSubjectPublicKeyInfoPem()
            })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var student = Guid.NewGuid().ToString();
        var rootPath = "/api/intake/extractions/collection/" + student;
        var examId = Guid.NewGuid();
        var examPath = rootPath + "/exams/" + examId;
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? body = null, string? routeClaim = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body };
            var claims = PortalStudentAssertionTests.Claims();
            claims["sub"] = student; claims["caller"] = "http-tests";
            claims["purpose"] = "worksheet-collection:" + method.Method;
            claims["route"] = routeClaim ?? path.Split('?')[0];
            request.Headers.Add(PortalStudentAssertion.HeaderName, PortalStudentAssertionTests.Sign(signer, claims));
            return await client.SendAsync(request);
        }
        var policyPath = rootPath + "/worksheet-pages/policy";
        var policy = await Data<JsonElement>(await Send(HttpMethod.Get, policyPath));
        Assert.Equal(16_000_000, policy.GetProperty("targetPixels").GetInt32());
        Assert.Equal(8192, policy.GetProperty("targetEdge").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, policyPath, routeClaim: examPath)).StatusCode);
        using var widePage = RasterFixture.Solid(ImageMagick.MagickColors.White, 9000, 80);
        var oversized = widePage.ToByteArray(ImageMagick.MagickFormat.Png);
        async Task<Guid> UploadOversized()
        {
            using var content = new ByteArrayContent(oversized);
            content.Headers.ContentType = new("image/png");
            var result = await Data<JsonElement>(await Send(HttpMethod.Put, rootPath + "/worksheet-pages", content));
            return result.GetProperty("imageId").GetGuid();
        }
        var normalizedId = await UploadOversized();
        Assert.Equal(normalizedId, await UploadOversized());
        using (var stored = database.CreateContext())
        {
            var width = await stored.Database.SqlQuery<int>($"SELECT width AS \"Value\" FROM worksheet_page WHERE id={normalizedId}").SingleAsync();
            Assert.Equal(policy.GetProperty("targetEdge").GetInt32(), width);
        }
        var originalBytes = ExtractionTestImages.Png();
        var page = new ByteArrayContent(originalBytes);
        page.Headers.ContentType = new("image/png");
        var receipt = await Data<JsonElement>(await Send(HttpMethod.Put, rootPath + "/worksheet-pages", page));
        var image = receipt.GetProperty("imageId").GetGuid();
        using var privateRead = await client.PostAsJsonAsync("/api/mistakes/presigned-url",
            new { objectPath = "mistakes/worksheets/example/page.jpg" });
        Assert.Equal(HttpStatusCode.Forbidden, privateRead.StatusCode);
        var paper = new { pages = new[] { image, normalizedId } };
        var repeated = new { pages = new[] { image, image } };
        var draftError = await Send(HttpMethod.Put, examPath, JsonContent.Create(repeated));
        Assert.Equal(HttpStatusCode.Conflict, draftError.StatusCode);
        Assert.Contains("DUPLICATE_PAGES", await draftError.Content.ReadAsStringAsync());
        var worksheets = rootPath + "/worksheets";
        var sheet = worksheets + "/" + Guid.NewGuid();
        for (var replayIndex = 0; replayIndex < 2; replayIndex++)
        {
            var archive = await Data<JsonElement>(await Send(HttpMethod.Put, sheet, JsonContent.Create(paper)));
            Assert.Equal(2, archive.GetProperty("pageCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, archive.GetProperty("analysisJob").ValueKind);
        }
        Assert.Single((await Data<JsonElement>(await Send(HttpMethod.Get, worksheets))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, sheet, routeClaim: examPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Put, sheet, JsonContent.Create(new { pages = new[] { image } }))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, sheet + "/pages/3")).StatusCode);
        Assert.Equal(originalBytes, await (await Send(HttpMethod.Get, sheet + "/pages/1")).Content.ReadAsByteArrayAsync());
        var check = rootPath + "/worksheet-pages/check";
        var hashes = new string?[] { null, Payload.HashBytes(originalBytes) };
        var found = await Data<JsonElement>(await Send(HttpMethod.Post, check, JsonContent.Create(new { destination = "exam", hashes })));
        var match = Assert.Single(found.EnumerateArray());
        Assert.Equal("reuse", match.GetProperty("kind").GetString());
        Assert.Equal(2, match.GetProperty("position").GetInt32());
        Assert.Equal(image, match.GetProperty("imageId").GetGuid());
        var sourceArchive = match.GetProperty("archiveId").GetGuid();
        Assert.EndsWith(sourceArchive.ToString(), sheet);
        (await Send(HttpMethod.Put, examPath, JsonContent.Create(paper))).EnsureSuccessStatusCode();
        var confirmed = new { paper.pages, reuse = paper.pages.Select(imageId => new { imageId, archiveId = sourceArchive }) };
        (await Send(HttpMethod.Put, examPath, JsonContent.Create(confirmed))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Put, worksheets + "/" + Guid.NewGuid(),
            JsonContent.Create(new { pages = paper.pages.Reverse() }))).StatusCode);
        (await Send(HttpMethod.Put, examPath, JsonContent.Create(paper))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, examPath, routeClaim: examPath + "/analysis")).StatusCode);
        var unclassified = await Data<JsonElement>(await Send(HttpMethod.Get, rootPath + "/exams"));
        Assert.Empty(unclassified.GetProperty("subjects").EnumerateArray());
        var only = Assert.Single(unclassified.GetProperty("items").EnumerateArray());
        foreach (var field in new[] { "title", "subject", "examDate", "score", "maxScore" })
            Assert.Equal(JsonValueKind.Null, only.GetProperty(field).ValueKind);
        var details = new { title = " Math ", subject = 2, examDate = "2026-12-01", score = 0 };
        var detailsPath = examPath + "/details";
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, detailsPath, JsonContent.Create(new { subject = 10 }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, detailsPath, JsonContent.Create(new { score = 12, maxScore = 10 }))).StatusCode);
        (await Send(HttpMethod.Put, detailsPath, JsonContent.Create(details))).EnsureSuccessStatusCode();
        var annotation = examPath + "/pages/1/annotation";
        var summary = examPath + "/annotations/summary";
        var initial = await Data<JsonElement>(await Send(HttpMethod.Get, annotation));
        Assert.Equal(JsonValueKind.Null, initial.GetProperty("editToken").ValueKind);
        var teacher = Guid.NewGuid();
        var tick = new { id = "a", batchId = "b", type = "check", x = .2, y = .3, size = .07, width = .01, color = "#ff0000" };
        JsonContent Edit(Guid? token = null, int subject = 2, bool clear = false) => JsonContent.Create(new
        {
            teacherId = teacher, subject, baseEditToken = token,
            document = new { version = 1, marks = clear ? Array.Empty<object>() : new object[] { tick } }
        });
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, annotation, Edit(subject: 3))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, examPath + "/pages/3/annotation", Edit())).StatusCode);
        var invalid = new { teacherId = teacher, subject = 2, document = new { version = 1, marks = new[] { tick, tick } } };
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, annotation, JsonContent.Create(invalid))).StatusCode);
        var written = await Data<JsonElement>(await Send(HttpMethod.Put, annotation, Edit()));
        var token = written.GetProperty("editToken").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Put, annotation, Edit())).StatusCode);
        var reopened = await Data<JsonElement>(await Send(HttpMethod.Get, annotation + "?subject=2"));
        Assert.Equal(token, reopened.GetProperty("editToken").GetGuid());
        Assert.Equal("a", reopened.GetProperty("document").GetProperty("marks")[0].GetProperty("id").GetString());
        Assert.Equal("[1]", (await Data<JsonElement>(await Send(HttpMethod.Get, summary))).GetProperty("positions").GetRawText());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, annotation + "?subject=3")).StatusCode);
        (await Send(HttpMethod.Put, annotation, Edit(token, clear: true))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Put, annotation, Edit(token))).StatusCode);
        Assert.Empty((await Data<JsonElement>(await Send(HttpMethod.Get, summary))).GetProperty("positions").EnumerateArray());

        var empty = await Data<JsonElement>(await Send(HttpMethod.Get, annotation));
        var clearedToken = empty.GetProperty("editToken").GetGuid();
        var edits = await Task.WhenAll(Send(HttpMethod.Put, annotation, Edit(clearedToken)),
            Send(HttpMethod.Put, annotation, Edit(clearedToken)));
        Assert.Single(edits, response => response.IsSuccessStatusCode);
        Assert.Single(edits, response => response.StatusCode == HttpStatusCode.Conflict);
        var otherPage = await Data<JsonElement>(await Send(HttpMethod.Get, examPath + "/pages/2/annotation"));
        Assert.Empty(otherPage.GetProperty("document").GetProperty("marks").EnumerateArray());

        var filtered = await Data<JsonElement>(await Send(HttpMethod.Get, rootPath + "/exams?subject=2"));
        var edited = Assert.Single(filtered.GetProperty("items").EnumerateArray());
        Assert.Equal(0, edited.GetProperty("score").GetDecimal());
        Assert.Equal(JsonValueKind.Null, edited.GetProperty("maxScore").ValueKind);
        var scorePath = examPath + "/score";
        var tokenBefore = edited.GetProperty("scoreToken").GetGuid();
        var split = new { scoreToken = tokenBefore, scoreA = 50.5, maxScoreA = 70, scoreB = 0, maxScoreB = 30 };
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, scorePath + "?subject=3", JsonContent.Create(split))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, scorePath, JsonContent.Create(new { scoreB = 31, maxScoreB = 30 }))).StatusCode);
        (await Send(HttpMethod.Put, scorePath + "?subject=2", JsonContent.Create(split))).EnsureSuccessStatusCode();
        var combined = await Data<JsonElement>(await Send(HttpMethod.Get, examPath));
        Assert.Equal(50.5m, combined.GetProperty("score").GetDecimal());
        Assert.Equal(100, combined.GetProperty("maxScore").GetDecimal());
        Assert.Equal(0, combined.GetProperty("scoreB").GetDecimal());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Put, scorePath, JsonContent.Create(split))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Put, detailsPath, JsonContent.Create(details))).StatusCode);
        var pendingScore = new { details.title, details.subject, details.examDate, scoreA = 12, scoreToken = combined.GetProperty("scoreToken").GetGuid() };
        var partialScore = await Data<JsonElement>(await Send(HttpMethod.Put, detailsPath, JsonContent.Create(pendingScore)));
        Assert.Equal(JsonValueKind.Null, partialScore.GetProperty("score").ValueKind);
        var overall = new { score = 82.5, maxScore = 100, scoreToken = partialScore.GetProperty("scoreToken").GetGuid() };
        (await Send(HttpMethod.Put, scorePath, JsonContent.Create(overall))).EnsureSuccessStatusCode();
        (await Send(HttpMethod.Put, examPath, JsonContent.Create(paper))).EnsureSuccessStatusCode();
        var saved = await Data<JsonElement>(await Send(HttpMethod.Get, examPath));
        Assert.Equal("Math", saved.GetProperty("title").GetString());
        Assert.Equal("2026-12-01", saved.GetProperty("examDate").GetString());
        Assert.Equal(82.5m, saved.GetProperty("score").GetDecimal());
        Assert.Equal(2, saved.GetProperty("pageCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("analysisJob").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, examPath + "/pages/3")).StatusCode);
        using var preview = await Send(HttpMethod.Get, examPath + "/pages/2?size=medium");
        preview.EnsureSuccessStatusCode();
        Assert.Equal("image/jpeg", preview.Content.Headers.ContentType!.MediaType);
        await using var db = database.CreateContext();
        Assert.Empty(await db.ExtractionJobs.ToListAsync());
        var runs = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
            await Data<JsonElement>(await Send(HttpMethod.Post, examPath + "/analysis"))));
        Assert.Equal(runs[0].GetProperty("id").GetGuid(), runs[1].GetProperty("id").GetGuid());
        // Creating the analysis binds the task and leaves it waiting; only an explicit start queues it.
        Assert.Equal("AwaitingStart", runs[0].GetProperty("status").GetString());
        Assert.Equal("AwaitingStart", runs[1].GetProperty("status").GetString());
        Assert.Single(await db.ExtractionJobs.ToListAsync());
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        await service.RunQueuedAsync(default);
        var waiting = await Data<JsonElement>(await Send(HttpMethod.Get, examPath + "/analysis"));
        Assert.Equal("AwaitingStart", waiting.GetProperty("status").GetString());
        var jobId = runs[0].GetProperty("id").GetGuid();
        Assert.Equal("Queued", (await Data<ExtractionJobView>(await client.PostAsync($"/api/intake/extractions/{jobId}/start", null))).Status);
        // A replay after the start returns the started task and never queues a second run.
        var replay = await Data<JsonElement>(await Send(HttpMethod.Post, examPath + "/analysis"));
        Assert.Equal(jobId, replay.GetProperty("id").GetGuid());
        Assert.Equal("Queued", replay.GetProperty("status").GetString());
        Assert.Single(await db.ExtractionJobs.ToListAsync());
        await service.RunQueuedAsync(default);
        var result = await Data<JsonElement>(await Send(HttpMethod.Get, examPath + "/analysis"));
        Assert.Equal("Succeeded", result.GetProperty("status").GetString());
        var counts = result.GetProperty("summary");
        var observed = await Data<JsonElement>(await Send(HttpMethod.Get, examPath));
        Assert.Equal(counts.GetProperty("total").GetInt32(), observed.GetProperty("resultTotal").GetInt32());
        var items = await db.MistakeItems.AsNoTracking().Where(i => i.SourceExamId == examId).ToListAsync();
        Assert.NotEmpty(items);
        var item = items[0];
        var itemPath = "/api/mistakes/" + item.Id;
        var source = (await Data<JsonElement>(await client.GetAsync(itemPath))).GetProperty("sourceExam");
        Assert.Equal(examId, source.GetProperty("id").GetGuid());
        Assert.Equal("Math", source.GetProperty("title").GetString());
        var otherId = Guid.NewGuid();
        var otherPath = rootPath + "/exams/" + otherId;
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Put, otherPath, JsonContent.Create(paper))).StatusCode);
        using var newPage = RasterFixture.Solid(ImageMagick.MagickColors.Blue, 200, 200);
        using var newContent = new ByteArrayContent(newPage.ToByteArray(ImageMagick.MagickFormat.Png));
        newContent.Headers.ContentType = new("image/png");
        var newReceipt = await Data<JsonElement>(await Send(HttpMethod.Put, rootPath + "/worksheet-pages", newContent));
        (await Send(HttpMethod.Put, otherPath, JsonContent.Create(new { pages = new[] { newReceipt.GetProperty("imageId").GetGuid() } }))).EnsureSuccessStatusCode();
        var otherJob = await Data<JsonElement>(await Send(HttpMethod.Post, otherPath + "/analysis"));
        Assert.NotEqual(jobId, otherJob.GetProperty("id").GetGuid());
        Assert.Equal("AwaitingStart", otherJob.GetProperty("status").GetString());
        var otherJobId = otherJob.GetProperty("id").GetGuid();
        Assert.Equal("Queued", (await Data<ExtractionJobView>(await client.PostAsync($"/api/intake/extractions/{otherJobId}/start", null))).Status);
        await service.DeleteAsync(new("admin", "admin", true), otherJobId);
        var cancelled = await Data<JsonElement>(await Send(HttpMethod.Get, otherPath + "/analysis"));
        Assert.False(cancelled.GetProperty("reviewed").GetBoolean());
        Assert.Equal("Queued", cancelled.GetProperty("statusBeforeDeletion").GetString());

        var beforeDeletion = await db.ExtractionJobs.Where(j => j.Id == jobId).Select(j => j.Status).SingleAsync();
        await service.DeleteAsync(new("admin", "admin", true), jobId);
        async Task<JsonElement> List(Guid id) => await Data<JsonElement>(await client.GetAsync(
            $"/api/mistakes?studentId={student}&subject=0&grade=0&page=1&size=10&examId={id}"));
        var filteredItems = await List(examId);
        Assert.Equal(1, filteredItems.GetProperty("pageMeta").GetProperty("totalCount").GetInt32());
        Assert.Equal(item.Id, Assert.Single(filteredItems.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Empty((await List(otherId)).GetProperty("items").EnumerateArray());
        var closed = await Data<JsonElement>(await Send(HttpMethod.Get, examPath + "/analysis"));
        Assert.Equal("Closed", closed.GetProperty("status").GetString());
        Assert.Equal(beforeDeletion, closed.GetProperty("statusBeforeDeletion").GetString());
        Assert.Equal(beforeDeletion == "Archived", closed.GetProperty("reviewed").GetBoolean());
        Assert.Equal(counts.GetRawText(), closed.GetProperty("summary").GetRawText());
        (await Send(HttpMethod.Put, detailsPath, JsonContent.Create(new { maxScore = 100 }))).EnsureSuccessStatusCode();
        var cleared = await Data<JsonElement>(await Send(HttpMethod.Get, examPath));
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("title").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("subject").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("examDate").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("score").ValueKind);
        Assert.Equal(100, cleared.GetProperty("maxScore").GetDecimal());
        Assert.Equal(observed.GetProperty("analysisJob").GetGuid(), cleared.GetProperty("analysisJob").GetGuid());
        var renamed = (await Data<JsonElement>(await client.GetAsync(itemPath))).GetProperty("sourceExam");
        Assert.Equal(JsonValueKind.Null, renamed.GetProperty("title").ValueKind);
        (await client.DeleteAsync(itemPath)).EnsureSuccessStatusCode();
        Assert.Empty((await List(examId)).GetProperty("items").EnumerateArray());
        var original = await Send(HttpMethod.Get, examPath + "/pages/1");
        original.EnsureSuccessStatusCode();
        Assert.Equal(originalBytes, await original.Content.ReadAsByteArrayAsync());
        var binding = await Data<JsonElement>(await Send(HttpMethod.Post, sheet + "/analysis"));
        var worksheetJob = binding.GetProperty("id").GetGuid();
        Assert.Equal("AwaitingStart", binding.GetProperty("status").GetString());
        Assert.Equal(worksheetJob, (await Data<JsonElement>(await Send(HttpMethod.Post, sheet + "/analysis"))).GetProperty("id").GetGuid());
        (await client.PostAsync($"/api/intake/extractions/{worksheetJob}/start", null)).EnsureSuccessStatusCode();
        await service.RunQueuedAsync(default);
        var completed = await Data<JsonElement>(await Send(HttpMethod.Get, sheet));
        Assert.Equal(worksheetJob, completed.GetProperty("analysisJob").GetGuid());
        await service.DeleteAsync(new("admin", "admin", true), worksheetJob);
        var retained = await Data<JsonElement>(await Send(HttpMethod.Get, sheet + "/analysis"));
        Assert.Equal(JsonValueKind.Null, retained.GetProperty("analysisJob").ValueKind);
        Assert.True(retained.GetProperty("resultTotal").GetInt32() > 0);
        Assert.Equal(originalBytes, await (await Send(HttpMethod.Get, sheet + "/pages/1")).Content.ReadAsByteArrayAsync());

        // Simulate a v41 exam whose original admission predates both reuse and duplicate validation.
        var legacyId = Guid.NewGuid();
        var legacyPages = new[] { image, image };
        var legacyHash = Payload.HashJson(new { title = (string?)null, subject = (int?)null,
            examDate = (DateOnly?)null, score = (decimal?)null, maxScore = (decimal?)null, pages = legacyPages });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,admission_hash,title,score)
            VALUES({student},{legacyId},{legacyPages},{legacyHash},'Existing paper',89)
            """);
        var legacyPath = rootPath + "/exams/" + legacyId;
        (await Send(HttpMethod.Put, legacyPath, JsonContent.Create(repeated))).EnsureSuccessStatusCode();
        var preserved = await Data<JsonElement>(await Send(HttpMethod.Get, legacyPath));
        Assert.Equal("Existing paper", preserved.GetProperty("title").GetString());
        Assert.Equal(89, preserved.GetProperty("score").GetDecimal());
        Assert.Equal(2, preserved.GetProperty("pageCount").GetInt32());
    }

    [Fact]
    public async Task ImagesOnly_UsesSignedStudentAndDeduplicatesOnlyWithinThatStudent()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var signer = RSA.Create(2048);
        using var root = new ExtractionHostFixture(database.Connection);
        const string trust = "Emenda:Security:PortalStudentAssertions:0:";
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [trust + "CallerName"] = "http-tests", [trust + "Issuer"] = "https://portal.example",
                [trust + "Audience"] = "emenda-images", [trust + "PublicKeyPem"] = signer.ExportSubjectPublicKeyInfoPem()
            })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var originalBytes = ExtractionTestImages.Png();
        async Task<HttpResponseMessage> Submit(string? student, bool extraField = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, PortalStudentAssertion.UploadPath);
            using var form = new MultipartFormDataContent();
            var image = new ByteArrayContent(originalBytes);
            image.Headers.ContentType = new("image/png");
            form.Add(image, "images", "page.png");
            if (extraField) form.Add(new StringContent("different-student"), "studentId");
            request.Content = form;
            if (student is not null)
            {
                var claims = PortalStudentAssertionTests.Claims();
                claims["sub"] = student; claims["caller"] = "http-tests";
                request.Headers.Add(PortalStudentAssertion.HeaderName, PortalStudentAssertionTests.Sign(signer, claims));
            }
            return await client.SendAsync(request);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await Submit(null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Submit("student-a", extraField: true)).StatusCode);
        var first = (await Data<JsonElement>(await Submit("student-a"))).GetProperty("id").GetGuid();
        var replay = (await Data<JsonElement>(await Submit("student-a"))).GetProperty("id").GetGuid();
        var other = (await Data<JsonElement>(await Submit("student-b"))).GetProperty("id").GetGuid();
        Assert.Equal(first, replay);
        Assert.NotEqual(first, other);
        await using var db = database.CreateContext();
        var stored = await db.ExtractionJobs.FindAsync(first);
        Assert.Equal("student-a", stored!.StudentId);
        Assert.Null(stored.Grade);
    }

    [Fact]
    public async Task ImagesOnly_ManualStartWaitsUntilTheCallerStartsTheJob()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var signer = RSA.Create(2048);
        using var root = new ExtractionHostFixture(database.Connection);
        const string trust = "Emenda:Security:PortalStudentAssertions:0:";
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [trust + "CallerName"] = "http-tests", [trust + "Issuer"] = "https://portal.example",
                [trust + "Audience"] = "emenda-images", [trust + "PublicKeyPem"] = signer.ExportSubjectPublicKeyInfoPem()
            })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        async Task<HttpResponseMessage> Submit(string query, byte[] bytes)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, PortalStudentAssertion.UploadPath + query);
            using var form = new MultipartFormDataContent();
            var image = new ByteArrayContent(bytes);
            image.Headers.ContentType = new("image/png");
            form.Add(image, "images", "page.png");
            request.Content = form;
            var claims = PortalStudentAssertionTests.Claims();
            claims["sub"] = "student-a"; claims["caller"] = "http-tests";
            request.Headers.Add(PortalStudentAssertion.HeaderName, PortalStudentAssertionTests.Sign(signer, claims));
            return await client.SendAsync(request);
        }
        var bytes = ExtractionTestImages.Png();
        Assert.Equal(HttpStatusCode.BadRequest, (await Submit("?start=auto", bytes)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Submit("?start=manual&start=manual", bytes)).StatusCode);

        var admitted = await Data<JsonElement>(await Submit("?start=manual", bytes));
        Assert.Equal("AwaitingStart", admitted.GetProperty("status").GetString());
        var id = admitted.GetProperty("id").GetGuid();
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        await service.RunQueuedAsync(default);
        var waiting = await Data<ExtractionJobView>(await client.GetAsync($"/api/intake/extractions/{id}"));
        Assert.Equal("AwaitingStart", waiting.Status);
        Assert.Equal(0, waiting.Attempt);
        Assert.Single(waiting.Sources);
        // A replay without the query returns the existing job and does not start it.
        var replay = await Data<JsonElement>(await Submit("", bytes));
        Assert.Equal(id, replay.GetProperty("id").GetGuid());
        Assert.Equal("AwaitingStart", replay.GetProperty("status").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/intake/extractions/{Guid.NewGuid()}/start", null)).StatusCode);
        Assert.Equal("Queued", (await Data<ExtractionJobView>(await client.PostAsync($"/api/intake/extractions/{id}/start", null))).Status);
        Assert.Equal("Queued", (await Data<ExtractionJobView>(await client.PostAsync($"/api/intake/extractions/{id}/start", null))).Status);
        await service.RunQueuedAsync(default);
        var started = await Data<ExtractionJobView>(await client.PostAsync($"/api/intake/extractions/{id}/start", null));
        Assert.Equal("Succeeded", started.Status);
        Assert.Equal(1, started.Attempt);

        var automaticBytes = DistinctPng(8);
        var manualBytes = DistinctPng(9);
        var automatic = await Data<JsonElement>(await Submit("", automaticBytes));
        Assert.Equal("Queued", automatic.GetProperty("status").GetString());
        var staging = (await Data<JsonElement>(await Submit("?start=manual", manualBytes))).GetProperty("id").GetGuid();
        await using (var db = database.CreateContext())
            await db.ExtractionJobs.Where(j => j.Id == staging).ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, "Staging"));
        using var early = await client.PostAsync($"/api/intake/extractions/{staging}/start", null);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal("start_not_available", (await early.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

        // Resuming an interrupted upload keeps the start mode chosen when the job was created.
        var resumedManual = await Data<JsonElement>(await Submit("", manualBytes));
        Assert.Equal(staging, resumedManual.GetProperty("id").GetGuid());
        Assert.Equal("AwaitingStart", resumedManual.GetProperty("status").GetString());
        var automaticId = automatic.GetProperty("id").GetGuid();
        await using (var db = database.CreateContext())
            await db.ExtractionJobs.Where(j => j.Id == automaticId).ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, "Staging"));
        var resumedAutomatic = await Data<JsonElement>(await Submit("?start=manual", automaticBytes));
        Assert.Equal(automaticId, resumedAutomatic.GetProperty("id").GetGuid());
        Assert.Equal("Queued", resumedAutomatic.GetProperty("status").GetString());
    }

    private static byte[] DistinctPng(int n)
    {
        using var image = new ImageMagick.MagickImage(ExtractionTestImages.Png());
        image.Colorize(new ImageMagick.MagickColor((byte)(n * 23), 40, 80), new ImageMagick.Percentage(100));
        return image.ToByteArray(ImageMagick.MagickFormat.Png);
    }

    [Fact]
    public async Task OnlyAuthenticatedAdminWithCsrfCanGrantTheSixthAttempt()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var admin = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var caller = factory.CreateClient();
        caller.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        var job = await service.SubmitAsync(new("http-tests", "http-tests"), new("student-a", 4, "source-a",
            [new() { ContentType = "image/png", Content = ExtractionTestImages.Png() }]));
        await using (var db = database.CreateContext())
            await db.ExtractionJobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(set =>
                set.SetProperty(j => j.Status, "Failed").SetProperty(j => j.Attempt, 5));

        var request = new ExtractionRetryRequest(Guid.NewGuid());
        using var denied = await caller.PostAsJsonAsync($"/api/intake/extractions/{job.Id}/retry", request);
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        Assert.Equal("attempts_exhausted", (await denied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        var url = $"/admin/api/extractions/{job.Id}/retry";
        var session = await factory.SeedSessionAsync(admin);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync(url, request)).StatusCode);
        await factory.AddCsrfAsync(admin, session);
        Assert.Equal("Queued", (await Data<ExtractionJobView>(await admin.PostAsJsonAsync(url, request))).Status);
        await service.RunQueuedAsync(default);
        var replay = await Data<ExtractionJobView>(await admin.PostAsJsonAsync(url, request));
        Assert.Equal("Succeeded", replay.Status);
        Assert.Equal(6, replay.Attempt);
    }

    [Fact]
    public async Task Operations_ListsAcrossCallers_RequiresGrantAndCsrf_AndRemovesDeletedTask()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var admin = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var agent = factory.CreateClient();
        const string ops = "/api/ops/extractions";
        const string key = "fixture-only-operations-credential-for-local-testing";
        using var scope = factory.Services.CreateScope();
        var callers = scope.ServiceProvider.GetRequiredService<DynamicCallerStore>();
        var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
        await callers.UpsertAsync("agent-fixture", key, "fixture", "");
        var job = await service.SubmitAsync(new("http-tests", "http-tests"), new("student-a", 4, "source-a",
            [new() { ContentType = "image/png", Content = ExtractionTestImages.Png() }]));
        var other = await service.SubmitAsync(new("agent-fixture", "agent-fixture"), new("student-b", 4, "source-b",
            [new() { ContentType = "image/png", Content = ExtractionTestImages.Png() }]));
        await service.RunQueuedAsync(default);
        await service.RunQueuedAsync(default);
        var ownerAccess = new ExtractionAccess("http-tests", "http-tests");
        var initial = await service.GetAsync(ownerAccess, job.Id);
        var first = initial.Questions.Single().Question;
        var mixed = await database.AdoptWorksheetAsync(service, ownerAccess, job.Id, new(Guid.NewGuid(), initial.Version, "Mixed worksheet",
            [first, first with { Id = Guid.NewGuid(), Statement = "Second question", Regions = [first.Regions[0] with { X1 = .5 }] }]));
        var retained = mixed.Questions[0];
        using var owner = factory.CreateClient();
        owner.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var imageBefore = await owner.GetByteArrayAsync($"/api/intake/extractions/{job.Id}/questions/{first.Id}/images/{mixed.Version}/0");
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync(ops)).StatusCode);
        agent.DefaultRequestHeaders.Add("X-Emenda-Api-Key", key);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync(ops)).StatusCode);
        await callers.UpdateAsync("agent-fixture", null, null, canOperateExtractions: true);
        var summaries = await Data<ExtractionSummaryPage>(await agent.GetAsync(ops));
        Assert.Equal(new[] { other.Id, job.Id }, summaries.Items.Select(x => x.Id));
        Assert.Equal(1, summaries.Items[0].MistakeCount);
        Assert.Equal(2, summaries.Items[1].MistakeCount);
        var session = await factory.SeedSessionAsync(admin);
        var route = $"/admin/api/extractions/{job.Id}";
        var adminItems = "/admin/api/mistakes";
        var filteredJobs = await Data<ExtractionSummaryPage>(await admin.GetAsync("/admin/api/extractions/summary?studentId=student-a"));
        Assert.Equal(job.Id, Assert.Single(filteredJobs.Items).Id);
        var mistakeRoute = $"{adminItems}/{retained.ItemId}";
        Assert.Equal(imageBefore, await admin.GetByteArrayAsync(mistakeRoute + "/images/0"));
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.DeleteAsync(route)).StatusCode);
        await factory.AddCsrfAsync(admin, session);
        var deletion = await Data<JsonElement>(await admin.DeleteAsync(route));
        Assert.Equal(job.Id, deletion.GetProperty("jobId").GetGuid());
        Assert.Equal(0, deletion.GetProperty("deletedMistakes").GetInt32());
        Assert.Equal(2, deletion.GetProperty("retainedConfirmed").GetInt32());
        var retainedPath = $"/api/intake/extractions/retained/{retained.ItemId}/images/0";
        Assert.Equal(imageBefore, await owner.GetByteArrayAsync(retainedPath));
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync(retainedPath)).StatusCode);
        var detail = await Data<JsonElement>(await owner.GetAsync($"/api/mistakes/{retained.ItemId}"));
        Assert.Equal(first.Statement, detail.GetProperty("content").GetProperty("statement").GetString());
        var filtered = await Data<JsonElement>(await admin.GetAsync(adminItems + "?studentId=student-a"));
        Assert.Contains(filtered.GetProperty("items").EnumerateArray(), row => row.GetProperty("id").GetGuid() == retained.ItemId);
        Assert.Equal(imageBefore, await admin.GetByteArrayAsync(mistakeRoute + "/images/0"));
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync(mistakeRoute)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(mistakeRoute)).StatusCode);
        Assert.Equal(other.Id, Assert.Single((await Data<ExtractionSummaryPage>(await agent.GetAsync(ops))).Items).Id);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync($"{ops}/{job.Id}/deletion")).StatusCode);
        await callers.UpdateAsync("agent-fixture", null, null, canOperateExtractions: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.DeleteAsync($"{ops}/{other.Id}")).StatusCode);
    }

    [Fact]
    public async Task RealHost_ServesEveryMistakeImageBySize()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var factory = new ExtractionHostFixture(database.Connection);
        using var caller = factory.CreateClient(new() { AllowAutoRedirect = false });
        caller.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("student-sizes"), "studentId");
        form.Add(new StringContent("4"), "grade");
        form.Add(new StringContent("worksheet-sizes"), "sourceKey");
        using var page = RasterFixture.Create(1600, 1000);
        var image = new ByteArrayContent(page.ToByteArray(ImageMagick.MagickFormat.Png));
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(image, "images", "page.png");
        var job = await Data<ExtractionJobView>(await caller.PostAsync("/api/intake/extractions", form));
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ExtractionService>().RunQueuedAsync(default);
        job = await Data<ExtractionJobView>(await caller.GetAsync($"/api/intake/extractions/{job.Id}"));
        var itemId = job.Questions.Single().ItemId!.Value;

        using var source = await caller.GetAsync($"/api/intake/extractions/{job.Id}/sources/{job.Sources[0].Id}?size=thumbnail");
        Assert.Equal(HttpStatusCode.OK, source.StatusCode);
        Assert.Equal("image/jpeg", source.Content.Headers.ContentType!.MediaType);
        Assert.True(source.Headers.CacheControl!.Private);
        Assert.True(source.Headers.CacheControl.NoStore);
        using (var decoded = new ImageMagick.MagickImage(await source.Content.ReadAsByteArrayAsync())) Assert.Equal(200u, decoded.Width);
        using var bogus = await caller.GetAsync($"/api/intake/extractions/{job.Id}/sources/{job.Sources[0].Id}?size=huge");
        Assert.Equal(HttpStatusCode.BadRequest, bogus.StatusCode);
        Assert.Contains("invalid_size", await bogus.Content.ReadAsStringAsync());

        using var card = await caller.GetAsync($"/api/mistakes/{itemId}/images/0?size=small");
        Assert.Equal(HttpStatusCode.OK, card.StatusCode);
        Assert.Equal("image/jpeg", card.Content.Headers.ContentType!.MediaType);
        using (var decoded = new ImageMagick.MagickImage(await card.Content.ReadAsByteArrayAsync())) Assert.Equal(400u, decoded.Width);
        using var fullCrop = await caller.GetAsync($"/api/mistakes/{itemId}/images/0");
        Assert.Equal("image/png", fullCrop.Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await caller.GetAsync($"/api/mistakes/{itemId}/images/1?size=small")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await caller.GetAsync($"/api/mistakes/{itemId}/images/0?size=xl")).StatusCode);

        // A legacy item reads through the same route; variants appear beside its original.
        var oss = factory.Services.GetRequiredService<IOssService>();
        var legacyPath = await oss.UploadAsync(page.ToByteArray(ImageMagick.MagickFormat.Jpeg), "page.jpg", "image/jpeg", OssBucket.Mistakes, "2025/06/14/legacy");
        var legacyId = Guid.NewGuid();
        await using (var db = database.CreateContext())
        {
            db.MistakeItems.Add(new() { Id = legacyId, StudentId = "student-sizes", Subject = 2, Grade = 4, SourceUploadId = "legacy-upload",
                QuestionId = "legacy", SourceRegions = [new() { SourceImagePath = legacyPath }], });
            await db.SaveChangesAsync();
        }
        using var legacy = await caller.GetAsync($"/api/mistakes/{legacyId}/images/0?size=medium");
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.True(await oss.ObjectExistsAsync(ImageVariants.PathFor(legacyPath, "medium")));
    }

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        using var json = JsonDocument.Parse(text);
        return json.RootElement.GetProperty("data").Deserialize<T>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
}

/// <summary>Real product host and auth middleware; only external AI/storage adapters are controlled.</summary>
public sealed class ExtractionHostFixture : WebApplicationFactory<Program>
{
    public const string CallerKey = "test-extraction-caller-credential-not-for-production";
    private readonly string _connection;
    private readonly bool _runWorker;
    private readonly IQuestionAnalysisClient? _analyzer;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "emenda-extraction-http-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _previous = [];

    public ExtractionHostFixture(string connection, bool runWorker = false, string callerName = "http-tests", IQuestionAnalysisClient? analyzer = null)
    {
        _connection = connection;
        _runWorker = runWorker;
        _analyzer = analyzer;
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "callers.json"), "{\"version\":1,\"callers\":[]}");
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings__Emenda"] = connection,
            ["Emenda__Security__Callers__0__Name"] = callerName, ["Emenda__Security__Callers__0__ApiKey"] = CallerKey,
            ["Emenda__Security__DynamicCallers__Path"] = Path.Combine(_root, "callers.json"),
            ["Emenda__Admin__Oidc__Authority"] = "http://127.0.0.1:5111",
            ["Emenda__Admin__Oidc__ClientId"] = "emenda-tests", ["Emenda__Admin__Oidc__ClientSecret"] = "test-identity-secret",
            ["Emenda__Admin__Oidc__RedirectUri"] = "http://127.0.0.1:5010/admin/auth/oidc/callback",
        };
        foreach (var pair in settings)
        {
            _previous[pair.Key] = Environment.GetEnvironmentVariable(pair.Key);
            Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<MistakeDbContext>>();
            services.RemoveAll<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<MistakeDbContext>>();
            services.AddDbContext<MistakeDbContext>(options => options.UseNpgsql(_connection));
            services.RemoveAll<IImageObjectStore>();
            services.AddSingleton<IImageObjectStore>(new LocalFileOssService(Path.Combine(_root, "oss")));
            services.RemoveAll<IQuestionAnalysisClient>();
            services.AddSingleton<IQuestionAnalysisClient>(_analyzer ?? new ControlledAnalysis());
            services.RemoveAll<ILayoutDetectionClient>();
            services.AddSingleton<ILayoutDetectionClient, ControlledLayout>();
            services.RemoveAll<IOptions<ExtractionOptions>>();
            services.AddSingleton(Options.Create(TestExtraction.Configured()));
            foreach (var registration in services.Where(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                && (d.ImplementationType == typeof(ExtractionHostedService)
                    || d.ImplementationType == typeof(Emenda.Host.Services.Images.ImageVariantWorker))).ToList()) services.Remove(registration);
            if (_runWorker) services.AddHostedService<ExtractionHostedService>();
        });
    }

    public Task<string> SeedSessionAsync(HttpClient client) => AdminTestSession.SignInAsync(Services, client);

    public async Task AddCsrfAsync(HttpClient client, string sessionKey)
    {
        using var response = await client.GetAsync("/admin/auth/oidc/csrf");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var cookie = response.Headers.GetValues("Set-Cookie").Select(h => h.Split(';')[0])
            .Single(h => h.StartsWith(AdminConsoleConstants.CsrfCookie + "=", StringComparison.Ordinal));
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", $"{AdminConsoleConstants.SessionCookie}={sessionKey}; {cookie}");
        client.DefaultRequestHeaders.Add(AdminConsoleConstants.CsrfHeader, json.RootElement.GetProperty("token").GetString());
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var pair in _previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
    private sealed class ControlledLayout : ILayoutDetectionClient
    {
        public Task<LayoutDetectionResult> DetectLayoutAsync(LayoutDetectionImage image, CancellationToken cancellationToken = default)
        {
            using var decoded = new ImageMagick.MagickImage(image.Bytes);
            return Task.FromResult(new LayoutDetectionResult { RequestId = "controlled-layout", Width = (int)decoded.Width,
                Height = (int)decoded.Height, Regions = [new(0, "question", new(0, 0, 1, 1))] });
        }
    }
    internal sealed class ControlledAnalysis : IQuestionAnalysisClient
    {
        /// <summary>A revision whose instruction ends with this finds nothing to change.</summary>
        public const string AdjustAnswer = "Recheck this answer";
        public const string NothingToChange = "没有要改的";

        public Task<QuestionAnalysisResult> AnalyzeAsync(QuestionAnalysisRequest request, CancellationToken ct = default) =>
            Task.FromResult(new QuestionAnalysisResult("controlled-test-model",
                request.Revision?.Instruction.EndsWith(AdjustAnswer) == true ? [request.Revision.Questions.Single() with { Evidence = "Rechecked answer" }] : [new ExtractionQuestionDraft
            {
                Subject = 2, Statement = "1 + 1 = ?", StudentAnswer = "3", ReferenceAnswer = "2",
                Explanation = "Add one and one", Evidence = "Actual attempt is 3 rather than 2", Outcome = "incorrect",
                Regions = request.Images.Select(i => new ExtractionRegion(i.SourceId, 0, 0, 1, 1)).ToList()
            }]));
    }
}
