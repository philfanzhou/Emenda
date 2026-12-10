using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.Extensions.Options;

namespace Emenda.Service.Tests;

public sealed class AiTutorQuestionClientTests
{
    private static readonly Guid Source = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private static readonly ExtractionRegion Region = new(Source, 0, 0, 1, 1);
    private static QuestionAnalysisRequest Request() => new(3, [new(Source, "image/png", 8, 100, 100, [Region], _ => Task.FromResult(Convert.FromBase64String("iVBORw0KGgo=")))]);
    private static ExtractionQuestionDraft Draft() => new() { Subject = 2, Statement = "1+1", Outcome = "unknown", Regions = [Region] };
    private static ExtractionOptions Settings() => new() { Enabled = true, TutorBaseUrl = "http://localhost:8787", TutorApiKey = new string('k', 32) };

    [Fact]
    public async Task SixtyPagesKeepOneBoundaryQuestionAcrossBoundedAnalysisRequests()
    {
        var images = Enumerable.Range(0, 60).Select(_ => Request().Images[0] with { SourceId = Guid.NewGuid(), Regions = [] }).ToList();
        var batches = new List<int>();
        var boundary = Draft() with { Regions = [Region with { SourceId = images[27].SourceId }, Region with { SourceId = images[28].SourceId }] };
        var client = Client(async (message, ct) =>
        {
            var lines = (await message.Content!.ReadAsStringAsync(ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var ids = lines.Skip(1).Select(line => JsonDocument.Parse(line).RootElement.GetProperty("sourceId").GetGuid()).ToHashSet();
            batches.Add(ids.Count);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new QuestionAnalysisResult("vision",
                boundary.Regions.All(r => ids.Contains(r.SourceId)) ? [boundary] : [])) };
        });
        var result = await client.AnalyzeAsync(Request() with { Images = images });
        Assert.Equal(new[] { 29, 30, 5 }, batches);
        Assert.Equal(boundary.Regions, Assert.Single(result.Questions).Regions);
    }

    [Fact]
    public async Task SendsExactContractAndPreservesCrossImageUnknown()
    {
        var draft = Draft() with { Regions = [Region with { SourceId = Other }, Region] };
        var page = Request().Images[0];
        var middle = Enumerable.Range(0, 28).Select(_ => page with { SourceId = Guid.NewGuid(), Regions = [] });
        var request = new QuestionAnalysisRequest(3, [page, .. middle, page with { SourceId = Other, Regions = [] }]);
        var client = Client(async (message, ct) =>
        {
            Assert.Equal("/api/v1/problems/analyze-images", message.RequestUri!.AbsolutePath);
            Assert.Equal(new string('k', 32), message.Headers.GetValues("X-Emenda-Analysis-Key").Single());
            Assert.Equal("application/x-ndjson", message.Content!.Headers.ContentType!.MediaType);
            var lines = (await message.Content.ReadAsStringAsync(ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(request.Images.Count, JsonDocument.Parse(lines[0]).RootElement.GetProperty("pages").GetArrayLength());
            Assert.Equal(request.Images.Select(i => i.SourceId), lines.Skip(1).Select(line => JsonDocument.Parse(line).RootElement.GetProperty("sourceId").GetGuid()));
            Assert.Equal(request.Images.Select(_ => "data:image/png;base64,iVBORw0KGgo="), lines.Skip(1).Select(line => JsonDocument.Parse(line).RootElement.GetProperty("dataUrl").GetString()));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new QuestionAnalysisResult("vision", [draft])) };
        });
        var result = await client.AnalyzeAsync(request);
        Assert.Equal("unknown", result.Questions[0].Outcome);
        Assert.Null(result.Questions[0].StudentAnswer);
        Assert.Equal(new[] { Other, Source }, result.Questions[0].Regions.Select(r => r.SourceId));
    }

    [Fact]
    public async Task OlderProviderAndSnapshotFieldsAreOmittedOnReadback()
    {
        var draft = JsonSerializer.SerializeToNode(Draft(), Payload.Json)!.AsObject();
        draft["questionNumber"] = "旧卷第 3 题";
        var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { model = "vision", questions = new[] { draft } })
        }));
        var analyzed = Assert.Single((await client.AnalyzeAsync(Request())).Questions);
        Assert.False(JsonSerializer.SerializeToElement(analyzed, Payload.Json).TryGetProperty("questionNumber", out _));

        var snapshot = Payload.Read<ExtractionSnapshot>(Payload.Serialize(new
        {
            questions = new[] { new { question = draft, itemId = Guid.NewGuid(), itemDeleted = false, images = Array.Empty<object>() } }
        }));
        var stored = JsonSerializer.SerializeToElement(snapshot, Payload.Json).GetProperty("questions")[0].GetProperty("question");
        Assert.Equal(analyzed.Statement, stored.GetProperty("statement").GetString());
        Assert.False(stored.TryGetProperty("questionNumber", out _));
    }

    [Fact]
    public async Task AcceptsImagesWithoutGradeAndKeepsIndependentQuestionGrades()
    {
        var body = $$"""{"model":"vision","questions":[{"subject":2,"grade":6,"statement":"1+1","studentAnswer":"2","referenceAnswer":"2","outcome":"correct","evidence":"Matches 2","regions":[{"sourceId":"{{Source}}","x0":0,"y0":0,"x1":1,"y1":1}]},{"subject":2,"grade":8,"statement":"x+2=3","studentAnswer":null,"referenceAnswer":"1","outcome":"unknown","regions":[{"sourceId":"{{Source}}","x0":0,"y0":0,"x1":1,"y1":1}]}]}""";
        var client = Client(async (message, ct) =>
        {
            var manifest = JsonDocument.Parse((await message.Content!.ReadAsStringAsync(ct)).Split('\n')[0]);
            Assert.Equal(JsonValueKind.Null, manifest.RootElement.GetProperty("grade").ValueKind);
            return new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        });
        var result = await client.AnalyzeAsync(Request() with { Grade = null });
        Assert.Equal(new int?[] { 6, 8 }, result.Questions.Select(q => q.Grade));
        Assert.Equal("", result.Questions[0].Explanation);
        Assert.Equal("Matches 2", result.Questions[0].Evidence);
        Assert.Equal("", result.Questions[1].Evidence);
    }

    [Fact]
    public async Task ReadsAllFortyQuestionsInProviderOrder()
    {
        var statements = Enumerable.Range(1, 40).Select(n => $"Question {n}").ToArray();
        var drafts = statements.Select(statement => Draft() with { Statement = statement }).ToList();
        var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new QuestionAnalysisResult("vision", drafts))
        }));

        Assert.Equal(statements, (await client.AnalyzeAsync(Request())).Questions.Select(q => q.Statement));
    }

    [Fact]
    public async Task RevisionPreservesOnlySuppliedQuestionIdentities()
    {
        var question = Draft() with { Id = Guid.NewGuid() };
        foreach (var id in new[] { question.Id, Guid.NewGuid() })
        {
            var client = Client(async (message, ct) =>
            {
                var header = (await message.Content!.ReadAsStringAsync(ct)).Split('\n')[0];
                var revision = JsonDocument.Parse(header).RootElement.GetProperty("revision");
                Assert.Equal(question.Id, revision.GetProperty("questions")[0].GetProperty("id").GetGuid());
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new QuestionAnalysisResult("vision", [question with { Id = id }])) };
            });
            var request = Request() with { Revision = new("Complete the original crop", "questions", [question]) };
            if (id == question.Id) Assert.Equal(id, (await client.AnalyzeAsync(request)).Questions.Single().Id);
            else Assert.Equal("invalid_analysis_response", (await Assert.ThrowsAsync<ExtractionException>(() => client.AnalyzeAsync(request))).Code);
        }
    }

    [Fact]
    public async Task CollectionOnRequestTravelsWithARevision_AndAnAutomaticAnalysisNeverSetsIt()
    {
        var collected = Draft() with { Id = Guid.NewGuid(), Outcome = "correct", StudentAnswer = "2", ReferenceAnswer = "2",
            Evidence = "Visible answer 2 matches", IncludedByRequest = true };
        Assert.DoesNotContain("includedByRequest", JsonSerializer.Serialize(Draft(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var wire = new List<string>();
        AiTutorQuestionClient Returning(ExtractionQuestionDraft question) => Client(async (message, ct) =>
        {
            wire.Add(await message.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new QuestionAnalysisResult("vision", [question])) };
        });

        var revised = await Returning(collected).AnalyzeAsync(Request() with { Revision = new("第 1 题做对了，我也想收录", "all", [collected]) });
        var automatic = await Returning(collected with { Id = Guid.Empty }).AnalyzeAsync(Request());

        Assert.True(revised.Questions.Single().IncludedByRequest);
        Assert.Contains("\"includedByRequest\":true", wire[0]);
        Assert.False(automatic.Questions.Single().IncludedByRequest);
        Assert.DoesNotContain("includedByRequest", wire[1]);
    }

    [Fact]
    public async Task RejectsForeignRegionsAndConfidentAnswersWithoutAttempt()
    {
        foreach (var draft in new[] { Draft() with { Regions = [Region with { SourceId = Other }] }, Draft() with { Outcome = "incorrect", ReferenceAnswer = "2", Evidence = "visible" }, Draft() with { Grade = 13 } })
        {
            var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new QuestionAnalysisResult("vision", [draft])) }));
            Assert.Equal("invalid_analysis_response", (await Assert.ThrowsAsync<ExtractionException>(() => client.AnalyzeAsync(Request()))).Code);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "analysis_credentials_rejected", 503)]
    [InlineData(HttpStatusCode.TooManyRequests, "analysis_rate_limited", 503)]
    [InlineData(HttpStatusCode.TemporaryRedirect, "analysis_provider_unavailable", 503)]
    [InlineData(HttpStatusCode.BadGateway, "analysis_provider_unavailable", 503)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "analysis_request_too_large", 413)]
    public async Task DoesNotRetryFailures(HttpStatusCode status, string code, int expectedStatus)
    {
        var calls = 0;
        var client = Client((_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(status)); });
        var error = await Assert.ThrowsAsync<ExtractionException>(() => client.AnalyzeAsync(Request()));
        Assert.Equal(code, error.Code);
        Assert.Equal(expectedStatus, error.Status);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "INVALID_ANALYSIS_REQUEST", "invalid_analysis_request")]
    [InlineData(HttpStatusCode.BadGateway, "INVALID_ANALYSIS_RESPONSE", "invalid_analysis_response")]
    public async Task LinksEachAttemptToTheJobAndPreservesTutorValidationErrors(HttpStatusCode status, string upstream, string code)
    {
        var jobId = Guid.NewGuid();
        var requestIds = new HashSet<Guid>();
        var client = Client((message, _) =>
        {
            Assert.Equal(jobId.ToString(), message.Headers.GetValues("X-Emenda-Job-Id").Single());
            Assert.True(requestIds.Add(Guid.Parse(message.Headers.GetValues("X-Request-Id").Single())));
            var response = new HttpResponseMessage(status);
            response.Headers.Add("X-Analysis-Error-Code", upstream);
            return Task.FromResult(response);
        });
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.ThrowsAsync<ExtractionException>(() => client.AnalyzeAsync(Request() with { ExtractionJobId = jobId }));
            Assert.Equal(code, error.Code);
            Assert.Equal((int)status, error.Status);
        }
    }

    [Fact]
    public async Task RejectsMalformedAndOversizedResponses()
    {
        foreach (var body in new[] { "not json", new string('x', 2 * 1024 * 1024 + 1) })
        {
            var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") }));
            Assert.Equal("invalid_analysis_response", (await Assert.ThrowsAsync<ExtractionException>(() => client.AnalyzeAsync(Request()))).Code);
        }
    }

    [Fact]
    public async Task RejectsOversizedRequestBeforeNetwork()
    {
        var client = Client((_, _) => throw new InvalidOperationException("must not send"));
        var request = Request() with { Images = [Request().Images[0] with { ByteLength = 15 * 1024 * 1024 + 1 }] };
        Assert.Equal("analysis_request_too_large", (await Assert.ThrowsAsync<ExtractionException>(() => client.AnalyzeAsync(request))).Code);
    }

    [Fact]
    public async Task PreservesCallerCancellation()
    {
        var client = Client(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new(HttpStatusCode.OK); });
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.AnalyzeAsync(Request(), cancel.Token));
    }

    [Theory]
    [InlineData("https://user:secret@example.test")]
    [InlineData("file:///tmp/provider")]
    [InlineData("https://example.test/path")]
    [InlineData("https://example.test?key=value")]
    public void RejectsUnsafeBaseUris(string value)
    {
        var settings = Settings();
        settings.TutorBaseUrl = value;
        Assert.False(settings.IsConfigured);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("text/plain", false)]
    [InlineData("text/html; charset=utf-8", false)]
    [InlineData("text/vnd.analysis+json", false)]
    [InlineData("application/json; charset=utf-16", false)]
    [InlineData("application/json", true)]
    [InlineData("application/json; charset=utf-8", true)]
    [InlineData("application/vnd.emenda.analysis+json; charset=\"UTF-8\"", true)]
    public async Task RequiresUtf8JsonContentType(string? contentType, bool accepted)
    {
        var client = Client((_, _) =>
        {
            var content = JsonContent.Create(new QuestionAnalysisResult("vision", [Draft()]));
            content.Headers.ContentType = contentType is null ? null : System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        if (accepted)
            Assert.Equal("vision", (await client.AnalyzeAsync(Request())).Model);
        else
            Assert.Equal("invalid_analysis_response", (await Assert.ThrowsAsync<ExtractionException>(() => client.AnalyzeAsync(Request()))).Code);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("br")]
    [InlineData("identity")]
    public async Task RejectsContentEncodingEvenWhenBodyIsValidJson(string encoding)
    {
        var client = Client((_, _) =>
        {
            var content = JsonContent.Create(new QuestionAnalysisResult("vision", [Draft()]));
            content.Headers.ContentEncoding.Add(encoding);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        Assert.Equal("invalid_analysis_response", (await Assert.ThrowsAsync<ExtractionException>(() => client.AnalyzeAsync(Request()))).Code);
    }

    [Fact]
    public async Task PreservesBase64PlusWithoutHtmlEscapingOnWire()
    {
        const string dataUrl = "data:image/png;base64,++++";
        var client = Client(async (message, ct) =>
        {
            var json = await message.Content!.ReadAsStringAsync(ct);
            Assert.Contains("++++", json);
            Assert.DoesNotContain("\\u002B", json, StringComparison.OrdinalIgnoreCase);
            var parsed = JsonDocument.Parse(json.Split('\n')[1]);
            Assert.Equal(dataUrl, parsed.RootElement.GetProperty("dataUrl").GetString());
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new QuestionAnalysisResult("vision", [Draft()])) };
        });
        var request = Request() with { Images = [Request().Images[0] with { ByteLength = 3, ReadOriginalAsync = _ => Task.FromResult(Convert.FromBase64String("++++")) }] };
        Assert.Equal("vision", (await client.AnalyzeAsync(request)).Model);
    }

    private static AiTutorQuestionClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new HttpClient(new Handler(send)), Options.Create(Settings()), Microsoft.Extensions.Logging.Abstractions.NullLogger<AiTutorQuestionClient>.Instance);
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await send(request, cancellationToken);
            response.RequestMessage ??= request;
            return response;
        }
    }
}
