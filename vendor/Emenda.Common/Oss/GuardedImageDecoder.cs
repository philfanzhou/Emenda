using System.Buffers.Binary;

namespace Emenda.Common.Oss;

/// <summary>
/// Checks physical BigTIFF directory bounds before automatic image decoding.
/// Callers must not modify the input concurrently. The caller retains stream ownership.
/// </summary>
public static class GuardedImageDecoder
{
    public static DecodedImage Load(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        ValidateBigTiff(stream);
        return new DecodedImage(bytes);
    }

    internal static void ValidateBigTiff(Stream stream, CancellationToken cancellationToken = default)
    {
        var start = stream.Position;
        try
        {
            var length = (ulong)(stream.Length - start);
            if (length < 4) return;
            Span<byte> header = stackalloc byte[16];
            ReadExactly(stream, header[..4]);
            var littleEndian = header[0] == 0x49 && header[1] == 0x49;
            if (!littleEndian && !(header[0] == 0x4d && header[1] == 0x4d)) return;
            if (ReadUInt16(header[2..4], littleEndian) != 43) return;
            if (length < 16) throw InvalidDirectory();
            ReadExactly(stream, header[4..]);
            if (ReadUInt16(header[4..6], littleEndian) != 8 || ReadUInt16(header[6..8], littleEndian) != 0)
                throw InvalidDirectory();

            var offset = ReadUInt64(header[8..], littleEndian);
            var directories = 0;
            Span<byte> value = stackalloc byte[8];
            while (offset != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Check by subtraction/division before computing count * 20 or adding offsets.
                if (offset > length || length - offset < 16) throw InvalidDirectory();
                stream.Position = start + (long)offset;
                ReadExactly(stream, value);
                var count = ReadUInt64(value, littleEndian);
                var remaining = length - offset - 8;
                if (count > (remaining - 8) / 20) throw InvalidDirectory();
                stream.Position = start + (long)(offset + 8 + count * 20);
                ReadExactly(stream, value);
                var next = ReadUInt64(value, littleEndian);
                if (next != 0 && next <= offset) throw InvalidDirectory();
                offset = next;
                // Match the decoder's existing forward-only main IFD chain limit.
                if (++directories >= 65534) throw InvalidDirectory();
            }
        }
        finally
        {
            stream.Position = start;
        }
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);

    private static ulong ReadUInt64(ReadOnlySpan<byte> bytes, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt64BigEndian(bytes);

    private static void ReadExactly(Stream stream, Span<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var count = stream.Read(bytes);
            if (count == 0) throw InvalidDirectory();
            bytes = bytes[count..];
        }
    }

    private static InvalidDataException InvalidDirectory() => new("Invalid BigTIFF directory structure.");
}
