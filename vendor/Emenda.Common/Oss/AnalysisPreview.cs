namespace Emenda.Common.Oss;

/// <summary>Private to an extraction job, never a display variant or a Student original.</summary>
public sealed class AnalysisPreview
{
    // Keep the existing 1600px ceiling. Reserve at least 2 MiB of the 8 MiB JSON envelope
    // for regions and revision context after base64; the client still checks actual wire bytes.
    private static readonly AnalysisPreview SmallBatch = new(4, 1600, 1024 * 1024);
    private static readonly AnalysisPreview MediumBatch = new(12, 1536, 384 * 1024);
    private static readonly AnalysisPreview LargeBatch = new(30, 1280, 144 * 1024);
    private readonly int _tier;
    public int MaxEdge { get; }
    public int MaxBytes { get; }

    private AnalysisPreview(int tier, int maxEdge, int maxBytes) => (_tier, MaxEdge, MaxBytes) = (tier, maxEdge, maxBytes);

    public static AnalysisPreview ForWorksheet(int pages) => pages switch
    {
        < 1 => throw new ArgumentOutOfRangeException(nameof(pages)),
        <= 4 => SmallBatch,
        <= 12 => MediumBatch,
        _ => LargeBatch // Accepted supplements can take a job beyond 30; scoped requests remain legal.
    };

    public string ObjectPath(Guid job, string sha256)
    {
        if (!IsHash(sha256)) throw new InvalidDataException("Invalid analysis source hash.");
        return $"mistakes/extractions/{job:N}/analysis-v1/{_tier}-{sha256}.jpg";
    }

    public static bool IsObjectPath(string path) => path.Split('/') is [_, _, var owner, _, _] &&
        Guid.TryParseExact(owner, "N", out var job) && IsObjectPath(job, path);

    public static bool IsObjectPath(Guid job, string path)
    {
        var prefix = $"mistakes/extractions/{job:N}/analysis-v1/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal) || !path.EndsWith(".jpg", StringComparison.Ordinal)) return false;
        var name = path.AsSpan(prefix.Length, path.Length - prefix.Length - 4);
        var dash = name.IndexOf('-');
        return dash >= 0 && name[..dash] is "4" or "12" or "30" && IsHash(name[(dash + 1)..]);
    }

    private static bool IsHash(ReadOnlySpan<char> value) => value.Length == 64 && !value.ContainsAnyExcept("0123456789abcdef");
}
