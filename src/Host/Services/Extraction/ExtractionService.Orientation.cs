using System.ComponentModel;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Service.Intake;
using ImageMagick;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    internal Func<byte[], CancellationToken, Task<int>> DetectWorksheetTurnAsync { private get; init; } = WorksheetOrientation.DetectAsync;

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

    private Task<(byte[] Bytes, string Type, int Degrees)?> OrientStoredPageAsync(MistakeDbContext db,
        ExtractionSource source, bool requireDetector, CancellationToken ct) =>
        OrientationSlots.RunAsync<(byte[] Bytes, string Type, int Degrees)?>(db, async token =>
        {
            var input = await VerifiedSourceAsync(source, token);
            // Workers may restart on a different host from the one that inspected the upload.
            QuestionImage.Inspect(input, source.ContentType);
            int degrees;
            try { degrees = source.PendingTurn ?? await DetectWorksheetTurnAsync(input, token); }
            catch (Exception e) when (!token.IsCancellationRequested &&
                e is Win32Exception or IOException or MagickException or OperationCanceledException)
            {
                logger.LogWarning("Orientation detection unavailable for page {SourceId} ({ErrorType})", source.Id, e.GetType().Name);
                if (requireDetector) throw new ExtractionException("orientation_unavailable", 503);
                return null;
            }
            if (degrees == 0) return null;
            var (bytes, type) = WorksheetOrientation.Rotate(input, degrees);
            return (bytes, type, degrees);
        }, ct);
}
