using Emenda.Common.Oss;
using Emenda.Host.Services.Images;
using Emenda.TestFixtures;
using ImageMagick;
using Moq;
using System.Security.Cryptography;

namespace Emenda.Service.Tests;

public sealed class ImageVariantTests
{
    [Theory]
    [InlineData(null, "full")]
    [InlineData("", "full")]
    [InlineData("FULL", "full")]
    [InlineData("large", "full")]
    [InlineData("Medium", "medium")]
    [InlineData("small", "small")]
    [InlineData(" thumbnail ", "thumbnail")]
    [InlineData("huge", null)]
    [InlineData("../x", null)]
    [InlineData("small/../../x", null)]
    public void SizeVocabularyIsClosed(string? requested, string? expected) => Assert.Equal(expected, ImageVariants.Normalize(requested));

    [Fact]
    public async Task MissingManagedThumbnailUsesTheVerifiedOriginalWithoutWritingNewVersions()
    {
        using var image = RasterFixture.Create(300, 200);
        var original = image.ToByteArray(MagickFormat.Png);
        var row = new ManagedLegacyImageStore.Entry
        {
            Path = $"emenda-image:{Guid.NewGuid():N}",
            MediaType = "image/png",
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(original))
        };
        var storage = new Mock<IOssService>(MockBehavior.Strict);
        storage.Setup(s => s.ObjectExistsAsync(ImageVariants.PathFor(row.ObjectKey, "thumbnail"))).ReturnsAsync(false);
        storage.Setup(s => s.DownloadAsync(row.ObjectKey)).ReturnsAsync(() => new MemoryStream(original));
        var thumbnail = await ManagedLegacyImageStore.ReadVariantAsync(storage.Object, row, "thumbnail", default);
        using var decoded = new MagickImage(thumbnail);
        Assert.Equal(MagickFormat.Jpeg, decoded.Format);
        Assert.Equal(200u, decoded.Width);
        row.Sha256 = new string('0', 64);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManagedLegacyImageStore.ReadVariantAsync(storage.Object, row, "thumbnail", default));
    }

    [Fact]
    public void RenderIsUprightBoundedAndNeverEnlarges()
    {
        using var tall = RasterFixture.Create(1000, 3000);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Orientation, (ushort)6); // stored 1000 x 3000, displayed as 3000 x 1000
        tall.SetProfile(exif);
        tall.Orientation = Orientation.RightTop;
        var photo = tall.ToByteArray(MagickFormat.Png);
        using (var check = new MagickImage(photo)) Assert.Equal(Orientation.RightTop, check.Orientation);
        var rendered = ImageVariants.Render(photo);
        Assert.Equal(["medium", "small", "thumbnail"], rendered.Keys.ToArray());
        foreach (var (size, max) in ImageVariants.Sizes)
        {
            Assert.True(rendered[size].AsSpan().StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }));
            using var decoded = new MagickImage(rendered[size]);
            Assert.Equal((uint)max, decoded.Width);
            Assert.InRange(decoded.Height, (uint)(max / 3), (uint)(max / 3) + 1);
            Assert.Equal(Orientation.Undefined, decoded.Orientation);
        }

        using var small = RasterFixture.Create(150, 90);
        small.Alpha(AlphaAction.Transparent);
        foreach (var bytes in ImageVariants.Render(small.ToByteArray(MagickFormat.Png)).Values)
        {
            using var decoded = new MagickImage(bytes);
            Assert.Equal(150u, decoded.Width);
            Assert.Equal(90u, decoded.Height);
            // Transparency is flattened on white, not black.
            Assert.True(decoded.GetPixels().GetPixel(10, 10).ToColor()!.R > 240);
        }
    }

    [Fact]
    public async Task VariantsAreStoredBesideTheParentAndRemovedWhenTheParentDisappears()
    {
        var root = Path.Combine(Path.GetTempPath(), "emenda-variants-" + Guid.NewGuid().ToString("N"));
        try
        {
            var oss = new LocalFileOssService(root);
            using var image = RasterFixture.Create(900, 600);
            var bytes = image.ToByteArray(MagickFormat.Png);
            var parent = await oss.UploadAsync(bytes, "page.png", "image/png", OssBucket.Mistakes, "legacy/2026");
            (bool stored, Dictionary<string, byte[]> variants) = await ImageVariants.StoreAsync(oss, parent, bytes);
            Assert.True(stored);
            Assert.True(await ImageVariants.AllExistAsync(oss, parent));
            Assert.Equal(variants["small"], await ImageVariants.TryReadAsync(oss, parent, "small"));
            Assert.Equal("mistakes/legacy/2026/page_small.jpg", ImageVariants.PathFor(parent, "small"));

            // A deleter removed the parent before this writer finished: the writer cleans up after itself.
            var gone = "mistakes/legacy/2026/deleted.png";
            var kept = (await ImageVariants.StoreAsync(oss, gone, bytes)).Stored;
            Assert.False(kept);
            foreach (var (size, _) in ImageVariants.Sizes) Assert.False(await oss.ObjectExistsAsync(ImageVariants.PathFor(gone, size)));

            // A read renders on a cache miss and never needs the parent again afterwards.
            await oss.DeleteAsync(ImageVariants.PathFor(parent, "thumbnail"));
            var calls = 0;
            var thumbnail = await ImageVariants.ReadOrCreateAsync(oss, parent, "thumbnail", _ => { calls++; return Task.FromResult(bytes); });
            Assert.Equal(1, calls);
            Assert.Equal(thumbnail, await ImageVariants.ReadOrCreateAsync(oss, parent, "thumbnail", _ => { calls++; return Task.FromResult(bytes); }));
            Assert.Equal(1, calls);
            await Assert.ThrowsAsync<ArgumentException>(() => ImageVariants.ReadOrCreateAsync(oss, parent, "large", _ => Task.FromResult(bytes)));
            await Assert.ThrowsAsync<ArgumentException>(() => ThumbnailHelper.GetOrGenerateThumbnailAsync(parent, "huge", oss));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
