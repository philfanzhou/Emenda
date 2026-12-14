using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

public interface IStudentOriginals
{
    bool Enrolled(string student);
    Task<Guid> AttachAsync(string student, Guid job, ExtractionSource source, byte[] bytes, CancellationToken ct);
    Task<byte[]> ReadAsync(string student, Guid job, Guid image, ExtractionSource source, CancellationToken ct);
    Task ReleaseAsync(string student, Guid job, Guid image, CancellationToken ct);
}

public sealed class StudentOriginalClient(HttpClient http, StudentOriginalSettings settings) : IStudentOriginals
{
    private const int EnvelopeBufferBytes = 8192;
    private const int RequestTimeoutSeconds = 30;
    private const int ServiceUnavailableStatus = 503;
    private const string PngContentType = "image/png";
    private const string PngExtension = "png";
    private const string JpegExtension = "jpg";
    private const string BearerScheme = "Bearer";
    private const string SourceBytesConflict = "source_bytes_conflict";

    public bool Enrolled(string student) => settings.Students.Contains(student);

    private sealed record Receipt(Guid ImageId, string ObjectKey, string MimeType, long ByteLength, string Sha256);
    private sealed record Envelope(bool Success, Receipt? Data);

    public async Task<Guid> AttachAsync(string student, Guid job, ExtractionSource source, byte[] bytes, CancellationToken ct)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(source.ContentType);
        var body = await ExchangeAsync(HttpMethod.Post, student, job, null, content, null, EnvelopeBufferBytes, ct);
        var receipt = Parse(body).Data;
        var ext = source.ContentType == PngContentType ? PngExtension : JpegExtension;
        var key = $"uploads/originals/{Payload.HashBytes(Encoding.UTF8.GetBytes(student))}/{source.Sha256}.{ext}";
        if (receipt is null || receipt.ImageId == Guid.Empty || receipt.MimeType != source.ContentType || receipt.ByteLength != source.Length ||
            receipt.Sha256 != source.Sha256 || receipt.ObjectKey != key) throw Invalid();
        return receipt.ImageId;
    }

    public async Task<byte[]> ReadAsync(string student, Guid job, Guid image, ExtractionSource source, CancellationToken ct)
    {
        if (source.Length is <=0 or >Rules.MaxImageBytes) throw Invalid();
        var data = await ExchangeAsync(HttpMethod.Get,student,job,image,null,source.ContentType,source.Length,ct);
        if (data.LongLength != source.Length || Payload.HashBytes(data) != source.Sha256) throw new ExtractionException(SourceBytesConflict, ServiceUnavailableStatus);
        return data;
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
        string? expectedType, long limit, CancellationToken ct)
    {
        if (settings.BaseUri is null || !StudentOriginalSettings.ValidStudent(student) || job == Guid.Empty || image == Guid.Empty) throw Invalid();
        var path = $"api/students/{student}/emenda-jobs/{job:D}/originals" + (image.HasValue ? $"/{image:D}" : "");
        using var request = new HttpRequestMessage(method,new Uri(settings.BaseUri,path)) {Content=content};
        request.Headers.Authorization = new AuthenticationHeaderValue(BearerScheme,settings.Sign());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(RequestTimeoutSeconds));
        try
        {
            using var response = await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
            if (!response.IsSuccessStatusCode || expectedType is not null && response.Content.Headers.ContentType?.MediaType != expectedType ||
                response.Content.Headers.ContentLength > limit) throw Invalid();
            await response.Content.LoadIntoBufferAsync(limit,timeout.Token);
            return await response.Content.ReadAsByteArrayAsync(timeout.Token);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !ct.IsCancellationRequested) { throw Invalid(); }
    }
}
