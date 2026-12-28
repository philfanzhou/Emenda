using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Host.Services.ExamRecords;
using Emenda.Host.Services.Records;
using Emenda.Service.Records;

namespace Emenda.Host.Mcp;

internal sealed record ExamRecordChange(int ExpectedRevision, int FormatVersion, string BaselineDigest,
    JsonObject Delta, JsonElement Compatibility = default);

/// <summary>Plan the same scoped change on both paths. Only commit supplies a locked archive.</summary>
internal sealed record ExamRecordProposal(ExamRecordChange Change, ExamRecordMergeResult Result)
{
    internal static async Task<ExamRecordProposal> PrepareAsync(MistakeDbContext db, ExamDelegation call,
        ExamRecordChange input, CancellationToken ct)
    {
        if (input.ExpectedRevision < 0 || !ExamRecordValidation.IsDigest(input.BaselineDigest))
            throw new ExamRecordException("invalid_request");
        ExamRecordWire.Negotiate(input.Compatibility, ExamRecordRuleCatalogue.Version);
        if (input.FormatVersion != 1) throw new ExamRecordException("incompatible_format");
        var access = ExamRecordWire.Access(call);
        var snapshot = await new ExamRecordStore(db).ReadAsync(access, null, ct);
        if ((snapshot?.Revision ?? 0) != input.ExpectedRevision)
            throw new ExamRecordException("revision_conflict", 409, snapshot?.Revision ?? 0);
        var baseline = await ExamRecordBaseline.ReadAsync(db, call, ct);
        var scope = new ExamRecordScope
        {
            ActivityId = call.Exam.ToString("D"),
            BaseRevision = input.ExpectedRevision,
            BaseBody = snapshot == null ? new() : JsonNode.Parse(snapshot.Body)!.AsObject(),
            CurrentPages = baseline.Pages.Select(p => new ExamRecordPage(p.PageId.ToString("D"), p.Order,
                p.Digest, p.SourceVersion)).ToArray()
        };
        var actor = ExamRecordActor.Agent(ExamRecordValidation.Hash($"{call.Caller}/{call.Actor:D}"));
        var context = new ExamRecordValidationContext
        {
            AuthorizedPaperId = call.Exam,
            AuthorizedPages = baseline.Pages.ToDictionary(p => p.PageId,
                p => new ExamRecordAuthorizedPage(p.SourceVersion, p.Digest)),
            // An arbitrary crop ID from the client cannot prove a verified extraction region.
            AuthorizedRegions = new Dictionary<Guid, ExamRecordAuthorizedRegion>()
        };
        var result = ExamRecordMerge.Apply(scope, actor, input.Delta, DateTimeOffset.UtcNow, context,
            new(input.BaselineDigest), new(baseline.Digest), ExamRecordWire.Guidance);
        result = await ExamCandidateLifecycle.ReconcileAsync(db, call, scope.BaseBody, result, context, ct);
        return new(input, result);
    }

    internal static JsonObject Reference(ExamRecordReferenceOutcome item, bool preview)
    {
        static string Name(Enum value) => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());
        var outcome = new JsonObject
        {
            ["ref"] = item.Reference,
            ["kind"] = Name(item.Kind),
            [preview ? "predictedOutcome" : "outcome"] =
                preview && item.Outcome == ExamRecordMatchOutcome.Created ? "new" : Name(item.Outcome)
        };
        if (item.StableId != null && (!preview || item.Outcome == ExamRecordMatchOutcome.Matched))
            outcome["stableId"] = item.StableId;
        if (item.Rejection is { } rejected) outcome["reasonCode"] = Name(rejected);
        else if (item.UnresolvedReason is { } unresolved) outcome["reasonCode"] = Name(unresolved);
        return outcome;
    }

    internal JsonObject Preview(ExamDelegation call)
    {
        var response = ExamRecordWire.Response(call, new
        {
            Change.ExpectedRevision, Change.BaselineDigest, Result.Outcome, Result.Findings
        });
        if (!Result.Accepted) return response;
        var validation = Result.Validation!;
        response["references"] = JsonSerializer.SerializeToNode(Result.Match!.Outcomes.Select(o => Reference(o, true)));
        response["normalizedChanges"] = Result.NormalizedChanges!.DeepClone();
        response["locationReview"] = JsonSerializer.SerializeToNode(ExamLocationReview.Inspect(Result.Snapshot!));
        response["inferredGroups"] = JsonSerializer.SerializeToNode(validation.Reconciliation.Questions.SelectMany(q =>
            q.Groups.Where(g => g.DerivedFromControlTotal || g.Members.Count > 1 || g.Basis == "reconstructed")
                .Select(g => new { kind = "score_group", ownerRef = q.Ref, members = g.Members, basis = g.Basis })));
        response["coverage"] = JsonSerializer.SerializeToNode(validation.Coverage);
        response["pendingItems"] = JsonSerializer.SerializeToNode(validation.PendingItems);
        return response;
    }
}
