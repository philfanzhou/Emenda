using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Host.Services.ExamRecords;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Records;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Emenda.Service.Records;
using static Emenda.Host.Services.Records.ExamRecordJson;

namespace Emenda.Host.Mcp;

/// <summary>
/// A submission may name one existing position. Resolve it inside the same authorized
/// exam transaction as extraction, without exposing the record or using it for review.
/// </summary>
internal sealed class ExamCandidateAssociation(JsonObject body, JsonObject position, int revision, string[] evidence)
{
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
        if (input.Questions is not [{ Regions: { Count: > 0 } } candidate] || candidate.Regions.Any(r => r is null) ||
            reference.ValueKind != JsonValueKind.Object || reference.EnumerateObject().Count() != 2 ||
            !reference.TryGetProperty("stableId", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { Length: > 0 and <= 64 } stableId || !char.IsAsciiLetterOrDigit(stableId[0]) ||
            stableId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or ':' or '-')) ||
            !reference.TryGetProperty("revision", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var revision) || revision < 1)
            return null;

        var store = new ExamRecordStore(db);
        var snapshot = await store.ReadAsync(ExamRecordWire.Access(call), null, ct);
        if (snapshot?.Revision != revision) return null;
        var document = JsonNode.Parse(snapshot.Body)!.AsObject();
        var baseline = await ExamRecordBaseline.ReadAsync(db, call, ct);
        return Resolve(document, stableId, revision, baseline.Pages, candidate);
    }

    internal static ExamCandidateAssociation? Resolve(JsonObject document, string stableId, int revision,
        ExamRecordBaseline.Page[] pages, ExtractionService.ExamCandidate candidate)
    {
        var matches = Positions(document).Where(p => Str(p["stableId"]) == stableId).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var selected = matches[0];
        var previous = Links(selected).ToArray();
        if (previous.Any(link => link != candidate.QuestionId) ||
            Positions(document).Any(p => p != selected && Links(p).Contains(candidate.QuestionId))) return null;
        var answer = selected["response"]?["finalAnswer"];
        var cited = (Arr(answer?["evidence"]) ?? []).Select(Str).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var descriptors = (Arr(document["source"]?["evidence"]) ?? []).OfType<JsonObject>()
            .Where(e => cited.Contains(Str(e["id"])!)).ToArray();
        var current = descriptors.Where(e => pages.Any(page =>
            page.PageId.ToString("D") == Str(e["pageId"]) && page.SourceVersion == Str(e["sourceVersion"]) &&
            page.Digest == Str(e["sourceDigest"]))).ToArray();
        if (descriptors.Length > 0 && current.Length == 0) return null;
        var ids = current.Where(e => candidate.Regions.Any(region => Supports(e, region)))
            .Select(e => Str(e["id"])!).Distinct().ToArray();
        // Never substitute a different position or treat a pending reading as a confirmation.
        if (candidate.StudentAnswer == null || FactString(answer) != candidate.StudentAnswer ||
            FactStatus(answer) is not ("unverified" or "verified") ||
            Ancestors(selected).Any(a => a["unresolvedAlignment"] != null))
            ids = [];
        return new(document, selected, revision, ids);
    }

    private static IEnumerable<JsonObject> Positions(JsonObject document)
    {
        foreach (var question in (Arr(document["questions"]) ?? []).OfType<JsonObject>())
        foreach (var container in (Arr(question["subparts"]) ?? []).OfType<JsonObject>().Prepend(question))
        foreach (var response in (Arr(container["responsePositions"]) ?? []).OfType<JsonObject>())
            yield return response;
    }

    private static IEnumerable<JsonObject> Ancestors(JsonNode node)
    {
        for (JsonNode? ancestor = node; ancestor != null; ancestor = ancestor.Parent)
            if (ancestor is JsonObject obj) yield return obj;
    }

    private static IEnumerable<Guid> Links(JsonObject response)
    {
        foreach (var fact in (Arr(response["externalLinks"]) ?? []).OfType<JsonObject>())
            if (Str(fact["value"]?["kind"]) == "candidate" &&
                Guid.TryParse(Str(fact["value"]?["targetId"]), out var id)) yield return id;
    }

    private static bool Supports(JsonObject descriptor, ExtractionRegion region)
    {
        if (region.SourceId.ToString("D") != Str(descriptor["pageId"])) return false;
        var locator = Obj(descriptor["locator"]);
        if (Str(locator?["kind"]) == "page") return true;
        if (Obj(locator?["region"]) is not { } bounds || Num(bounds["x"]) is not decimal x ||
            Num(bounds["y"]) is not decimal y || Num(bounds["width"]) is not decimal width ||
            Num(bounds["height"]) is not decimal height) return false;
        return region.X0 < (double)(x + width) && region.X1 > (double)x &&
            region.Y0 < (double)(y + height) && region.Y1 > (double)y;
    }

    internal async Task<bool> LinkAsync(MistakeDbContext db, ExamDelegation call,
        ExtractionService.CandidateResult result, CancellationToken ct)
    {
        if (result.QuestionId is not Guid candidate || evidence.Length == 0) return false;
        if (Links(position).Contains(candidate)) return true;
        var activity = call.Exam.ToString("D");
        var target = candidate.ToString("D");
        var version = result.Version.ToString(CultureInfo.InvariantCulture);
        const ExamRecordExternalLinkKind kind = ExamRecordExternalLinkKind.Candidate;
        var actor = ExamRecordActor.Service("exam-candidates");
        var decision = ExamRecordExternalLinkPolicy.Evaluate(
            new(actor, kind, target, version, "verified", Evidence: evidence),
            [new(activity, kind, target, version)], activity);
        if (decision.Link is not { } link) return false;
        var links = (position["externalLinks"] ??= new JsonArray()).AsArray();
        links.Add(JsonSerializer.SerializeToNode(new
        {
            value = new { link.Kind, link.TargetId, link.TargetVersion }, evidence = link.EvidenceIds,
            origin = "derivation", status = "verified", recordedBy = new { actor.Role, actor.Ref },
            recordedAt = DateTimeOffset.UtcNow
        }, JsonSerializerOptions.Web));
        var key = Payload.Identity($"exam-candidate-link:{call.Request:N}");
        await new ExamRecordStore(db).SaveAsync(ExamRecordWire.Access(call),
            new(revision, key, 1, body.ToJsonString(), call.Digest), ct);
        return true;
    }
}
