using Emenda.Common.Oss;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    /// <summary>The most times a picture is redrawn smaller to fit the image byte budget.</summary>
    private const int MaxByteRetries = 8;

    /// <summary>The share of the planned scale a picture keeps after each byte-budget retry.</summary>
    private const double ByteRetryScaleFactor = 0.7;

    /// <summary>
    /// The question's one stored picture, cut from the originals in region reading order. One region is stored as its
    /// crop; several are stacked (or laid out by the optional rows). No per-region object is written. A picture is
    /// always drawn, scaled down as far as the image bounds need; below <see cref="Rules.MinPictureScale"/> it is
    /// reported as reduced, so a recrop or re-upload can be offered.
    /// </summary>
    private async Task<(ExtractionPrimaryImage Picture, bool Reduced)> ComposeQuestionImageAsync(Guid jobId, Guid requestKey,
        ExtractionQuestionDraft draft, IReadOnlyDictionary<Guid, ExtractionSource> sources, CancellationToken ct,
        string? stagingStudent = null)
    {
        // Plan from the recorded upright page sizes before any original is decoded.
        var pages = draft.Regions.Select(r => r.SourceId).Distinct().ToDictionary(id => id, id => (sources[id].Width, sources[id].Height));
        var maxScale = 1d;
        for (int sizeFixes = 0, byteRetries = 0; ;)
        {
            var natural = draft.Regions.Select(r => QuestionImage.CropSize(pages[r.SourceId].Width, pages[r.SourceId].Height,
                r.X0, r.Y0, r.X1, r.Y1)).ToArray();
            QuestionImage.PictureLayout layout;
            try
            {
                layout = QuestionImage.Plan(natural, PictureRows(draft), maxScale);
            }
            catch (ArgumentException)
            {
                throw new ExtractionException("crop_too_large", 413);
            }
            (byte[] Bytes, int Width, int Height) image;
            try
            {
                image = await DrawAsync(draft, sources, layout, ct);
            }
            catch (PageMismatch mismatch) when (sizeFixes++ < pages.Count)
            {
                // A recorded page size that disagrees with the verified original must neither stretch the picture nor
                // fail the worksheet: plan again from the size the original actually decodes to.
                logger.LogWarning("Question picture page size differs from its record; planning from the decoded size");
                pages[mismatch.SourceId] = mismatch.Size;
                continue;
            }
            if (image.Bytes.Length <= Rules.MaxCropBytes)
            {
                var hash = Payload.HashBytes(image.Bytes);
                var path = $"mistakes/extractions/{jobId:N}/versions/{requestKey:N}/{PictureKey(draft, sources)}-{hash}.png";
                await TrackObjectAsync(jobId, path, ct, stagingStudent);
                await StoreAsync(path, image.Bytes, "image/png", ct);
                return (new(path, image.Width, image.Height, image.Bytes.LongLength, hash), layout.Scale < Rules.MinPictureScale);
            }
            // A PNG over the byte limit within the pixel bounds is unusual (noisy photos); draw it smaller, a few times.
            if (++byteRetries > MaxByteRetries) throw new ExtractionException("crop_too_large", 413);
            maxScale = layout.Scale * ByteRetryScaleFactor;
        }
    }

    private sealed class PageMismatch(Guid sourceId, (int Width, int Height) size) : Exception
    {
        public Guid SourceId { get; } = sourceId;
        public (int Width, int Height) Size { get; } = size;
    }

    // One original at a time, each part cut straight at its planned size.
    private async Task<(byte[] Bytes, int Width, int Height)> DrawAsync(ExtractionQuestionDraft draft,
        IReadOnlyDictionary<Guid, ExtractionSource> sources, QuestionImage.PictureLayout layout, CancellationToken ct)
    {
        var parts = new byte[draft.Regions.Count][];
        foreach (var page in draft.Regions.Select((region, index) => (region, index)).GroupBy(p => p.region.SourceId))
        {
            var original = await VerifiedSourceAsync(sources[page.Key], ct);
            List<byte[]> cut;
            try
            {
                cut = QuestionImage.CropParts(original, page.Select(p => (p.region.X0, p.region.Y0, p.region.X1, p.region.Y1,
                    layout.Sizes[p.index].Width, layout.Sizes[p.index].Height)).ToList(), layout.Scale, ct);
            }
            catch (QuestionImage.PageSizeMismatchException mismatch)
            {
                throw new PageMismatch(page.Key, (mismatch.Width, mismatch.Height));
            }
            foreach (var (part, (_, index)) in cut.Zip(page)) parts[index] = part;
        }
        return parts.Length == 1 ? (parts[0], layout.Width, layout.Height) : QuestionImage.Compose(parts, layout, ct);
    }

    private const string PictureReduced = "question_image_reduced";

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
