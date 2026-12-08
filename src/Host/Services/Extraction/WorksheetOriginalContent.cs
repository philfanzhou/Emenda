using System.Net;
using System.Text.Json;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

/// <summary>One manifest and one original per line; serialization never builds a whole-worksheet JSON buffer.</summary>
internal sealed class WorksheetOriginalContent(QuestionAnalysisRequest request, JsonSerializerOptions json) : HttpContent
{
    private static readonly byte[] NewLine = [(byte)'\n'];

    protected override bool TryComputeLength(out long length) { length = 0; return false; }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        // Previous layout is not needed to re-read the originals. Omit it from revision context
        // so an older analysis provider can still respond during a rolling deployment or rollback.
        var revision = request.Revision is { } previousRevision
            ? previousRevision with { Questions = previousRevision.Questions.Select(q => q with { Composition = null }).ToList() } : null;
        var manifest = new { request.Grade, Revision = revision, Pages = request.Images.Select(i => new { i.Width, i.Height }) };
        await JsonSerializer.SerializeAsync(stream, manifest, json, ct);
        await stream.WriteAsync(NewLine, ct);
        foreach (var image in request.Images)
        {
            var bytes = await image.ReadOriginalAsync(ct);
            if (bytes.LongLength != image.ByteLength) throw new ExtractionException("source_bytes_conflict", 503);
            var page = new { image.SourceId, image.Width, image.Height, image.Regions,
                DataUrl = $"data:{image.ContentType};base64,{Convert.ToBase64String(bytes)}" };
            await JsonSerializer.SerializeAsync(stream, page, json, ct);
            await stream.WriteAsync(NewLine, ct);
        }
    }
}
