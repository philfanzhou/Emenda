using System.Diagnostics.CodeAnalysis;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

internal static class Rules
{
    internal const int MaxAttempts = 5;
    internal const int MaxSources = 30;
    internal const int MaxWorksheetPages = 60;
    internal const int MaxImageBytes = 15 * 1024 * 1024;

    /// <summary>The highest subject number a question may carry.</summary>
    internal const int MaxSubject = 9;

    /// <summary>The highest grade a question may carry.</summary>
    internal const int MaxGrade = 12;

    /// <summary>The longest statement or student answer a question may carry.</summary>
    internal const int MaxQuestionTextLength = 8000;

    /// <summary>The longest reference answer, explanation or evidence a question may carry.</summary>
    internal const int MaxAnswerTextLength = 16000;

    /// <summary>The most regions a question may carry.</summary>
    internal const int MaxQuestionRegions = 32;

    internal static bool ValidComposition(ExtractionComposition layout, int count) =>
        layout.Rows is { Count: > 0 } rows && rows.Count <= count &&
        rows.All(row => row is { Count: > 0 } && row.Count <= count) &&
        rows.SelectMany(row => row).Order().SequenceEqual(Enumerable.Range(0, count));

    internal const int MaxCropBytes = 64 * 1024 * 1024;

    /// <summary>
    /// A question picture is scaled down as far as the image bounds need. Below half of the original resolution it may
    /// not be legible: it is still published, flagged <c>question_image_reduced</c> so a recrop or re-upload is offered.
    /// </summary>
    internal const double MinPictureScale = 0.5;

    /// <summary>Newly covering more than this share of another question's region needs clarification.</summary>
    internal const double AdjustmentOverlapLimit = 0.2;

    /// <summary>
    /// Collect an incorrect answer or an explicit request. Leave uncertainty in the analysis.
    /// </summary>
    internal static bool Collected(ExtractionQuestionDraft question) =>
        !question.Dismissed && (question.Outcome == "incorrect" || question.IncludedByRequest);

    /// <summary>
    /// Accepts a model adjustment only when it changes the selected question alone: same identity, subject,
    /// grade, no split, merge or new record, and no crop reaching
    /// into another question.
    /// </summary>
    internal static ExtractionQuestionDraft Adjustment(List<ExtractionQuestionDraft> current, ExtractionQuestionDraft target,
        List<ExtractionQuestionDraft> proposed, IReadOnlyCollection<ExtractionSource> sources)
    {
        if (proposed.Count != 1 || proposed[0] is not { } adjusted || adjusted.Id != target.Id
            || adjusted.Subject != target.Subject)
            throw new ExtractionException("adjustment_out_of_scope", 422);
        // An adjustment changes crops and content; the existing grade is preserved.
        adjusted = adjusted with { Grade = target.Grade,
            IncludedByRequest = adjusted.Outcome == "correct" && (adjusted.IncludedByRequest || target.IncludedByRequest), Dismissed = target.Dismissed };
        try { ValidateQuestions(current.Select(q => q.Id == target.Id ? adjusted : q).ToList(), sources, automatic: false); }
        catch (ExtractionException error) when (error.Code == "duplicate_question")
        { throw new ExtractionException("adjustment_out_of_scope", 422); }
        catch (ExtractionException) { throw new ExtractionException("invalid_analysis_response", 502); }
        foreach (var region in current.Where(q => q.Id != target.Id).SelectMany(q => q.Regions))
        {
            // Only coverage the adjustment adds counts, summed over all of its regions; an existing
            // shared boundary is not a new claim.
            var added = CoveredArea(adjusted.Regions, region) - CoveredArea(target.Regions, region);
            if (added > AdjustmentOverlapLimit * (region.X1 - region.X0) * (region.Y1 - region.Y0))
                throw new ExtractionException("clarification_required", 422);
        }
        return adjusted;
    }

    /// <summary>Only collected and out-of-scope records contribute content to a fresh result.</summary>
    internal static List<ExtractionQuestionDraft> Reanalysis(IReadOnlyList<ExtractionQuestionView> current,
        IReadOnlySet<Guid> protectedIds, IReadOnlySet<Guid> activeItems, IReadOnlySet<int> allowedSubjects, List<ExtractionQuestionDraft>? proposed,
        IReadOnlyCollection<ExtractionSource> sources, Func<int, Guid> newId)
    {
        if (proposed is null || proposed.Any(q => q is null || q.Id != Guid.Empty || q.Dismissed))
            throw new ExtractionException("invalid_analysis_response", 502);
        var fresh = proposed.Select((q, i) => q with { Id = newId(i),
            IncludedByRequest = q.Outcome == "correct" && q.IncludedByRequest }).ToList();
        try { ValidateQuestions(fresh, sources, automatic: false); }
        catch (ExtractionException) { throw new ExtractionException("invalid_analysis_response", 502); }

        var retained = current.Where(v => protectedIds.Contains(v.Question.Id)).Select(v => v.Question).ToList();
        var collected = current.Where(v => v.ItemId is { } item && activeItems.Contains(item)).Select(v => v.Question).ToList();
        var result = new List<ExtractionQuestionDraft>();
        var used = new HashSet<Guid>();
        foreach (var q in fresh.Where(q => allowedSubjects.Contains(q.Subject)))
        {
            // The model has no database IDs. Use the original page geometry to recognize a collected
            // question even if its transcription changed. Ambiguous overlaps must not replace collected work.
            var overlaps = collected.Where(old => old.Regions.Any(r =>
                CoveredArea(q.Regions, r) > AdjustmentOverlapLimit * Area(r)) ||
                q.Regions.Any(r => CoveredArea(old.Regions, r) > AdjustmentOverlapLimit * Area(r))).ToList();
            // Two subjects can share the same page. An exact same-subject binding takes
            // precedence over a different subject's overlapping region.
            var exact = overlaps.Where(old => old.Subject == q.Subject && old.Regions.SequenceEqual(q.Regions)).ToList();
            if (exact.Count == 1 && overlaps.Count(old => old.Subject == q.Subject) == 1) overlaps = exact;
            if (overlaps.Count > 0)
            {
                if (overlaps.Count == 1 && q.Regions.All(r => CoveredArea(overlaps[0].Regions, r) >= 0.5 * Area(r))
                    && overlaps[0].Regions.All(r => CoveredArea(q.Regions, r) >= 0.5 * Area(r))
                    && used.Add(overlaps[0].Id))
                {
                    result.Add(overlaps[0]);
                    continue;
                }
                throw new ExtractionException("clarification_required", 422);
            }
            // An exact location may reuse a live binding. Its prior judgment and collection flags never carry forward.
            var matches = current.Where(v => !protectedIds.Contains(v.Question.Id) && !v.ItemDeleted &&
                v.Question.Subject == q.Subject && v.Question.Regions.SequenceEqual(q.Regions)).Take(2).ToList();
            result.Add(matches.Count == 1 && used.Add(matches[0].Question.Id)
                ? q with { Id = matches[0].Question.Id } : q);
        }
        var pages = sources.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i);
        (int, double, double) Start(ExtractionQuestionDraft q) => (pages[q.Regions[0].SourceId], q.Regions[0].Y0, q.Regions[0].X0);
        foreach (var old in retained.Where(q => !used.Contains(q.Id)))
        {
            var at = result.FindIndex(q => Start(q).CompareTo(Start(old)) > 0);
            result.Insert(at < 0 ? result.Count : at, old);
        }
        return result;
    }

    private static double Area(ExtractionRegion region) => (region.X1 - region.X0) * (region.Y1 - region.Y0);

    /// <summary>Area of the union of <paramref name="regions"/> inside <paramref name="within"/>.</summary>
    private static double CoveredArea(IEnumerable<ExtractionRegion> regions, ExtractionRegion within)
    {
        var clipped = regions.Where(r => r.SourceId == within.SourceId)
            .Select(r => (X0: Math.Max(r.X0, within.X0), Y0: Math.Max(r.Y0, within.Y0), X1: Math.Min(r.X1, within.X1), Y1: Math.Min(r.Y1, within.Y1)))
            .Where(r => r.X0 < r.X1 && r.Y0 < r.Y1).ToList();
        var xs = clipped.SelectMany(r => new[] { r.X0, r.X1 }).Distinct().Order().ToList();
        var ys = clipped.SelectMany(r => new[] { r.Y0, r.Y1 }).Distinct().Order().ToList();
        var area = 0d;
        for (var i = 0; i + 1 < xs.Count; i++)
            for (var j = 0; j + 1 < ys.Count; j++)
            {
                var (x, y) = ((xs[i] + xs[i + 1]) / 2, (ys[j] + ys[j + 1]) / 2);
                if (clipped.Any(r => r.X0 <= x && x <= r.X1 && r.Y0 <= y && y <= r.Y1))
                    area += (xs[i + 1] - xs[i]) * (ys[j + 1] - ys[j]);
            }
        return area;
    }

    internal static void ValidateUpload(ExtractionUpload upload)
    {
        if (upload is null || upload.Grade is < 1 or > 12 || string.IsNullOrWhiteSpace(upload.SourceKey) || upload.SourceKey.Length > 64 ||
            upload.SourceKey.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw new ExtractionException("invalid_request");
        ValidateImages(upload.StudentId, upload.Images);
    }

    internal static void ValidateImages(string studentId, List<ExtractionImage> images)
    {
        if (string.IsNullOrWhiteSpace(studentId) || studentId.Length > 36)
            throw new ExtractionException("invalid_request");
        ValidateImages(images);
    }

    internal static void ValidateImages(List<ExtractionImage> images)
    {
        if (images is null || images.Count is < 1 or > MaxSources ||
            images.Any(i => i is null || i.Content is null || i.Content.Length is 0 or > MaxImageBytes ||
                i.ContentType is not ("image/jpeg" or "image/png")))
            throw new ExtractionException("invalid_request");
    }

    internal static void ValidateQuestions([NotNull] List<ExtractionQuestionDraft>? questions,
        IReadOnlyCollection<ExtractionSource> sources, bool automatic)
    {
        if (questions is null ||
            questions.Any(q => q is null) || questions.Select(q => q.Id).Distinct().Count() != questions.Count)
            throw new ExtractionException("invalid_questions");
        var sourceIds = sources.Select(s => s.Id).ToHashSet();
        foreach (var q in questions)
        {
            if (q.Id == Guid.Empty || q.Subject is < 1 or > MaxSubject || q.Grade is < 1 or > MaxGrade || string.IsNullOrWhiteSpace(q.Statement) ||
                q.Statement.Length > MaxQuestionTextLength || q.StudentAnswer?.Length > MaxQuestionTextLength ||
                q.ReferenceAnswer is null || q.ReferenceAnswer.Length > MaxAnswerTextLength ||
                q.Explanation is null || q.Explanation.Length > MaxAnswerTextLength || q.Evidence is null || q.Evidence.Length > MaxAnswerTextLength ||
                automatic && q.Dismissed || q.Dismissed && q.IncludedByRequest ||
                q.Outcome is not ("correct" or "incorrect" or "unknown") || q.IncludedByRequest && q.Outcome != "correct" ||
                q.Regions is null || q.Regions.Count is < 1 or > MaxQuestionRegions)
                throw new ExtractionException("invalid_questions");
            if (q.Outcome != "unknown" && (string.IsNullOrWhiteSpace(q.StudentAnswer) ||
                string.IsNullOrWhiteSpace(q.ReferenceAnswer) || string.IsNullOrWhiteSpace(q.Evidence)))
                throw new ExtractionException("judgment_requires_evidence");
            foreach (var r in q.Regions)
            {
                if (r is null || !sourceIds.Contains(r.SourceId) || !double.IsFinite(r.X0) || !double.IsFinite(r.Y0) ||
                    !double.IsFinite(r.X1) || !double.IsFinite(r.Y1) || r.X0 < 0 || r.Y0 < 0 || r.X1 > 1 ||
                    r.Y1 > 1 || r.X0 >= r.X1 || r.Y0 >= r.Y1)
                    throw new ExtractionException("invalid_region");
            }
            if (q.Composition is { } composition && !ValidComposition(composition, q.Regions.Count))
                throw new ExtractionException("invalid_composition");
            if (q.Regions.Distinct().Count() != q.Regions.Count) throw new ExtractionException("duplicate_region");
        }
        if (automatic && questions.Count > 0 && !sourceIds.SetEquals(questions.SelectMany(q => q.Regions).Select(r => r.SourceId)))
            throw new ExtractionException("source_omitted");
        var canonical = questions.Select(q => Payload.HashJson(new { q.Subject, q.Statement, q.StudentAnswer,
            Regions = q.Regions.OrderBy(r => r.SourceId).ThenBy(r => r.X0).ThenBy(r => r.Y0).ThenBy(r => r.X1).ThenBy(r => r.Y1) })).ToList();
        if (canonical.Distinct().Count() != canonical.Count) throw new ExtractionException("duplicate_question");
    }
}
