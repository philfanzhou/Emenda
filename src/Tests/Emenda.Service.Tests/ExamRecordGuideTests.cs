using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Learning;
using Emenda.Host.Services.Records;
using Emenda.Service.Records;


namespace Emenda.Service.Tests;

public sealed class ExamRecordGuideTests
{
    // Mirror the reviewed gateway policy independently of the provider declaration.
    private const string Name = "emenda-exam-records";
    private const string Version = "1.2.0";
    private const string Digest = "d3e7e6ca10fba71fd23c4e5bc9697b7c17b5640b2fea9d0d2ce3f6396209ea3e";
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

}
