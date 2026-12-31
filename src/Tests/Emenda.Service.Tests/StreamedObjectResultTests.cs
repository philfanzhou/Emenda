using Emenda.Common.Oss;
using Emenda.Host.Services.Images;
using Microsoft.AspNetCore.Http;

namespace Emenda.Service.Tests;

public sealed class StreamedObjectResultTests
{
    [Fact]
    public async Task ObjectBytesAndContentTypeStreamDirectlyToTheResponse()
    {
        var root = Path.Combine(Path.GetTempPath(), "emenda-stream-" + Guid.NewGuid().ToString("N"));
        var path = "mistakes/legacy/photo.jpg";
        var fullPath = Path.Combine(root, path);
        var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9, 1, 2, 3, 4 };
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, bytes);
        try
        {
            var storage = new LocalFileOssService(root);
            var picture = MistakePicture.Stored(storage, path, "image/jpeg");
            var result = Assert.IsType<StreamedObjectResult>(picture.ToResponse(default));
            Assert.Equal(bytes, await picture.ReadBytesAsync(default));
            var context = new DefaultHttpContext();
            context.Response.Body = new MemoryStream();

            await result.ExecuteAsync(context);

            Assert.Equal("image/jpeg", context.Response.ContentType);
            Assert.Equal(bytes, ((MemoryStream)context.Response.Body).ToArray());
            Assert.Equal(bytes.LongLength, await storage.GetObjectSizeAsync(path, default));
        }
        finally { Directory.Delete(root, true); }
    }
}
