using System.Text.Json.Nodes;
using static Emenda.Host.Services.Records.ExamRecordJson;

namespace Emenda.Host.Services.Records;

internal static class ExamFocus
{
    internal static (string Role, string Basis) Suggest(JsonObject position)
    {
        var reference = Str(position["ref"]);
        for (JsonNode? node = position.Parent; node != null; node = node.Parent)
        {
            if (node is not JsonObject owner || owner["scoreGroups"] is not JsonArray groups) continue;
            foreach (var group in groups.OfType<JsonObject>())
            {
                if (group["members"] is not JsonArray members || !members.Any(r => Str(r) == reference) ||
                    FactBasis(group["basis"]) == "estimated") continue;
                return Score(group, "earned", members.Count > 1);
            }
        }
        if (position["originalMarking"] is JsonArray { Count: 1 } marks && marks[0] is JsonObject mark)
            return Score(mark, "value", false);
        return ("undetermined", "no_award");

        (string, string) Score(JsonObject source, string key, bool shared)
        {
            if (FactBasis(source["basis"]) is not ("recorded" or "direct" or "reconstructed") ||
                FactStatus(source[key]) is "pending" or "superseded" ||
                FactStatus(source["maximum"]) is "pending" or "superseded" ||
                FactNumber(source[key]) is not decimal earned ||
                FactNumber(source["maximum"]) is not decimal maximum || maximum <= 0)
                return ("undetermined", "incomplete_award");
            if (earned < maximum) return shared ? ("undetermined", "shared_loss") : ("focus", "individual_loss");
            if (FactString(position["response"]?["state"]) is "answered" or "answer_outside_box")
                return ("context", shared ? "shared_full_credit" : "full_credit");
            return ("undetermined", "inspect_response");
        }
    }
}
