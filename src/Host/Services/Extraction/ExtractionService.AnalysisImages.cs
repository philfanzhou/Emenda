using Emenda.Common.Oss;
using Emenda.Database.Entities;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    private static AnalysisPreview PreviewProfile(IEnumerable<ExtractionSource> sources) =>
        AnalysisPreview.ForWorksheet(sources.Select(s => (long)s.Width * s.Height));

    private async Task AppendAnalysisImageAsync(List<QuestionAnalysisImage> inputs, ExtractionJobEntity job, AnalysisPreview profile,
        ExtractionSource source, List<ExtractionRegion> regions, byte[]? verifiedOriginal, CancellationToken ct)
    {
        const int maxPreviewBytes = AiTutorQuestionClient.RequestLimit / 4 * 3;
        var path = profile.ObjectPath(job.Id, source.Sha256, source.ContentType);
        byte[] preview;
        if (await oss.ObjectExistsOrThrowAsync(path, ct)) preview = await ReadObjectAsync(path, maxPreviewBytes, ct);
        else
        {
            // Fence concurrent cold requests and job/supplement deletion, not the inference call.
            await using var storage = await SerializeJobAsync(job.Id, ct);
            await using var db = Open();
            var json = await db.ExtractionJobs.Where(j => j.Id == job.Id).Select(j => j.SourcesJson).SingleOrDefaultAsync(ct)
                ?? throw new ExtractionException("not_found", 404);
            var live = Sources(job, json);
            if (PreviewProfile(live) != profile || !live.Contains(source))
                throw new ExtractionException("version_conflict", 409);
            if (await oss.ObjectExistsOrThrowAsync(path, ct)) preview = await ReadObjectAsync(path, maxPreviewBytes, ct);
            else
            {
                preview = QuestionImage.Preview(verifiedOriginal ?? await VerifiedSourceAsync(source, ct), profile);
                if (preview.Length > maxPreviewBytes) throw new ExtractionException("analysis_request_too_large", 413);
                await RegisterJobObjectsAsync(db, job.Id, [path], ct);
                await StoreAsync(path, preview, source.ContentType, ct);
            }
        }
        // Inspect the encoded header; neither the original nor its EXIF frame describes the wire image.
        var prefix = $"data:{source.ContentType};base64,";
        if (inputs.Sum(i => (long)i.DataUrl.Length) + prefix.Length + 4L * ((preview.Length + 2) / 3) > AiTutorQuestionClient.RequestLimit)
            throw new ExtractionException("analysis_request_too_large", 413);
        var metadata = QuestionImage.Inspect(preview, source.ContentType, maxPreviewBytes);
        inputs.Add(new(source.Id, prefix + Convert.ToBase64String(preview), metadata.Width, metadata.Height, regions));
    }

    private static IEnumerable<string> SourceAndAnalysisPaths(ExtractionJobEntity job)
    {
        var sources = Sources(job);
        if (sources.Count == 0) yield break;
        var profile = PreviewProfile(sources);
        foreach (var source in sources)
        {
            yield return source.Path;
            yield return profile.ObjectPath(job.Id, source.Sha256, source.ContentType);
        }
    }
}
