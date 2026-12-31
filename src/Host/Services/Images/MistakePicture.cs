using Emenda.Common.Oss;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Images;

// Only the HTTP boundary streams directly. Review and MCP need bounded bytes for hashing or embedding.
internal sealed class MistakePicture
{
    private readonly byte[]? bytes;
    private readonly IOssService? storage;
    private readonly string? path;
    internal string ContentType { get; }

    private MistakePicture(string type, byte[]? bytes, IOssService? storage, string? path)
        => (ContentType, this.bytes, this.storage, this.path) = (type, bytes, storage, path);

    internal static MistakePicture Buffered(byte[] bytes, string type) => new(type, bytes, null, null);
    internal static MistakePicture Stored(IOssService storage, string path, string type) => new(type, null, storage, path);

    internal IResult ToResponse(CancellationToken ct) => bytes is not null
        ? Results.File(bytes, ContentType)
        : new StreamedObjectResult(storage!, path!, ContentType, ct);

    internal async Task<byte[]> ReadBytesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (bytes is not null) return bytes;
        byte[]? result = null;
        try
        {
            await storage!.ReadObjectAsync(path!, async (source, token) =>
            {
                result = await ImageBytes.ReadAsync(source, MistakeImageReader.MaxLegacyBytes, token);
            }, ct);
        }
        catch (FileNotFoundException) { throw new ExtractionException("not_found", 404); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or Minio.Exceptions.MinioException)
        {
            ct.ThrowIfCancellationRequested();
            throw new ExtractionException("image_unavailable", 503);
        }
        ct.ThrowIfCancellationRequested();
        return result is { Length: > 0 } ? result : throw new ExtractionException("image_unavailable", 503);
    }
}
