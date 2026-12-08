using Emenda.Common.Oss;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    /// <summary>
    /// The question's one stored picture, cut from the originals in region reading order. One region is stored as its
    /// crop; several are stacked (or laid out by the optional rows). No per-region object is written.
    /// </summary>
    private async Task<ExtractionPrimaryImage> ComposeQuestionImageAsync(Guid jobId, Guid requestKey,
        ExtractionQuestionDraft draft, IReadOnlyDictionary<Guid, ExtractionSource> sources, CancellationToken ct)
    {
        var originals = new Dictionary<Guid, byte[]>();
        var parts = new List<(byte[] Bytes, int Width, int Height)>();
        foreach (var region in draft.Regions)
        {
            if (!originals.TryGetValue(region.SourceId, out var original))
                originals[region.SourceId] = original = await VerifiedSourceAsync(sources[region.SourceId], ct);
            parts.Add(QuestionImage.Crop(original, region.X0, region.Y0, region.X1, region.Y1));
        }
        originals.Clear();
        var image = parts.Count == 1 ? parts[0]
            : QuestionImage.Compose(parts, PictureRows(draft), Rules.MinPictureScale, ct) is { } composed
                ? (composed.Bytes, composed.Width, composed.Height)
                : throw new ExtractionException("question_image_too_large", 422);
        if (image.Bytes.Length > Rules.MaxCropBytes) throw new ExtractionException("question_image_too_large", 422);
        var hash = Payload.HashBytes(image.Bytes);
        var path = $"mistakes/extractions/{jobId:N}/versions/{requestKey:N}/{PictureKey(draft, sources)}-{hash}.png";
        await TrackObjectAsync(jobId, path, ct);
        await StoreAsync(path, image.Bytes, "image/png", ct);
        return new(path, image.Width, image.Height, image.Bytes.LongLength, hash);
    }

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
