using System.Buffers.Binary;
using ImageMagick;

namespace Emenda.Common.Oss;

/// <summary>Bounded, upright question images; retained originals are never rewritten.</summary>
public static class QuestionImage
{
    public sealed record Metadata(int Width, int Height, int DisplayWidth, int DisplayHeight, int? Orientation);

    public static Metadata Inspect(byte[] bytes, string contentType, int maxEncodedBytes = 15 * 1024 * 1024)
    {
        if (bytes.Length == 0 || bytes.Length > maxEncodedBytes) throw new ArgumentException("Invalid image size.");
        var png = bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var jpeg = bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 });
        if (!(contentType == "image/png" && png || contentType == "image/jpeg" && jpeg))
            throw new ArgumentException("Image signature does not match its media type.");
        ImageDecoderPolicy.EnsureInitialized();
        using var images = new MagickImageCollection();
        images.Ping(bytes, new MagickReadSettings { FrameCount = 2 });
        if (images.Count != 1) throw new ArgumentException("Exactly one image frame is required.");
        var image = images[0];
        if (image.Width is 0 or > 8192 || image.Height is 0 or > 8192 || (long)image.Width * image.Height > 16_000_000)
            throw new ArgumentException("Image exceeds pixel bounds.");
        var orientation = image.Orientation == Orientation.Undefined ? (int?)null : (int)image.Orientation;
        if (orientation is < 1 or > 8) throw new ArgumentException("Invalid image orientation.");
        var w = checked((int)image.Width);
        var h = checked((int)image.Height);
        return new(w, h, orientation is >= 5 and <= 8 ? h : w, orientation is >= 5 and <= 8 ? w : h, orientation);
    }

    public static byte[] Preview(byte[] bytes, AnalysisPreview profile)
    {
        ImageDecoderPolicy.EnsureInitialized();
        using var image = new MagickImage(bytes);
        var png = image.Format == MagickFormat.Png;
        var upright = image.Orientation is Orientation.Undefined or Orientation.TopLeft;
        image.AutoOrient();
        var (width, height) = profile.Dimensions(image.Width, image.Height);
        if (width != image.Width || height != image.Height)
            image.Resize(new MagickGeometry(width, height) { IgnoreAspectRatio = true });
        else if (upright)
        {
            if (png && IsPlainPng(bytes)) return bytes;
            if (!png && CleanJpeg(bytes) is { } clean) return clean;
        }

        image.Strip();
        if (png) return image.ToByteArray(MagickFormat.Png);
        image.Quality = 85;
        return image.ToByteArray(MagickFormat.Jpeg);
    }

    // Copy compressed scans verbatim and omit metadata (e.g. EXIF/ICC) and trailing data.
    // For uncommon marker layouts let the image library produce a clean encoding.
    private static byte[]? CleanJpeg(byte[] bytes)
    {
        if (bytes.Length < 4 || bytes[0] != 0xff || bytes[1] != 0xd8) return null;
        var offset = 2;
        var keep = 0;
        using var output = new MemoryStream();
        while (offset + 1 < bytes.Length && bytes[offset] == 0xff)
        {
            var start = offset;
            while (offset < bytes.Length && bytes[offset] == 0xff) offset++;
            if (offset == bytes.Length) return null;
            var marker = bytes[offset++];
            if (marker == 0xd9)
            {
                if (keep == 0) return offset == bytes.Length ? bytes : bytes[..offset];
                output.Write(bytes.AsSpan(keep, offset - keep));
                return output.ToArray();
            }
            if (offset + 2 > bytes.Length) return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));
            if (length < 2 || length > bytes.Length - offset) return null;
            var jfif = marker == 0xe0 && length == 16 && bytes.AsSpan(offset + 2, 5).SequenceEqual("JFIF\0"u8)
                && bytes[offset + 14] == 0 && bytes[offset + 15] == 0;
            // APP14 can control the colour transform; let the decoder handle it.
            if (marker == 0xee) return null;
            if (!jfif && (marker is >= 0xe0 and <= 0xef or 0xfe))
            {
                output.Write(bytes.AsSpan(keep, start - keep));
                keep = offset + length;
            }
            offset += length;
            if (marker != 0xda) continue;
            // Entropy data escapes FF as FF00. Restart markers also belong to the scan.
            while (offset < bytes.Length)
            {
                var delta = bytes.AsSpan(offset).IndexOf((byte)0xff);
                if (delta < 0) return null;
                offset += delta;
                var next = offset + 1;
                while (next < bytes.Length && bytes[next] == 0xff) next++;
                if (next == bytes.Length) return null;
                if (bytes[next] != 0 && bytes[next] is not (>= 0xd0 and <= 0xd7)) break;
                offset = next + 1;
            }
        }
        return null;
    }

    private static bool IsPlainPng(byte[] bytes)
    {
        for (var offset = 8; offset + 12 <= bytes.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset));
            if (length > bytes.Length - offset - 12) return false;
            var type = bytes.AsSpan(offset + 4, 4);
            offset += (int)length + 12;
            if (type.SequenceEqual("IEND"u8)) return length == 0 && offset == bytes.Length;
            if (!type.SequenceEqual("IHDR"u8) && !type.SequenceEqual("PLTE"u8) && !type.SequenceEqual("IDAT"u8) && !type.SequenceEqual("tRNS"u8))
                return false;
        }
        return false;
    }

    public static (byte[] Bytes, int Width, int Height) Crop(byte[] bytes, double x0, double y0, double x1, double y1)
    {
        if (!double.IsFinite(x0) || !double.IsFinite(y0) || !double.IsFinite(x1) || !double.IsFinite(y1) ||
            x0 < 0 || y0 < 0 || x1 > 1 || y1 > 1 || x0 >= x1 || y0 >= y1)
            throw new ArgumentException("Invalid image region.");
        ImageDecoderPolicy.EnsureInitialized();
        using var image = new MagickImage(bytes);
        image.AutoOrient();
        var left = (int)Math.Floor(x0 * image.Width);
        var top = (int)Math.Floor(y0 * image.Height);
        var right = Math.Min((int)image.Width, (int)Math.Ceiling(x1 * image.Width));
        var bottom = Math.Min((int)image.Height, (int)Math.Ceiling(y1 * image.Height));
        var width = right - left;
        var height = bottom - top;
        image.Crop(new MagickGeometry(left, top, (uint)width, (uint)height));
        image.ResetPage();
        image.Strip();
        return (image.ToByteArray(MagickFormat.Png), width, height);
    }
}
