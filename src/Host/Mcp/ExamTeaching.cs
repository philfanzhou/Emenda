using ModelContextProtocol.Protocol;

namespace Emenda.Host.Mcp;

internal sealed class ExamTeaching
{
    internal const string Version = "1.0.0";
    internal sealed record Release(string Name, string Digest, string[] Required);

    internal static readonly Release[] Releases =
    [
        new("emenda-exam-analysis", "71aa8c672718e626e7bcd85486e6e361604a97417cebc307ffe8d736cb455a4f",
            ["emenda_get_exam_analysis_context", "emenda_get_exam_page"]),
        new("emenda-exam-grading", "8f5f0bc3d51c75a38c3a7fe970afcb276a1fd6a8b79a4627abbc350eb3cd0702",
            ["emenda_get_exam"]),
        new("emenda-exam-annotation", "2d3bd9a9a030e95b7106bbae8eca73913cef49dde66cdc6ffa712210aeeb6a6e",
            ["emenda_get_exam_annotations", "emenda_preview_exam_annotations"]),
        new("emenda-mistake-analysis", "3b580a8b615bcb472ffcbad41a24b880fec62b230ffd5b6f1a90377d2645b472",
            ["emenda_get_exam_page"]),
        new("emenda-mistake-review", "d19d0c44e4bdc1410ae3231d37fa1ff7100d5aede1a18ff8a42463cc87850024",
            ["emenda_get_exam_review"]),
    ];

    private readonly Dictionary<string, (Resource Entry, TeachingBundle Package)> files = new(StringComparer.Ordinal);
    internal string? InstalledVersion { get; }

    public ExamTeaching()
    {
        foreach (var release in Releases)
        {
            var bundle = TeachingBundle.LoadEmbedded(release);
            var list = bundle.List().Resources;
            if (list.Count == 0)
            {
                files.Clear();
                return;
            }
            foreach (var resource in list) files.Add(resource.Uri, (resource, bundle));
        }
        InstalledVersion = Version;
    }

    internal ListResourcesResult Include(ListResourcesResult other) => new()
    {
        Resources = other.Resources.Concat(files.Values.Select(f => f.Entry)).ToList()
    };

    internal ReadResourceResult? Read(string uri) =>
        files.TryGetValue(uri, out var f) ? f.Package.Read(uri) : null;
}
