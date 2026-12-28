using Emenda.Common.Oss;

namespace Emenda.Host.Services.Images;

internal sealed class StreamedObjectResult(IOssService storage, string objectPath, string contentType, CancellationToken ct) : IResult
{
    public async Task ExecuteAsync(HttpContext context)
    {
        context.Response.ContentType = contentType;
        await storage.ReadObjectAsync(objectPath, async (source, token) =>
        {
            await using (source)
                await source.CopyToAsync(context.Response.Body, token);
        }, ct);
    }
}
