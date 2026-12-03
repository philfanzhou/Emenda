using Emenda.Common.Oss;

namespace Emenda.Service.Tests;

public sealed class ExtractionImageTests
{
    private static AnalysisPreview LargePages(int pages) =>
        AnalysisPreview.ForWorksheet(Enumerable.Repeat(12_000_000L, pages));

    [Fact]
    public void AnalysisCacheInventoryAcceptsOnlyJobOwnedVersionedKeys()
    {
        var job = Guid.NewGuid();
        var hash = new string('a', 64);
        var key = LargePages(5).ObjectPath(job, hash, "image/jpeg");
        Assert.True(AnalysisPreview.IsObjectPath(job, key));
        Assert.True(AnalysisPreview.IsObjectPath(key));
        Assert.True(AnalysisPreview.IsObjectPath(job, $"mistakes/extractions/{job:N}/analysis-v1/12-{hash}.jpg"));
        Assert.False(AnalysisPreview.IsObjectPath(Guid.NewGuid(), key));
        foreach (var invalid in new[] { key.Replace("analysis-v2/", "originals/"), key.Replace($"{AnalysisPreview.SinglePagePixels}-", "999-"),
            key.Replace(hash, "../" + hash), key.Replace(hash, hash[..63]), key.Replace(".jpg", "_small.jpg") })
            Assert.False(AnalysisPreview.IsObjectPath(invalid));
    }

    [Fact]
    public void RegionValidation_RejectsOutOfBoundsAndNonFiniteCoordinates()
    {
        Assert.Throws<ArgumentException>(() => QuestionImage.Crop([], double.NaN, 0, 1, 1));
        Assert.Throws<ArgumentException>(() => QuestionImage.Crop([], 0, 0, 2, 1));
        Assert.Throws<ArgumentException>(() => QuestionImage.Crop([], .5, 0, .5, 1));
    }
}
