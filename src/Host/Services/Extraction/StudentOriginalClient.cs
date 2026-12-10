using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

public sealed record WorksheetPage(Guid ImageId, string Sha256, string ContentType, int Length, int Width, int Height, int? Orientation);

public interface IWorksheetReferences
{
    Task<WorksheetPage[]> ResolveAsync(string student, Guid[] pages, Guid? holdFor, CancellationToken ct);
}

public interface IStudentOriginals
{
    bool Enrolled(string student);
    Task<Guid> AttachAsync(string student, Guid job, ExtractionSource source, byte[] bytes, CancellationToken ct);
    Task<byte[]> ReadAsync(string student, Guid job, Guid image, ExtractionSource source, CancellationToken ct);
    Task ReleaseAsync(string student, Guid job, Guid image, CancellationToken ct);
}

public sealed class StudentOriginalClient(HttpClient http, StudentOriginalSettings settings) : IStudentOriginals, IWorksheetReferences
{
    public bool Enrolled(string student) => settings.Students.Contains(student);

    private sealed record Receipt(Guid ImageId, string ObjectKey, string MimeType, long ByteLength, string Sha256);
    private sealed record Envelope(bool Success, Receipt? Data);

    public async Task<WorksheetPage[]> ResolveAsync(string student, Guid[] pages, Guid? holdFor, CancellationToken ct)
    {
        using var content = System.Net.Http.Json.JsonContent.Create(new { pages });
        var bytes = await ExchangeAsync(HttpMethod.Post, student, holdFor, null, content, null, 32768, ct, "/references");
        try
        {
            var envelope = JsonSerializer.Deserialize<PageEnvelope>(bytes, Payload.Json);
            if (envelope is not { Success: true, Data: { } rows } || rows.Any(p => p == null) || !rows.Select(p => p.ImageId).SequenceEqual(pages)
                || rows.Any(p => p.ContentType is not ("image/jpeg" or "image/png") || p.Length is <= 0 or > Rules.MaxImageBytes
                    || p.Width is <= 0 or > 8192 || p.Height is <= 0 or > 8192 || (long)p.Width * p.Height > 16_000_000
                    || p.Orientation is < 1 or > 8 || p.Sha256 is not { Length: 64 } || !p.Sha256.All(char.IsAsciiHexDigitLower)))
                throw Invalid();
            return rows;
        }
        catch (JsonException) { throw Invalid(); }
    }

    private sealed record PageEnvelope(bool Success, WorksheetPage[]? Data);

    public async Task<Guid> AttachAsync(string student, Guid job, ExtractionSource source, byte[] bytes, CancellationToken ct)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(source.ContentType);
        var body = await ExchangeAsync(HttpMethod.Post, student, job, null, content, null, 8192, ct);
        var receipt = Parse(body).Data;
        var ext = source.ContentType == "image/png" ? "png" : "jpg";
        var key = $"uploads/originals/{Payload.HashBytes(Encoding.UTF8.GetBytes(student))}/{source.Sha256}.{ext}";
        if (receipt is null || receipt.ImageId == Guid.Empty || receipt.MimeType != source.ContentType || receipt.ByteLength != source.Length ||
            receipt.Sha256 != source.Sha256 || receipt.ObjectKey != key) throw Invalid();
        return receipt.ImageId;
    }

    public async Task<byte[]> ReadAsync(string student, Guid job, Guid image, ExtractionSource source, CancellationToken ct)
    {
        if (source.Length is <=0 or >Rules.MaxImageBytes) throw Invalid();
        var data = await ExchangeAsync(HttpMethod.Get,student,job,image,null,source.ContentType,source.Length,ct);
        if (data.LongLength != source.Length || Payload.HashBytes(data) != source.Sha256) throw new ExtractionException("source_bytes_conflict",503);
        return data;
    }

    public async Task ReleaseAsync(string student, Guid job, Guid image, CancellationToken ct) =>
        Parse(await ExchangeAsync(HttpMethod.Delete,student,job,image,null,null,8192,ct));

    private static Envelope Parse(byte[] bytes)
    {
        try { return JsonSerializer.Deserialize<Envelope>(bytes, Payload.Json) is {Success:true} envelope ? envelope : throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }
    private static ExtractionException Invalid() => new("student_original_unavailable",503);

    private async Task<byte[]> ExchangeAsync(HttpMethod method, string student, Guid? job, Guid? image, HttpContent? content,
        string? expectedType, long limit, CancellationToken ct, string suffix = "")
    {
        if (settings.BaseUri is null || !StudentOriginalSettings.ValidStudent(student) || job == Guid.Empty || image == Guid.Empty) throw Invalid();
        var path = job.HasValue ? $"api/students/{student}/emenda-jobs/{job:D}/originals" + (image.HasValue ? $"/{image:D}" : suffix)
            : $"api/students/{student}/worksheet-pages/resolve";
        using var request = new HttpRequestMessage(method,new Uri(settings.BaseUri,path)) {Content=content};
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",settings.Sign());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
            if (suffix == "/references" && response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new ExtractionException("invalid_page_reference");
            if (!response.IsSuccessStatusCode || expectedType is not null && response.Content.Headers.ContentType?.MediaType != expectedType ||
                response.Content.Headers.ContentLength > limit) throw Invalid();
            await response.Content.LoadIntoBufferAsync(limit,timeout.Token);
            return await response.Content.ReadAsByteArrayAsync(timeout.Token);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !ct.IsCancellationRequested) { throw Invalid(); }
    }
}
