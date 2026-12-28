using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Services.ExamRecords;
using static Emenda.Host.Services.Records.ExamRecordJson;
using Codes = Emenda.Host.Services.Records.ExamRecordRuleCodes;

namespace Emenda.Host.Services.Records;

internal sealed record ExamRecordSourceVersions(string Pages, string? Annotations = null, string? Grade = null, string? Extraction = null);

internal sealed record ExamRecordMergeResult(
    bool Accepted, bool Changed, string Outcome, JsonObject? Snapshot, JsonObject? NormalizedChanges,
    IReadOnlyList<ExamRecordFinding> Findings, ExamRecordMatchResult? Match, ExamRecordValidationResult? Validation);

/// <summary>Pure, scoped reconciliation shared by preflight and save. The caller binds authorization and rechecks material under lock.</summary>
internal sealed partial class ExamRecordMerge(ExamRecordScope scope, ExamRecordActor actor, DateTimeOffset now)
{
    private readonly string _timestamp = now.ToUniversalTime().ToString("O");
    private readonly List<ExamRecordFinding> _issues = [];
    private readonly HashSet<string> _fresh = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _stored = new(StringComparer.Ordinal);
    private ExamRecordMatchResult? _match;

    internal static ExamRecordMergeResult Apply(
        ExamRecordScope scope, ExamRecordActor actor, JsonObject delta, DateTimeOffset now,
        ExamRecordValidationContext? context = null, ExamRecordSourceVersions? expected = null,
        ExamRecordSourceVersions? current = null, JsonObject? guidance = null)
    {
        var merge = new ExamRecordMerge(scope, actor, now);
        if (expected != null)
        {
            void Compare(string name, string? before, string? after)
            {
                if (before != after)
                    merge.Fail(name == "annotations" ? Codes.StaleAnnotation : Codes.StaleEvidence, "/baselineDigest",
                        new Dictionary<string, object?> { ["refresh"] = name });
            }
            Compare("pages", expected.Pages, current?.Pages);
            Compare("annotations", expected.Annotations, current?.Annotations);
            Compare("grade", expected.Grade, current?.Grade);
            Compare("extraction", expected.Extraction, current?.Extraction);
        }
        if (scope.BaseRevision > 0 && Int(scope.BaseBody["formatVersion"]) != 1)
            merge.Fail(Codes.UnsupportedFormatVersion, "/formatVersion");
        if (scope.CurrentPages is not { Count: > 0 })
            merge.Fail(Codes.StaleEvidence, "/baselineDigest");
        if (merge._issues.Count > 0) return merge.Reject();
        try
        {
            return merge.Plan(delta.DeepClone().AsObject(), context ?? ExamRecordValidationContext.Empty, guidance);
        }
        catch (OverflowException)
        {
            merge.Fail(Codes.InvalidRange, "/delta");
            return merge.Reject();
        }
    }

    private void Fail(string code, string pointer, IReadOnlyDictionary<string, object?>? details = null) =>
        _issues.Add(ExamRecordFinding.FromRule(code, pointer, details: details));

    private ExamRecordMergeResult Reject() =>
        new(false, false, ExamRecordOutcome.Rejected, null, null, _issues, _match, null);

    private ExamRecordMergeResult Plan(JsonObject delta, ExamRecordValidationContext context, JsonObject? guidance)
    {
        if (!_inventoryOnly && scope.BaseRevision > 0 && RebuildScores(delta, context, guidance) is { } refreshed)
            return refreshed;
        var scoring = delta.Remove("scoringRules", out var rules);
        var hasSources = delta.Remove("scoreSources", out var observations);
        if (hasSources || scoring)
        {
            if (hasSources && observations is not JsonArray { Count: > 0 and <= 4096 })
            {
                Fail(Codes.InvalidEvidence, "/delta/scoreSources");
                return Reject();
            }
            var failure = PrepareScores(delta, scoring ? rules : new JsonArray(), context, guidance, Arr(observations));
            if (failure is not null) return failure;
        }
        var body = scope.BaseRevision == 0 ? EmptyBody() : scope.BaseBody.DeepClone().AsObject();
        // Reconcile against the current inventory while keeping each earlier descriptor intact.
        var priorPages = body["pages"]!;
        if (scope.BaseRevision != 0) body["pages"] = CurrentPages(priorPages.AsArray());
        var before = body.DeepClone();
        var source = body["source"]!.AsObject();
        var evidence = source["evidence"]!.AsArray();
        if (delta.Remove("locations", out var locations) && !ReadLocations(locations)) return Reject();
        var checks = ExamRecordValidator.ValidateChange(body, delta, context);
        if (!checks.Accepted)
        {
            _issues.AddRange(checks.Findings);
            return Reject();
        }
        InspectInput(delta, "/delta");
        if (_issues.Count > 0) return Reject();
        NormalizeEvidence(delta, evidence, context);
        if (_issues.Count > 0) return Reject();

        _match = new ExamRecordMatcher().Match(scope with { BaseBody = body }, new ExamRecordSubmission
        {
            Actor = actor, Questions = Arr(delta["questions"]) ?? [], Evidence = Arr(delta["evidence"]) ?? []
        });
        foreach (var outcome in _match.Outcomes.Where(o => o.Outcome == ExamRecordMatchOutcome.Rejected))
        {
            var code = ExamRecordWireNames.ReasonCode(outcome.Rejection ?? ExamRecordRejectionCode.InvalidRequest);
            Fail(ExamRecordRuleCatalogue.Find(ExamRecordRuleCatalogue.IdPrefix + code)?.Code ?? Codes.InvalidAlignment,
                "/delta/questions", new Dictionary<string, object?> { ["ref"] = outcome.Reference, ["reason"] = code });
        }
        if (_match.Outcomes.Any(o => o.Outcome == ExamRecordMatchOutcome.Unresolved) && _match.Alignments.Count == 0)
            Fail(Codes.InvalidAlignment, "/delta/questions");
        if (_issues.Count > 0) return Reject();
        if (delta["evidence"] is JsonArray descriptors)
            foreach (var descriptor in descriptors) evidence.Add(descriptor!.DeepClone());
        if (delta["recordContext"] is JsonObject contextDelta)
            MergeFields(source["recordContext"]!.AsObject(), contextDelta, "/source/recordContext", null);
        var normalized = ApplyContainers(body["questions"]!.AsArray(), Arr(delta["questions"]) ?? [], _match);
        if (_issues.Count == 0 && _locations != null) BindLocations(body, evidence);
        if (_issues.Count > 0) return Reject();
        if (_scoringHistory != null)
            (body["extensions"] ??= new JsonObject())[ScoringExtension] = _scoringHistory;
        if (!_inventoryOnly && body["extensions"]?[ScoringExtension] is JsonArray ledger)
            VerifyScores(body, ledger, context);
        if (_issues.Count != 0) return Reject();
        var changed = scope.BaseRevision == 0 || !JsonNode.DeepEquals(before, body);
        if (changed)
        {
            body["rules"] = new JsonObject { ["version"] = ExamRecordRuleCatalogue.Version, ["digest"] = ExamRecordRuleCatalogue.Digest };
            if (guidance is not null) body["guidance"] = guidance.DeepClone();
            body["coverage"] = JsonSerializer.SerializeToNode(ExamRecordValidator.ComputeCoverage(body, context));
        }
        else body["pages"] = priorPages;
        var result = ExamRecordValidator.ValidateSnapshot(scope.BaseRevision == 0 ? null : scope.BaseBody,
            body, context, retainHistoricalSources: true);
        if (!result.Accepted)
        {
            _issues.AddRange(result.Findings);
            return Reject();
        }
        var diff = new JsonObject
        {
            ["recordContextFields"] = JsonSerializer.SerializeToNode(Obj(delta["recordContext"])?.Select(x => x.Key).Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>()),
            ["evidenceIds"] = JsonSerializer.SerializeToNode(_fresh.Order(StringComparer.Ordinal)),
            ["questions"] = normalized
        };
        if (_normalizedSources != null) diff["scoreSources"] = _normalizedSources;
        if (_normalizedRules != null) diff["scoringRules"] = _normalizedRules;
        if (_locations != null) diff["locations"] = _locations;
        return new(true, changed, result.Outcome, body, diff, result.Findings, _match, result);
    }

    private JsonArray CurrentPages(JsonArray previous)
    {
        var pages = new JsonArray();
        foreach (var page in scope.CurrentPages!.OrderBy(p => p.Order))
        {
            var item = previous.OfType<JsonObject>().FirstOrDefault(p =>
                Str(p["pageId"]) == page.PageId && Str(p["digest"]) == page.Digest)?.DeepClone().AsObject() ?? new();
            item["pageId"] = page.PageId;
            item["order"] = page.Order;
            item["digest"] = page.Digest;
            if (page.Role is "question" or "answer_card" or "mixed" or "other") item["role"] = page.Role;
            if (page.SourceVersion is not null) item["sourceVersion"] = page.SourceVersion;
            pages.Add(item);
        }
        return pages;
    }

    private JsonObject EmptyBody()
    {
        return new JsonObject
        {
            ["formatVersion"] = 1, ["pages"] = CurrentPages([]), ["questions"] = new JsonArray(),
            ["source"] = new JsonObject { ["recordContext"] = new JsonObject(), ["evidence"] = new JsonArray() }
        };
    }
}
