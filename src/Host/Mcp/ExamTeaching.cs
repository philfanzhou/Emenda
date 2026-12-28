using ModelContextProtocol.Protocol;

namespace Emenda.Host.Mcp;

internal sealed class ExamTeaching
{
    internal const string Version = "1.0.0";
    internal sealed record Release(string Name, string Digest, string[] Required, string PackageVersion = Version);

    internal static readonly Release RecordGuide = new("emenda-exam-records",
        "093d221e8df3bda9a70c407329c117cd9d885e70adff252340a1da488f5659b5", ["emenda_get_exam_record"]);

    private static readonly TeachingBundle RecordPackage = TeachingBundle.LoadEmbedded(RecordGuide);
    internal static Release? AvailableGuide => RecordPackage.Available ? RecordGuide : null;

    // Older gateways require both manifest and file URIs in resources/list before reading any bytes.
    internal static readonly Release[] Retained =
    [
        new("emenda-exam-analysis", "71aa8c672718e626e7bcd85486e6e361604a97417cebc307ffe8d736cb455a4f",
            ["emenda_get_exam_analysis_context", "emenda_get_exam_page"]),
        new("emenda-mistake-analysis", "3b580a8b615bcb472ffcbad41a24b880fec62b230ffd5b6f1a90377d2645b472",
            ["emenda_get_exam_page"]),
    ];

    internal static readonly Release[] Releases =
    [
        new("emenda-exam-analysis", "19cc69ebeaea38324b8f451a00333485e14697ab2c667aa19a3d889037dd2f28",
            ["emenda_get_exam_analysis_context", "emenda_get_exam_page"], "1.1.0"),
        new("emenda-exam-grading", "8f5f0bc3d51c75a38c3a7fe970afcb276a1fd6a8b79a4627abbc350eb3cd0702",
            ["emenda_get_exam"]),
        new("emenda-exam-annotation", "2d3bd9a9a030e95b7106bbae8eca73913cef49dde66cdc6ffa712210aeeb6a6e",
            ["emenda_get_exam_annotations", "emenda_preview_exam_annotations"]),
        new("emenda-mistake-analysis", "df36afdbf359624eaf1eb7c49e024c6a807fb3b8d6b50a4eca8332ea1e5c1628",
            ["emenda_get_exam_page"], "1.1.0"),
        new("emenda-mistake-review", "d19d0c44e4bdc1410ae3231d37fa1ff7100d5aede1a18ff8a42463cc87850024",
            ["emenda_get_exam_review"]),
        RecordGuide,
    ];

    private readonly Dictionary<string, (Resource Entry, TeachingBundle Package)> files = new(StringComparer.Ordinal);
    internal string? InstalledVersion { get; }

    public ExamTeaching()
    {
        var complete = true;
        foreach (var release in Releases)
        {
            var bundle = release == RecordGuide ? RecordPackage : TeachingBundle.LoadEmbedded(release);
            if (!bundle.Available)
            {
                if (release != RecordGuide) complete = false;
                continue;
            }
            foreach (var resource in bundle.List().Resources) files.Add(resource.Uri, (resource, bundle));
        }
        // The legacy context reports the original workflow set regardless of optional record guidance.
        InstalledVersion = complete ? Version : null;
        foreach (var release in Retained)
        {
            var bundle = TeachingBundle.LoadEmbedded(release, retained: true);
            foreach (var resource in bundle.List().Resources) files.TryAdd(resource.Uri, (resource, bundle));
        }
    }

    internal ListResourcesResult Include(ListResourcesResult other, bool records) => new()
    {
        Resources = other.Resources.Concat(files.Values
            .Where(f => records || f.Package != RecordPackage).Select(f => f.Entry)).ToList()
    };

    internal ReadResourceResult? Read(string uri, bool records) =>
        files.TryGetValue(uri, out var f) && (records || f.Package != RecordPackage) ? f.Package.Read(uri) : null;
}
