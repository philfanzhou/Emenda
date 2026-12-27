using System.Text;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Reports;

// Linear, searchable notation for the accepted TeX subset. Parentheses preserve grouping across line wraps.
internal sealed class PrintMath(string text)
{
    private int index;
    internal static string Format(string source)
    {
        if (!ReportMath.Valid(source)) throw new ExtractionException("invalid_formula");
        if (source.StartsWith(@"\begin{aligned}", StringComparison.Ordinal))
            source = source[15..^13].Replace("&", "").Replace(@"\\", "\n");
        return new PrintMath(source).Sequence();
    }

    private string Sequence()
    {
        var result = new StringBuilder();
        while (index < text.Length && text[index] != '}') result.Append(Atom());
        return result.ToString();
    }

    private string Group()
    {
        while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
        if (index == text.Length || text[index] is '^' or '_' or '}') throw new ExtractionException("invalid_formula");
        return Atom(true);
    }

    private string Atom(bool argument = false)
    {
        if (index >= text.Length) throw new ExtractionException("invalid_formula");
        char c = text[index++];
        if (c == '{')
        {
            var nested = Sequence();
            if (index >= text.Length || text[index++] != '}') throw new ExtractionException("invalid_formula");
            return argument || nested.Length == 1 ? nested : $"({nested})";
        }
        if (c is '^' or '_')
        {
            var value = Group();
            const string plain = "0123456789+-";
            string symbols = c == '^' ? "⁰¹²³⁴⁵⁶⁷⁸⁹⁺⁻" : "₀₁₂₃₄₅₆₇₈₉₊₋";
            if (value.Length == 0) throw new ExtractionException("invalid_formula");
            return value.All(plain.Contains) ? new string(value.Select(v => symbols[plain.IndexOf(v)]).ToArray()) : $"{c}({value})";
        }
        if (c != '\\') return c.ToString();
        int start = index;
        while (index < text.Length && char.IsAsciiLetter(text[index])) index++;
        if (index == start)
        {
            char escaped = text[index++];
            return escaped is ',' or ';' or ':' or '!' ? " " : escaped.ToString();
        }
        var op = text[start..index];
        return op switch
        {
            "frac" => $"({Group()})/({Group()})", "sqrt" => $"√({Group()})",
            "text" or "mathrm" or "mathbf" or "mathit" => Group(),
            "overline" or "vec" => $"{op}({Group()})",
            "cdot" => "·", "times" => "×", "div" => "÷", "pm" => "±", "approx" => "≈", "equiv" => "≡",
            "le" or "leq" => "≤", "ge" or "geq" => "≥", "ne" or "neq" => "≠", "circ" or "degree" => "°",
            "rightarrow" or "to" => " → ", "leftarrow" => " ← ", "leftrightarrow" => " ↔ ",
            "rightleftharpoons" => " ⇌ ", "implies" => " ⇒ ",
            "alpha" => "α", "beta" => "β", "gamma" => "γ", "delta" => "δ", "Delta" => "Δ", "theta" => "θ",
            "lambda" => "λ", "mu" => "μ", "pi" => "π", "rho" => "ρ", "sigma" => "σ", "omega" => "ω",
            "Omega" => "Ω", "nu" => "ν", "varepsilon" => "ε", "infty" => "∞", "angle" => "∠",
            "parallel" => "∥", "perp" => "⊥", "quad" => "  ", "qquad" => "    ",
            _ => op + " "
        };
    }
}
