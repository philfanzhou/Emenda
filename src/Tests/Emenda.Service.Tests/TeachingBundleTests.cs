using System.Text;
using System.Text.Json.Nodes;
using Emenda.Host.Mcp;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Emenda.Service.Tests;

public sealed class TeachingBundleTests
{
    private static byte[] Read(string path) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Mcp", "Skills", TeachingBundle.Name, path));

    private static TeachingBundle Change(Action<JsonNode> edit)
    {
        var manifest = JsonNode.Parse(Read("manifest.json"))!;
        edit(manifest);
        return TeachingBundle.Load(p => p == "manifest.json" ? Encoding.UTF8.GetBytes(manifest.ToJsonString()) : Read(p));
    }

    [Fact]
    public void ResourceUrisMatchOnlyTheAdvertisedBytes()
    {
        var bundle = TeachingBundle.LoadEmbedded();
        var uri = bundle.List().Resources.Single(r => r.Name.EndsWith("/SKILL.md", StringComparison.Ordinal)).Uri;
        Assert.IsType<TextResourceContents>(Assert.Single(bundle.Read(uri).Contents));
        foreach (var invalid in new[]
        {
            uri.Replace("://emenda/", "://other/"), uri.Replace(TeachingBundle.Name, "other-skill"),
            uri.Replace("SKILL.md", "../SKILL.md"), uri.Replace("SKILL.md", "%2e%2e/SKILL.md"),
            uri.Split('?')[0], uri + "0", uri + "#ignored", uri.Replace("skill:", "https:")
        }) Assert.Throws<McpException>(() => bundle.Read(invalid));
    }

    [Fact]
    public void InvalidPackagesAreRejectedAtomically()
    {
        foreach (var invalid in new Action<JsonNode>[]
        {
            m => m["version"] = "latest", m => m["minimumProviderVersion"] = 2,
            m => m["requiredCapabilities"]![0] = "publish_exam_report",
            m => m["files"]![0]!["sha256"] = "unknown",
            m => m["files"]![1]!["path"] = "references/../SKILL.md",
            m => m["files"]![1]!["path"] = "references/%2fother.md",
            m => m["files"]![1]!["path"] = "SKILL.md",
            m => m["files"]![0] = null, m => m["extra"] = "unexpected"
        }) Assert.Empty(Change(invalid).List().Resources);
        Assert.Empty(TeachingBundle.Load(_ => null).List().Resources);
        Assert.Empty(TeachingBundle.Load(p => p == "SKILL.md" ? "altered"u8.ToArray() : Read(p)).List().Resources);
    }

    [Fact]
    public void VersionChangesInvalidateTheOldManifestUri()
    {
        var old = Change(m => m["version"] = "1.0.0");
        var next = Change(m => m["version"] = "1.0.1");
        var uri = old.List().Resources.Single(r => r.MimeType == "application/json").Uri;
        Assert.Equal(3, next.List().Resources.Count);
        Assert.Throws<McpException>(() => next.Read(uri));
    }
}
