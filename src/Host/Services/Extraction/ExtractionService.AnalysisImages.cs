using Emenda.Common.Oss;
using Emenda.Database.Entities;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    private async Task<QuestionAnalysisImage> AnalysisImageAsync(ExtractionJobEntity job, AnalysisPreview profile,
        ExtractionSource source, List<ExtractionRegion> regions, byte[]? verifiedOriginal, CancellationToken ct)
    {
        var path = profile.ObjectPath(job.Id, source.Sha256);
        byte[] jpeg;
        if (await oss.ObjectExistsOrThrowAsync(path, ct)) jpeg = await ReadObjectAsync(path, profile.MaxBytes, ct);
        else
        {
            // Fence concurrent cold requests and job/supplement deletion, not the inference call.
            await using var storage = await SerializeJobAsync(job.Id, ct);
            await using var db = Open();
            var json = await db.ExtractionJobs.Where(j => j.Id == job.Id).Select(j => j.SourcesJson).SingleOrDefaultAsync(ct)
                ?? throw new ExtractionException("not_found", 404);
            var live = Sources(job, json);
            if (AnalysisPreview.ForWorksheet(live.Count) != profile || !live.Contains(source))
                throw new ExtractionException("version_conflict", 409);
            if (await oss.ObjectExistsOrThrowAsync(path, ct)) jpeg = await ReadObjectAsync(path, profile.MaxBytes, ct);
            else
            {
                jpeg = QuestionImage.Preview(verifiedOriginal ?? await VerifiedSourceAsync(source, ct), profile.MaxBytes, (uint)profile.MaxEdge);
                await RegisterJobObjectsAsync(db, job.Id, [path], ct);
                await StoreAsync(path, jpeg, "image/jpeg", ct);
            }
        }
        // Inspect the encoded header; neither the original nor its EXIF frame describes the wire image.
        var metadata = QuestionImage.Inspect(jpeg, "image/jpeg");
        return new(source.Id, "data:image/jpeg;base64," + Convert.ToBase64String(jpeg), metadata.Width, metadata.Height, regions);
    }

    private static IEnumerable<string> SourceAndAnalysisPaths(ExtractionJobEntity job)
    {
        var sources = Sources(job);
        foreach (var source in sources)
        {
            yield return source.Path;
            yield return AnalysisPreview.ForWorksheet(sources.Count).ObjectPath(job.Id, source.Sha256);
        }
    }
}
