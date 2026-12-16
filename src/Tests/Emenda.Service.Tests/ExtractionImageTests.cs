using Emenda.Common.Oss;
using Emenda.TestFixtures;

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

    private static byte[] Page(ImageMagick.IMagickColor<byte> color, int width, int height)
    {
        using var image = RasterFixture.Solid(color, width, height);
        return image.ToByteArray(ImageMagick.MagickFormat.Png);
    }

    [Fact]
    public void WorksheetUploadPreservesSmallImagesAndNormalizesOnlyOversizedPages()
    {
        var policy = Host.Services.Extraction.WorksheetUploadPolicy.Current;
        Assert.Equal((15 * 1024 * 1024, 16384, 48_000_000, 8192, 16_000_000),
            (policy.MaxUploadBytes, policy.MaxInputEdge, policy.MaxInputPixels, policy.TargetEdge, policy.TargetPixels));
        var small = new Service.Intake.ExtractionImage { Content = Page(ImageMagick.MagickColors.White, 40, 40), ContentType = "image/png" };
        Assert.Same(small, policy.Prepare(small));
        var large = new Service.Intake.ExtractionImage { Content = Page(ImageMagick.MagickColors.White, 9000, 80), ContentType = "image/png" };
        var prepared = policy.Prepare(large);
        Assert.Equal("image/jpeg", prepared.ContentType);
        var info = QuestionImage.Inspect(prepared.Content, prepared.ContentType);
        Assert.Equal(policy.TargetEdge, info.Width);
        Assert.InRange(info.Width * info.Height, 1, policy.TargetPixels);
        Assert.Equal(prepared.Content, policy.Prepare(large).Content);
        var thin = new Service.Intake.ExtractionImage { Content = Page(ImageMagick.MagickColors.White, 1, 9000), ContentType = "image/png" };
        var narrow = policy.Prepare(thin);
        Assert.Equal(8192, QuestionImage.Inspect(narrow.Content, narrow.ContentType).Height);
        var excessive = new Service.Intake.ExtractionImage { Content = Page(ImageMagick.MagickColors.White, 16385, 10), ContentType = "image/png" };
        Assert.Equal("image_dimensions_exceeded", Assert.Throws<Service.Intake.ExtractionException>(() => policy.Prepare(excessive)).Code);
    }

    private static (byte[] Bytes, int Width, int Height) Draw(IReadOnlyList<byte[]> pages, List<List<int>> rows)
    {
        var layout = QuestionImage.Plan(pages.Select(p =>
        {
            using var image = new ImageMagick.MagickImage(p);
            return ((int)image.Width, (int)image.Height);
        }).ToArray(), rows);
        var parts = pages.Select((page, i) => QuestionImage.CropParts(page, [(0, 0, 1, 1, layout.Sizes[i].Width, layout.Sizes[i].Height)], layout.Scale).Single()).ToList();
        return QuestionImage.Compose(parts, layout);
    }

    [Fact]
    public void CompositionRespectsRowsAndLeavesWhiteGapWithoutRescaling()
    {
        var layout = Draw([Page(ImageMagick.MagickColors.Red, 2, 2), Page(ImageMagick.MagickColors.Blue, 2, 2)], [[1, 0]]);
        Assert.Equal((20, 2), (layout.Width, layout.Height));
        using var combined = new ImageMagick.MagickImage(layout.Bytes);
        using var pixels = combined.GetPixels();
        Assert.Equal("#0000FF", pixels.GetPixel(0, 0).ToColor()!.ToHexString());
        Assert.Equal("#FFFFFF", pixels.GetPixel(3, 0).ToColor()!.ToHexString());
        Assert.Equal("#FF0000", pixels.GetPixel(19, 1).ToColor()!.ToHexString());
    }

    [Fact]
    public void CrossPageCompositionFlattensTransparentRegionsOntoWhite()
    {
        // Pre-encoded PNG so fixture creation does not initialize ImageMagick before the decoder policy.
        var part = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEUlEQVR4nGNgYPj//z8DAwMADvoC/n68pVoAAAAASUVORK5CYII=");
        var layout = QuestionImage.Plan([(2, 1), (2, 1)], [[0], [1]]);
        var result = QuestionImage.Compose([part, part], layout);
        using var image = new ImageMagick.MagickImage(result.Bytes);
        Assert.Equal((2u, 18u), (image.Width, image.Height));
        using var pixels = image.GetPixels();
        Assert.Equal("#0000FF", pixels.GetPixel(0, 0).ToColor()!.ToHexString());
        Assert.Equal("#FFFFFF", pixels.GetPixel(1, 0).ToColor()!.ToHexString());
        Assert.Equal("#FFFFFF", pixels.GetPixel(0, 1).ToColor()!.ToHexString());
        Assert.Equal("#0000FF", pixels.GetPixel(0, 17).ToColor()!.ToHexString());
    }

    [Fact]
    public void TallCompositionIsScaledUniformlyToFitWhileStillLegible()
    {
        // Three stacked regions of 6000px need 18032px; the picture keeps every region at the same reduced scale.
        var plan = QuestionImage.Plan([(90, 6000), (60, 6000), (30, 6000)], [[0], [1], [2]]);
        Assert.InRange(plan.Scale, 0.4, 8192d / 18032);
        var layout = Draw([Page(ImageMagick.MagickColors.Red, 90, 6000), Page(ImageMagick.MagickColors.Blue, 60, 6000),
            Page(ImageMagick.MagickColors.Green, 30, 6000)], [[0], [1], [2]]);
        Assert.Equal((plan.Width, plan.Height), (layout.Width, layout.Height));
        Assert.InRange(layout.Height, 8000, 8192);
        Assert.Equal((int)(90 * plan.Scale), layout.Width);
        using var combined = new ImageMagick.MagickImage(layout.Bytes);
        using var pixels = combined.GetPixels();
        var second = plan.Sizes[0].Height + plan.Gap;
        Assert.Equal("#FF0000", pixels.GetPixel(0, 0).ToColor()!.ToHexString());
        Assert.Equal("#0000FF", pixels.GetPixel(0, second + 1).ToColor()!.ToHexString());
        Assert.Equal("#FFFFFF", pixels.GetPixel(layout.Width - 1, second + 1).ToColor()!.ToHexString());
    }

    [Fact]
    public void AnyLayoutIsPlannedWithinTheBounds_AndACapLowersTheScale()
    {
        // Two full 8192px pages fit only just below one half: still planned, and the caller warns about legibility.
        var plan = QuestionImage.Plan([(8192, 8192), (8192, 8192)], [[0], [1]]);
        Assert.True(plan.Scale < 0.5);
        Assert.True(plan.Height <= 8192 && (long)plan.Width * plan.Height <= 16_000_000);
        Assert.Equal(1, QuestionImage.Plan([(20, 20)], [[0]]).Scale);
        Assert.Equal(0.5, QuestionImage.Plan([(20, 20)], [[0]], 0.5).Scale);
        Assert.Equal((10, 10), (QuestionImage.Plan([(20, 20)], [[0]], 0.5).Width, QuestionImage.Plan([(20, 20)], [[0]], 0.5).Height));
    }

    [Fact]
    public void ThinPartsThatRoundUpToOnePixelStillFit()
    {
        // Thirty one-pixel parts kept at one pixel would push a canvas planned exactly at the limit over it.
        var natural = new List<(int, int)> { (100, 4100), (100, 4111) };
        natural.AddRange(Enumerable.Repeat((100, 1), 30));
        var plan = QuestionImage.Plan(natural, Enumerable.Range(0, natural.Count).Select(i => new List<int> { i }).ToList());
        Assert.InRange(plan.Height, 1, 8192);
        Assert.True(plan.Gap >= 2);
        Assert.True((long)plan.Width * plan.Height <= 16_000_000);
    }

    [Fact]
    public void PartsAreRefusedWhenTheRecordedPageSizeIsWrong()
    {
        var page = Page(ImageMagick.MagickColors.Red, 40, 20);
        // Same shape, twice the size: the recorded page was 80x40.
        var mismatch = Assert.Throws<QuestionImage.PageSizeMismatchException>(() => QuestionImage.CropParts(page, [(0, 0, 1, 1, 40, 20)], 0.5));
        Assert.Equal((40, 20), (mismatch.Width, mismatch.Height));
        Assert.Throws<QuestionImage.PageSizeMismatchException>(() => QuestionImage.CropParts(page, [(0, 0, 1, 1, 20, 40)]));
        Assert.Single(QuestionImage.CropParts(page, [(0, 0, 1, 1, 20, 10)], 0.5));
    }

    [Fact]
    public void PlannedCropSizeMatchesTheCut()
    {
        var page = Page(ImageMagick.MagickColors.Red, 41, 23);
        var size = QuestionImage.CropSize(41, 23, .13, .27, .91, .66);
        var cut = QuestionImage.Crop(page, .13, .27, .91, .66);
        Assert.Equal(size, (cut.Width, cut.Height));
        using var part = new ImageMagick.MagickImage(QuestionImage.CropParts(page, [(.13, .27, .91, .66, size.Width, size.Height)]).Single());
        Assert.Equal(((uint)size.Width, (uint)size.Height), (part.Width, part.Height));
    }

    [Fact]
    public void RegionValidation_RejectsOutOfBoundsAndNonFiniteCoordinates()
    {
        Assert.Throws<ArgumentException>(() => QuestionImage.Crop([], double.NaN, 0, 1, 1));
        Assert.Throws<ArgumentException>(() => QuestionImage.Crop([], 0, 0, 2, 1));
        Assert.Throws<ArgumentException>(() => QuestionImage.Crop([], .5, 0, .5, 1));
    }
}
