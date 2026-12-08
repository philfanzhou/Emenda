using Emenda.Common.Oss;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    /// <summary>
    /// The question's one stored picture, cut from the originals in region reading order. One region is stored as its
    /// crop; several are stacked (or laid out by the optional rows). No per-region object is written. Null when the
    /// picture would need a scale below <paramref name="minScale"/> to fit the image bounds.
    /// </summary>
    private async Task<ExtractionPrimaryImage?> ComposeQuestionImageAsync(Guid jobId, Guid requestKey,
        ExtractionQuestionDraft draft, IReadOnlyDictionary<Guid, ExtractionSource> sources, double minScale, CancellationToken ct)
    {
        // Plan from the recorded upright page sizes, so nothing is decoded for a picture that cannot be drawn.
        var natural = draft.Regions.Select(r => QuestionImage.CropSize(sources[r.SourceId].Width, sources[r.SourceId].Height,
            r.X0, r.Y0, r.X1, r.Y1)).ToArray();
        if (QuestionImage.Plan(natural, PictureRows(draft), minScale) is not { } layout) return null;
        // One original at a time, each part cut straight at its planned size.
        var parts = new byte[draft.Regions.Count][];
        foreach (var page in draft.Regions.Select((region, index) => (region, index)).GroupBy(p => p.region.SourceId))
        {
            var original = await VerifiedSourceAsync(sources[page.Key], ct);
            List<byte[]> cut;
            try
            {
                cut = QuestionImage.CropParts(original, page.Select(p => (p.region.X0, p.region.Y0, p.region.X1, p.region.Y1,
                    layout.Sizes[p.index].Width, layout.Sizes[p.index].Height)).ToList(), ct);
            }
            catch (InvalidDataException)
            {
                // The recorded page size disagrees with the verified original: never store a stretched picture.
                logger.LogWarning("Question picture parts do not match their recorded page size");
                throw new ExtractionException("source_bytes_conflict", 503);
            }
            foreach (var (part, (_, index)) in cut.Zip(page)) parts[index] = part;
        }
        var image = parts.Length == 1 ? (parts[0], layout.Width, layout.Height) : QuestionImage.Compose(parts, layout, ct);
        if (image.Item1.Length > Rules.MaxCropBytes) return null;
        var hash = Payload.HashBytes(image.Item1);
        var path = $"mistakes/extractions/{jobId:N}/versions/{requestKey:N}/{PictureKey(draft, sources)}-{hash}.png";
        await TrackObjectAsync(jobId, path, ct);
        await StoreAsync(path, image.Item1, "image/png", ct);
        return new(path, image.Item2, image.Item3, image.Item1.LongLength, hash);
    }

    private const string PictureTooLarge = "question_image_too_large";

    private static List<List<int>> PictureRows(ExtractionQuestionDraft draft) =>
        draft.Composition?.Rows ?? Enumerable.Range(0, draft.Regions.Count).Select(i => new List<int> { i }).ToList();

    // Names every input of the picture: the ordered boxes, their layout and the exact original bytes.
    private static string PictureKey(ExtractionQuestionDraft draft, IReadOnlyDictionary<Guid, ExtractionSource> sources) =>
        Payload.HashJson(new { kind = "question-picture-v1", regions = draft.Regions, rows = PictureRows(draft),
            originals = draft.Regions.Select(r => sources[r.SourceId].Sha256).ToArray() });

    /// <summary>The prior picture still matches when it was made from the same boxes, layout and originals.</summary>
    private static bool PictureMatches(ExtractionQuestionView? old, ExtractionQuestionDraft draft,
        IReadOnlyDictionary<Guid, ExtractionSource> sources) =>
        old is { ItemDeleted: false, Images.Count: 0, PrimaryImage: { } picture } &&
        picture.Path[(picture.Path.LastIndexOf('/') + 1)..].StartsWith(PictureKey(draft, sources) + "-", StringComparison.Ordinal);
}
