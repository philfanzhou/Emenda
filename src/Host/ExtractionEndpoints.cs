using System.Data.Common;
using System.Globalization;
using Emenda.Common.Oss;
using System.Text.Json;
using Emenda.Host.Admin;
using Emenda.Host.Authentication;
using Emenda.Host.Security;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Emenda.Host;

public static partial class ExtractionEndpoints
{
    /// <summary>The upload budget slack that covers multipart framing around the image payloads.</summary>
    private const long UploadBudgetSlackBytes = 65536;

    private const long UploadBudget = (long)Rules.MaxSources * Rules.MaxImageBytes + UploadBudgetSlackBytes;

    private sealed record PageManifest(Guid[] Pages);

    private const int JsonBudget = 2 * 1024 * 1024;

    /// <summary>The longest single form value an upload may carry.</summary>
    private const int FormValueLengthLimit = 4096;

    /// <summary>The number of scalar form fields an upload carries beside its image files.</summary>
    private const int FormValueCountAllowance = 3;

    /// <summary>The longest multipart header block an upload may carry.</summary>
    private const int FormHeadersLengthLimit = 16384;

    /// <summary>The chunk size a JSON request body is read in.</summary>
    private const int JsonReadBufferBytes = 8192;

    /// <summary>The cache lifetime an immutable image response keeps in the browser.</summary>
    private const string ImmutableImageCacheControl = "private, max-age=86400";

    public static IServiceCollection AddExtraction(this IServiceCollection services, IConfiguration configuration, ExtractionOptions settings)
    {
        services.AddSingleton<IOptions<ExtractionOptions>>(Options.Create(settings));
        services.AddHttpClient<IQuestionAnalysisClient, AiTutorQuestionClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(AiTutorQuestionClient.CreateHandler);
        services.AddSingleton(StudentOriginalSettings.Read(configuration));
        services.AddHttpClient<IStudentOriginals, StudentOriginalClient>().RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddScoped<ExtractionService>();
        services.AddScoped<ExamReportStore>();
        services.AddScoped<ReportSources>();
        services.AddScoped<ExamPublicationService>();
        services.AddScoped<ExamExportService>();
        services.AddScoped<LegacyExamImport>();
        services.AddHostedService<ExamExportWorker>();
        services.AddScoped<IExtractionService>(sp => sp.GetRequiredService<ExtractionService>());
        services.AddScoped<IExtractionDeletionService>(sp => sp.GetRequiredService<ExtractionService>());
        services.AddHostedService<ExtractionHostedService>();
        return services;
    }

    public static WebApplication MapExtractionEndpoints(this WebApplication app)
    {
        const string intake = "/api/intake/extractions";
        const string admin = "/admin/api/extractions";
        MapGroup(app.MapGroup(intake), new(intake), administrator: false);
        MapCollection(app);
        MapExamReports(app);
        var operations = app.MapGroup("/api/ops/extractions");
        MapErrors(operations);
        MapOperations(operations, administrator: false);
        app.MapGet("/admin/extractions", (HttpContext http) => Results.LocalRedirect("/admin" + http.Request.QueryString));
        if (app.Services.GetRequiredService<AdminConsoleSettings>().Available)
            MapGroup(app.MapGroup(admin).RequireAuthorization(AdminConsoleConstants.Policy), new(admin), administrator: true);
        return app;
    }

    internal static void MapErrors(RouteGroupBuilder group)
    {
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            context.HttpContext.Response.Headers.XContentTypeOptions = "nosniff";
            try { return await next(context); }
            catch (DuplicatePagesException error)
            {
                return Results.Json(new { success = false, errorCode = "DUPLICATE_PAGES", matches = error.Matches }, statusCode: 409);
            }
            catch (ExtractionException error) { return Error(error.Code, error.Status); }
            catch (JsonException) { return Error("invalid_request", 400); }
            catch (BadHttpRequestException error) { return Error("invalid_request", error.StatusCode); }
            catch (InvalidDataException) { return Error("invalid_request", 400); }
            catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested) { throw; }
            catch (DbException) { return Error("database_unavailable", 503); }
            catch (IOException) { return Error("storage_unavailable", 503); }
        });
    }

    private static void MapGroup(RouteGroupBuilder group, ExtractionImageResponses images, bool administrator)
    {
        MapErrors(group);
        if (!administrator)
        {
            group.MapPost("", async (HttpContext http, IExtractionService service, CancellationToken ct) =>
            {
                var upload = await UploadAsync(http, ct);
                var result = await service.SubmitAsync(Access(http, false), upload, ct);
                return Accepted(images.Job(result));
            }).WithMetadata(new RequestSizeLimitAttribute(UploadBudget));
            group.MapPost("/images", async (HttpContext http, IConfiguration configuration, ExtractionService service, CancellationToken ct) =>
            {
                var access = Access(http, false);
                if (!PortalStudentAssertion.TryResolveStudentId(http, configuration, out var studentId))
                    throw new ExtractionException("student_assertion_invalid", 403);
                var manualStart = ManualStart(http.Request.Query);
                if (http.Request.HasJsonContentType())
                {
                    var pages = await BodyAsync<PageManifest>(http, ct);
                    var admission = await service.SubmitPagesAsync(access, studentId!, pages.Pages, manualStart, ct);
                    return Accepted(ResultSummary.From(admission, images));
                }
                var form = await ReadUploadFormAsync(http, ct);
                if (form.Keys.Count != 0) throw new ExtractionException("invalid_request");
                var job = await service.SubmitImagesAsync(access, studentId!, await ReadImagesAsync(form, ct), manualStart, ct);
                return Accepted(ResultSummary.From(job, images));
            }).WithMetadata(new RequestSizeLimitAttribute(UploadBudget));
            group.MapGet("/{id:guid}/summary", async (HttpContext http, Guid id, IExtractionService service, CancellationToken ct) =>
                Ok(ResultSummary.From(await service.GetAsync(Access(http, false), id, ct), images)));
        }
        if (administrator)
        {
            MapOperations(group, administrator: true);
            group.MapGet("/{id:guid}/withdrawals/{key:guid}/images/{index:int}", async (HttpContext http, Guid id,
                Guid key, int index, string? size, ExtractionService service, CancellationToken ct) =>
                await ImmutableImage(http, await service.PrepareWithdrawalImageAsync(Access(http, true), id, key, index, size, ct), ct));
        }
        group.MapGet("/retained/{itemId:guid}/images/{index:int}",
            async (HttpContext http, Guid itemId, int index, string? size, ExtractionService service, CancellationToken ct) =>
                await ImmutableImage(http, await service.PrepareRetainedCropAsync(Access(http, administrator), itemId, index, size, ct), ct));
        group.MapGet("", async (HttpContext http, string? studentId, int? page, IExtractionService service, CancellationToken ct) =>
            Ok((await service.ListAsync(Access(http, administrator), studentId, page ?? 1, ct))
                .Select(job => images.Job(job, ImageVariants.Thumbnail))));
        group.MapGet("/{id:guid}", async (HttpContext http, Guid id, IExtractionService service, CancellationToken ct) =>
            Ok(images.Job(await service.GetAsync(Access(http, administrator), id, ct))));
        group.MapGet("/{id:guid}/versions/{version:int}", async (HttpContext http, Guid id, int version, IExtractionService service, CancellationToken ct) =>
            Ok(images.Snapshot(id, version, await service.GetVersionAsync(Access(http, administrator), id, version, ct))));
        group.MapPost("/{id:guid}/start", async (HttpContext http, Guid id, IExtractionService service, CancellationToken ct) =>
            Ok(images.Job(await service.StartAsync(Access(http, administrator), id, ct))));
        group.MapPost("/{id:guid}/retry", async (HttpContext http, Guid id, IExtractionService service, CancellationToken ct) =>
            Ok(images.Job(await service.RetryAsync(Access(http, administrator), id, await BodyAsync<ExtractionRetryRequest>(http, ct), ct))));
        group.MapGet("/{id:guid}/sources/{sourceId:guid}", async (HttpContext http, Guid id, Guid sourceId, string? size, IExtractionService service, CancellationToken ct) =>
            Image(http, await service.ReadSourceAsync(Access(http, administrator), id, sourceId, size, ct), mutable: true));
        group.MapGet("/{id:guid}/questions/{questionId:guid}/images/{version:int}/{index:int}",
            async (HttpContext http, Guid id, Guid questionId, int version, int index, string? size, ExtractionService service, CancellationToken ct) =>
                await ImmutableImage(http, await service.PrepareCropAsync(Access(http, administrator), id, questionId, version, index, size, ct), ct));
        group.MapPost("/{id:guid}/questions/{questionId:guid}/review",
            async (HttpContext http, Guid id, Guid questionId, ExtractionService service,
                Emenda.Database.MistakeDbContext db, Emenda.Domain.Services.IMistakeDomainService mistakes, CancellationToken ct) =>
                await ReviewAsync(http, administrator, id, questionId, service, db, mistakes, ct));
        MapCorrectionRoutes(group, images, administrator);
    }

    private static ExtractionAccess Access(HttpContext http, bool administrator)
    {
        if (administrator)
        {
            if (!http.User.Identities.Any(i => i.IsAuthenticated)) throw new ExtractionException("administrator_required", 403);
            var actor = http.User.FindFirst("sub")?.Value
                ?? http.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                ?? http.User.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value
                ?? http.User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(actor)) throw new ExtractionException("administrator_identity_missing", 403);
            return new("admin", actor, true);
        }
        var caller = http.Items[ProductCallerAuthenticationMiddleware.CallerNameItemKey]?.ToString();
        if (string.IsNullOrWhiteSpace(caller)) throw new ExtractionException("caller_required", 401);
        return new(caller, caller);
    }

    private static async Task<ExtractionUpload> UploadAsync(HttpContext http, CancellationToken ct)
    {
        var form = await ReadUploadFormAsync(http, ct);
        if (form.Keys.Any(k => k is not ("studentId" or "grade" or "sourceKey")) ||
            form["studentId"].Count != 1 || form["grade"].Count != 1 || form["sourceKey"].Count != 1 ||
            !int.TryParse(form["grade"], NumberStyles.None, CultureInfo.InvariantCulture, out var grade))
            throw new ExtractionException("invalid_request");
        var images = await ReadImagesAsync(form, ct);
        var upload = new ExtractionUpload(form["studentId"].ToString(), grade, form["sourceKey"].ToString(), images);
        return upload;
    }

    /// <summary>An absent <c>start</c> queues the job; only <c>start=manual</c> defers it, and other values are rejected before the body is read.</summary>
    private static bool ManualStart(IQueryCollection query)
    {
        if (!query.TryGetValue("start", out var start)) return false;
        if (start is [ "manual" ]) return true;
        throw new ExtractionException("invalid_request");
    }

    private static async Task<IFormCollection> ReadUploadFormAsync(HttpContext http, CancellationToken ct)
    {
        if (http.Request.ContentLength > UploadBudget) throw new ExtractionException("request_too_large", 413);
        if (!http.Request.HasFormContentType || http.Request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) != true)
            throw new ExtractionException("multipart_required", 415);
        return await ReadMultipartFormAsync(http, ct);
    }

    private static Task<IFormCollection> ReadMultipartFormAsync(HttpContext http, CancellationToken ct)
    {
        var feature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = UploadBudget;

        var options = new FormOptions
        {
            MultipartBodyLengthLimit = Rules.MaxImageBytes,
            ValueLengthLimit = FormValueLengthLimit,
            ValueCountLimit = FormValueCountAllowance + Rules.MaxSources,
            MultipartHeadersLengthLimit = FormHeadersLengthLimit
        };
        return new FormFeature(http.Request, options).ReadFormAsync(ct);
    }

    private static async Task<List<ExtractionImage>> ReadImagesAsync(IFormCollection form, CancellationToken ct)
    {
        if (form.Files.Count is < 1 or > Rules.MaxSources || form.Files.Any(f => f.Name is not ("images" or "images[]") ||
                f.Length is 0 or > Rules.MaxImageBytes || f.ContentType is not ("image/jpeg" or "image/png")))
            throw new ExtractionException("invalid_request");
        var images = new List<ExtractionImage>();
        foreach (var file in form.Files)
        {
            await using var stream = file.OpenReadStream();
            var content = new byte[checked((int)file.Length)];
            try { await stream.ReadExactlyAsync(content, ct); }
            catch (EndOfStreamException) { throw new ExtractionException("invalid_request"); }
            images.Add(new() { Content = content, ContentType = file.ContentType });
        }
        return images;
    }

    private static async Task<T> BodyAsync<T>(HttpContext http, CancellationToken ct)
    {
        if (http.Request.ContentType?.Split(';')[0].Trim() != "application/json") throw new ExtractionException("json_required", 415);
        if (http.Request.ContentLength > JsonBudget) throw new ExtractionException("request_too_large", 413);
        using var body = new MemoryStream();
        var buffer = new byte[JsonReadBufferBytes];
        while (true)
        {
            var count = await http.Request.Body.ReadAsync(buffer, ct);
            if (count == 0) break;
            if (body.Length + count > JsonBudget) throw new ExtractionException("request_too_large", 413);
            await body.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        return JsonSerializer.Deserialize<T>(body.GetBuffer().AsSpan(0, checked((int)body.Length)), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new ExtractionException("invalid_request");
    }

    private static IResult Ok(object data) => Results.Json(new { success = true, data });
    private static IResult Accepted(object data) => Results.Json(new { success = true, data }, statusCode: StatusCodes.Status202Accepted);

    // Source IDs survive orientation repairs. Versioned crop addresses remain immutable.
    internal static IResult Image(HttpContext http, (byte[] Bytes, string ContentType) image, bool mutable = false)
    {
        http.Response.Headers.CacheControl = mutable ? "private, no-store" : ImmutableImageCacheControl;
        return Results.File(image.Bytes, image.ContentType);
    }

    // Versioned crop and revision addresses are immutable. Authorization and identity lookup happen
    // first; a matching If-None-Match then returns 304 before any object storage read. The immutable
    // cache policy and ETag are written only after the read succeeds, so error responses stay uncached.
    internal static async Task<IResult> ImmutableImage(HttpContext http, Emenda.Host.Services.Extraction.ExtractionService.PreparedImage image, CancellationToken ct)
    {
        var tag = new EntityTagHeaderValue(image.ETag);
        if (NotModified(http, tag))
        {
            http.Response.Headers.CacheControl = ImmutableImageCacheControl;
            http.Response.GetTypedHeaders().ETag = tag;
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        var content = await image.Read(ct);
        http.Response.GetTypedHeaders().ETag = tag;
        return Image(http, content);
    }

    internal static bool NotModified(HttpContext http, EntityTagHeaderValue tag) =>
        EntityTagHeaderValue.TryParseList(http.Request.Headers.IfNoneMatch.Select(value => value ?? string.Empty).ToArray(), out var conditions)
        && conditions.Any(value => value == EntityTagHeaderValue.Any || value.Compare(tag, useStrongComparison: false));
    private static IResult Error(string code, int status) => Results.Json(new { success = false, errorCode = code }, statusCode: status);
}
