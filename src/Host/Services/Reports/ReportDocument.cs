using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.CustomContainers;
using Markdig.Extensions.Mathematics;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Emenda.Host.Services.Reports;

/// <summary>Versioned, inert nodes for both the reader and the print renderer. Text is never HTML.</summary>
internal sealed record ReportDocument(int Version, IReadOnlyList<ReportDocument.Node> Blocks)
{
    internal sealed record Node(string Kind, int Line, string? Text = null, string? Target = null,
        int? Level = null, Node[]? Children = null, object? Value = null);

    internal sealed class Invalid(string code, int line, int column, int? page = null, Guid? itemId = null) : Exception(code)
    {
        public int Line { get; } = line;
        public int Column { get; } = column;
        public int? Page { get; } = page;
        public Guid? ItemId { get; } = itemId;
    }

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder { MaximumNestingDepth = 32 }
        .UsePipeTables().UseTaskLists().UseCustomContainers().UseMathematics().UsePreciseSourceLocation().Build();

    internal static ReportDocument Parse(string body, ReportEvidence.Scope scope, ReportEvidence source)
    {
        if (scope != source.Owner) throw new Invalid("report_scope_mismatch", 1, 1);
        if (string.IsNullOrWhiteSpace(body) || body.Contains('\0') || body.Length > 1_048_576 ||
            Encoding.UTF8.GetByteCount(body) > 1_048_576) throw new Invalid("invalid_report_size", 1, 1);
        var parser = new Reader(source, body);
        return new ReportDocument(1, Markdown.Parse(body, Pipeline).Select(parser.Block).ToArray());
    }

    private sealed class Reader(ReportEvidence source, string body)
    {
        private readonly Dictionary<string, int> headings = new(StringComparer.Ordinal);
        private readonly ReportChecks.Recovery recovery = new(source);
        private int count;
        private long evidenceCharacters;

        private static Invalid Error(MarkdownObject token, string code) =>
            new(code, token.Line + 1, token.Column + 1);

        private void Count(MarkdownObject token)
        {
            if (++count > 20000) throw Error(token, "too_many_report_nodes");
        }

        internal Node Block(Block block)
        {
            Count(block);
            var line = block.Line + 1;
            switch (block)
            {
                case HeadingBlock h:
                    var raw = body[h.Span.Start..(h.Span.End + 1)];
                    var slug = Regex.Replace(raw.ToLowerInvariant(), @"[^\p{L}\p{N}]+", "-").Trim('-');
                    if (slug.Length == 0) slug = "section";
                    var occurrence = headings[slug] = headings.GetValueOrDefault(slug) + 1;
                    return new("heading", line, Target: $"h-{slug}-{occurrence}", Level: h.Level, Children: Inlines(h));
                case ParagraphBlock p:
                    var paragraph = body[p.Span.Start..(p.Span.End + 1)].Trim();
                    if (paragraph.StartsWith("::", StringComparison.Ordinal)) return Resolve(p, paragraph);
                    if (paragraph.StartsWith("$$", StringComparison.Ordinal) && paragraph.Length > 4 &&
                        paragraph.EndsWith("$$", StringComparison.Ordinal))
                        return Formula(p, paragraph[2..^2], true);
                    return new("paragraph", line, Children: Inlines(p));
                case MathBlock m:
                    if (m.ClosingFencedCharCount == 0) throw Error(m, "unclosed_formula");
                    return Formula(m, m.Lines.ToString(), true);
                case CustomContainer c:
                    if (c.Info is not ("important" or "mistake-reason" or "answer" or "suggestion") ||
                        !string.IsNullOrEmpty(c.Arguments) || c.ClosingFencedCharCount == 0)
                        throw Error(c, "invalid_teaching_callout");
                    return new("callout", line, Target: c.Info, Children: c.Select(Block).ToArray());
                case CodeBlock code:
                    return new("code-block", line, Text: code.Lines.ToString());
                case ContainerBlock group:
                    var kind = group switch
                    {
                        ListBlock list => list.IsOrdered ? "ordered-list" : "list",
                        ListItemBlock => "item",
                        QuoteBlock => "quote",
                        Table => "table",
                        TableRow row => row.IsHeader ? "table-header" : "table-row",
                        TableCell => "cell",
                        _ => throw Error(group, "unsupported_block")
                    };
                    return new(kind, line, Children: group.Select(Block).ToArray());
                case ThematicBreakBlock: return new("rule", line);
                default: throw Error(block, "unsupported_or_unsafe_block");
            }
        }

        private Node[] Inlines(LeafBlock block) => block.Inline?.Select(Inline).ToArray() ?? [];

        private Node Inline(Inline inline)
        {
            Count(inline);
            var line = inline.Line + 1;
            switch (inline)
            {
                case LiteralInline text:
                    var literal = text.Content.ToString();
                    if (literal.Contains('$') && !text.IsFirstCharacterEscaped) throw Error(text, "malformed_formula");
                    if (literal.TrimStart().StartsWith("::", StringComparison.Ordinal)) throw Error(text, "invalid_directive");
                    return new("text", line, Text: literal);
                case HtmlEntityInline entity: return new("text", line, Text: entity.Transcoded.ToString());
                case CodeInline code: return new("code", line, Text: code.Content);
                case TaskList task: return new("checkbox", line, Value: task.Checked);
                case LineBreakInline br: return new(br.IsHard ? "break" : "space", line);
                case MathInline math: return Formula(math, math.Content.ToString(), math.DelimiterCount == 2);
                case EmphasisInline emphasis:
                    return new(emphasis.DelimiterCount == 2 ? "strong" : "emphasis", line,
                        Children: emphasis.Select(Inline).ToArray());
                case LinkInline { IsImage: true } image:
                    if (image.Url is not { } url || !url.StartsWith("attachment:", StringComparison.Ordinal) ||
                        !Guid.TryParseExact(url[11..], "D", out var id)) throw Error(image, "unsafe_image");
                    Asset(id, image);
                    return new("image", line, Target: id.ToString("D"), Children: image.Select(Inline).ToArray());
                case LinkInline { Url: { } anchor } link when Regex.IsMatch(anchor, @"\A#[\p{L}\p{N}-]+\z"):
                    return new("link", line, Target: anchor, Children: link.Select(Inline).ToArray());
                default: throw Error(inline, "unsupported_or_unsafe_inline");
            }
        }

        private static Node Formula(MarkdownObject token, string formula, bool display)
        {
            if (!ReportMath.Valid(formula)) throw Error(token, "invalid_formula");
            return new(display ? "display-math" : "math", token.Line + 1, Text: formula);
        }

        private void Asset(Guid id, MarkdownObject token)
        {
            if (!source.Attachments.Any(a => a.Owner == source.Owner && a.Id == id && a.Available &&
                a.Mime is "image/png" or "image/jpeg" && a.Width > 0 && a.Height > 0 &&
                (long)a.Width * a.Height <= 40_000_000)) throw Error(token, "missing_or_invalid_asset");
        }

        private object Correction(ReportEvidence.Item item, MarkdownObject token)
        {
            Count(token);
            evidenceCharacters += (long)item.Question.Length + (item.Answer?.Length ?? 0) + (item.Explanation?.Length ?? 0);
            if (evidenceCharacters > 4_194_304) throw Error(token, "expanded_evidence_too_large");
            if (item.Picture is { } picture) Asset(picture, token);
            return new { item.Id, item.Question, item.Answer, item.Explanation, item.Picture };
        }

        private Node Resolve(ParagraphBlock token, string text)
        {
            var line = token.Line + 1;
            var confirmed = source.Items.Where(i => i.Owner == source.Owner && i.Confirmed);
            if (text.StartsWith("::recovery", StringComparison.Ordinal))
            {
                Count(token);
                return recovery.Resolve(text, line, token.Column + 1);
            }
            switch (text)
            {
                case "::exam-info": return new("exam-info", line, Value: new { source.Title, source.Date, source.Owner.Subject });
                case "::exam-score": return new("exam-score", line, Value: source.Recorded);
                case "::score-breakdown":
                    if (source.Breakdown != null)
                        foreach (var row in source.Breakdown)
                        {
                            Count(token);
                            evidenceCharacters += row.Label.Length;
                            if (evidenceCharacters > 4_194_304) throw Error(token, "expanded_evidence_too_large");
                        }
                    return new("score-breakdown", line, Value: source.Breakdown);
                case "::mistake-list": return new("mistake-list", line, Value: confirmed.Select(i => Correction(i, token)).ToArray());
                case "::page-break": return new("page-break", line);
            }
            var page = Regex.Match(text, @"\A::(exam-page|annotated-page)\{page=([1-9][0-9]{0,5})\}\z");
            if (page.Success)
            {
                var position = int.Parse(page.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                var original = source.Pages.ElementAtOrDefault(position - 1);
                var kind = page.Groups[1].Value;
                if (original == null || original.Owner != source.Owner || !original.Available ||
                    (kind == "annotated-page" && !original.MarksAvailable))
                    throw new Invalid("missing_exam_page", line, token.Column + 1, page: position);
                return new(kind, line, Target: original.Id.ToString("D"), Value: position);
            }
            var mistake = Regex.Match(text, "\\A::mistake\\{id=\"([a-fA-F0-9-]{36})\"\\}\\z");
            if (mistake.Success && Guid.TryParseExact(mistake.Groups[1].Value, "D", out var id))
            {
                var item = confirmed.SingleOrDefault(i => i.Id == id)
                    ?? throw new Invalid("missing_confirmed_mistake", line, token.Column + 1, itemId: id);
                return new("mistake", line, Target: id.ToString("D"), Value: Correction(item, token));
            }
            throw Error(token, "invalid_directive");
        }
    }
}
