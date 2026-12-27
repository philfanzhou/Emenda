using System.Buffers;

namespace Emenda.Common.Oss;

/// <summary>Reads an image within its byte budget. The caller owns the stream.</summary>
public static class ImageBytes
{
    public static async Task<byte[]?> ReadAsync(Stream stream, int limit, CancellationToken ct, long? length = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!length.HasValue && stream.CanSeek) length = stream.Length - stream.Position;
        if (length is long size)
        {
            if (size < 0 || size > limit) return null;
            var bytes = new byte[(int)size];
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct);
            if (count != size) throw new EndOfStreamException("Truncated image.");
            if (await stream.ReadAsync(new byte[1], ct) != 0) return null;
            return bytes;
        }

        using var memory = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int count;
            while ((count = await stream.ReadAsync(buffer, ct)) > 0)
            {
                if (memory.Length + count > limit) return null;
                memory.Write(buffer, 0, count);
            }
            return memory.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
