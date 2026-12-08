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
    public async Task CompositionRespectsRowsAndLeavesWhiteGapWithoutRescaling()
    {
        using var red = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 2, 2);
        using var blue = new ImageMagick.MagickImage(ImageMagick.MagickColors.Blue, 2, 2);
        var images = new[] { red.ToByteArray(ImageMagick.MagickFormat.Png), blue.ToByteArray(ImageMagick.MagickFormat.Png) };
        var result = await QuestionImage.ComposeAsync([(2, 2), (2, 2)], [[1, 0]], (i, _) => Task.FromResult(images[i]), default);
        var layout = Assert.IsType<(byte[], int, int)>(result);
        Assert.Equal((20, 2), (layout.Item2, layout.Item3));
        using var combined = new ImageMagick.MagickImage(layout.Item1);
        using var pixels = combined.GetPixels();
        Assert.Equal("#0000FF", pixels.GetPixel(0, 0).ToColor()!.ToHexString());
        Assert.Equal("#FFFFFF", pixels.GetPixel(3, 0).ToColor()!.ToHexString());
        Assert.Equal("#FF0000", pixels.GetPixel(19, 1).ToColor()!.ToHexString());
    }

    [Fact]
    public async Task OversizedCompositionDoesNotReadOrDropAnyCrop()
    {
        var result = await QuestionImage.ComposeAsync([(8192, 1024), (8192, 1024)], [[0], [1]],
            (_, _) => throw new InvalidOperationException("Canvas must be checked before decoding crops."), default);
        Assert.Null(result);
    }

    [Fact]
    public void RegionValidation_RejectsOutOfBoundsAndNonFiniteCoordinates()
    {
        Assert.Throws<ArgumentException>(() => QuestionImage.Crop([], double.NaN, 0, 1, 1));
        Assert.Throws<ArgumentException>(() => QuestionImage.Crop([], 0, 0, 2, 1));
        Assert.Throws<ArgumentException>(() => QuestionImage.Crop([], .5, 0, .5, 1));
    }
}
