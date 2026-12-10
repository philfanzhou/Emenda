using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using Emenda.Service.Intake;
using Microsoft.Extensions.Options;

namespace Emenda.Host.Services.Extraction;

public sealed class AiTutorQuestionClient(HttpClient client, IOptions<ExtractionOptions> options, ILogger<AiTutorQuestionClient> logger) : IQuestionAnalysisClient
{
    private const int ResponseLimit = 2 * 1024 * 1024;
    // Serialized bytes are sent only as HTTP JSON, never embedded in HTML.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Use this handler when registering the typed client; credentials must never follow redirects.
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None
    };

    public async Task<QuestionAnalysisResult> AnalyzeAsync(QuestionAnalysisRequest request, CancellationToken ct = default)
    {
        ValidateRequest(request, Rules.MaxWorksheetPages);
        if (request.Images.Count <= Rules.MaxSources) return await AnalyzeBatchAsync(request, ct);
        // Include the page on either side of a boundary. Only the batch that owns
        // the earliest cited page publishes the question, including its continuation.
        const int primaryPages = Rules.MaxSources - 2;
        var questions = new List<ExtractionQuestionDraft>();
        var positions = request.Images.Select((image, i) => (image.SourceId, i)).ToDictionary(p => p.SourceId, p => p.i);
        string? model = null;
        for (var start = 0; start < request.Images.Count; start += primaryPages)
        {
            var end = Math.Min(start + primaryPages, request.Images.Count);
            var first = Math.Max(start - 1, 0);
            var last = Math.Min(end + 1, request.Images.Count);
            var images = request.Images.GetRange(first, last - first);
            var scope = images.Select(image => image.SourceId).ToHashSet();
            var revision = request.Revision;
            if (revision != null)
                revision = revision with { Questions = revision.Questions.Where(q => q.Regions.All(r => scope.Contains(r.SourceId))).ToList() };
            var result = await AnalyzeBatchAsync(request with { Images = images, Revision = revision }, ct);
            model ??= result.Model;
            foreach (var question in result.Questions)
            {
                var page = question.Regions.Min(r => positions[r.SourceId]);
                if (page >= start && page < end) questions.Add(question);
            }
        }
        return new(model!, questions);
    }

    private async Task<QuestionAnalysisResult> AnalyzeBatchAsync(QuestionAnalysisRequest request, CancellationToken ct)
    {
        var settings = options.Value;
        if (!settings.IsConfigured) throw new ExtractionException("analysis_unavailable", 503);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.OperationTimeoutSeconds));
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(settings.TutorBaseUrl), "/api/v1/problems/analyze-images"));
        var requestId = Guid.NewGuid();
        message.Headers.Add("X-Request-Id", requestId.ToString());
        if (request.ExtractionJobId is Guid jobId)
            message.Headers.Add("X-Emenda-Job-Id", jobId.ToString());
        logger.LogInformation("Starting ai-tutor analysis for job {JobId}, request {RequestId}, pages {PageCount}",
            request.ExtractionJobId, requestId, request.Images.Count);
        message.Headers.Add("X-Emenda-Analysis-Key", settings.TutorApiKey);
        message.Content = new WorksheetOriginalContent(request, Json);
        message.Content.Headers.ContentType = new("application/x-ndjson");
        try
        {
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var upstreamCode = response.Headers.TryGetValues("X-Analysis-Error-Code", out var values) ? values.FirstOrDefault() : null;
                if (upstreamCode is not { Length: > 0 and <= 64 } || !upstreamCode.All(c => c is >= 'A' and <= 'Z' or '_'))
                    upstreamCode = null;
                logger.LogWarning("ai-tutor failed for job {JobId}, request {RequestId}, HTTP {StatusCode}, upstream code {UpstreamCode}",
                    request.ExtractionJobId, requestId, (int)response.StatusCode, upstreamCode);
                throw response.StatusCode switch
                {
                    HttpStatusCode.BadRequest when upstreamCode == "INVALID_ANALYSIS_REQUEST" => new ExtractionException("invalid_analysis_request", 400),
                    HttpStatusCode.RequestEntityTooLarge => new ExtractionException("analysis_request_too_large", 413),
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new ExtractionException("analysis_credentials_rejected", 503),
                    HttpStatusCode.TooManyRequests => new ExtractionException("analysis_rate_limited", 503),
                    HttpStatusCode.BadGateway when upstreamCode == "INVALID_ANALYSIS_RESPONSE" => new ExtractionException("invalid_analysis_response", 502),
                    _ => new ExtractionException("analysis_provider_unavailable", 503)
                };
            }
            if (response.RequestMessage?.RequestUri != message.RequestUri)
                throw new ExtractionException("analysis_redirect_rejected", 503);
            var contentType = response.Content.Headers.ContentType;
            var mediaType = contentType?.MediaType;
            var charset = contentType?.CharSet?.Trim('"');
            if (mediaType is null || !(mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                    || mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase)
                    && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
                || charset is not null && !charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
                || response.Content.Headers.ContentEncoding.Count != 0)
                throw new ExtractionException("invalid_analysis_response", 502);
            if (response.Content.Headers.ContentLength > ResponseLimit)
                throw new ExtractionException("invalid_analysis_response", 502);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var bytes = new MemoryStream();
            var buffer = new byte[16384];
            int count;
            while ((count = await stream.ReadAsync(buffer, timeout.Token)) != 0)
            {
                if (bytes.Length + count > ResponseLimit) throw new ExtractionException("invalid_analysis_response", 502);
                bytes.Write(buffer, 0, count);
            }
            using var document = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("model", out _)
                || !root.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array)
                throw new JsonException();
            foreach (var question in questions.EnumerateArray())
            {
                if (question.ValueKind != JsonValueKind.Object) throw new JsonException();
                foreach (var name in new[] { "subject", "statement", "studentAnswer", "referenceAnswer", "outcome", "regions" })
                    if (!question.TryGetProperty(name, out _)) throw new JsonException();
                var outcome = question.GetProperty("outcome");
                if (outcome.ValueKind != JsonValueKind.String ||
                    (outcome.GetString() == "incorrect" && !question.TryGetProperty("explanation", out _)) ||
                    (outcome.GetString() != "unknown" && !question.TryGetProperty("evidence", out _)))
                    throw new JsonException();
            }
            var result = root.Deserialize<QuestionAnalysisResult>(Json);
            ValidateResult(result, request.Images.Select(i => i.SourceId).ToHashSet());
            if (request.Revision is not null && result!.Questions.Any(q => q.Id != Guid.Empty && !request.Revision.Questions.Any(c => c.Id == q.Id)))
                throw new ExtractionException("invalid_analysis_response", 502);
            // Collection on request answers a revision hint; an automatic analysis never sets it.
            return request.Revision is { } revision && (revision.Scope != "worksheet" || revision.Instruction.Length > 0) ? result!
                : result! with { Questions = result.Questions.Select(q => q with { IncludedByRequest = false }).ToList() };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new ExtractionException("analysis_timeout", 504); }
        catch (HttpRequestException) { throw new ExtractionException("analysis_provider_unavailable", 503); }
        catch (IOException) { throw new ExtractionException("analysis_provider_unavailable", 503); }
        catch (JsonException) { throw new ExtractionException("invalid_analysis_response", 502); }
    }

    private static bool ValidRegion(ExtractionRegion? r, HashSet<Guid> sources) => r is not null
        && sources.Contains(r.SourceId) && double.IsFinite(r.X0) && double.IsFinite(r.Y0)
        && double.IsFinite(r.X1) && double.IsFinite(r.Y1)
        && r.X0 >= 0 && r.Y0 >= 0 && r.X1 <= 1 && r.Y1 <= 1 && r.X0 < r.X1 && r.Y0 < r.Y1;

    private static void ValidateRequest(QuestionAnalysisRequest request, int maxPages)
    {
        if (request is null || request.Grade is < 1 or > 12 || request.Images is null || (request.Images.Count < 1 || request.Images.Count > maxPages))
            throw new ExtractionException("invalid_analysis_request");
        var sources = request.Images.Where(i => i is not null).Select(i => i.SourceId).ToHashSet();
        if (sources.Contains(Guid.Empty) || sources.Count != request.Images.Count || request.Images.Any(i => i is null
            || i.Width is < 1 or > 8192 || i.Height is < 1 or > 8192 || (long)i.Width * i.Height > 16000000
            || i.ContentType is not ("image/jpeg" or "image/png") || i.ByteLength < 1 || i.ReadOriginalAsync is null
            || i.Regions is null || i.Regions.Count > 256 || i.Regions.Any(r => !ValidRegion(r, [i.SourceId]))))
            throw new ExtractionException("invalid_analysis_request");
        if (request.Images.Any(i => i.ByteLength > Rules.MaxImageBytes))
            throw new ExtractionException("analysis_request_too_large", 413);
        if (request.Revision is { } revision)
        {
            if (revision.Instruction is null || revision.Instruction.Length > 4000
                || (revision.Scope == "worksheet" ? revision.Questions?.Count != 0 : string.IsNullOrWhiteSpace(revision.Instruction))
                || revision.Scope is not ("questions" or "regions" or "all" or "worksheet") || revision.Questions is null)
                throw new ExtractionException("invalid_analysis_request");
            var originals = request.Images.Select(i => new ExtractionSource(i.SourceId, "", "image/jpeg", 0, "", i.Width, i.Height, null)).ToList();
            Rules.ValidateQuestions(revision.Questions, originals, automatic: false);
        }
    }

    private static void ValidateResult(QuestionAnalysisResult? result, HashSet<Guid> sources)
    {
        if (result is null || string.IsNullOrWhiteSpace(result.Model) || result.Model.Length > 256
            || result.Questions is null)
            throw new ExtractionException("invalid_analysis_response", 502);
        foreach (var q in result.Questions)
            if (q is null || q.Subject is < 1 or > Rules.MaxSubject || q.Grade is < 1 or > Rules.MaxGrade || string.IsNullOrWhiteSpace(q.Statement) || q.Statement.Length > Rules.MaxQuestionTextLength
                || q.StudentAnswer?.Length > Rules.MaxQuestionTextLength || q.ReferenceAnswer is null || q.ReferenceAnswer.Length > Rules.MaxAnswerTextLength
                || q.Explanation is null || q.Explanation.Length > Rules.MaxAnswerTextLength || q.Evidence is null || q.Evidence.Length > Rules.MaxAnswerTextLength
                || q.Outcome is not ("correct" or "incorrect" or "unknown")
                || q.Outcome != "unknown" && (string.IsNullOrWhiteSpace(q.StudentAnswer) || string.IsNullOrWhiteSpace(q.ReferenceAnswer) || string.IsNullOrWhiteSpace(q.Evidence))
                || q.Regions is null || q.Regions.Count is < 1 or > Rules.MaxQuestionRegions || q.Regions.Any(r => !ValidRegion(r, sources)))
                throw new ExtractionException("invalid_analysis_response", 502);
    }
}
