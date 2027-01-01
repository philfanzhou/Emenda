using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Host.Services.ExamRecords;
using Emenda.Host.Services.Records;
using Microsoft.EntityFrameworkCore;
using static Emenda.Host.Services.Records.ExamRecordJson;

namespace Emenda.Host.Learning;

/// <summary>Admission and withdrawal do not grant record writes. Compare links on authorized
/// reads and persist a service correction when a later capture matches the linked container.</summary>
internal static class ExamCandidateLifecycle
{
    internal sealed record Transition(string Path, JsonObject Fact, string Position, bool IsActive);

    internal static async Task<List<Transition>> InspectAsync(MistakeDbContext db, ExamDelegation call,
        JsonNode document, CancellationToken ct)
    {
        var links = Facts(document).Where(f => f.Pointer.Contains("/externalLinks/", StringComparison.Ordinal) &&
            FactStatus(f.Fact) == "verified" && FactRole(f.Fact) == "service" &&
            Str(f.Fact["value"]?["kind"]) is "candidate" or "mistake" &&
            Guid.TryParse(Str(f.Fact["value"]?["targetId"]), out _)).ToArray();
        if (links.Length == 0) return [];
        var ids = links.Select(l => Guid.Parse(Str(l.Fact["value"]?["targetId"])!)).Distinct().ToArray();
        var active = await db.ActiveMistakes.AsNoTracking().Where(item => item.StudentId == call.Student &&
                item.Subject == call.Subject && item.SourceExamId == call.Exam && ids.Contains(item.Id))
            .Select(item => item.Id).ToHashSetAsync(ct);
        var changes = new List<Transition>();
        foreach (var (path, fact) in links)
        {
            var id = Guid.Parse(Str(fact["value"]?["targetId"])!);
            var isActive = active.Contains(id);
            if (Str(fact["value"]?["kind"]) == "mistake" && isActive) continue;
            if (Str(fact.Parent?.Parent?["stableId"]) is { } position)
                changes.Add(new(path, fact, position, isActive));
        }
        return changes;
    }

    internal static async Task<ExamRecordMergeResult> ReconcileAsync(MistakeDbContext db, ExamDelegation call,
        JsonObject previous, ExamRecordMergeResult result, ExamRecordValidationContext context, CancellationToken ct)
    {
        if (!result.Accepted || result.Snapshot == null || result.Match == null) return result;
        var matched = result.Match.Outcomes.Where(o => o.Kind is ExamRecordContainerKind.Question or ExamRecordContainerKind.ResponsePosition &&
            o.Outcome == ExamRecordMatchOutcome.Matched).Select(o => o.StableId).ToHashSet(StringComparer.Ordinal);
        if (matched.Count == 0) return result;
        // The selected question and its associated positions are a single business scope.
        // Refresh all its links together, leaving unrelated legacy positions untouched.
        var transitions = await InspectAsync(db, call, previous, ct);
        var groups = transitions.Where(t => matched.Contains(t.Position) &&
                t.Fact.Parent?.Parent?.Parent == previous["questions"])
            .Select(t => Str(t.Fact["value"]?["targetId"])).ToHashSet(StringComparer.Ordinal);
        var changed = false;
        foreach (var link in transitions)
        {
            if ((!matched.Contains(link.Position) && !groups.Contains(Str(link.Fact["value"]?["targetId"]))) ||
                ResolvePointer(result.Snapshot, link.Path) is not JsonObject target ||
                Str(target.Parent?.Parent?["stableId"]) != link.Position ||
                !JsonNode.DeepEquals(target, link.Fact)) continue;
            Correct(target, link);
            changed = true;
        }
        if (!changed) return result;
        var validation = ExamRecordValidator.ValidateSnapshot(previous, result.Snapshot, context, retainHistoricalSources: true);
        return result with { Accepted = validation.Accepted, Changed = validation.Accepted,
            Outcome = validation.Outcome, Validation = validation, Findings = validation.Findings };
    }

    internal static void Correct(JsonObject target, Transition link)
    {
        target["origin"] = "correction";
        target["status"] = link.IsActive ? "verified" : "superseded";
        target["recordedAt"] = DateTimeOffset.UtcNow.ToString("O");
        target["recordedBy"] = new JsonObject { ["role"] = "service", ["ref"] = "exam-candidates" };
        target["supersedes"] = new JsonObject
        {
            ["path"] = link.Path, ["previousValue"] = link.Fact["value"]!.DeepClone(),
            ["evidence"] = link.Fact["evidence"]!.DeepClone()
        };
        if (link.IsActive) target["value"]!["kind"] = "mistake";
    }
}
