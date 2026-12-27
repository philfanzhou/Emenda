namespace Emenda.Host.Services.Reports;

internal static class ReportMath
{
    private static readonly HashSet<string> Commands = new(StringComparer.Ordinal)
    {
        "frac", "sqrt", "text", "mathrm", "mathbf", "mathit", "cdot", "times", "div", "pm",
        "approx", "equiv", "le", "ge", "ne", "leq", "geq", "neq", "circ", "degree",
        "rightarrow", "leftarrow", "rightleftharpoons", "leftrightarrow", "to", "implies",
        "alpha", "beta", "gamma", "delta", "Delta", "theta", "lambda", "mu", "pi", "rho",
        "sigma", "omega", "Omega", "nu", "varepsilon", "sin", "cos", "tan", "log", "ln",
        "vec", "overline", "quad", "qquad", "infty", "angle", "parallel", "perp"
    };

    internal static bool Valid(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4096) return false;
        var aligned = text.StartsWith(@"\begin{aligned}", StringComparison.Ordinal)
            && text.EndsWith(@"\end{aligned}", StringComparison.Ordinal);
        if (aligned) text = text[15..^13];
        var depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '$' or '%' or '#' || (c == '&' && !aligned) ||
                (char.IsControl(c) && !char.IsWhiteSpace(c))) return false;
            if (c == '{' && ++depth > 32) return false;
            if (c == '}' && --depth < 0) return false;
            if (c is '^' or '_' && (i == 0 || i + 1 == text.Length || text[i + 1] is '^' or '_' or '}')) return false;
            if (c != '\\') continue;
            if (++i == text.Length) return false;
            if (text[i] is ',' or ':' or ';' or '!' or '%' or ' ' or '{' or '}' || (aligned && text[i] == '\\')) continue;
            int start = i;
            while (i < text.Length && char.IsAsciiLetter(text[i])) i++;
            var command = text[start..i];
            if (!Commands.Contains(command)) return false;
            int groups = command switch
            {
                "frac" => 2,
                "sqrt" or "text" or "mathrm" or "mathbf" or "mathit" or "vec" or "overline" => 1,
                _ => 0
            };
            var j = i;
            for (var n = 0; n < groups; n++)
            {
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                if (j >= text.Length || text[j++] != '{') return false;
                var first = j;
                int level = 1;
                while (j < text.Length && level > 0)
                {
                    if (text[j] == '\\') j++;
                    else if (text[j] == '{') level++;
                    else if (text[j] == '}') level--;
                    j++;
                }
                if (level != 0 || j == first + 1) return false;
            }
            i--;
        }
        return depth == 0 && !string.IsNullOrWhiteSpace(text);
    }
}
