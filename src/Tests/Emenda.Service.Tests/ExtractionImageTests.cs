using System.Text;
using Emenda.Common.Oss;
using ImageMagick;

namespace Emenda.Service.Tests;

public sealed class ExtractionImageTests
{
    private static AnalysisPreview LargePages(int pages) =>
        AnalysisPreview.ForWorksheet(Enumerable.Repeat(12_000_000L, pages));

    [Fact]
    public void AreaBudgetUsesActualPageAreasAndSupportsAnyRevisionSubset()
    {
        Assert.Equal((1280u, 1707u), LargePages(13).Dimensions(1280, 1707));
        Assert.Equal((4032u, 3024u), LargePages(1).Dimensions(4032, 3024));
        var longExam = LargePages(30);
        Assert.Equal((2560u, 1920u), longExam.Dimensions(4032, 3024));
        Assert.Equal((8192u, 1u), longExam.Dimensions(8192, 1));
        Assert.Equal(longExam, LargePages(31));

        var mixed = Enumerable.Repeat(12_000_000L, 20).Concat(Enumerable.Repeat(1_000_000L, 10)).ToArray();
        var profile = AnalysisPreview.ForWorksheet(mixed);
        Assert.Equal((AnalysisPreview.WorksheetPixels - 10_000_000) / 20, profile.MaxPixels);
        Assert.Equal((1000u, 1000u), profile.Dimensions(1000, 1000));
        Assert.Equal(profile, AnalysisPreview.ForWorksheet(mixed.Reverse()));
        Assert.Equal(profile, AnalysisPreview.ForWorksheet(mixed.Append(1L)));
        Assert.Equal(LargePages(1), AnalysisPreview.ForWorksheet([1_000_000L, 12_000_000L]));
    }

    [Fact]
    public void FlatAndDetailedPagesKeepTheSamePixelGridRegardlessOfEncodedBytes()
    {
        var header = Encoding.ASCII.GetBytes("P6\n2700 2000\n255\n");
        var raster = new byte[header.Length + 2700 * 2000 * 3];
        var profile = LargePages(30);
        var target = profile.Dimensions(2700, 2000);
        var sizes = new List<int>();
        foreach (var noisy in new[] { false, true })
        {
            if (noisy) new Random(31).NextBytes(raster);
            header.CopyTo(raster, 0);
            using var original = new MagickImage(raster);
            var bytes = original.ToByteArray(MagickFormat.Png);
            var preview = QuestionImage.Preview(bytes, profile);
            sizes.Add(preview.Length);
            var meta = QuestionImage.Inspect(preview, "image/png");
            Assert.Equal(((int)target.Width, (int)target.Height), (meta.Width, meta.Height));
            Assert.Equal(preview, QuestionImage.Preview(bytes, LargePages(30)));
        }
        Assert.True(sizes[1] > sizes[0] * 10);
    }

    [Fact]
    public void InBudgetJpegKeepsItsCompressedScanAndDropsPrivateMetadata()
    {
        using var original = new MagickImage(MagickColors.White, 300, 200);
        original.Strip();
        var clean = original.ToByteArray(MagickFormat.Jpeg);
        var withComment = clean[..2].Concat(new byte[] { 255, 254, 0, 8 })
            .Concat("secret"u8.ToArray()).Concat(clean[2..]).ToArray();
        var profile = LargePages(13);
        var actual = QuestionImage.Preview(withComment.Concat("trailing-private-data"u8.ToArray()).ToArray(), profile);
        Assert.DoesNotContain("secret", Encoding.Latin1.GetString(actual));
        using var decoded = new MagickImage(actual);
        Assert.Equal(300u, decoded.Width);
        Assert.Equal(clean, actual);
        Assert.Same(actual, QuestionImage.Preview(actual, profile));
    }

    [Fact]
    public void RotatedOriginal_CropsInUprightFrame_AndOriginalBytesRemainIntact()
    {
        byte[] pixels = [255,0,0, 0,0,255, 0,255,0, 255,255,0, 0,255,255, 255,0,255];
        var header = Encoding.ASCII.GetBytes("P6\n2 3\n255\n");
        using var source = new MagickImage(header.Concat(pixels).ToArray());
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Orientation, (ushort)6);
        source.SetProfile(exif);
        source.Orientation = Orientation.RightTop;
        var original = source.ToByteArray(MagickFormat.Png);
        var copy = original.ToArray();
        var metadata = QuestionImage.Inspect(original, "image/png");
        Assert.Equal(3, metadata.DisplayWidth);
        Assert.Equal(2, metadata.DisplayHeight);
        var preview = QuestionImage.Preview(original, LargePages(30));
        var upright = QuestionImage.Inspect(preview, "image/png");
        Assert.Equal((3, 2), (upright.Width, upright.Height));
        var cropped = QuestionImage.Crop(original, 0, 0, 1.0 / 3, .5);
        Assert.Equal(1, cropped.Width);
        Assert.Equal(1, cropped.Height);
        using var decoded = new MagickImage(cropped.Bytes);
        using var actualPixels = decoded.GetPixels();
        var color = actualPixels.GetPixel(0, 0).ToColor()!;
        Assert.Equal(0, color.R);
        Assert.Equal(255, color.G);
        Assert.Equal(255, color.B);
        Assert.Equal(copy, original);
    }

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
