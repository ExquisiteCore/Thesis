using System.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Thesis.Core;
using Thesis.Schema;

namespace Thesis.Gui;

internal static class NativeContentEditor
{
    public const string DefaultFontName = "Microsoft YaHei UI";
    public const string CodeFontName = "Consolas";
    public const float DefaultBaseFontSize = 15f;

    private sealed record InlineFormat(bool Bold, bool Italic, bool Strike, bool Superscript, bool Subscript, bool Code, bool Underline);
    private sealed record InlineRun(string Text, InlineFormat Format);

    public static bool SupportsBlocks(IReadOnlyList<ThesisContentBlock> blocks) => blocks.All(block => block.Type == "paragraph");

    public static void LoadBlocks(RichEditBox editor, IReadOnlyList<ThesisContentBlock> blocks, float baseFontSize = DefaultBaseFontSize)
    {
        if (!SupportsBlocks(blocks)) throw new InvalidDataException("此编辑器仅载入段落；表格、图片、公式和原稿对象由对应的原生对象控件编辑。");
        baseFontSize = Math.Clamp(baseFontSize, 12f, 26f);
        var text = new StringBuilder();
        var ranges = new List<(ThesisContentBlock Block, int Start, int Length)>();
        foreach (var block in blocks)
        {
            var content = ContentEditing.Text(block);
            var start = text.Length;
            text.Append(content);
            ranges.Add((block, start, content.Length));
            text.Append('\n');
        }
        if (text.Length > 0) text.Length--;

        var document = editor.Document;
        document.BatchDisplayUpdates();
        try
        {
            var defaultFormat = document.GetDefaultCharacterFormat();
            defaultFormat.Name = DefaultFontName;
            defaultFormat.Size = baseFontSize;
            defaultFormat.Bold = FormatEffect.Off;
            defaultFormat.Italic = FormatEffect.Off;
            defaultFormat.Underline = UnderlineType.None;
            defaultFormat.Strikethrough = FormatEffect.Off;
            defaultFormat.Superscript = FormatEffect.Off;
            defaultFormat.Subscript = FormatEffect.Off;
            document.SetDefaultCharacterFormat(defaultFormat);

            var defaultParagraph = document.GetDefaultParagraphFormat();
            defaultParagraph.SetLineSpacing(LineSpacingRule.Multiple, 1.65f);
            defaultParagraph.SpaceBefore = 0f;
            defaultParagraph.SpaceAfter = 8f;
            document.SetDefaultParagraphFormat(defaultParagraph);

            document.SetText(TextSetOptions.None, text.ToString());
            if (text.Length > 0)
            {
                var full = document.GetRange(0, text.Length);
                var resetCf = full.CharacterFormat;
                resetCf.Name = DefaultFontName;
                resetCf.Size = baseFontSize;
                resetCf.Bold = FormatEffect.Off;
                resetCf.Italic = FormatEffect.Off;
                resetCf.Underline = UnderlineType.None;
                resetCf.Strikethrough = FormatEffect.Off;
                resetCf.Superscript = FormatEffect.Off;
                resetCf.Subscript = FormatEffect.Off;
            }

            foreach (var (block, start, length) in ranges)
            {
                var range = document.GetRange(start, start + length);
                var styleTag = block.ParagraphStyle?.ToLowerInvariant() ?? "body";
                ApplyParagraphVisual(range, styleTag, baseFontSize, applyCharacterDefaults: true);

                range.ParagraphFormat.ListType = block.ListKind switch
                {
                    "bullet" => MarkerType.Bullet,
                    "numbered" => MarkerType.Arabic,
                    _ => MarkerType.None
                };
                if (block.ListKind is not null)
                {
                    range.ParagraphFormat.SetIndents(24f * ((block.ListLevel ?? 0) + 1), 0f, 0f);
                    range.ParagraphFormat.SpaceAfter = 4f;
                }

                var isHeading = styleTag is "heading1" or "heading2" or "heading3";
                var offset = start;
                foreach (var run in block.Runs)
                {
                    if (run.Text.Length == 0) continue;
                    var runRange = document.GetRange(offset, offset + run.Text.Length);
                    var cf = runRange.CharacterFormat;
                    if (run.Bold && !isHeading) cf.Bold = FormatEffect.On;
                    if (run.Italic) cf.Italic = FormatEffect.On;
                    if (run.Underline) cf.Underline = UnderlineType.Single;
                    if (run.Strike) cf.Strikethrough = FormatEffect.On;
                    if (run.Superscript) cf.Superscript = FormatEffect.On;
                    if (run.Subscript) cf.Subscript = FormatEffect.On;
                    if (run.Code)
                    {
                        cf.Name = CodeFontName;
                        if (!isHeading) cf.Size = Math.Max(10f, baseFontSize - 1f);
                    }
                    offset += run.Text.Length;
                }
            }
            document.Selection.SetRange(0, 0);
            if (ranges.Count == 0 || ranges[0].Block.ParagraphStyle?.ToLowerInvariant() is not ("heading1" or "heading2" or "heading3"))
            {
                var caretCf = document.Selection.CharacterFormat;
                caretCf.Name = DefaultFontName;
                caretCf.Size = baseFontSize;
                caretCf.Bold = FormatEffect.Off;
                caretCf.Italic = FormatEffect.Off;
                caretCf.Underline = UnderlineType.None;
                caretCf.Strikethrough = FormatEffect.Off;
                caretCf.Superscript = FormatEffect.Off;
                caretCf.Subscript = FormatEffect.Off;
            }
            document.ClearUndoRedoHistory();
        }
        finally
        {
            document.ApplyDisplayUpdates();
        }
    }

    public static void ApplyParagraphStyle(ITextRange selection, string styleTag, float baseFontSize)
    {
        var paraRange = selection.GetClone();
        paraRange.Expand(TextRangeUnit.Paragraph);
        var normalized = styleTag.ToLowerInvariant();
        var isHeading = normalized is "heading1" or "heading2" or "heading3";
        ApplyParagraphVisual(paraRange, normalized, Math.Clamp(baseFontSize, 12f, 26f), applyCharacterDefaults: true);
        if (!isHeading)
        {
            paraRange.CharacterFormat.Bold = FormatEffect.Off;
            paraRange.CharacterFormat.Size = Math.Clamp(baseFontSize, 12f, 26f);
        }
    }

    public static void ToggleInlineCode(ITextRange selection, float baseFontSize)
    {
        var cf = selection.CharacterFormat;
        var isCode = string.Equals(cf.Name, CodeFontName, StringComparison.OrdinalIgnoreCase);
        if (isCode)
        {
            cf.Name = DefaultFontName;
            cf.Size = Math.Clamp(baseFontSize, 12f, 26f);
        }
        else
        {
            cf.Name = CodeFontName;
            cf.Size = Math.Max(10f, Math.Clamp(baseFontSize, 12f, 26f) - 1f);
        }
    }

    public static void ClearFormatting(ITextRange selection, float baseFontSize)
    {
        baseFontSize = Math.Clamp(baseFontSize, 12f, 26f);
        var cf = selection.CharacterFormat;
        cf.Bold = FormatEffect.Off;
        cf.Italic = FormatEffect.Off;
        cf.Underline = UnderlineType.None;
        cf.Strikethrough = FormatEffect.Off;
        cf.Superscript = FormatEffect.Off;
        cf.Subscript = FormatEffect.Off;
        cf.Name = DefaultFontName;
        cf.Size = baseFontSize;
        if (selection.ParagraphFormat.Style is ParagraphStyle.Heading1 or ParagraphStyle.Heading2 or ParagraphStyle.Heading3)
        {
            ApplyParagraphStyle(selection, "normal", baseFontSize);
        }
    }

    public static bool AdjustListIndent(ITextRange selection, int delta)
    {
        var pf = selection.ParagraphFormat;
        if (pf.ListType is MarkerType.None or MarkerType.Undefined) return false;
        var currentLevel = Math.Max(0, (int)Math.Round(pf.LeftIndent / 24f) - 1);
        var nextLevel = Math.Clamp(currentLevel + delta, 0, 2);
        pf.SetIndents(24f * (nextLevel + 1), 0f, 0f);
        return true;
    }

    public static bool TryApplyMarkdownShortcut(RichEditBox editor, float baseFontSize)
    {
        var document = editor.Document;
        var selection = document.Selection;
        if (selection.Length != 0) return false;

        var caret = selection.StartPosition;
        var lineProbe = document.GetRange(caret, caret);
        lineProbe.StartOf(TextRangeUnit.Paragraph, false);
        var lineStart = lineProbe.StartPosition;
        if (caret <= lineStart || caret - lineStart > 4) return false;

        var prefixRange = document.GetRange(lineStart, caret);
        prefixRange.GetText(TextGetOptions.None, out var prefix);
        if (string.IsNullOrEmpty(prefix)) return false;

        string? headingTag = prefix switch
        {
            "#" => "heading1",
            "##" => "heading2",
            "###" => "heading3",
            _ => null
        };
        MarkerType? listMarker = prefix switch
        {
            "-" or "*" => MarkerType.Bullet,
            "1." => MarkerType.Arabic,
            _ => null
        };
        if (headingTag is null && listMarker is null) return false;

        document.BeginUndoGroup();
        try
        {
            prefixRange.SetText(TextSetOptions.None, "");
            var after = document.GetRange(lineStart, lineStart);
            if (headingTag is not null)
            {
                ApplyParagraphStyle(after, headingTag, baseFontSize);
            }
            else if (listMarker is { } marker)
            {
                after.ParagraphFormat.ListType = marker;
                after.ParagraphFormat.SetIndents(24f, 0f, 0f);
                after.ParagraphFormat.SpaceAfter = 4f;
            }
            document.Selection.SetRange(lineStart, lineStart);
            return true;
        }
        finally
        {
            document.EndUndoGroup();
        }
    }

    public static void InsertPlainTextClean(RichEditBox editor, string rawText, float baseFontSize)
    {
        if (string.IsNullOrEmpty(rawText)) return;
        var normalized = rawText.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r');
        var document = editor.Document;
        document.BeginUndoGroup();
        try
        {
            var selection = document.Selection;
            var start = selection.StartPosition;
            selection.SetText(TextSetOptions.None, normalized);
            var inserted = document.GetRange(start, start + normalized.Length);
            var cf = inserted.CharacterFormat;
            cf.Name = DefaultFontName;
            cf.Size = Math.Clamp(baseFontSize, 12f, 26f);
            cf.Bold = FormatEffect.Off;
            cf.Italic = FormatEffect.Off;
            cf.Underline = UnderlineType.None;
            cf.Strikethrough = FormatEffect.Off;
            cf.Superscript = FormatEffect.Off;
            cf.Subscript = FormatEffect.Off;
            var pf = inserted.ParagraphFormat;
            pf.SetLineSpacing(LineSpacingRule.Multiple, 1.65f);
            pf.SpaceAfter = 8f;
            selection.SetRange(start + normalized.Length, start + normalized.Length);
        }
        finally
        {
            document.EndUndoGroup();
        }
    }

    public static string GetRawText(RichEditBox editor)
    {
        editor.Document.GetText(TextGetOptions.UseLf, out var text);
        return NormalizeDocumentText(text);
    }

    public static int CountReadableCharacters(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var count = 0;
        foreach (var ch in text)
        {
            if (!char.IsWhiteSpace(ch)) count++;
        }
        return count;
    }

    public static List<ThesisContentBlock> ReadBlocks(RichEditBox editor)
    {
        var text = GetRawText(editor);
        if (text.Length == 0) return [];
        var blocks = new List<ThesisContentBlock>();
        var start = 0;
        foreach (var line in text.Split('\n'))
        {
            var range = editor.Document.GetRange(start, start + line.Length);
            var style = range.ParagraphFormat.Style switch
            {
                ParagraphStyle.Heading1 => "heading1",
                ParagraphStyle.Heading2 => "heading2",
                ParagraphStyle.Heading3 => "heading3",
                _ => "body"
            };
            var listKind = range.ParagraphFormat.ListType switch
            {
                MarkerType.Bullet or MarkerType.BlackCircleWingding or MarkerType.WhiteCircleWingding => "bullet",
                MarkerType.None or MarkerType.Undefined => null,
                _ => "numbered"
            };
            var isHeading = style is "heading1" or "heading2" or "heading3";
            blocks.Add(new ThesisContentBlock
            {
                Text = line,
                ParagraphStyle = style,
                ListKind = listKind,
                ListLevel = listKind is null ? null : Math.Max(0, (int)Math.Round(range.ParagraphFormat.LeftIndent / 24) - 1),
                Runs = ReadStructuredRuns(editor, line, start, isHeading)
            });
            start += line.Length + 1;
        }
        return blocks;
    }

    private static void ApplyParagraphVisual(ITextRange range, string styleTag, float baseFontSize, bool applyCharacterDefaults)
    {
        var pf = range.ParagraphFormat;
        switch (styleTag)
        {
            case "heading1":
                pf.Style = ParagraphStyle.Heading1;
                pf.SpaceBefore = 16f;
                pf.SpaceAfter = 8f;
                pf.SetLineSpacing(LineSpacingRule.Multiple, 1.35f);
                if (applyCharacterDefaults)
                {
                    range.CharacterFormat.Size = baseFontSize + 6f;
                    range.CharacterFormat.Bold = FormatEffect.On;
                }
                break;
            case "heading2":
                pf.Style = ParagraphStyle.Heading2;
                pf.SpaceBefore = 13f;
                pf.SpaceAfter = 6f;
                pf.SetLineSpacing(LineSpacingRule.Multiple, 1.4f);
                if (applyCharacterDefaults)
                {
                    range.CharacterFormat.Size = baseFontSize + 3.5f;
                    range.CharacterFormat.Bold = FormatEffect.On;
                }
                break;
            case "heading3":
                pf.Style = ParagraphStyle.Heading3;
                pf.SpaceBefore = 10f;
                pf.SpaceAfter = 4f;
                pf.SetLineSpacing(LineSpacingRule.Multiple, 1.45f);
                if (applyCharacterDefaults)
                {
                    range.CharacterFormat.Size = baseFontSize + 1.5f;
                    range.CharacterFormat.Bold = FormatEffect.On;
                }
                break;
            default:
                pf.Style = ParagraphStyle.Normal;
                pf.SpaceBefore = 0f;
                pf.SpaceAfter = 8f;
                pf.SetLineSpacing(LineSpacingRule.Multiple, 1.65f);
                break;
        }
    }

    private static string NormalizeDocumentText(string value)
    {
        value = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\0');
        return value.EndsWith('\n') ? value[..^1] : value;
    }

    private static List<ThesisTextRun> ReadStructuredRuns(RichEditBox editor, string text, int offset, bool isHeading)
    {
        if (text.Length == 0) return [];
        var runs = new List<InlineRun>();
        ReadRunsLinear(editor, text, offset, isHeading, runs);
        var result = new List<ThesisTextRun>();
        foreach (var run in runs)
        {
            if (result.Count > 0 && result[^1] is { } previous
                && previous.Bold == run.Format.Bold && previous.Italic == run.Format.Italic
                && previous.Strike == run.Format.Strike && previous.Code == run.Format.Code
                && previous.Underline == run.Format.Underline
                && previous.Superscript == run.Format.Superscript && previous.Subscript == run.Format.Subscript)
            {
                result[^1].Text += run.Text;
            }
            else
            {
                result.Add(new ThesisTextRun
                {
                    Text = run.Text,
                    Bold = run.Format.Bold,
                    Italic = run.Format.Italic,
                    Strike = run.Format.Strike,
                    Code = run.Format.Code,
                    Underline = run.Format.Underline,
                    Superscript = run.Format.Superscript,
                    Subscript = run.Format.Subscript
                });
            }
        }
        return result;
    }

    private static void ReadRunsLinear(RichEditBox editor, string text, int offset, bool isHeading, List<InlineRun> output)
    {
        var document = editor.Document;
        var limit = offset + text.Length;
        var cursor = offset;
        while (cursor < limit)
        {
            var probe = document.GetRange(cursor, cursor);
            probe.Expand(TextRangeUnit.CharacterFormat);
            var end = Math.Clamp(probe.EndPosition, cursor, limit);
            if (end <= cursor)
            {
                end = cursor + 1;
                var localIndex = cursor - offset;
                if (end < limit && char.IsHighSurrogate(text[localIndex]) && char.IsLowSurrogate(text[localIndex + 1]))
                    end++;
            }

            var sliceLength = end - cursor;
            var format = document.GetRange(cursor, end).CharacterFormat;
            if (IsMixed(format) && sliceLength > 1)
            {
                ReadRunsFallback(editor, text, offset, cursor - offset, sliceLength, isHeading, output);
            }
            else
            {
                output.Add(new InlineRun(text.Substring(cursor - offset, sliceLength), ExtractFormat(format, isHeading)));
            }
            cursor = end;
        }
    }

    private static void ReadRunsFallback(RichEditBox editor, string text, int offset, int start, int length, bool isHeading, List<InlineRun> output)
    {
        if (length == 0) return;
        var format = editor.Document.GetRange(offset + start, offset + start + length).CharacterFormat;
        if (IsMixed(format) && length > 1)
        {
            var half = length / 2;
            if (char.IsHighSurrogate(text[start + half - 1]) && char.IsLowSurrogate(text[start + half])) half--;
            if (half == 0) half = 2;
            if (half < length)
            {
                ReadRunsFallback(editor, text, offset, start, half, isHeading, output);
                ReadRunsFallback(editor, text, offset, start + half, length - half, isHeading, output);
                return;
            }
        }
        output.Add(new InlineRun(text.Substring(start, length), ExtractFormat(format, isHeading)));
    }

    private static bool IsMixed(ITextCharacterFormat format) =>
        format.Bold is FormatEffect.Undefined or FormatEffect.Toggle
        || format.Italic is FormatEffect.Undefined or FormatEffect.Toggle
        || format.Strikethrough is FormatEffect.Undefined or FormatEffect.Toggle
        || format.Superscript is FormatEffect.Undefined or FormatEffect.Toggle
        || format.Subscript is FormatEffect.Undefined or FormatEffect.Toggle
        || format.Underline == UnderlineType.Undefined
        || string.IsNullOrEmpty(format.Name);

    private static InlineFormat ExtractFormat(ITextCharacterFormat format, bool isHeading) => new(
        !isHeading && format.Bold == FormatEffect.On,
        format.Italic == FormatEffect.On,
        format.Strikethrough == FormatEffect.On,
        format.Superscript == FormatEffect.On,
        format.Subscript == FormatEffect.On,
        string.Equals(format.Name, CodeFontName, StringComparison.OrdinalIgnoreCase),
        format.Underline is not (UnderlineType.None or UnderlineType.Undefined));
}
