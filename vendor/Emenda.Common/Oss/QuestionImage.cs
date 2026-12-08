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

    private const int MaxSide = 8192;
    private const long MaxPixels = 16_000_000;
    private const int Gap = 16;

    /// <summary>
    /// Places the parts on one white canvas, row by row, entries of a row left to right. Within the shared decoder
    /// bounds every input pixel is kept. A larger layout is scaled down uniformly (gaps included) to fit; if that
    /// needs a scale below <paramref name="minScale"/>, null is returned before any part is decoded.
    /// </summary>
    public static (byte[] Bytes, int Width, int Height, double Scale)? Compose(
        IReadOnlyList<(byte[] Bytes, int Width, int Height)> parts, IReadOnlyList<List<int>> rows, double minScale,
        CancellationToken ct = default)
    {
        var natural = Layout(parts.Select(p => (p.Width, p.Height)).ToArray(), rows, Gap);
        var scale = Math.Min(1d, Math.Min(MaxSide / (double)natural.Width, MaxSide / (double)natural.Height));
        scale = Math.Min(scale, Math.Sqrt(MaxPixels / ((double)natural.Width * natural.Height)));
        if (scale < minScale) return null;
        // Rounding down keeps every scaled term, and so the canvas, within the bounds the scale was chosen for.
        var sizes = parts.Select(p => scale < 1
            ? (Math.Max(1, (int)(p.Width * scale)), Math.Max(1, (int)(p.Height * scale))) : (p.Width, p.Height)).ToArray();
        var gap = scale < 1 ? (int)(Gap * scale) : Gap;
        var (width, height, rowHeights) = Layout(sizes, rows, gap);
        if (width is < 1 or > MaxSide || height is < 1 or > MaxSide || width * height > MaxPixels) return null;

        ImageDecoderPolicy.EnsureInitialized();
        using var canvas = new MagickImage(MagickColors.White, (uint)width, (uint)height);
        var y = 0L;
        for (var row = 0; row < rows.Count; row++)
        {
            var x = 0L;
            foreach (var index in rows[row])
            {
                ct.ThrowIfCancellationRequested();
                using var part = new MagickImage(parts[index].Bytes);
                if (part.Width != parts[index].Width || part.Height != parts[index].Height)
                    throw new InvalidDataException("Part dimensions do not match.");
                var (w, h) = sizes[index];
                if (part.Width != w || part.Height != h)
                    part.Resize(new MagickGeometry((uint)w, (uint)h) { IgnoreAspectRatio = true });
                canvas.Composite(part, (int)x, (int)y, CompositeOperator.Over);
                x += w + gap;
            }
            y += rowHeights[row] + gap;
        }
        canvas.Strip();
        return (canvas.ToByteArray(MagickFormat.Png), (int)width, (int)height, scale);
    }

    private static (long Width, long Height, long[] RowHeights) Layout(
        IReadOnlyList<(int Width, int Height)> sizes, IReadOnlyList<List<int>> rows, int gap)
    {
        var width = rows.Max(row => row.Sum(i => (long)sizes[i].Width) + (row.Count - 1L) * gap);
        var rowHeights = rows.Select(row => (long)row.Max(i => sizes[i].Height)).ToArray();
        return (width, rowHeights.Sum() + (rows.Count - 1L) * gap, rowHeights);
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
