using System.Text;
using System.Text.Json;
using Emenda.Host.Mcp;
using ModelContextProtocol.Protocol;

namespace Emenda.Service.Tests;

public sealed class ExamReviewReleaseTests
{
    [Theory]
    [InlineData("1.0.0", "71aa8c672718e626e7bcd85486e6e361604a97417cebc307ffe8d736cb455a4f", false)]
    [InlineData("1.2.0", "a69b49fb72984f8b22220d698757abae54df9d42ebe7190f2ecc802a048e160b", true)]
    public void WorkflowPinsRemainUsableWithoutPrivateRecordAccess(string version, string digest, bool capture)
    {
        const string root = "skill://emenda/emenda-exam-analysis/";
        var catalog = new ExamTeaching();
        var resources = catalog.Include(new() { Resources = [] }, records: false).Resources;
        Assert.DoesNotContain(resources, r => r.Uri.Contains("/emenda-exam-records/", StringComparison.Ordinal));
        string Read(string path, string hash)
        {
            var uri = root + path + "?sha256=" + hash;
            Assert.Single(resources.Where(x => x.Uri == uri));
            var bytes = Assert.IsType<TextResourceContents>(Assert.Single(catalog.Read(uri, records: false)!.Contents)).Text;
            Assert.Equal(hash, ExamDelegation.Hash(Encoding.UTF8.GetBytes(bytes)));
            return bytes;
        }
        using var manifest = JsonDocument.Parse(Read("manifest.json", digest));
        var policy = manifest.RootElement;
        Assert.Equal(version, policy.GetProperty("version").GetString());
        Assert.Equal(new[] { "emenda_get_exam_analysis_context", "emenda_get_exam_page" },
            policy.GetProperty("requiredCapabilities").EnumerateArray().Select(e => e.GetString()));
        var bundle = policy.GetProperty("files").EnumerateArray().ToDictionary(
            f => f.GetProperty("path").GetString()!,
            f => Read(f.GetProperty("path").GetString()!, f.GetProperty("sha256").GetString()!));
        foreach (var name in new[] { "emenda_get_exam_record", "emenda_validate_exam_record", "emenda_save_exam_record" })
            Assert.Equal(capture, bundle["SKILL.md"].Contains(name, StringComparison.Ordinal));
        if (capture)
        {
            var checklist = bundle["references/checklist.md"];
            Assert.Contains("Keep the last verified complete range", checklist, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("candidate-only", checklist);
            Assert.Contains("report-only", checklist);
            Assert.Contains("Do not probe private state", checklist);
            Assert.Contains("skip", bundle["SKILL.md"], StringComparison.OrdinalIgnoreCase);
        }
    }
}
