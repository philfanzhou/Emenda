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

    private static (byte[] Bytes, int Width, int Height) Part(ImageMagick.IMagickColor<byte> color, int width, int height)
    {
        using var image = new ImageMagick.MagickImage(color, (uint)width, (uint)height);
        return (image.ToByteArray(ImageMagick.MagickFormat.Png), width, height);
    }

    [Fact]
    public void CompositionRespectsRowsAndLeavesWhiteGapWithoutRescaling()
    {
        var result = QuestionImage.Compose([Part(ImageMagick.MagickColors.Red, 2, 2), Part(ImageMagick.MagickColors.Blue, 2, 2)],
            [[1, 0]], 0.5);
        var layout = Assert.IsType<(byte[] Bytes, int Width, int Height, double Scale)>(result);
        Assert.Equal((20, 2, 1d), (layout.Width, layout.Height, layout.Scale));
        using var combined = new ImageMagick.MagickImage(layout.Bytes);
        using var pixels = combined.GetPixels();
        Assert.Equal("#0000FF", pixels.GetPixel(0, 0).ToColor()!.ToHexString());
        Assert.Equal("#FFFFFF", pixels.GetPixel(3, 0).ToColor()!.ToHexString());
        Assert.Equal("#FF0000", pixels.GetPixel(19, 1).ToColor()!.ToHexString());
    }

    [Fact]
    public void TallCompositionIsScaledUniformlyToFitWhileStillLegible()
    {
        // Three stacked regions of 6000px need 18032px; the picture keeps every region at the same reduced scale.
        var parts = new[] { Part(ImageMagick.MagickColors.Red, 90, 6000), Part(ImageMagick.MagickColors.Blue, 60, 6000),
            Part(ImageMagick.MagickColors.Green, 30, 6000) };
        var result = QuestionImage.Compose(parts, [[0], [1], [2]], 0.4);
        var layout = Assert.IsType<(byte[] Bytes, int Width, int Height, double Scale)>(result);
        Assert.InRange(layout.Scale, 0.4, 8192d / 18032);
        Assert.InRange(layout.Height, 8000, 8192);
        Assert.Equal((int)(90 * layout.Scale), layout.Width);
        using var combined = new ImageMagick.MagickImage(layout.Bytes);
        Assert.Equal(((uint)layout.Width, (uint)layout.Height), (combined.Width, combined.Height));
        using var pixels = combined.GetPixels();
        var second = (int)(6000 * layout.Scale) + (int)(16 * layout.Scale);
        Assert.Equal("#FF0000", pixels.GetPixel(0, 0).ToColor()!.ToHexString());
        Assert.Equal("#0000FF", pixels.GetPixel(0, second + 1).ToColor()!.ToHexString());
        Assert.Equal("#FFFFFF", pixels.GetPixel(layout.Width - 1, second + 1).ToColor()!.ToHexString());
    }

    [Fact]
    public void UnreadableCompositionIsRefusedBeforeAnyPartIsDecoded()
    {
        // Fitting two full 8192px pages in one picture would need a scale just below one half.
        var result = QuestionImage.Compose([([], 8192, 8192), ([], 8192, 8192)], [[0], [1]], 0.5);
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
