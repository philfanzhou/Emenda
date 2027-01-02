using Emenda.Service.Intake;
using System.Text;
using System.Text.RegularExpressions;

namespace Emenda.Host.Services.Extraction;

internal static partial class SharedQuestionMatcher
{
    // Compare in the upright coordinate frame of the common registered pages.
    // Parts on other pages may complete a question that began on the shared page.
    internal static bool Matches(ExtractionQuestionDraft a, ExtractionQuestionDraft b)
    {
        if (a.Subject != b.Subject || a.Subject <= 0) return false;
        var common = a.Regions.Select(r => r.SourceId).Intersect(b.Regions.Select(r => r.SourceId)).ToArray();
        if (common.Length == 0) return false;
        double overlap = 1;
        foreach (var page in common)
        {
            var left = a.Regions.Where(r => r.SourceId == page).ToArray();
            var right = b.Regions.Where(r => r.SourceId == page).ToArray();
            if (left.Length != right.Length) return false;
            foreach (var (x, y) in left.Zip(right))
                overlap = Math.Min(overlap, IoU(x, y));
        }
        if (!(overlap >= .60)) return false;
        static string Normalize(string value) => string.Concat(value.Normalize(NormalizationForm.FormKC)
            .Where(c => !char.IsWhiteSpace(c)));
        var first = Normalize(a.Statement);
        var second = Normalize(b.Statement);
        if (first.Length == 0 || second.Length == 0) return false;
        if (first == second) return true;
        if (!Tokens().Matches(first).Select(m => m.Value).SequenceEqual(Tokens().Matches(second).Select(m => m.Value)))
            return false;
        // A unique set of adjacent character pairs bounds work even on long passages.
        static HashSet<int> Pairs(string text)
        {
            var pairs = new HashSet<int>();
            for (var i = 1; i < text.Length; i++) pairs.Add((text[i - 1] << 16) | text[i]);
            return pairs;
        }
        var xPairs = Pairs(first);
        var yPairs = Pairs(second);
        var size = xPairs.Count + yPairs.Count;
        xPairs.IntersectWith(yPairs);
        return size > 0 && 2d * xPairs.Count / size >= (overlap >= .85 ? .90 : .96);
    }

    [GeneratedRegex(@"\d+(?:\.\d+)?|[a-zA-Z]+|[+−*/×÷=<>≤≥-]|[①-⑳]|\([一二三四五六七八九十]+\)")]
    private static partial Regex Tokens();

    private static double IoU(ExtractionRegion a, ExtractionRegion b)
    {
        var common = Math.Max(0, Math.Min(a.X1,b.X1) - Math.Max(a.X0,b.X0))
                   * Math.Max(0, Math.Min(a.Y1,b.Y1) - Math.Max(a.Y0,b.Y0));
        var union = (a.X1-a.X0)*(a.Y1-a.Y0) + (b.X1-b.X0)*(b.Y1-b.Y0) - common;
        return union > 0 ? common / union : 0;
    }
}
