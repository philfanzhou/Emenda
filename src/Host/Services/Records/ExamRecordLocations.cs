using System.Text.Json.Nodes;
using static Emenda.Host.Services.Records.ExamRecordJson;

namespace Emenda.Host.Services.Records;

/// <summary>Evidence bindings supplement the facts in a v1 snapshot. Never grant crop authority.</summary>
internal static class ExamRecordLocations
{
    internal const string Key = "emenda.locations";

    internal static IEnumerable<string> Citations(JsonObject document, JsonObject target, string purpose)
    {
        if (Str(target["stableId"]) is not { } id || Obj(document["extensions"])?[Key] is not JsonObject index ||
            Obj(index[id])?[purpose] is not JsonArray evidence) return [];
        return evidence.Select(Str).OfType<string>();
    }

    internal static bool Supports(string collection, string? purpose) => purpose switch
    {
        "question" or "material" or "reference" => collection is "questions" or "subparts",
        "answerArea" or "response" or "working" or "drawing" or "insertion" or "scratch" or
            "marker" or "marginNote" => collection == "responsePositions",
        "sharedArea" => collection is "questions" or "subparts" or "responsePositions",
        "marking" => true,
        _ => false
    };
}
