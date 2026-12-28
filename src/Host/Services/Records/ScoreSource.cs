using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Emenda.Host.Services.Records;

internal sealed record ScoreSource(string Id, string Kind, string Text, decimal? Earned,
    decimal? Maximum, decimal X, decimal Y)
{
    private static readonly Regex Score = new(
        @"^(?<scope>本页|暂评|总分|合计|小计)?\s*[:：]?\s*(?<value>[0-9]{1,5}(?:\.[0-9]{1,3})?|½)\s*[/／]\s*(?<max>[0-9]{1,5}(?:\.[0-9]{1,3})?)$",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    internal static IEnumerable<ScoreSource> Read(JsonElement document)
    {
        foreach (var mark in document.GetProperty("marks").EnumerateArray())
        {
            if (!mark.TryGetProperty("id", out var key) || key.GetString() is not { } id ||
                !mark.TryGetProperty("x", out var x) || !x.TryGetDecimal(out var left) ||
                !mark.TryGetProperty("y", out var y) || !y.TryGetDecimal(out var top)) continue;
            var type = mark.GetProperty("type").GetString();
            if (type == "check") yield return new(id, "check", "✓", null, null, left, top);
            if (type != "text" || !mark.TryGetProperty("text", out var label) ||
                label.GetString() is not { Length: <= 80 } raw) continue;
            var match = Score.Match(raw.Trim());
            if (!match.Success) continue;
            var kind = match.Groups["scope"].Value switch
            {
                "" => "award", "暂评" => "estimate", "本页" => "page", _ => "control"
            };
            var value = match.Groups["value"].Value;
            var earned = value == "½" ? .5m : decimal.Parse(value, CultureInfo.InvariantCulture);
            var maximum = decimal.Parse(match.Groups["max"].Value, CultureInfo.InvariantCulture);
            if (maximum > 0 && earned <= maximum) yield return new(id, kind, raw, earned, maximum, left, top);
        }
    }
}
