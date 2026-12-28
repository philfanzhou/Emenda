using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Mcp;
using Emenda.Host.Services.Records;
using Emenda.Service.Records;
using ModelContextProtocol.Protocol;

namespace Emenda.Service.Tests;

public sealed class ExamRecordGuideTests
{
    // Mirror the reviewed gateway policy independently of the provider declaration.
    private const string Name = "emenda-exam-records";
    private const string Version = "1.2.0";
    private const string Digest = "d3e7e6ca10fba71fd23c4e5bc9697b7c17b5640b2fea9d0d2ce3f6396209ea3e";
    private const string Root = "skill://emenda/" + Name + "/";

    private static byte[] Local(string path) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Mcp", "Skills", Name, path));

    [Fact]
    public void PinnedPolicyResolvesTheSameLocalNativeAndToolOnlyContent()
    {
        var manifest = Local("manifest.json");
        Assert.Equal(Digest, ExamDelegation.Hash(manifest));
        var release = JsonNode.Parse(manifest)!;
        Assert.Equal(Name, release["name"]!.GetValue<string>());
        Assert.Equal(Version, release["version"]!.GetValue<string>());
        Assert.Equal("emenda_get_exam_record", Assert.Single(release["requiredCapabilities"]!.AsArray())!.GetValue<string>());
        var catalog = new ExamTeaching();
        var resources = catalog.Include(new ListResourcesResult { Resources = [] }, records: true).Resources;
        var granted = resources.Where(r => r.Uri.StartsWith(Root, StringComparison.Ordinal))
            .ToDictionary(r => r.Uri, StringComparer.Ordinal);
        var pinned = release["files"]!.AsArray().ToDictionary(f => f!["path"]!.GetValue<string>(),
            f => f!["sha256"]!.GetValue<string>(), StringComparer.Ordinal);
        pinned.Add("manifest.json", Digest);
        var previous = ExamTeaching.Retained.Where(r => r.Name == Name).Select(r => TeachingBundle.LoadEmbedded(r, retained: true)).ToArray();
        Assert.Equal(2, previous.Length);
        Assert.All(previous, bundle => Assert.True(bundle.Available));
        var expected = previous.SelectMany(bundle => bundle.List().Resources).Select(r => r.Uri)
            .Union(pinned.Select(p => Root + p.Key + "?sha256=" + p.Value));
        Assert.Equal(expected.Order(), granted.Keys.Order());
        Assert.All(granted.Keys, uri => Assert.Null(catalog.Read(uri, records: false)));
        Assert.Contains("SKILL.md", pinned.Keys);
        foreach (var (path, hash) in pinned)
        {
            var uri = Root + path + "?sha256=" + hash;
            var entry = granted[uri];
            var resource = Assert.IsType<TextResourceContents>(Assert.Single(catalog.Read(entry.Uri, records: true)!.Contents));
            Assert.Null(catalog.Read(entry.Uri, records: false));
            Assert.Equal(uri, resource.Uri);
            Assert.Equal(Local(path), Encoding.UTF8.GetBytes(resource.Text));
            Assert.Equal(hash, ExamDelegation.Hash(Encoding.UTF8.GetBytes(resource.Text)));
        }
        Assert.Null(catalog.Read(Root + "SKILL.md?sha256=" + Digest, records: true));
    }

    [Fact]
    public void RuleLookupUsesTheExactProviderCatalogAndScope()
    {
        var guide = Encoding.UTF8.GetString(Local("SKILL.md"));
        Assert.Contains("ExamRecords.v1.schema.json", guide);
        Assert.Contains(ExamRecordRuleCatalogue.Version, guide);
        Assert.Contains(ExamRecordRuleCatalogue.Digest, guide);
        Assert.Contains("get_skill_reference", guide);
        var index = Encoding.UTF8.GetString(Local("references/rules.md"));
        var sections = index.Split("\n## ", StringSplitOptions.None);
        Assert.Contains(ExamRecordRuleCatalogue.Version, sections[0]);
        Assert.Contains(ExamRecordRuleCatalogue.Digest, sections[0]);
        Assert.Equal(ExamRecordRuleCatalogue.All.Count + 1, sections.Length);
        foreach (var (rule, section) in ExamRecordRuleCatalogue.All.Zip(sections.Skip(1)))
        {
            Assert.StartsWith(rule.Id + "\n", section);
            Assert.Contains($"{rule.Layer} · {rule.Scope} · {rule.Severity}", section);
            Assert.Contains(rule.Trigger, section);
            Assert.Contains(rule.EvidenceRequirement, section);
            Assert.Contains(rule.ExpectedFinding, section);
            Assert.Contains(rule.Repair, section);
            Assert.Contains(rule.PositiveFixture, section);
            Assert.Contains(rule.NegativeFixture, section);
        }
    }

    [Fact]
    public void NewGuideIsOptionalAndAStaleExplicitPinFails()
    {
        var rules = ExamRecordRuleCatalogue.Version;
        var pin = new { name = Name, version = Version, digest = Digest };
        Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(pin), ExamRecordWire.Guidance));
        ExamRecordWire.Negotiate(JsonSerializer.SerializeToElement(new { guidanceBundle = pin }), rules);
        ExamRecordWire.Negotiate(JsonSerializer.SerializeToElement(new { ruleCatalogVersions = new[] { rules } }), rules);
        var stale = JsonSerializer.SerializeToElement(new { guidanceBundle = pin with { version = "0.9.0" } });
        Assert.Equal("incompatible_guidance", Assert.Throws<ExamRecordException>(() =>
            ExamRecordWire.Negotiate(stale, rules)).Code);
        var wrongRules = JsonSerializer.SerializeToElement(new { ruleCatalogVersions = new[] { "old" } });
        Assert.Equal("incompatible_rules", Assert.Throws<ExamRecordException>(() =>
            ExamRecordWire.Negotiate(wrongRules, rules)).Code);
        var nullGuide = JsonSerializer.SerializeToElement(new { guidanceBundle = (object?)null });
        Assert.Equal("incompatible_guidance", Assert.Throws<ExamRecordException>(() =>
            ExamRecordWire.Negotiate(nullGuide, rules)).Code);
    }

    [Fact]
    public void MissingRecordResourcesCannotGrantOrReplaceTheLegacyExamGuide()
    {
        var offer = ExamTeaching.RecordGuide;
        Assert.False(TeachingBundle.Load(path => path.EndsWith("rules.md", StringComparison.Ordinal)
            ? null : Local(path), offer).Available);
        Assert.False(TeachingBundle.Load(Local, offer with { PackageVersion = "1.0.1" }).Available);
        Assert.False(TeachingBundle.Load(Local, offer with { Required = ["emenda_save_exam_record"] }).Available);
        Assert.True(TeachingBundle.LoadEmbedded(ExamTeaching.Releases.Single(r => r.Name == "emenda-exam-analysis"))
            .Available);
    }
}
