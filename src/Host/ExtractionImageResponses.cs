using Emenda.Common.Oss;
using Emenda.Service.Dtos;
using Emenda.Service.Intake;

namespace Emenda.Host;

/// <summary>Add caller-appropriate display links at the HTTP boundary, after loading the stored snapshot.</summary>
internal sealed class ExtractionImageResponses(string routePrefix)
{
    public ExtractionJobView Job(ExtractionJobView job, string size = ImageVariants.Small) => job with
    {
        Sources = Sources(job.Id, job.Sources, size),
        Questions = job.Questions.Select(q => Question(job.Id, job.Version, q, size)).ToList()
    };

    public ExtractionSnapshot Snapshot(Guid job, int version, ExtractionSnapshot snapshot) => snapshot with
    {
        Questions = snapshot.Questions.Select(q => Question(job, version, q, ImageVariants.Small)).ToList()
    };

    public ExtractionQuestionRevisionView Revision(ExtractionQuestionRevisionView revision) => revision with
    {
        Question = revision.Question is { } q ? Question(revision.Id, revision.Version, q, ImageVariants.Small) : null
    };

    public ExtractionSupplementView Supplement(Guid job, ExtractionSupplementView supplement) =>
        supplement.Status == "Completed" ? supplement with { Sources = Sources(job, supplement.Sources, ImageVariants.Small) } : supplement with { Sources = supplement.Sources.Select(s => s with { OrientationChecked = false, PendingTurn = null, UploadRotation = null }).ToList() };

    public ImageDisplayLinks Crop(Guid job, Guid question, int version, int index, string size) =>
        new($"{routePrefix}/{job:D}/questions/{question:D}/images/{version}/{index}", size);

    private List<ExtractionSource> Sources(Guid job, List<ExtractionSource> sources, string size) =>
        sources.Select(s => s with { OrientationChecked = false, PendingTurn = null, UploadRotation = null, Links = new($"{routePrefix}/{job:D}/sources/{s.Id:D}", size) }).ToList();

    private ExtractionQuestionView Question(Guid job, int version, ExtractionQuestionView question, string size) => question with
    {
        Images = question.Images.Select((crop, i) => crop with { Links = Crop(job, question.Question.Id, version, i, size) }).ToList(),
        Supplement = question.Supplement is { } supplement ? Supplement(job, supplement) : null
    };
}
