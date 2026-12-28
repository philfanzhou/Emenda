using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Records;
using Emenda.Service.Intake;
using static Emenda.Host.Services.Records.ExamRecordJson;

namespace Emenda.Host.Mcp;

internal sealed partial class ExamCandidateAssociation
{
    // Resolve every ID against the pinned tree before publishing anything. A client can
    // propose a role, never a review state, a verified link or a business item identity.
    internal static ExamCandidateAssociation? ResolveScope(JsonObject document, JsonElement reference, int revision,
        ExamRecordBaseline.Page[] pages, ExtractionService.ExamCandidate candidate, Guid? itemId = null)
    {
        if (reference.ValueKind != JsonValueKind.Object || reference.EnumerateObject().Count() != 3 ||
            !reference.TryGetProperty("revision", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var requested) || requested != revision || revision < 1 ||
            Identifier(reference, "questionStableId") is not { } id ||
            !reference.TryGetProperty("positions", out var positions) || positions.ValueKind != JsonValueKind.Array ||
            positions.GetArrayLength() > 200 || candidate.Outcome is not ("incorrect" or "unknown"))
            return null;
        var roles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in positions.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || entry.EnumerateObject().Count() != 2 ||
                Identifier(entry, "stableId") is not { } position ||
                Identifier(entry, "role") is not ("error" or "partial" or "context" or "pending") ||
                !roles.TryAdd(position, entry.GetProperty("role").GetString()!)) return null;
        }

        var questions = Questions(document).ToArray();
        if (questions.Where(q => Str(q["stableId"]) == id).ToArray() is not [var question]) return null;
        var selected = Positions(question).ToArray();
        var all = questions.SelectMany(Positions).ToArray();
        if (roles.Keys.Any(key => selected.Count(p => Str(p["stableId"]) == key) != 1 ||
                                  all.Count(p => Str(p["stableId"]) == key) != 1)) return null;
        // No second candidate for a different selection in the same question, or vice versa.
        // A legacy position can be promoted only while retaining the original binding.
        if (Conflicts(document, question, itemId)) return null;
        var extensions = Obj(document["extensions"]);
        if (extensions?[ScopeKey] is not (null or JsonObject) ||
            extensions is { Count: >= 64 } && !extensions.ContainsKey(ScopeKey)) return null;
        var previous = itemId.HasValue ? Obj(extensions?[ScopeKey]?[itemId.Value.ToString("D")]) : null;
        if (previous != null && (Str(previous["questionStableId"]) != id ||
            (Arr(previous["positions"]) ?? []).OfType<JsonObject>().Any(p =>
                Str(p["stableId"]) is not { } key || !roles.TryGetValue(key, out var role) ||
                Str(p["role"]) is not "pending" && role != Str(p["role"])))) return null;

        var source = new EvidenceIndex(document, pages, candidate);
        if (source.Retired(question["statement"] ?? question["printedNumber"]) ||
            roles.Keys.Any(key => source.Retired(ResponseFact(selected.Single(p => Str(p["stableId"]) == key)))))
            return null;
        var areas = all.ToDictionary(p => p, source.Response);
        string[] Anchors(JsonObject q) => source.Question(q).Concat(Positions(q).SelectMany(p => areas[p]))
            .Distinct(StringComparer.Ordinal).ToArray();
        var own = source.Question(question).Concat(selected.Where(p => roles.Count == 0 ||
            roles.ContainsKey(Str(p["stableId"]) ?? "")).SelectMany(p => areas[p])).Distinct(StringComparer.Ordinal).ToArray();
        if (own.Length == 0 || question["unresolvedAlignment"] != null)
            return new(document, revision, []);
        // Every submitted crop must be attributable to this question. A single wide crop
        // covering the unique anchors of another item cannot establish a boundary.
        if (candidate.Regions.Any(r => !own.Any(e => source.Contains(r, e))) ||
            questions.Where(q => q != question).SelectMany(Anchors).Any(source.LocatedAndSupported))
            return null;
        var support = own.Where(source.LocatedAndSupported).Order(StringComparer.Ordinal).Take(64).ToArray();
        if (support.Length == 0) return new(document, revision, []);

        var bindings = new List<Binding> { new(question, support) };
        var members = new JsonArray();
        foreach (var (key, role) in roles.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var position = selected.Single(p => Str(p["stableId"]) == key);
            var answer = FactString(position["response"]?["finalAnswer"]);
            var evidence = areas[position].Where(source.LocatedAndSupported)
                .Where(e => !all.Any(other => other != position && areas[other].Any(o =>
                    source.Competes(e, o, answer != null && answer == FactString(other["response"]?["finalAnswer"])))))
                .Order(StringComparer.Ordinal).Take(64).ToArray();
            var reason = role == "pending" ? "requested_pending" :
                Ancestors(position).Any(a => a["unresolvedAlignment"] != null) ? "unresolved_alignment" :
                evidence.Length == 0 ? "no_unique_region" : null;
            var member = new JsonObject
            {
                ["stableId"] = key, ["role"] = role, ["state"] = reason == null ? "linked" : "pending",
                // The candidate has a single transcript. It cannot settle multiple positions.
                ["transcription"] = roles.Count != 1 || reason != null || role == "context" ||
                    answer == null || candidate.StudentAnswer == null ||
                    FactString(position["response"]?["uncertainty"]) is not (null or "none") ? "unknown" :
                    answer == candidate.StudentAnswer ? "match" : "conflict"
            };
            if (reason != null) member["reason"] = reason;
            else bindings.Add(new(position, evidence));
            members.Add(member);
        }
        if (itemId.HasValue && selected.Any(p => Links(p).Contains(itemId.Value) &&
            !bindings.Any(b => b.Container == p))) return null;
        return new(document, revision, [.. bindings], new JsonObject
        {
            ["questionStableId"] = id, ["scope"] = roles.Count == 0 ? "question" : "positions",
            ["positions"] = members
        });
    }

    private static JsonNode? ResponseFact(JsonObject position) =>
        position["response"]?["finalAnswer"] ?? position["response"]?["verbatimText"] ??
        position["response"]?["state"] ?? position["response"]?["process"];

    // A page citation may corroborate text in the legacy protocol. New identities need
    // bounded evidence. Supplementary locations can narrow a fact, never relocate it.
    private sealed class EvidenceIndex
    {
        private readonly Dictionary<string, ExtractionRegion> current = new(StringComparer.Ordinal);
        private readonly HashSet<string> wholePages = new(StringComparer.Ordinal);
        private readonly JsonObject document;
        private readonly ExtractionService.ExamCandidate candidate;

        internal EvidenceIndex(JsonObject document, ExamRecordBaseline.Page[] pages, ExtractionService.ExamCandidate candidate)
        {
            this.document = document;
            this.candidate = candidate;
            foreach (var e in (Arr(document["source"]?["evidence"]) ?? []).OfType<JsonObject>())
            {
                if (Str(e["id"]) is not { } id || Obj(e["locator"]) is not { } locator ||
                    !Guid.TryParse(Str(e["pageId"]), out var pageId) ||
                    !pages.Any(p => p.PageId == pageId && p.SourceVersion == Str(e["sourceVersion"]) &&
                        p.Digest == Str(e["sourceDigest"]))) continue;
                if (Str(locator["kind"]) == "page")
                {
                    current[id] = new(pageId, 0, 0, 1, 1);
                    wholePages.Add(id);
                }
                else if (Str(locator["kind"]) is "coarse_region" or "verified_crop" &&
                    Obj(locator["region"]) is { } region && Num(region["x"]) is decimal x &&
                    Num(region["y"]) is decimal y && Num(region["width"]) is decimal width &&
                    Num(region["height"]) is decimal height && x is >= 0 and <= 1 && y is >= 0 and <= 1 &&
                    width is > 0 and <= 1 && height is > 0 and <= 1)
                {
                    if (x + width <= 1 && y + height <= 1 && (width < 1 || height < 1))
                        current[id] = new(pageId, (double)x, (double)y, (double)(x + width), (double)(y + height));
                }
            }
        }

        private static string[] Cited(JsonNode? fact) => (Arr(fact?["evidence"]) ?? [])
            .Select(Str).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        internal bool Retired(JsonNode? fact) => Cited(fact) is { Length: > 0 } ids && !ids.Any(current.ContainsKey);
        internal string[] Response(JsonObject position) =>
            FactString(position["response"]?["state"]) switch
            {
                "missing_answer_region" or "unreadable" => [],
                "blank_answer_line" => Narrow(position, ResponseFact(position), "answerArea"),
                "no_final_answer" => Narrow(position, ResponseFact(position), "working"),
                _ => Narrow(position, ResponseFact(position), "response", "drawing")
            };
        internal string[] Question(JsonObject question) =>
            Narrow(question, question["statement"] ?? question["printedNumber"], "question");

        private string[] Narrow(JsonObject container, JsonNode? fact, params string[] purposes)
        {
            if (FactStatus(fact) is not ("verified" or "unverified")) return [];
            var ids = Cited(fact).Where(current.ContainsKey).ToArray();
            var locations = purposes.SelectMany(p => ExamRecordLocations.Citations(document, container, p))
                .Distinct(StringComparer.Ordinal).ToArray();
            if (locations.Length > 0)
                return locations.Where(loc => current.ContainsKey(loc) && !wholePages.Contains(loc) &&
                    ids.Any(id => Encloses(current[id], current[loc]))).ToArray();
            return ids.Where(id => !wholePages.Contains(id) ||
                !ids.Any(other => !wholePages.Contains(other) && current[id].SourceId == current[other].SourceId)).ToArray();
        }

        private static bool Encloses(ExtractionRegion outer, ExtractionRegion inner) =>
            outer.SourceId == inner.SourceId && outer.X0 <= inner.X0 && outer.Y0 <= inner.Y0 &&
            outer.X1 >= inner.X1 && outer.Y1 >= inner.Y1;
        internal bool Contains(ExtractionRegion crop, string id) => wholePages.Contains(id)
            ? current[id].SourceId == crop.SourceId : Encloses(crop, current[id]);
        internal bool Supported(string id) => candidate.Regions.Any(region => Contains(region, id));
        internal bool LocatedAndSupported(string id) => !wholePages.Contains(id) && Supported(id);
        internal bool Competes(string id, string other, bool sameText)
        {
            var a = current[id];
            var b = current[other];
            return a.SourceId == b.SourceId && (wholePages.Contains(other) ? sameText :
                a.X0 < b.X1 && a.X1 > b.X0 && a.Y0 < b.Y1 && a.Y1 > b.Y0);
        }
    }
}
