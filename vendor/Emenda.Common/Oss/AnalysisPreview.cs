using System.Globalization;

namespace Emenda.Common.Oss;

/// <summary>Pixel budget shared by every analysis of the same worksheet.</summary>
public sealed record AnalysisPreview
{
    public const int SinglePagePixels = 1920 * 2560;
    public const int WorksheetPixels = 30 * 1280 * 1707;
    public const int MaxPagesPerRequest = 30;
    public int MaxPixels { get; }
    private AnalysisPreview(int maxPixels) => MaxPixels = maxPixels;

    public static AnalysisPreview ForWorksheet(int pages)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pages);
        // A supplemented worksheet can have >30 pages; a scoped request still sends at most 30.
        return new(Math.Min(SinglePagePixels, WorksheetPixels / Math.Min(pages, MaxPagesPerRequest)));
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

    private static readonly HashSet<string> PixelBudgets = Enumerable.Range(1, MaxPagesPerRequest)
        .Select(n => ForWorksheet(n).MaxPixels.ToString(CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);

    public static bool IsObjectPath(Guid job, string path)
    {
        if (path.Split('/') is not ["mistakes", "extractions", var owner, var version, var file] || owner != job.ToString("N")) return false;
        var parts = file.Split('-', '.');
        if (parts.Length != 3 || !IsHash(parts[1])) return false;
        return version switch
        {
            "analysis-v1" => parts[0] is "4" or "12" or "30" && parts[2] == "jpg",
            "analysis-v2" => PixelBudgets.Contains(parts[0]) && parts[2] is "jpg" or "png",
            _ => false
        };
    }

    private static bool IsHash(ReadOnlySpan<char> value) => value.Length == 64 && !value.ContainsAnyExcept("0123456789abcdef");
}
