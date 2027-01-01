using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Host.Services.Records;
using Emenda.Host.Services.Reports;
using Emenda.Service.Records;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Learning;

internal sealed class ExamRecordCommit(MistakeDbContext db, IConfiguration config)
{
    private sealed record Direct(Guid RequestKey, int ExpectedRevision, int FormatVersion, string BaselineDigest,
        JsonObject Delta, JsonElement Compatibility = default);
    private sealed record Begin(string Stage, Guid RequestKey, int ExpectedRevision, int FormatVersion,
        string BaselineDigest, int Length, string Sha256, JsonElement Compatibility = default);
    private sealed record Part(string Stage, Guid RequestKey, [property: System.Text.Json.Serialization.JsonPropertyName("part")] int PartNumber, string Data, string Sha256);
    private sealed record End(string Stage, Guid RequestKey, string Sha256);
    private sealed record Lookup(string Stage, Guid RequestKey, string? Sha256 = null);

    private static string RulesPin() => ExamRecordValidation.Hash(
        ExamRecordRuleCatalogue.Digest + "|" + ExamRecordWire.Guidance?.ToJsonString());

    private void Authorize(ExamDelegation call, bool lookup)
    {
        if (!new ExamRecordHandler(db, config).Authorized(call) || call.Operation != "save_exam_record")
            throw new ExamRecordException("record_unavailable");
        if (lookup) return;
        if (!config.GetValue<bool>("Emenda:Mcp:ExamRecordWrites")) throw new ExamRecordException("record_unavailable");
        ExamPilot.RequireWrite(config, call.Student, call.Operation);
    }

    internal async Task<object> SaveAsync(ExamDelegation call, JsonElement input, CancellationToken ct)
    {
        var stage = input.TryGetProperty("stage", out var s)
            ? s.ValueKind == JsonValueKind.String ? s.GetString() : throw new ExamRecordException("invalid_request")
            : null;
        var lookup = stage == "receipt";
        if (!input.TryGetProperty("requestKey", out var keyField) || keyField.ValueKind != JsonValueKind.String ||
            !keyField.TryGetGuid(out var key) || key == Guid.Empty || keyField.GetString() != key.ToString("D"))
            throw new ExamRecordException("invalid_request");
        var access = ExamRecordWire.Access(call) with { RequestId = call.Request };
        var store = new ExamRecordStore(db);
        try
        {
            Authorize(call, lookup);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var result = await ProcessAsync(call, access, store, input, key, stage, ct);
            Authorize(call, lookup);
            await tx.CommitAsync(ct);
            return result;
        }
        catch (Exception ex) when (stage is "commit" or "part" && ex is
            ExamRecordException { Code: "record_unavailable" } or Emenda.Service.Intake.ExtractionException { Status: 403 })
        {
            await store.DiscardStagingAsync(access, key, ct);
            throw;
        }
    }

    private async Task<object> ProcessAsync(ExamDelegation call, ExamRecordAccess access, ExamRecordStore store,
        JsonElement input, Guid key, string? stage, CancellationToken ct)
    {
        if (stage == "part")
        {
            var part = input.Read<Part>();
            var ack = await store.PutPartAsync(access, new(key, part.PartNumber, part.Data, part.Sha256), ct);
            return ExamRecordWire.Response(call, new { stage = "part", ack.RequestKey, ack.Part, ack.Received });
        }
        var digest = stage switch
        {
            "begin" => input.Read<Begin>().Sha256,
            "commit" => input.Read<End>().Sha256,
            "receipt" => input.Read<Lookup>().Sha256,
            null => call.Digest,
            _ => throw new ExamRecordException("invalid_request")
        };
        if (digest != null) ExamRecordValidation.ValidateRequestDigest(digest);
        var state = await store.OpenDeltaAsync(access, key, stage == "commit", stage == "receipt", digest, ct);
        var staged = state?.BaseVersion.Split(':') is { Length: 5 };
        if (stage == "receipt")
        {
            if (state == null || staged && digest == null) throw new ExamRecordException("receipt_not_found", 404);
            return state.Completed == null
                ? ExamRecordWire.Response(call, new { stage, state = "pending", requestKey = key })
                : ExamRecordWire.Response(call, new { stage, state = "committed", receipt = state.Completed });
        }
        if (state != null && staged != (stage != null)) throw new ExamRecordException("request_conflict", 409);
        if (state?.Completed is { } prior && stage != "begin")
            return Committed(call, prior);

        ExamRecordChange change;
        if (stage == "begin")
        {
            var begin = input.Read<Begin>();
            ExamRecordWire.Negotiate(begin.Compatibility, ExamRecordRuleCatalogue.Version);
            ExamRecordValidation.ValidateRequestDigest(begin.BaselineDigest);
            var pin = begin.BaselineDigest + ":" + RulesPin() + ":" + call.Digest;
            if (state == null && (await ExamRecordBaseline.ReadAsync(db, call, ct)).Digest != begin.BaselineDigest)
                throw new ExamRecordException("stale_evidence", 409);
            var session = await store.BeginAsync(access, new(begin.ExpectedRevision, key, begin.FormatVersion,
                begin.Length, begin.Sha256), ct, pin);
            if (state?.Completed != null) return Committed(call, state.Completed);
            return ExamRecordWire.Response(call, new { stage = "session", session.RequestKey,
                session.ExpiresAt, session.MaxBodyBytes, session.MaxPartBytes });
        }
        if (stage == "commit")
        {
            if (state?.Delta == null || !staged) throw new ExamRecordException("receipt_not_found", 404);
            var parts = state.BaseVersion.Split(':');
            if (parts[3] != RulesPin()) throw new ExamRecordException("incompatible_rules", 409);
            var delta = ExamTransport.Parse(state.Delta);
            change = new(int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), 1, parts[2],
                JsonNode.Parse(delta.GetRawText())!.AsObject());
        }
        else
        {
            var direct = input.Read<Direct>();
            change = new(direct.ExpectedRevision, direct.FormatVersion, direct.BaselineDigest, direct.Delta, direct.Compatibility);
        }
        var proposal = await ExamRecordProposal.PrepareAsync(db, call, change, ct);
        var result = proposal.Result;
        if (!result.Accepted) return ExamRecordWire.Response(call, new { outcome = "rejected", findings = SafeFindings(result) });
        var receipt = await store.PersistDeltaAsync(access, new(change.ExpectedRevision, key, 1,
            result.Snapshot!.ToJsonString(), digest!), state, ct);
        var details = Details(receipt, proposal);
        await store.SaveDetailsAsync(access, key, details, ct);
        return Committed(call, details);
    }

    // A write grant does not confer general read permission. Keep receipt details scoped to submitted references.
    private static IEnumerable<object> SafeFindings(ExamRecordMergeResult result) =>
        result.Findings.Select(f => new
        {
            f.Code, f.Severity, f.RuleId, f.RuleVersion, f.Repair,
            pointer = f.Pointer.StartsWith("/delta/", StringComparison.Ordinal) ? f.Pointer : "/"
        });

    private static JsonObject Details(ExamRecordReceipt receipt, ExamRecordProposal proposal)
    {
        var result = proposal.Result;
        var matches = result.Match!.Outcomes;
        var submitted = matches.Select(o => o.Reference).ToHashSet();
        var questions = matches.Where(o => o.Kind == Services.ExamRecords.ExamRecordContainerKind.Question).ToArray();
        var ids = questions.Select(o => o.StableId).OfType<string>().ToHashSet();
        var validation = result.Validation!;
        var summary = validation.Reconciliation.Questions.Where(q => q.StableId != null && ids.Contains(q.StableId))
            .Select(q => new { @ref = questions.First(x => x.StableId == q.StableId).Reference,
                q.StableId, q.Earned, q.Maximum, basis = q.OfficialBasis, q.Complete }).ToArray();
        return JsonSerializer.SerializeToNode(new
        {
            receipt.RequestKey, receipt.Operation, receipt.Revision, receipt.FormatVersion, receipt.Digest,
            receipt.RequestDigest, receipt.Changed, receipt.CompletedAt,
            outcomes = matches.Select(o => ExamRecordProposal.Reference(o, false)),
            savedScope = new
            {
                recordContextFields = proposal.Change.Delta["recordContext"]?.AsObject().Select(f => f.Key).ToArray() ?? [],
                evidenceIds = proposal.Change.Delta["evidence"]?.AsArray().Select(e => e!["id"]!.ToString()).ToArray() ?? [],
                locationTargets = proposal.Change.Delta["locations"]?.AsArray().Select(l => l!["target"]!.ToString()).Distinct().ToArray() ?? [],
                questionRefs = questions.Select(q => q.Reference)
            },
            reconciliation = new { status = summary.Length == 0 ? "unscored" :
                summary.All(q => q.Complete) ? "complete" : "partial", summary },
            remainingGaps = validation.PendingItems.Where(p => p.ContainerRef != null && submitted.Contains(p.ContainerRef))
                .Select(p => new { p.Kind, p.ContainerRef, p.Count }),
            findings = SafeFindings(result)
        }, JsonSerializerOptions.Web)!.AsObject();
    }

    private static object Committed(ExamDelegation call, JsonObject receipt) =>
        ExamRecordWire.Response(call, new { outcome = "committed", receipt, findings = receipt["findings"] });
}
