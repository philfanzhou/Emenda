using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Emenda.Host.Mcp;

internal sealed class TeachingBundle
{
    internal const string Name = "emenda-mistake-summary";
    private string package = Name;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Entry(string Path, string Sha256);
    private sealed record Manifest(string Name, string Version, int MinimumProviderVersion,
        string[] RequiredCapabilities, Entry[] Files, string? Provenance = null);
    private sealed record FileData(string Path, string Text, string MimeType);
    private readonly Dictionary<string, FileData> files = new(StringComparer.Ordinal);
    internal bool Available => files.Count != 0;

    private TeachingBundle() { }

    internal static TeachingBundle LoadEmbedded(ExamTeaching.Release? release = null, bool retained = false) => Load(path =>
    {
        var assembly = typeof(TeachingBundle).Assembly;
        var key = (release?.Name ?? Name).Replace('-', '_') + "." + path.Replace('/', '.');
        // An older manifest can reuse unchanged references only if every original digest still matches.
        var folder = release?.PackageVersion switch
        {
            "1.2.0" => "LegacyTeaching.V12.", "1.1.0" => "LegacyTeaching.V11.", _ => "LegacyTeaching."
        };
        using var stream = (retained ? assembly.GetManifestResourceStream("Emenda.Host.Mcp." + folder + key) : null)
            ?? assembly.GetManifestResourceStream("Emenda.Host.Mcp.Skills." + key);
        if (stream == null || stream.Length > 65536) return null;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }, release);

    internal static TeachingBundle Load(Func<string, byte[]?> read, ExamTeaching.Release? release = null)
    {
        try
        {
            var raw = read("manifest.json");
            if (raw is not { Length: > 0 and <= 16384 }) return new();
            var manifest = JsonSerializer.Deserialize<Manifest>(raw, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                RespectRequiredConstructorParameters = true,
                RespectNullableAnnotations = true,
                AllowDuplicateProperties = false,
                MaxDepth = 8
            });
            if (manifest is not { MinimumProviderVersion: 1, Files.Length: >= 1 and <= 16 } ||
                manifest.Name != (release?.Name ?? Name) ||
                !Regex.IsMatch(manifest.Version, @"\A(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\z") ||
                !manifest.RequiredCapabilities.SequenceEqual(release?.Required ?? ["mistake_summary"])) return new();
            if (release != null && (manifest.Provenance != "Emenda / synthetic examples" ||
                manifest.Version != release.PackageVersion || Digest(raw) != release.Digest ||
                release.Required.Any(c => !c.StartsWith("emenda_", StringComparison.Ordinal) ||
                    !ExamDispatcher.Known(c[7..])))) return new();

            var candidate = new TeachingBundle { package = manifest.Name };
            candidate.Add("manifest.json", raw, "application/json");
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in manifest.Files)
            {
                // Resolve only a reviewed text entry or a single reference filename.
                if (file == null || !paths.Add(file.Path) ||
                    (file.Path != "SKILL.md" && !Regex.IsMatch(file.Path, @"\Areferences/[a-z0-9][a-z0-9-]{0,62}\.md\z")))
                    return new();
                var bytes = read(file.Path);
                if (bytes is not { Length: > 0 and <= 65536 } || Digest(bytes) != file.Sha256) return new();
                var text = candidate.Add(file.Path, bytes, "text/markdown");
                if (text.Contains('\0') || (file.Path == "SKILL.md" &&
                    (!text.StartsWith($"---\nname: {manifest.Name}\ndescription: ", StringComparison.Ordinal) ||
                     !text.Contains("\n---\n", StringComparison.Ordinal)))) return new();
            }
            return paths.Contains("SKILL.md") ? candidate : new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or DecoderFallbackException)
        {
            return new();
        }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private string Add(string path, byte[] bytes, string type)
    {
        var text = Utf8.GetString(bytes);
        files.Add("skill://emenda/" + package + "/" + path + "?sha256=" + Digest(bytes), new FileData(path, text, type));
        return text;
    }

    internal ListResourcesResult List() => new()
    {
        Resources = files.Select(f => new Resource
        {
            Name = package + "/" + f.Value.Path, Uri = f.Key, MimeType = f.Value.MimeType
        }).ToList()
    };

    internal ReadResourceResult Read(string uri)
    {
        if (!files.TryGetValue(uri, out var file)) throw new McpException("Unknown skill resource.");
        return new ReadResourceResult
        {
            Contents = [new TextResourceContents { Uri = uri, MimeType = file.MimeType, Text = file.Text }]
        };
    }
}
