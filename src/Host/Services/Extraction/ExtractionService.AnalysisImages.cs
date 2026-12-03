using Emenda.Common.Oss;
using Emenda.Database.Entities;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    private static AnalysisPreview PreviewProfile(IEnumerable<ExtractionSource> sources) =>
        AnalysisPreview.ForWorksheet(sources.Select(s => (long)s.Width * s.Height));

    private QuestionAnalysisImage AnalysisSource(ExtractionSource source, List<ExtractionRegion> regions) =>
        new(source.Id, source.ContentType, source.Length, source.Width, source.Height, regions,
            ct => VerifiedSourceAsync(source, ct));

    // Include private previews written by older versions when cleaning up a job.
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
