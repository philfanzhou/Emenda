using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Host.Services.ExamRecords;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Records;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Emenda.Service.Records;
using Microsoft.EntityFrameworkCore;
using static Emenda.Host.Services.Records.ExamRecordJson;

namespace Emenda.Host.Mcp;

/// <summary>Resolve one direct candidate within the same authorized exam transaction as extraction.</summary>
internal sealed partial class ExamCandidateAssociation
{
    internal const string ScopeKey = "emenda.candidate-scopes";
    private sealed record Binding(JsonObject Container, string[] Evidence);
    private readonly JsonObject body;
    private readonly int revision;
    private readonly Binding[] bindings;
    internal JsonObject? Scope { get; }
    internal bool HasUniqueEvidence => bindings.Length > 0;

    private ExamCandidateAssociation(JsonObject body, int revision, Binding[] bindings, JsonObject? scope = null)
    {
        this.body = body;
        this.revision = revision;
        this.bindings = bindings;
        Scope = scope;
    }

    internal static void Authorize(IConfiguration config, ExamDelegation call)
    {
        if (!config.GetValue<bool>("Emenda:Mcp:ExamRecords") || !config.GetValue<bool>("Emenda:Mcp:ExamRecordWrites"))
            throw new ExtractionException("record_unavailable", 403);
        ExamPilot.RequireWrite(config, call.Student, "save_exam_record");
    }

    internal static async Task<ExamCandidateAssociation?> ResolveAsync(MistakeDbContext db, ExamDelegation call,
        ExtractionService.CandidateRequest input, CancellationToken ct)
    {
        var reference = input.RecordReference;
        if (input.Questions is not [{ Regions: { Count: > 0 and <= Rules.MaxQuestionRegions } } candidate] ||
            candidate.Regions.Any(r => r is null) || reference.ValueKind != JsonValueKind.Object ||
            !reference.TryGetProperty("revision", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var revision) || revision < 1)
            return null;

        var store = new ExamRecordStore(db);
        var snapshot = await store.ReadAsync(ExamRecordWire.Access(call), null, ct);
        if (snapshot?.Revision != revision) return null;
        var document = JsonNode.Parse(snapshot.Body)!.AsObject();
        var baseline = await ExamRecordBaseline.ReadAsync(db, call, ct);
        var item = await TargetAsync(db, call, candidate.QuestionId, ct);
        if (reference.EnumerateObject().Count() == 2 && Identifier(reference, "stableId") is { } stableId)
            return Resolve(document, stableId, revision, baseline.Pages, candidate, item?.Id);
        return ResolveScope(document, reference, revision, baseline.Pages, candidate, item?.Id);
    }

    private static string? Identifier(JsonElement value, string key) =>
        value.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String &&
        prop.GetString() is { Length: > 0 and <= 64 } id && char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-') ? id : null;

    private sealed record Target(Guid Id, int Status);

    // The submitted question UUID is never a mistake item identity. Resolve the binding
    // through the current authorized job and verify the actual business item.
    private static Task<Target?> TargetAsync(MistakeDbContext db, ExamDelegation call, Guid questionId,
        CancellationToken ct) => db.Database.SqlQuery<Target>($"""
            SELECT item.id AS "Id", item.review_status AS "Status"
            FROM student_exam exam
            JOIN extraction_question q ON q.job_id=exam.analysis_job AND q.active
            JOIN mistake_item item ON item.id=q.item_id AND item.student_id=exam.student_id
                AND item.source_exam_id=exam.id AND item.subject=exam.subject
            WHERE exam.student_id={call.Student} AND exam.id={call.Exam} AND exam.subject={call.Subject}
                AND q.id={questionId}
            """).SingleOrDefaultAsync(ct);

    internal static ExamCandidateAssociation? Resolve(JsonObject document, string stableId, int revision,
        ExamRecordBaseline.Page[] pages, ExtractionService.ExamCandidate candidate, Guid? itemId = null)
    {
        var positions = Questions(document).SelectMany(Positions).ToArray();
        var matches = positions.Where(p => Str(p["stableId"]) == stableId).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var selected = matches[0];
        var question = Ancestors(selected).First(a => a.Parent == document["questions"]);
        if (Conflicts(document, question, itemId) ||
            Links(question).Any() && !Links(selected).Any() ||
            Positions(question).Any(p => p != selected && Links(p).Any())) return null;
        var source = new EvidenceIndex(document, pages, candidate);
        var answer = selected["response"]?["finalAnswer"];
        if (source.Retired(answer)) return null;
        var ids = source.Response(selected).Where(source.Supported).ToArray();
        var ambiguous = positions.Any(p => p != selected &&
            FactString(p["response"]?["finalAnswer"]) == candidate.StudentAnswer &&
            source.Response(p).Any(source.Supported));
        if (ambiguous || candidate.StudentAnswer == null || FactString(answer) != candidate.StudentAnswer ||
            FactStatus(answer) is not ("unverified" or "verified") ||
            Ancestors(selected).Any(a => a["unresolvedAlignment"] != null))
            ids = [];
        return new(document, revision, ids.Length == 0 ? [] : [new(selected, ids)]);
    }

    private static IEnumerable<JsonObject> Questions(JsonObject document) =>
        (Arr(document["questions"]) ?? []).OfType<JsonObject>();

    private static IEnumerable<JsonObject> Positions(JsonObject question)
    {
        foreach (var container in (Arr(question["subparts"]) ?? []).OfType<JsonObject>().Prepend(question))
        foreach (var response in (Arr(container["responsePositions"]) ?? []).OfType<JsonObject>())
            yield return response;
    }

    private static IEnumerable<JsonObject> Ancestors(JsonNode node)
    {
        for (JsonNode? ancestor = node; ancestor != null; ancestor = ancestor.Parent)
            if (ancestor is JsonObject obj) yield return obj;
    }

    private static IEnumerable<JsonObject> ItemLinks(JsonObject container) =>
        (Arr(container["externalLinks"]) ?? []).OfType<JsonObject>()
            .Where(f => Str(f["value"]?["kind"]) is "candidate" or "mistake");

    private static bool Conflicts(JsonObject document, JsonObject owner, Guid? itemId)
    {
        foreach (var question in Questions(document))
        foreach (var fact in Positions(question).Prepend(question).SelectMany(ItemLinks))
        {
            if (!Guid.TryParse(Str(fact["value"]?["targetId"]), out var id)) continue;
            if (question != owner && itemId != id) continue;
            // A retired association is history, never a grant to reuse either side.
            if (question != owner || itemId != id || FactRole(fact) != "service" ||
                FactStatus(fact) != "verified") return true;
        }
        return false;
    }

    private static IEnumerable<Guid> Links(JsonObject response) =>
        ItemLinks(response).Where(f => FactStatus(f) == "verified" && FactRole(f) == "service")
            .Select(f => Guid.TryParse(Str(f["value"]?["targetId"]), out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty);

    internal async Task<string> LinkAsync(MistakeDbContext db, ExamDelegation call,
        ExtractionService.CandidateResult result, CancellationToken ct)
    {
        if (result.QuestionId is not Guid question || !HasUniqueEvidence) return "pending";
        var item = await TargetAsync(db, call, question, ct);
        if (item is null || item.Status is not ((int)ReviewStatus.PendingReview or (int)ReviewStatus.Confirmed))
            return "pending";
        var target = item.Id.ToString("D");
        var changed = false;
        if (item.Status == (int)ReviewStatus.Confirmed)
        {
            foreach (var transition in await ExamCandidateLifecycle.InspectAsync(db, call, body, ct))
            {
                if (!transition.Confirmed || Str(transition.Fact["value"]?["targetId"]) != target ||
                    !bindings.Any(b => b.Container == transition.Fact.Parent?.Parent)) continue;
                ExamCandidateLifecycle.Correct(transition.Fact, transition);
                changed = true;
            }
        }
        var kind = item.Status == (int)ReviewStatus.Confirmed
            ? ExamRecordExternalLinkKind.Mistake : ExamRecordExternalLinkKind.Candidate;
        var activity = call.Exam.ToString("D");
        var version = result.Version.ToString(CultureInfo.InvariantCulture);
        var actor = ExamRecordActor.Service("exam-candidates");
        foreach (var binding in bindings)
        {
            if (Links(binding.Container).Contains(item.Id)) continue;
            var decision = ExamRecordExternalLinkPolicy.Evaluate(
                new(actor, kind, target, version, "verified", Evidence: binding.Evidence),
                [new(activity, kind, target, version)], activity);
            if (decision.Link is not { } link) return "pending";
            var links = (binding.Container["externalLinks"] ??= new JsonArray()).AsArray();
            links.Add(JsonSerializer.SerializeToNode(new
            {
                value = new { link.Kind, link.TargetId, link.TargetVersion }, evidence = link.EvidenceIds,
                origin = "derivation", status = "verified", recordedBy = new { actor.Role, actor.Ref },
                recordedAt = DateTimeOffset.UtcNow
            }, JsonSerializerOptions.Web));
            changed = true;
        }
        if (Scope != null)
        {
            var extensions = (body["extensions"] ??= new JsonObject()).AsObject();
            var scopes = (extensions[ScopeKey] ??= new JsonObject()).AsObject();
            if (!JsonNode.DeepEquals(scopes[target], Scope))
            {
                scopes[target] = Scope;
                changed = true;
            }
        }
        if (changed) await SaveAsync(db, call, ct);
        return Scope?["positions"]?.AsArray().Any(p => Str(p?["state"]) == "pending") == true
            ? "partial" : "linked";
    }

    private async Task SaveAsync(MistakeDbContext db, ExamDelegation call, CancellationToken ct)
    {
        var key = Payload.Identity($"exam-candidate-link:{call.Request:N}");
        await new ExamRecordStore(db).SaveAsync(ExamRecordWire.Access(call) with { RequestId = call.Request },
            new(revision, key, 1, body.ToJsonString(), call.Digest), ct);
    }
}
