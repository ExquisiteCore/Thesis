using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Thesis.Schema;
using MarkdownTable = Markdig.Extensions.Tables.Table;
using MarkdownRow = Markdig.Extensions.Tables.TableRow;

namespace Thesis.Core;

/// <summary>Shared, loss-aware adapters for the native document model. No desktop dependencies.</summary>
public static class ContentEditing
{
    public static List<ThesisContentBlock> Read(List<string> paragraphs, List<ThesisContentBlock> blocks, List<ThesisTableContent> tables)
    {
        var result = blocks.Count > 0 ? blocks : paragraphs.Select(text => new ThesisContentBlock { Text = text }).ToList();
        if (blocks.Count == 0) result = [.. result, .. tables.Select(table => new ThesisContentBlock { Type = "table", Table = table })];
        return ThesisJson.Clone(result);
    }

    public static string Text(ThesisContentBlock block) => block.Runs.Count > 0
        ? string.Concat(block.Runs.Select(run => run.Text)) : block.Text ?? block.Latex ?? block.Caption ?? "";

    public static bool AreBlocksEqual(IReadOnlyList<ThesisContentBlock> left, IReadOnlyList<ThesisContentBlock> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (!BlockEquals(left[i], right[i])) return false;
        }
        return true;
    }

    public static int CountNonWhitespaceCharacters(ThesisContent content)
    {
        static int CountText(string? value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            var count = 0;
            foreach (var c in value)
            {
                if (!char.IsWhiteSpace(c)) count++;
            }
            return count;
        }

        static int CountBlocks(List<string> paragraphs, List<ThesisContentBlock> blocks, List<ThesisTableContent> tables, string? markdown)
        {
            if (markdown is not null) return CountText(markdown);
            var total = 0;
            if (blocks.Count > 0)
            {
                foreach (var block in blocks)
                {
                    if (block.Type == "table" && block.Table is not null)
                    {
                        total += CountTable(block.Table);
                    }
                    else
                    {
                        total += CountText(Text(block));
                    }
                }
                return total;
            }
            foreach (var p in paragraphs) total += CountText(p);
            foreach (var t in tables) total += CountTable(t);
            return total;
        }

        static int CountTable(ThesisTableContent table)
        {
            var total = CountText(table.Caption);
            foreach (var h in table.Headers) total += CountText(h);
            foreach (var row in table.Rows)
            {
                foreach (var cell in row) total += CountText(cell);
            }
            return total;
        }

        var count = CountText(content.Title) + CountText(content.AbstractZh) + CountText(content.AbstractEn) + CountText(content.Acknowledgements);
        foreach (var chapter in content.Chapters)
        {
            count += CountText(chapter.Title);
            count += CountBlocks(chapter.Paragraphs, chapter.Blocks, chapter.Tables, chapter.Markdown);
            if (!chapter.OrderedContentIncludesSections)
            {
                foreach (var section in chapter.Sections)
                {
                    count += CountText(section.Title);
                    count += CountBlocks(section.Paragraphs, section.Blocks, section.Tables, section.Markdown);
                }
            }
        }
        foreach (var reference in content.References) count += CountText(reference);
        return count;
    }

    private static bool BlockEquals(ThesisContentBlock a, ThesisContentBlock b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (!string.Equals(a.Type, b.Type, StringComparison.Ordinal)
            || !string.Equals(a.Text, b.Text, StringComparison.Ordinal)
            || !string.Equals(a.ParagraphStyle, b.ParagraphStyle, StringComparison.Ordinal)
            || !string.Equals(a.ListKind, b.ListKind, StringComparison.Ordinal)
            || a.ListLevel != b.ListLevel
            || !string.Equals(a.Latex, b.Latex, StringComparison.Ordinal)
            || a.DisplayEquation != b.DisplayEquation
            || !string.Equals(a.Path, b.Path, StringComparison.Ordinal)
            || !string.Equals(a.Caption, b.Caption, StringComparison.Ordinal)
            || !string.Equals(a.AltText, b.AltText, StringComparison.Ordinal)
            || a.WidthEmu != b.WidthEmu
            || a.HeightEmu != b.HeightEmu
            || !string.Equals(a.SourcePath, b.SourcePath, StringComparison.Ordinal)
            || !string.Equals(a.SourceSha256, b.SourceSha256, StringComparison.Ordinal)
            || a.SourceBodyElementIndex != b.SourceBodyElementIndex
            || !string.Equals(a.Role, b.Role, StringComparison.Ordinal))
        {
            return false;
        }

        if (a.Runs.Count != b.Runs.Count) return false;
        for (var i = 0; i < a.Runs.Count; i++)
        {
            var ra = a.Runs[i];
            var rb = b.Runs[i];
            if (!string.Equals(ra.Text, rb.Text, StringComparison.Ordinal)
                || ra.Bold != rb.Bold || ra.Italic != rb.Italic || ra.Underline != rb.Underline
                || ra.Strike != rb.Strike || ra.Code != rb.Code
                || ra.Superscript != rb.Superscript || ra.Subscript != rb.Subscript)
            {
                return false;
            }
        }

        return TableEquals(a.Table, b.Table);
    }

    private static bool TableEquals(ThesisTableContent? a, ThesisTableContent? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (!string.Equals(a.Caption, b.Caption, StringComparison.Ordinal)
            || a.Headers.Count != b.Headers.Count
            || a.Rows.Count != b.Rows.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Headers.Count; i++)
        {
            if (!string.Equals(a.Headers[i], b.Headers[i], StringComparison.Ordinal)) return false;
        }

        for (var r = 0; r < a.Rows.Count; r++)
        {
            if (a.Rows[r].Count != b.Rows[r].Count) return false;
            for (var c = 0; c < a.Rows[r].Count; c++)
            {
                if (!string.Equals(a.Rows[r][c], b.Rows[r][c], StringComparison.Ordinal)) return false;
            }
        }

        return true;
    }

    public static ThesisContentBlock CreateTable(int rows, int columns)
    {
        if (rows is < 1 or > 100 || columns is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(rows), "表格支持 1–100 行、1–20 列。");
        return new() { Type = "table", Table = new() { Headers = Enumerable.Repeat("", columns).ToList(),
            Rows = Enumerable.Range(0, rows).Select(_ => Enumerable.Repeat("", columns).ToList()).ToList() } };
    }

    public static void ResizeTable(ThesisTableContent table, int rows, int columns)
    {
        _ = CreateTable(rows, columns);
        static void Resize(List<string> values, int count) { while (values.Count < count) values.Add(""); if (values.Count > count) values.RemoveRange(count, values.Count - count); }
        Resize(table.Headers, columns);
        while (table.Rows.Count < rows) table.Rows.Add([]);
        if (table.Rows.Count > rows) table.Rows.RemoveRange(rows, table.Rows.Count - rows);
        foreach (var row in table.Rows) Resize(row, columns);
    }

    public static bool TryParseMarkdown(string markdown, out List<ThesisContentBlock> blocks)
    {
        var result = new List<ThesisContentBlock>();
        bool ReadContainer(ContainerBlock container, string? list = null, int depth = 0)
        {
            foreach (var block in container)
            {
                switch (block)
                {
                    case Markdig.Extensions.Mathematics.MathBlock math:
                        result.Add(new() { Type = "equation", Latex = math.Lines.ToString(), DisplayEquation = true }); break;
                    case MarkdownTable table:
                        var rows = table.OfType<MarkdownRow>().Select(row => row.Select(cell => string.Join(" ", ((ContainerBlock)cell).OfType<LeafBlock>().Select(leaf => MarkdownSupport.PlainText(leaf.Inline)))).ToList()).ToList();
                        // Rich cells remain in the interchange form rather than silently losing their formatting.
                        if (table.Descendants<EmphasisInline>().Any() || table.Descendants<LinkInline>().Any()) return false;
                        result.Add(new() { Type = "table", Table = new() { Headers = rows.FirstOrDefault() ?? [], Rows = rows.Skip(1).ToList() } }); break;
                    case FencedCodeBlock fence when fence.Info is "thesis-block" or "thesis-native":
                        result.Add(ThesisJson.DeserializeStrict<ThesisContentBlock>(fence.Lines.ToString())); break;
                    case ListBlock items:
                        if (items.IsOrdered && items.OrderedStart != "1") return false;
                        foreach (var item in items.OfType<ListItemBlock>()) if (!ReadContainer(item, items.IsOrdered ? "numbered" : "bullet", depth + 1)) return false;
                        break;
                    case LeafBlock leaf when leaf is ParagraphBlock or HeadingBlock:
                        if (leaf is HeadingBlock { Level: > 3 }) return false;
                        var runs = new List<ThesisTextRun>();
                        var images = new List<ThesisContentBlock>();
                        if (!ReadInline(leaf.Inline, new(), runs, images)) return false;
                        if (runs.Count > 0 || images.Count == 0) result.Add(new() { Text = string.Concat(runs.Select(r => r.Text)), Runs = runs,
                            ParagraphStyle = leaf is HeadingBlock heading ? "heading" + heading.Level : "body", ListKind = list, ListLevel = list is null ? null : depth - 1 });
                        // Interleaved inline images need inline positioning; retain their source until that is supported.
                        if (runs.Count > 0 && images.Count > 0) return false;
                        result.AddRange(images); break;
                    default: return false;
                }
            }
            return true;
        }
        try
        {
            if (!ReadContainer(MarkdownSupport.Parse(markdown))) { blocks = []; return false; }
            blocks = result; return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException) { blocks = []; return false; }
    }

    private static bool ReadInline(ContainerInline? inline, ThesisTextRun format, List<ThesisTextRun> runs, List<ThesisContentBlock> images)
    {
        if (inline is null) return true;
        foreach (var item in inline)
        {
            var next = new ThesisTextRun { Bold = format.Bold, Italic = format.Italic, Strike = format.Strike,
                Code = format.Code, Superscript = format.Superscript, Subscript = format.Subscript };
            switch (item)
            {
                case EmphasisInline emphasis:
                    if (emphasis.DelimiterChar is '*' or '_') { next.Bold |= emphasis.DelimiterCount >= 2; next.Italic |= emphasis.DelimiterCount % 2 == 1; }
                    else if (emphasis.DelimiterChar == '~') { next.Strike |= emphasis.DelimiterCount >= 2; next.Subscript |= emphasis.DelimiterCount == 1; }
                    else if (emphasis.DelimiterChar == '^') next.Superscript = true;
                    else return false;
                    if (!ReadInline(emphasis, next, runs, images)) return false;
                    continue;
                case LinkInline { IsImage: true } image:
                    images.Add(new() { Type = "image", Path = image.Url, Caption = MarkdownSupport.PlainText(image), AltText = MarkdownSupport.PlainText(image) }); continue;
                case LiteralInline literal: next.Text = literal.Content.ToString(); break;
                case CodeInline code: next.Text = code.Content; next.Code = true; break;
                case LineBreakInline lineBreak: next.Text = lineBreak.IsHard ? "\v" : " "; break;
                default: return false;
            }
            runs.Add(next);
        }
        return true;
    }
}
