using System.Text.Json.Serialization;
using Emenda.Common.Oss;
using Emenda.Service.Dtos;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

internal sealed record ResultSummary(Guid Id, string Status, int Version, string? ErrorCode,
    IReadOnlyList<ResultGroup> Groups)
{
    // Match the persisted Portal/Student subject IDs, not a model-provided ordering.
    private static readonly string[] Subjects = ["语文", "数学", "英语", "物理", "化学", "生物", "历史", "地理", "政治"];

    public static ResultSummary From(ExtractionJobView job, ExtractionImageResponses images)
    {
        var groups = job.Questions.Concat(job.DismissedQuestions).GroupBy(q => (q.Question.Subject, q.Question.Grade))
            .OrderBy(g => g.Key.Subject).ThenBy(g => g.Key.Grade ?? int.MaxValue)
            .Select(group =>
            {
                // Every collected question is one mistake to review: unknown ones and correct ones collected on request
                // are listed, but only incorrect judgments are counted as incorrect.
                // A question flagged as undrawable has no item yet; it is shown on the task, not as a mistake card.
                var mistakes = group.Where(q => !q.ItemDeleted && q.ImageError is null && Rules.Collected(q.Question)).Select(q =>
                    new ResultMistake(q.Question.Id, q.ItemId, q.ItemDeleted,
                        q.Question.Statement, q.Question.StudentAnswer, q.Question.ReferenceAnswer,
                        q.Question.Explanation, q.Question.Evidence,
                        q.PrimaryImage is not null
                            ? [images.Crop(job.Id, q, job.Version, q.Images.Count, ImageVariants.Thumbnail)]
                            : q.Images.Select((_, index) =>
                                images.Crop(job.Id, q, job.Version, index, ImageVariants.Thumbnail)).ToArray(),
                        q.Question.IncludedByRequest))
                    .ToArray();
                return new ResultGroup(new ResultCounts(group.Key.Subject,
                    Subjects[group.Key.Subject - 1], group.Key.Grade, group.Count(),
                    group.Count(q => !q.Question.Dismissed && !q.ItemDeleted && q.Question.Outcome == "incorrect"), mistakes.Length), mistakes);
            }).ToArray();
        return new(job.Id, job.Status, job.Version, job.ErrorCode, groups);
    }
}

internal sealed record ResultGroup(ResultCounts Summary, IReadOnlyList<ResultMistake> Mistakes);
internal sealed record ResultCounts(int Subject, string SubjectName, int? Grade, int Total, int Incorrect, int MistakeCount);
internal sealed record ResultMistake(Guid QuestionId, Guid? ItemId, bool ItemDeleted,
    string Statement, string? StudentAnswer, string ReferenceAnswer, string Explanation, string Evidence, IReadOnlyList<ImageDisplayLinks> ImageLinks,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IncludedByRequest = false)
{
    public IEnumerable<string> Images => ImageLinks.Select(image => image.DisplayUrl);
}
