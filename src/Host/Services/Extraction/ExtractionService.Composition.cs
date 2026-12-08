using Emenda.Common.Oss;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    private async Task<ExtractionPrimaryImage?> ComposePrimaryAsync(Guid jobId, Guid requestKey, ExtractionQuestionDraft draft,
        List<ExtractionCrop> crops, CancellationToken ct)
    {
        if (crops.Count < 2) return null;
        var rows = draft.Composition?.Rows ?? Enumerable.Range(0, crops.Count).Select(i => new List<int> { i }).ToList();
        var image = await QuestionImage.ComposeAsync(crops.Select(c => (c.Width, c.Height)).ToArray(), rows,
            (index, token) => VerifiedCropAsync(crops[index], token), ct);
        if (image is not { } result || result.Bytes.Length > Rules.MaxCropBytes) return null;
        var hash = Payload.HashBytes(result.Bytes);
        var layoutHash = Payload.HashJson(new { kind = "primary-v1", rows, crops = crops.Select(c => c.Sha256).ToArray() });
        var path = $"mistakes/extractions/{jobId:N}/versions/{requestKey:N}/{layoutHash}-{hash}.png";
        await TrackObjectAsync(jobId, path, ct);
        await StoreAsync(path, result.Bytes, "image/png", ct);
        return new(path, result.Width, result.Height, result.Bytes.LongLength, hash);
    }
}
