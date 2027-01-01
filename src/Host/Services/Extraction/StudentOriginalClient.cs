using System.Net.Http.Headers;
using System.Text.Json;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

public sealed record OriginalContent(Guid ImageId, string MimeType, long ByteLength, string ContentSha256,
    long Revision, int Width, int Height, string? OrientationStatus = null);

public interface IStudentOriginals
{
    bool Enrolled(string student);
    Task<Guid> AttachAsync(string student, Guid job, ExtractionSource source, byte[] bytes, CancellationToken ct);
    Task<byte[]> ReadAsync(string student, Guid job, Guid image, ExtractionSource source, CancellationToken ct);
    Task<OriginalContent> CurrentAsync(string student, Guid job, Guid image, CancellationToken ct);
    Task<OriginalContent> ReplaceAsync(string student, Guid job, Guid image, long expectedRevision, byte[] bytes, string type, CancellationToken ct);
    Task ReleaseAsync(string student, Guid job, Guid image, CancellationToken ct);
}

public sealed class StudentOriginalClient(HttpClient http, StudentOriginalSettings settings) : IStudentOriginals
{
    private const int EnvelopeBufferBytes = 8192;
    private const int RequestTimeoutSeconds = 30;
    private const int ServiceUnavailableStatus = 503;
    private const string BearerScheme = "Bearer";
    private const string SourceBytesConflict = "source_bytes_conflict";

    public bool Enrolled(string student) => settings.Students.Contains(student);

    private sealed record Receipt(Guid ImageId, string MimeType, long ByteLength, string Sha256,
        string? UploadSha256, string? ContentSha256, long? Revision);
    private sealed record Envelope(bool Success, Receipt? Data);

    public async Task<Guid> AttachAsync(string student, Guid job, ExtractionSource source, byte[] bytes, CancellationToken ct)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(source.ContentType);
        var body = await ExchangeAsync(HttpMethod.Post, student, job, null, content, null, EnvelopeBufferBytes, ct, source.Id);
        var receipt = Parse(body).Data;
        if (receipt is null || receipt.ImageId == Guid.Empty || (receipt.UploadSha256 ?? receipt.Sha256) != source.Sha256 ||
            receipt.Revision is <= 0 || (receipt.Revision is null or 1 && (receipt.MimeType != source.ContentType ||
            receipt.ByteLength != source.Length || (receipt.ContentSha256 ?? receipt.Sha256) != source.Sha256))) throw Invalid();
        return receipt.ImageId;
    }

    public async Task<byte[]> ReadAsync(string student, Guid job, Guid image, ExtractionSource source, CancellationToken ct)
    {
        if (source.Length is <=0 or >Rules.MaxImageBytes) throw Invalid();
        var data = await ExchangeAsync(HttpMethod.Get,student,job,image,null,source.ContentType,source.Length,ct,
            suffix: source.ImageRevision.HasValue ? $"?revision={source.ImageRevision}" : "");
        if (data.LongLength != source.Length || Payload.HashBytes(data) != source.Sha256) throw new ExtractionException(SourceBytesConflict, ServiceUnavailableStatus);
        return data;
    }

    private static OriginalContent Content(byte[] response, Guid image)
    {
        try
        {
            var data = JsonSerializer.Deserialize<ContentEnvelope>(response, Payload.Json);
            if (data?.Data?.OrientationStatus is string status && status != "complete")
                throw status == "failed" ? new ExtractionException("invalid_image",422)
                    : new ExtractionException("orientation_pending",503);
            if (data is not { Success: true, Data: { Revision: > 0, Width: > 0, Height: > 0, ByteLength: > 0 } value }
                || value.ImageId != image || value.ContentSha256?.Length != 64 ||
                value.ByteLength > Rules.MaxImageBytes || value.MimeType is not ("image/jpeg" or "image/png"))
                throw Invalid();
            return value;
        }
        catch (JsonException) { throw Invalid(); }
    }

    private sealed record ContentEnvelope(bool Success, OriginalContent? Data);

    public async Task<OriginalContent> CurrentAsync(string student, Guid job, Guid image, CancellationToken ct) =>
        Content(await ExchangeAsync(HttpMethod.Get, student, job, image, null, null,
            EnvelopeBufferBytes, ct, suffix: "/metadata"), image);

    public async Task<OriginalContent> ReplaceAsync(string student, Guid job, Guid image, long expectedRevision,
        byte[] bytes, string type, CancellationToken ct)
    {
        using var body = new ByteArrayContent(bytes);
        body.Headers.ContentType = new(type);
        var result = Content(await ExchangeAsync(HttpMethod.Put, student, job, image, body, null,
            EnvelopeBufferBytes, ct, suffix: $"/content?expectedRevision={expectedRevision}"), image);
        if (result.ByteLength != bytes.LongLength || result.ContentSha256 != Payload.HashBytes(bytes)
            || result.MimeType != type || result.Revision != expectedRevision + 1) throw Invalid();
        return result;
    }

    public async Task ReleaseAsync(string student, Guid job, Guid image, CancellationToken ct) =>
        Parse(await ExchangeAsync(HttpMethod.Delete,student,job,image,null,null,EnvelopeBufferBytes,ct));

    private static Envelope Parse(byte[] bytes)
    {
        try { return JsonSerializer.Deserialize<Envelope>(bytes, Payload.Json) is {Success:true} envelope ? envelope : throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }
    private static ExtractionException Invalid() => new("student_original_unavailable", ServiceUnavailableStatus);

    private async Task<byte[]> ExchangeAsync(HttpMethod method, string student, Guid job, Guid? image, HttpContent? content,
        string? expectedType, long limit, CancellationToken ct, Guid? requestId = null, string suffix = "")
    {
        if (settings.BaseUri is null || !StudentOriginalSettings.ValidStudent(student) || job == Guid.Empty || image == Guid.Empty) throw Invalid();
        var path = $"api/students/{student}/emenda-jobs/{job:D}/originals" + (image.HasValue ? $"/{image:D}" : "");
        using var request = new HttpRequestMessage(method,new Uri(settings.BaseUri,path + suffix)) {Content=content};
        if (requestId.HasValue) request.Headers.Add("Idempotency-Key", requestId.Value.ToString("D"));
        request.Headers.Authorization = new AuthenticationHeaderValue(BearerScheme,settings.Sign());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(RequestTimeoutSeconds));
        try
        {
            using var response = await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
                throw new ExtractionException(method == HttpMethod.Post ? "duplicate_upload" : "revision_conflict", 409);
            if (!response.IsSuccessStatusCode || expectedType is not null && response.Content.Headers.ContentType?.MediaType != expectedType ||
                response.Content.Headers.ContentLength > limit) throw Invalid();
            await response.Content.LoadIntoBufferAsync(limit,timeout.Token);
            return await response.Content.ReadAsByteArrayAsync(timeout.Token);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !ct.IsCancellationRequested) { throw Invalid(); }
    }
}
