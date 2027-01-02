using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Service.Intake;
using ImageMagick;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    private static bool MatchesInput(ExtractionSource source, string hash, string type) =>
        (source.Sha256 == hash && source.ContentType == type) ||
        (source.UploadRotation is { } rotation && rotation.InputSha256 == hash && rotation.InputContentType == type);

    private static ExtractionSource DescribeUpload(ExtractionImage input, string hash, Func<Guid, string, string> pathFor, bool deferred = false)
    {
        if (deferred)
        {
            if (!ImageProcessing.InputFormats.Matches(input.Content,input.ContentType)) throw new ExtractionException("invalid_image");
            var pending = Guid.NewGuid();
            return new(pending,pathFor(pending,input.ContentType),input.ContentType,input.Content.LongLength,hash,0,0,null);
        }
        QuestionImage.Metadata info;
        try { info = QuestionImage.Inspect(input.Content, input.ContentType); }
        catch (Exception e) when (e is ArgumentException or MagickException or InvalidDataException)
        { throw new ExtractionException("invalid_image"); }

        var id = Guid.NewGuid();
        return new(id, pathFor(id, input.ContentType), input.ContentType, input.Content.LongLength, hash,
            info.DisplayWidth, info.DisplayHeight, info.Orientation);
    }

    // Old writers recorded their intent before switching files. Never infer a committed
    // revision from that intent or apply its angle again after an upgrade.
    private static void RequirePublishedSources(IEnumerable<ExtractionSource> sources)
    {
        if (sources.Any(s => s.PendingTurn.HasValue || s.PendingDigest != null))
            throw new ExtractionException("orientation_pending", 409);
    }
}
