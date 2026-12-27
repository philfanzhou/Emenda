using System.Text.Json;
using Emenda.Host.Services.Reports;

namespace Emenda.Service.Tests;

public sealed class ExamPublicationTests
{
    private static readonly ReportEvidence.Scope Scope = new("portal", "learner", 3, Guid.NewGuid());
    private static readonly ReportSources.Original Original = new(Guid.NewGuid(), "page-secret", "image/png", 1, 80, 100,
        null, Guid.NewGuid(), null);
    private static readonly ReportSources.Correction Item = new(Guid.NewGuid(), "Question", "Answer", "Why", "image-secret");

    private static ReportSources.Snapshot Source() =>
        new("Paper", null, 3, new(20, 50), Guid.NewGuid(), [Original], [Item], 1, 0, "review-secret");

    [Fact]
    public void PublishedProjectionExcludesEditingTokensAndStorageMetadata()
    {
        var source = Source();
        var report = new ExamPublicationService.Published(new(1, DateTime.UtcNow, false),
            source.Resolve("::exam-score", Scope), source, "v1", "digest");
        var body = JsonSerializer.Serialize(report.Visible(), JsonSerializerOptions.Web);
        Assert.Contains("Answer", body);
        Assert.DoesNotContain("secret", body);
        Assert.DoesNotContain(source.ScoreToken.ToString(), body);
        Assert.DoesNotContain(Original.AnnotationVersion!.Value.ToString(), body);
    }

    [Fact]
    public void SourceEditsChangeFreshnessAndWithdrawalDeniesRetention()
    {
        var source = Source();
        var edited = source with { Corrections = [Item with { Answer = "Changed" }] };
        Assert.NotEqual(source.Fingerprint(), edited.Fingerprint());
        Assert.True(edited.Retains(source));
        Assert.False((edited with { Corrections = [] }).Retains(source));
        Assert.False((edited with { Corrections = [Item with { ImageVersion = "replacement" }] }).Retains(source));
        Assert.False((edited with { Originals = [Original with { Sha256 = "new" }] }).Retains(source));
    }
}
