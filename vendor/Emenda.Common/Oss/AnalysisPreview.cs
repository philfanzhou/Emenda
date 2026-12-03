using System.Globalization;

namespace Emenda.Common.Oss;

/// <summary>Pixel budget shared by every analysis of the same worksheet.</summary>
public sealed record AnalysisPreview
{
    // Input validation already bounds every source to this area.
    public const int SinglePagePixels = 16_000_000;
    public const int WorksheetPixels = 30 * 1920 * 2560;
    public const int MaxPagesPerRequest = 30;
    public int MaxPixels { get; }
    private AnalysisPreview(int maxPixels) => MaxPixels = maxPixels;

    public static AnalysisPreview ForWorksheet(IEnumerable<long> sourceAreas)
    {
        // A revision can select any 30 supplemented pages. Budget the largest possible subset.
        var areas = sourceAreas.OrderDescending().Take(MaxPagesPerRequest).Reverse().ToArray();
        if (areas.Length == 0 || areas[0] <= 0) throw new ArgumentException("Expected positive page areas.");
        long remaining = WorksheetPixels;
        for (var i = 0; i < areas.Length; i++)
        {
            var share = (int)Math.Min(SinglePagePixels, remaining / (areas.Length - i));
            if (areas[i] >= share) return new(share);
            // A small original uses only its own pixels. Larger pages share the remainder.
            remaining -= areas[i];
        }
        return new(SinglePagePixels);
    }

    public (uint Width, uint Height) Dimensions(uint width, uint height)
    {
        var area = (long)width * height;
        if (area <= MaxPixels) return (width, height);
        var scale = Math.Sqrt((double)MaxPixels / area);
        return (Math.Max(1, (uint)(width * scale)), Math.Max(1, (uint)(height * scale)));
    }

    public string ObjectPath(Guid job, string sha256, string contentType)
    {
        if (!IsHash(sha256)) throw new InvalidDataException("Invalid analysis source hash.");
        var extension = contentType switch { "image/jpeg" => "jpg", "image/png" => "png", _ => throw new InvalidDataException("Invalid image type.") };
        return $"mistakes/extractions/{job:N}/analysis-v2/{MaxPixels.ToString(CultureInfo.InvariantCulture)}-{sha256}.{extension}";
    }

    public static bool IsObjectPath(string path) => path.Split('/') is [_, _, var owner, _, _] &&
        Guid.TryParseExact(owner, "N", out var job) && IsObjectPath(job, path);

    private static readonly HashSet<string> LegacyPixelBudgets = Enumerable.Range(1, MaxPagesPerRequest)
        .Select(n => Math.Min(1920 * 2560, 30 * 1280 * 1707 / n).ToString(CultureInfo.InvariantCulture))
        .ToHashSet(StringComparer.Ordinal);

    private static bool IsPixelBudget(string value) => LegacyPixelBudgets.Contains(value) ||
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var pixels)
        && pixels >= WorksheetPixels / MaxPagesPerRequest && pixels <= SinglePagePixels
        && value == pixels.ToString(CultureInfo.InvariantCulture);

    public static bool IsObjectPath(Guid job, string path)
    {
        if (path.Split('/') is not ["mistakes", "extractions", var owner, var version, var file] || owner != job.ToString("N")) return false;
        var parts = file.Split('-', '.');
        if (parts.Length != 3 || !IsHash(parts[1])) return false;
        return version switch
        {
            "analysis-v1" => parts[0] is "4" or "12" or "30" && parts[2] == "jpg",
            "analysis-v2" => IsPixelBudget(parts[0]) && parts[2] is "jpg" or "png",
            _ => false
        };
    }

    private static bool IsHash(ReadOnlySpan<char> value) => value.Length == 64 && !value.ContainsAnyExcept("0123456789abcdef");
}
