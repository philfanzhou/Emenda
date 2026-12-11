using ImageMagick;

namespace Emenda.Common.Oss;

/// <summary>Bounded, upright question images; retained originals are never rewritten.</summary>
public static class QuestionImage
{
    public sealed record Metadata(int Width, int Height, int DisplayWidth, int DisplayHeight, int? Orientation);

    public static Metadata Inspect(byte[] bytes, string contentType, int maxEncodedBytes = 15 * 1024 * 1024) =>
        Inspect(bytes, contentType, maxEncodedBytes, MaxSide, MaxPixels);

    public static Metadata Inspect(byte[] bytes, string contentType, int maxEncodedBytes, int maxEdge, long maxPixels)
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
        if (image.Width == 0 || image.Height == 0 || image.Width > maxEdge || image.Height > maxEdge || (long)image.Width * image.Height > maxPixels)
            throw new PixelBoundsException();
        var orientation = image.Orientation == Orientation.Undefined ? (int?)null : (int)image.Orientation;
        if (orientation is < 1 or > 8) throw new ArgumentException("Invalid image orientation.");
        var w = checked((int)image.Width);
        var h = checked((int)image.Height);
        return new(w, h, orientation is >= 5 and <= 8 ? h : w, orientation is >= 5 and <= 8 ? w : h, orientation);
    }

    public sealed class PixelBoundsException() : ArgumentException("Image exceeds pixel bounds.");

    public const int MaxSide = 8192;
    public const long MaxPixels = 16_000_000;
    private const int Gap = 16;

    /// <summary>A part's cut disagrees with the page size it was planned from; carries the decoded upright size.</summary>
    public sealed class PageSizeMismatchException(int width, int height)
        : Exception("Planned part size does not match the image.")
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
    }

    /// <summary>Where each part goes on a picture's canvas, at one uniform scale.</summary>
    public sealed record PictureLayout(double Scale, int Gap, IReadOnlyList<(int Width, int Height)> Sizes,
        IReadOnlyList<List<int>> Rows, int Width, int Height);

    /// <summary>
    /// Plans a picture of parts with the given natural pixel sizes, row by row, entries of a row left to right. Within
    /// the shared decoder bounds every pixel is kept; a larger layout is scaled down uniformly (gaps included) to fit,
    /// and never above <paramref name="maxScale"/>. The caller judges legibility from the resulting scale. Nothing is
    /// decoded.
    /// </summary>
    public static PictureLayout Plan(IReadOnlyList<(int Width, int Height)> natural, IReadOnlyList<List<int>> rows,
        double maxScale = 1)
    {
        var (width, height, _) = Layout(natural, rows, Gap);
        var scale = maxScale;
        // Rounding down keeps each scaled term within its share, but a part never shrinks below one pixel, so very
        // thin parts can still push the canvas over; then lower the scale by the remaining overshoot and plan again.
        // A layout of one-pixel parts without gaps always fits, so this ends.
        for (var attempt = 0; ; attempt++)
        {
            scale = Math.Min(scale, Math.Min(MaxSide / (double)width, MaxSide / (double)height));
            scale = Math.Min(scale, Math.Sqrt(MaxPixels / ((double)width * height)));
            var current = scale;
            var sizes = natural.Select(p => current < 1
                ? (Math.Max(1, (int)(p.Width * current)), Math.Max(1, (int)(p.Height * current))) : (p.Width, p.Height)).ToArray();
            // Parts stay visibly separated however far the picture is reduced.
            var gap = scale < 1 ? Math.Max(2, (int)(Gap * scale)) : Gap;
            var (w, h, _) = Layout(sizes, rows, gap);
            if (w is >= 1 and <= MaxSide && h is >= 1 and <= MaxSide && w * h <= MaxPixels)
                return new(scale, gap, sizes, rows, (int)w, (int)h);
            if (attempt == 64) throw new ArgumentException("Picture layout cannot fit the image bounds.");
            (width, height) = ((long)Math.Ceiling(w / scale), (long)Math.Ceiling(h / scale));
            scale *= 0.999;
        }
    }

    /// <summary>The pixel size <see cref="Crop"/> cuts from an upright image of the given size.</summary>
    public static (int Width, int Height) CropSize(int width, int height, double x0, double y0, double x1, double y1)
    {
        var left = (int)Math.Floor(x0 * width);
        var top = (int)Math.Floor(y0 * height);
        return (Math.Min(width, (int)Math.Ceiling(x1 * width)) - left, Math.Min(height, (int)Math.Ceiling(y1 * height)) - top);
    }

    /// <summary>
    /// Decodes one original once and cuts each region at its planned size, as PNG. Memory stays bounded by one
    /// decoded original (within the 16 MP upload bound) and one region at full resolution, whatever the page count.
    /// </summary>
    public static List<byte[]> CropParts(byte[] original,
        IReadOnlyList<(double X0, double Y0, double X1, double Y1, int Width, int Height)> parts, double scale = 1,
        CancellationToken ct = default)
    {
        ImageDecoderPolicy.EnsureInitialized();
        using var image = new MagickImage(original);
        image.AutoOrient();
        var result = new List<byte[]>(parts.Count);
        foreach (var part in parts)
        {
            ct.ThrowIfCancellationRequested();
            ValidateRegion(part.X0, part.Y0, part.X1, part.Y1);
            // Copy only the region's pixels, never a second full page.
            var (width, height) = CropSize((int)image.Width, (int)image.Height, part.X0, part.Y0, part.X1, part.Y1);
            using var crop = image.CloneArea(new MagickGeometry((int)Math.Floor(part.X0 * image.Width),
                (int)Math.Floor(part.Y0 * image.Height), (uint)width, (uint)height));
            crop.ResetPage();
            // The plan comes from recorded page sizes with this same rounding, so the cut at the planned scale gives
            // exactly the planned size. Any difference means the record does not match the image; never stretch it.
            var (expectedWidth, expectedHeight) = scale < 1
                ? (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale))) : (width, height);
            if (expectedWidth != part.Width || expectedHeight != part.Height)
                throw new PageSizeMismatchException((int)image.Width, (int)image.Height);
            // A uniform scale rounds each side down on its own, so the exact size is set explicitly.
            if (crop.Width != part.Width || crop.Height != part.Height)
                crop.Resize(new MagickGeometry((uint)part.Width, (uint)part.Height) { IgnoreAspectRatio = true });
            crop.Strip();
            result.Add(crop.ToByteArray(MagickFormat.Png));
        }
        return result;
    }

    /// <summary>Places parts already cut at the planned sizes on one white canvas.</summary>
    public static (byte[] Bytes, int Width, int Height) Compose(IReadOnlyList<byte[]> parts, PictureLayout layout,
        CancellationToken ct = default)
    {
        var rowHeights = Layout(layout.Sizes, layout.Rows, layout.Gap).RowHeights;
        ImageDecoderPolicy.EnsureInitialized();
        // The color constructor opens the XC pseudo-image, which the worksheet decoder policy disallows.
        using var canvas = new MagickImage();
        canvas.ReadPixels(new byte[] { 255, 255, 255 }, new PixelReadSettings(1, 1, StorageType.Char, "RGB"));
        canvas.Extent((uint)layout.Width, (uint)layout.Height, MagickColors.White);
        var y = 0L;
        for (var row = 0; row < layout.Rows.Count; row++)
        {
            var x = 0L;
            foreach (var index in layout.Rows[row])
            {
                ct.ThrowIfCancellationRequested();
                using var part = new MagickImage(parts[index]);
                var (w, h) = layout.Sizes[index];
                if (part.Width != w || part.Height != h) throw new InvalidDataException("Part dimensions do not match.");
                canvas.Composite(part, (int)x, (int)y, CompositeOperator.Over);
                x += w + layout.Gap;
            }
            y += rowHeights[row] + layout.Gap;
        }
        canvas.Strip();
        return (canvas.ToByteArray(MagickFormat.Png), layout.Width, layout.Height);
    }

    private static (long Width, long Height, long[] RowHeights) Layout(
        IReadOnlyList<(int Width, int Height)> sizes, IReadOnlyList<List<int>> rows, int gap)
    {
        var width = rows.Max(row => row.Sum(i => (long)sizes[i].Width) + (row.Count - 1L) * gap);
        var rowHeights = rows.Select(row => (long)row.Max(i => sizes[i].Height)).ToArray();
        return (width, rowHeights.Sum() + (rows.Count - 1L) * gap, rowHeights);
    }

    private static void ValidateRegion(double x0, double y0, double x1, double y1)
    {
        if (!double.IsFinite(x0) || !double.IsFinite(y0) || !double.IsFinite(x1) || !double.IsFinite(y1) ||
            x0 < 0 || y0 < 0 || x1 > 1 || y1 > 1 || x0 >= x1 || y0 >= y1)
            throw new ArgumentException("Invalid image region.");
    }

    private static void Cut(IMagickImage<byte> image, double x0, double y0, double x1, double y1)
    {
        var (width, height) = CropSize((int)image.Width, (int)image.Height, x0, y0, x1, y1);
        image.Crop(new MagickGeometry((int)Math.Floor(x0 * image.Width), (int)Math.Floor(y0 * image.Height), (uint)width, (uint)height));
        image.ResetPage();
    }

    public static (byte[] Bytes, int Width, int Height) Crop(byte[] bytes, double x0, double y0, double x1, double y1)
    {
        ValidateRegion(x0, y0, x1, y1);
        ImageDecoderPolicy.EnsureInitialized();
        using var image = new MagickImage(bytes);
        image.AutoOrient();
        Cut(image, x0, y0, x1, y1);
        image.Strip();
        return (image.ToByteArray(MagickFormat.Png), (int)image.Width, (int)image.Height);
    }
}
