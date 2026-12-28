using System.Globalization;
using System.Text.RegularExpressions;

namespace Emenda.Host.Services.Records;

internal static class UnitInstruction
{
    private static readonly Regex Pattern = new(
        @"(?:每\s*(?:个\s*)?(?:小题|题|空|格|问|小问)\s*(?<n>[0-9]+(?:\.[0-9]+)?)\s*分|(?<n>[0-9]+(?:\.[0-9]+)?)\s*分[/／](?:空|题|问)|(?<n>[0-9]+(?:\.[0-9]+)?)\s*points?\s+(?:each|per (?:blank|question)))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    internal static bool PricesWholeQuestion(string? instruction) =>
        instruction != null && (instruction.Contains('题') ||
            instruction.Contains("per question", StringComparison.OrdinalIgnoreCase));

    internal static bool Matches(string? instruction, decimal? each)
    {
        if (instruction is not { Length: > 0 and <= 256 } || each is not > 0) return false;
        var matches = Pattern.Matches(instruction);
        return matches.Count == 1 && decimal.TryParse(matches[0].Groups["n"].Value,
            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var points) && each == points;
    }
}
