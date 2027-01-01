using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Host.Services.Records;
using Emenda.Service.Records;

namespace Emenda.Host.Learning;

internal sealed class ExamRecordHandler(MistakeDbContext db, IConfiguration config) : IExamHandler
{
    // Keep the example static. A plan must never echo an exam's answers, marks or private identifiers.
    private const string PreviewPurpose = """
        Check proposed evidence when permitted. Put question text in the statement fact.
        Use locations to cite each response independently of its answerArea, working, materials and marking.
        Resolve locationReview tasks when evidence permits. Keep shared-area omissions separate from blank lines.
        Prefer scoringRules for printed unit values, checks and control totals across pages.
        With page evidence alone, save positions first and read back their resolved refs.
        For an individually marked answer, add originalMarking to the position and scoreGroups to its question.
        Keep the printed anchors. Use the position ref in members. Count the award once.
        Replace all sample refs, evidence IDs and values. Omit unsupported facts. Never split shared credit.
        Example fragment to merge into an existing question in the next delta:
        {
          "ref":"q1",
          "responsePositions":[{"ref":"p1","originalMarking":[{
            "id":"m1",
            "value":{"value":0,"origin":"transcription","evidence":["ev"]},
            "maximum":{"value":1,"origin":"transcription","evidence":["ev"]},
            "basis":{"value":"direct","origin":"transcription","evidence":["ev"]}
          }]}],
          "scoreGroups":[{
            "id":"g1","members":["p1"],
            "earned":{"value":0,"origin":"transcription","evidence":["ev"]},
            "maximum":{"value":1,"origin":"transcription","evidence":["ev"]},
            "basis":{"value":"direct","origin":"transcription","evidence":["ev"]}
          }]
        }
        """;

    private sealed record Query(string View = "summary", int? Revision = null, string? Cursor = null,
        JsonElement Compatibility = default);

    public IReadOnlyCollection<string> Operations => config.GetValue<bool>("Emenda:Mcp:ExamRecords")
        ? ["get_exam_record", "validate_exam_record", "save_exam_record"] : [];

    public bool Authorized(ExamDelegation call) => Operations.Contains(call.Operation) &&
        db.CallerScope == call.Caller && call.Exam != Guid.Empty && ExamDispatcher.Enabled(config, call.Caller);

    public async Task<object> ExecuteAsync(ExamDelegation call, JsonElement payload, CancellationToken ct)
    {
        if (!Authorized(call)) throw new ExamRecordException("record_unavailable");
        if (call.Operation == "save_exam_record")
            return await new ExamRecordCommit(db, config).SaveAsync(call, payload, ct);
        if (call.Operation == "validate_exam_record")
        {
            var preview = await ExamRecordProposal.PrepareAsync(db, call, payload.Read<ExamRecordChange>(), ct);
            if (!Authorized(call)) throw new ExamRecordException("record_unavailable");
            return preview.Preview(call);
        }
        var query = payload.Read<Query>();
        if (query.View is not ("summary" or "questions" or "pages") || query.Revision <= 0 ||
            payload.TryGetProperty("revision", out _) && query.Revision == null ||
            payload.TryGetProperty("cursor", out _) && (query.Cursor == null || query.View == "summary" || query.Revision == null))
            throw new ExamRecordException("invalid_request");
        var access = ExamRecordWire.Access(call);
        var store = new ExamRecordStore(db);
        var snapshot = await store.ReadAsync(access, query.Revision, ct);
        var body = snapshot == null ? null : JsonNode.Parse(snapshot.Body)!.AsObject();
        ExamRecordWire.Negotiate(query.Compatibility, body?["rules"]?["version"]?.ToString() ?? ExamRecordRuleCatalogue.Version);
        var baseline = await ExamRecordBaseline.ReadAsync(db, call, ct);
        var workPlan = new
        {
            steps = new object[]
            {
                new { order = 1, operation = "emenda_get_exam_page", purpose = "Inspect authorized original pages and answer cards." },
                new { order = 2, operation = "emenda_validate_exam_record", purpose = PreviewPurpose },
                new { order = 3, operation = "emenda_save_exam_record", purpose = "Save requested ranges with independent authorization." },
                new { order = 4, operation = "emenda_get_exam_record", view = "summary", purpose = "Check coverage and outstanding evidence." }
            }
        };
        if (!Authorized(call)) throw new ExamRecordException("record_unavailable");
        if (snapshot == null || body == null)
            return ExamRecordWire.Response(call, new { recordState = "empty", evidenceBaseline = baseline.Projection, workPlan });
        if (query.View != "summary")
        {
            var view = query.View == "pages" ? ExamRecordView.Pages : ExamRecordView.Questions;
            var slice = await store.ReadSliceAsync(access, view, snapshot.Revision, query.Cursor, ct)
                ?? throw new ExamRecordException("record_unavailable");
            var response = ExamRecordWire.Response(call, new
            {
                recordState = "available", query.View, snapshot.Revision, slice = slice.Items
            });
            if (slice.NextCursor != null) response["nextCursor"] = slice.NextCursor;
            if (view == ExamRecordView.Questions)
            {
                ProjectDetails(body, response);
                // The pinned slice stays byte-for-byte historical. A separate marker prevents
                // clients from treating an old candidate association as live review authority.
                var changes = await ExamCandidateLifecycle.InspectAsync(db, call, response["slice"]!, ct);
                if (changes.Count > 0)
                    response["linkDrift"] = JsonSerializer.SerializeToNode(changes.Select(link =>
                        new { pointer = "/slice" + link.Path, state = "superseded" }));
            }
            if (view == ExamRecordView.Pages)
            {
                var ids = slice.Items.Select(p => p.GetProperty("pageId").GetString()).ToHashSet();
                var evidence = body["source"]?["evidence"]?.AsArray().OfType<JsonObject>()
                    .Where(e => ids.Contains(e["pageId"]?.ToString())).Select(baseline.ProjectEvidence);
                response["evidence"] = JsonSerializer.SerializeToNode(evidence ?? []);
                response["recordContext"] = body["source"]?["recordContext"]?.DeepClone();
                response["times"] = body["source"]?["times"]?.DeepClone();
            }
            return response;
        }
        return ExamRecordWire.Response(call, new
        {
            recordState = "available", snapshot.Revision, snapshot.FormatVersion,
            appliedRules = body["rules"], recordedGuidance = body["guidance"],
            evidenceBaseline = baseline.Projection, coverage = body["coverage"],
            outstanding = Outstanding(body),
            locationReview = ExamLocationReview.Inspect(body),
            sourceDrift = baseline.Drift(body), workPlan
        });
    }

    // Secondary indexes are projected only for the current pinned question slice.
    internal static void ProjectDetails(JsonObject body, JsonObject response)
    {
        var slice = response["slice"]!.AsArray();
        var containers = ExamLocationReview.Containers(slice).ToList();
        var refs = containers.Select(c => c["ref"]?.ToString()).OfType<string>().ToHashSet(StringComparer.Ordinal);
        response["locationReview"] = JsonSerializer.SerializeToNode(ExamLocationReview.Inspect(body, refs));
        if (body["extensions"] is not JsonObject extensions) return;
        if (extensions[ExamRecordLocations.Key] is JsonObject locations)
        {
            var selected = new JsonObject();
            foreach (var container in containers)
                if (container["stableId"]?.ToString() is { } id && locations[id] != null)
                    selected[id] = locations[id]!.DeepClone();
            if (selected.Count > 0) response["locations"] = selected;
        }
        if (extensions[ExamCandidateAssociation.ScopeKey] is JsonObject scopes)
        {
            var selected = new JsonObject();
            foreach (var question in slice.OfType<JsonObject>())
                foreach (var link in (question["externalLinks"] as JsonArray ?? []).OfType<JsonObject>())
                    if (link["value"]?["targetId"]?.ToString() is { } target && scopes[target] is JsonObject item &&
                        item["questionStableId"]?.ToString() == question["stableId"]?.ToString())
                        selected[target] = item.DeepClone();
            if (selected.Count > 0) response["candidateScopes"] = selected;
        }
        if (extensions["emenda.scoring-rules"] is JsonArray rules)
        {
            var selected = new JsonArray();
            foreach (var rule in rules.OfType<JsonObject>())
            {
                if (rule["positions"] is JsonArray members && members.Any(p => refs.Contains(p!.ToString())))
                {
                    (response["scoreSources"] ??= new JsonArray()).AsArray().Add(rule.DeepClone());
                    continue;
                }
                var targets = (rule["targets"] as JsonArray ?? []).OfType<JsonObject>()
                    .Where(t => t["question"]?.ToString() is { } q && refs.Contains(q)).ToArray();
                if (targets.Length == 0) continue;
                var copy = rule.DeepClone();
                copy["targets"] = new JsonArray(targets.Select(t => t.DeepClone()).ToArray());
                selected.Add(copy);
            }
            if (selected.Count > 0) response["scoringRules"] = selected;
        }
    }

    // Read historical coverage as recorded. Never reinterpret an old revision using the current rule set.
    private static IEnumerable<object> Outstanding(JsonObject body)
    {
        foreach (var slice in new[] { "pages", "questions", "answerAreas", "evaluation" })
            if (body["coverage"]?[slice]?["gaps"] is JsonArray gaps)
                foreach (var gap in gaps.OfType<JsonObject>())
                    yield return new { kind = gap["kind"], code = gap["kind"], pointer = "/coverage/" + slice, count = gap["count"] };
        foreach (var item in Alignments(body["questions"], "/questions")) yield return item;
    }

    private static IEnumerable<object> Alignments(JsonNode? nodes, string path)
    {
        if (nodes is not JsonArray array) yield break;
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject item) continue;
            var pointer = $"{path}/{i}";
            if (item["unresolvedAlignment"] is JsonObject alignment)
                yield return new
                {
                    kind = "unresolved_alignment", code = "unresolved_alignment",
                    pointer = pointer + "/unresolvedAlignment", containerRef = item["ref"] ?? item["id"],
                    count = (alignment["candidates"] as JsonArray)?.Count ?? 1
                };
            foreach (var key in new[] { "subparts", "responsePositions", "sharedMarks", "scoreGroups" })
                foreach (var child in Alignments(item[key], pointer + "/" + key)) yield return child;
        }
    }
}
