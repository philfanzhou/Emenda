namespace Emenda.Common.Oss;

public interface IStreamingObjectReader
{
    Task<long?> GetObjectSizeAsync(string objectPath, CancellationToken ct);
    Task ReadAsync(string objectPath, Func<Stream, CancellationToken, Task> consume, CancellationToken ct);
}

public static class ObjectReader
{
    public static async Task<long?> GetObjectSizeAsync(this IOssService storage, string objectPath, CancellationToken ct)
    {
        if (storage is IStreamingObjectReader reader) return await reader.GetObjectSizeAsync(objectPath, ct);
        await using var source = await storage.DownloadAsync(objectPath);
        return source.CanSeek ? source.Length : null;
    }

    public static async Task ReadObjectAsync(this IOssService storage, string objectPath,
        Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
    {
        if (storage is IStreamingObjectReader reader)
        {
            await reader.ReadAsync(objectPath, consume, ct);
            return;
        }
        await using var source = await storage.DownloadAsync(objectPath);
        await consume(source, ct);
    }
}
