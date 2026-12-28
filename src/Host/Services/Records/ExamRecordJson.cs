using System.Globalization;
using System.Text.Json.Nodes;

namespace Emenda.Host.Services.Records;

/// <summary>Small deterministic JSON helpers shared by the record checks, coverage and reconciliation.</summary>
internal static class ExamRecordJson
{
    internal static JsonObject? Obj(JsonNode? node) => node as JsonObject;

    internal static JsonArray? Arr(JsonNode? node) => node as JsonArray;

    internal static string? Str(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;
        return value.TryGetValue<string>(out var text) ? text : null;
    }

    internal static decimal? Num(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;
        if (value.TryGetValue<decimal>(out var number))
            return number;
        if (value.TryGetValue<long>(out var integer))
            return integer;
        if (value.TryGetValue<int>(out var small))
            return small;
        if (value.TryGetValue<double>(out var real) && double.IsFinite(real))
            return (decimal)real;
        return null;
    }

    internal static int? Int(JsonNode? node)
    {
        var number = Num(node);
        if (number is null || number != decimal.Truncate(number.Value))
            return null;
        if (number > int.MaxValue || number < int.MinValue)
            return null;
        return (int)number.Value;
    }

    internal static string? FactString(JsonNode? fact) => Obj(fact) is { } obj ? Str(obj["value"]) : null;

    internal static decimal? FactNumber(JsonNode? fact) => Obj(fact) is { } obj ? Num(obj["value"]) : null;

    internal static string? FactStatus(JsonNode? fact) => Obj(fact) is { } obj ? Str(obj["status"]) : null;

    internal static string? FactOrigin(JsonNode? fact) => Obj(fact) is { } obj ? Str(obj["origin"]) : null;

    internal static string? FactRole(JsonNode? fact) => Obj(Obj(fact)?["recordedBy"]) is { } actor ? Str(actor["role"]) : null;

    internal static string? FactBasis(JsonNode? fact) => FactString(fact);

    internal static string EscapeToken(string token) =>
        token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    internal static string Pointer(string prefix, params object[] tokens)
    {
        var builder = prefix;
        foreach (var token in tokens)
            builder += "/" + EscapeToken(Convert.ToString(token, CultureInfo.InvariantCulture) ?? "");
        return builder.Length == 0 ? "/" : builder;
    }

    /// <summary>Enumerates every fact envelope (an object with origin, status and recordedBy) with its JSON Pointer.</summary>
    internal static IEnumerable<(string Pointer, JsonObject Fact)> Facts(JsonNode? root, string prefix = "")
    {
        var stack = new Stack<(JsonNode? Node, string Pointer)>();
        stack.Push((root, prefix));
        while (stack.Count > 0)
        {
            var (node, pointer) = stack.Pop();
            switch (node)
            {
                case JsonObject obj:
                    if (obj.ContainsKey("origin") && obj.ContainsKey("status") && obj.ContainsKey("recordedBy"))
                    {
                        yield return (pointer.Length == 0 ? "/" : pointer, obj);
                        continue;
                    }
                    // Push in reverse so facts enumerate in document order.
                    foreach (var property in obj.Reverse())
                        stack.Push((property.Value, Pointer(pointer, property.Key)));
                    break;
                case JsonArray array:
                    for (var index = array.Count - 1; index >= 0; index--)
                        stack.Push((array[index], Pointer(pointer, index)));
                    break;
            }
        }
    }

    /// <summary>Enumerates every string value in a JSON tree with its pointer.</summary>
    internal static IEnumerable<(string Pointer, string Value)> Strings(JsonNode? root, string prefix = "")
    {
        var stack = new Stack<(JsonNode? Node, string Pointer)>();
        stack.Push((root, prefix));
        while (stack.Count > 0)
        {
            var (node, pointer) = stack.Pop();
            switch (node)
            {
                case JsonObject obj:
                    foreach (var property in obj.Reverse())
                        stack.Push((property.Value, Pointer(pointer, property.Key)));
                    break;
                case JsonArray array:
                    for (var index = array.Count - 1; index >= 0; index--)
                        stack.Push((array[index], Pointer(pointer, index)));
                    break;
                case JsonValue value when value.TryGetValue<string>(out var text):
                    yield return (pointer.Length == 0 ? "/" : pointer, text);
                    break;
            }
        }
    }

    internal static JsonNode? ResolvePointer(JsonNode? root, string pointer)
    {
        if (string.IsNullOrEmpty(pointer) || pointer[0] != '/')
            return null;
        var current = root;
        var segments = pointer.Split('/');
        for (var index = 1; index < segments.Length; index++)
        {
            var token = segments[index].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            current = current switch
            {
                JsonObject obj => obj.TryGetPropertyValue(token, out var property) ? property : null,
                JsonArray array when int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var position)
                    && position >= 0 && position < array.Count => array[position],
                _ => null,
            };
            if (current is null)
                return null;
        }
        return current;
    }
}
