using Emenda.Common.Oss;
using Emenda.Host.Services.Images;
using Emenda.Service.Intake;

namespace Emenda.Service.Tests;

public sealed class MistakePictureTests
{
    [Fact]
    public async Task BufferedCropKeepsContentTypeAndBytes()
    {
        byte[] bytes = [1, 2, 3];
        var picture = MistakePicture.Buffered(bytes, "image/png");
        Assert.Equal("image/png", picture.ContentType);
        Assert.Same(bytes, await picture.ReadBytesAsync(default));
    }

    [Fact]
    public async Task StreamingReadRejectsOversizedOrEmptyObjectsAndHonorsCancellation()
    {
        var root = Directory.CreateTempSubdirectory("emenda-budget-");
        try
        {
            var picture = MistakePicture.Stored(new LocalFileOssService(root.FullName), "photo.jpg", "image/jpeg");
            foreach (var length in new[] { 0, MistakeImageReader.MaxLegacyBytes + 1 })
            {
                using (var stream = File.Create(Path.Combine(root.FullName, "photo.jpg")))
                    stream.SetLength(length);
                var error = await Assert.ThrowsAsync<ExtractionException>(() => picture.ReadBytesAsync(default));
                Assert.Equal(503, error.Status);
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => picture.ReadBytesAsync(new CancellationToken(true)));
        }
        finally { root.Delete(true); }
    }
}
