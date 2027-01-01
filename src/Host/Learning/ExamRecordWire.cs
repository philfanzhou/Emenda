using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Services.Records;
using Emenda.Service.Intake;
using Emenda.Service.Records;

namespace Emenda.Host.Learning;

internal static class ExamRecordWire
{
    internal const string Contract = "ruoyu.study/exam-record/v1";
    // Evidence receipts bind this wire version, independently of where the guidance is served.
    internal static JsonObject Guidance => new()
    {
        ["name"] = "emenda-exam-records", ["version"] = "1.2.0",
        ["digest"] = "d3e7e6ca10fba71fd23c4e5bc9697b7c17b5640b2fea9d0d2ce3f6396209ea3e"
    };
    internal static bool IsRecord(string name) =>
        name is "get_exam_record" or "validate_exam_record" or "save_exam_record";

    internal static ExamRecordAccess Access(ExamDelegation call) => new(call.Caller, call.Student, call.Exam,
        call.Subject, call.Actor.ToString("D"), call.Grant, "emenda_" + call.Operation);

    internal static JsonObject Response(ExamDelegation call, object data)
    {
        var result = JsonSerializer.SerializeToNode(data, JsonSerializerOptions.Web)!.AsObject();
        result["contractId"] = Contract;
        result["operation"] = "emenda_" + call.Operation;
        result["versions"] = JsonSerializer.SerializeToNode(new
        {
            contract = new { id = Contract, version = 1 },
            documentFormat = new { current = 1, supported = new[] { 1 } },
            ruleCatalog = new { current = new { version = ExamRecordRuleCatalogue.Version, digest = ExamRecordRuleCatalogue.Digest } },
            guidanceBundle = Guidance
        });
        return result;
    }

    internal static object Failure(ExamDelegation call, Exception exception)
    {
        var code = exception switch
        {
            ExamRecordException ex => ex.Code,
            ExtractionException { Code: "invalid_payload" } or JsonException => "invalid_request",
            _ => "record_unavailable"
        };
        var repair = code switch
        {
            "record_unavailable" => "The operation is unavailable for the current grant and scope.",
            "incompatible_guidance" or "incompatible_rules" or "incompatible_format" => "Check supported versions before retrying.",
            "invalid_cursor" or "revision_not_found" => "Restart from an authorized record summary.",
            "request_too_large" or "bounded_scope_required" => "Submit a smaller complete question range.",
            "revision_conflict" or "stale_evidence" => "Refresh the affected evidence and revision before retrying.",
            "request_conflict" => "Check the previous receipt and retry only identical content.",
            _ => "Check the operation schema, references and current scope."
        };
        var error = new { code, severity = "error", ruleId = "ruoyu.exam-record/" + code, ruleVersion = "1", pointer = "/", repair };
        if (exception is ExamRecordException { CurrentRevision: { } actual } && code == "revision_conflict")
            return Response(call, new { error = new { error.code, error.severity, error.ruleId, error.ruleVersion,
                error.pointer, error.repair, details = new { currentRevision = actual } } });
        return code == "record_unavailable"
            ? new { contractId = Contract, operation = "emenda_" + call.Operation, error }
            : Response(call, new { error });
    }

    internal static void Negotiate(JsonElement input, string rules)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        if (input.ValueKind != JsonValueKind.Object) throw new ExamRecordException("invalid_request");
        foreach (var field in input.EnumerateObject())
        {
            var value = field.Value;
            switch (field.Name)
            {
                case "documentFormatVersions" when value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0:
                    var formats = value.EnumerateArray().Select(i => i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out var f)
                        ? f : throw new ExamRecordException("invalid_request")).ToArray();
                    if (!formats.Contains(1)) throw new ExamRecordException("incompatible_format");
                    break;
                case "ruleCatalogVersions" when value.ValueKind == JsonValueKind.Array:
                    if (value.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String))
                        throw new ExamRecordException("invalid_request");
                    if (!value.EnumerateArray().Any(v => v.ValueEquals(rules))) throw new ExamRecordException("incompatible_rules");
                    break;
                case "guidanceBundle":
                    if (!JsonNode.DeepEquals(JsonNode.Parse(value.GetRawText()), Guidance))
                        throw new ExamRecordException("incompatible_guidance");
                    break;
                default: throw new ExamRecordException("invalid_request");
            }
        }
    }
}
