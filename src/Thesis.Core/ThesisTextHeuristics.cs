using System.Text.RegularExpressions;
using Thesis.Schema;

namespace Thesis.Core;

public static partial class ThesisTextHeuristics
{
    [GeneratedRegex(@"^图\s*[\d一二三四五六七八九十IVXivx]+[-－\.．]?\d*\s+", RegexOptions.CultureInvariant)]
    private static partial Regex FigureCaptionZhPattern();

    [GeneratedRegex(@"^Figure\s+\d+(?:[-.]\d+)?\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FigureCaptionEnPattern();

    [GeneratedRegex(@"^表\s*[\d一二三四五六七八九十IVXivx]+[-－\.．]?\d*\s+", RegexOptions.CultureInvariant)]
    private static partial Regex TableCaptionZhPattern();

    [GeneratedRegex(@"^Table\s+\d+(?:[-.]\d+)?\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TableCaptionEnPattern();

    [GeneratedRegex(@"^第[一二三四五六七八九十百千万零〇两0-9Xx]+章(?![\d.．、])", RegexOptions.CultureInvariant)]
    private static partial Regex DirectHeading1Pattern();

    [GeneratedRegex(@"^\d{1,2}\.\d{1,2}(?!\.)\s+", RegexOptions.CultureInvariant)]
    private static partial Regex DirectHeading2Pattern();

    [GeneratedRegex(@"^\d{1,2}\.\d{1,2}\.\d{1,2}(?!\.)\s+", RegexOptions.CultureInvariant)]
    private static partial Regex DirectHeading3Pattern();

    [GeneratedRegex(@"^(?:注：|\d+、|\[序号\])", RegexOptions.CultureInvariant)]
    private static partial Regex NonBodyPrefixPattern();

    [GeneratedRegex(@"\.{3,}|\d\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex TocTailPattern();

    [GeneratedRegex(@"^(?:第[一二三四五六七八九十百千万零〇两0-9Xx]+章|\d{1,2}\.\d{1,2}|[A-Za-z].+)", RegexOptions.CultureInvariant)]
    private static partial Regex TocEntryStartPattern();

    public static bool IsChineseAbstractHeading(string text)
    {
        var normalized = NormalizeHeading(text);
        return normalized is "摘要" or "中文摘要";
    }

    public static bool IsEnglishAbstractHeading(string text)
    {
        return string.Equals(NormalizeHeading(text), "abstract", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTocHeading(string text)
    {
        var normalized = NormalizeHeading(text);
        return normalized is "目录" or "目次" or "contents" or "tableofcontents";
    }

    public static bool IsReferencesHeading(string text)
    {
        var normalized = NormalizeHeading(text);
        return normalized is "参考文献" or "references" or "bibliography";
    }

    public static bool IsChineseKeywords(string text)
    {
        return NormalizeHeading(text).StartsWith("关键词", StringComparison.Ordinal);
    }

    public static bool IsEnglishKeywords(string text)
    {
        var normalized = NormalizeHeading(text);
        return normalized.StartsWith("keywords", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("key words", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("keyterms", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAcknowledgementsHeading(string text)
    {
        var normalized = NormalizeHeading(text);
        return normalized is "致谢" or "谢辞" or "acknowledgements" or "acknowledgments";
    }

    public static bool IsAppendixHeading(string text)
    {
        var normalized = NormalizeHeading(text);
        return normalized.StartsWith("附录", StringComparison.Ordinal)
            || normalized.StartsWith("appendix", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsFigureCaption(string text)
    {
        var trimmed = text.Trim();
        return FigureCaptionZhPattern().IsMatch(trimmed) || FigureCaptionEnPattern().IsMatch(trimmed);
    }

    public static bool IsTableCaption(string text)
    {
        var trimmed = text.Trim();
        return TableCaptionZhPattern().IsMatch(trimmed) || TableCaptionEnPattern().IsMatch(trimmed);
    }

    public static bool IsDirectHeading1(DocumentParagraph paragraph)
    {
        if (IsSpecialSemanticHeading(paragraph.Text) || IsLikelyTocLine(paragraph.Text))
        {
            return false;
        }

        return DirectHeading1Pattern().IsMatch(paragraph.Text.Trim())
            && string.Equals(paragraph.Format.Alignment, "center", StringComparison.OrdinalIgnoreCase)
            && paragraph.Format.RunFormat?.Bold == true
            && GetFontSize(paragraph) >= 30;
    }

    public static bool IsDirectHeading2(DocumentParagraph paragraph)
    {
        return !IsLikelyTocLine(paragraph.Text)
            && DirectHeading2Pattern().IsMatch(paragraph.Text.Trim())
            && IsLeftOrDefaultAligned(paragraph)
            && paragraph.Format.RunFormat?.Bold == true
            && GetFontSize(paragraph) is >= 23 and <= 26
            && !HasFirstLineIndent(paragraph);
    }

    public static bool IsDirectHeading3(DocumentParagraph paragraph)
    {
        return !IsLikelyTocLine(paragraph.Text)
            && DirectHeading3Pattern().IsMatch(paragraph.Text.Trim())
            && IsLeftOrDefaultAligned(paragraph)
            && paragraph.Format.RunFormat?.Bold == true
            && GetFontSize(paragraph) is >= 20 and <= 22
            && !HasFirstLineIndent(paragraph);
    }

    public static bool IsDirectBody(DocumentParagraph paragraph)
    {
        var text = paragraph.Text.Trim();
        if (text.Length < 8
            || IsSpecialSemanticHeading(text)
            || IsLikelyTocLine(text)
            || IsDirectHeading1(paragraph)
            || IsDirectHeading2(paragraph)
            || IsDirectHeading3(paragraph)
            || NonBodyPrefixPattern().IsMatch(text))
        {
            return false;
        }

        return paragraph.Format.RunFormat?.Bold != true
            && GetFontSize(paragraph) is >= 20 and <= 22
            && string.Equals(paragraph.Format.LineSpacing, "360", StringComparison.OrdinalIgnoreCase)
            && string.Equals(paragraph.Format.LineSpacingRule, "atleast", StringComparison.OrdinalIgnoreCase)
            && paragraph.Format.FirstLineIndentTwips is >= 360 and <= 560;
    }

    public static bool IsSpecialSemanticHeading(string text)
    {
        return IsChineseAbstractHeading(text)
            || IsEnglishAbstractHeading(text)
            || IsTocHeading(text)
            || IsReferencesHeading(text)
            || IsAcknowledgementsHeading(text)
            || IsAppendixHeading(text);
    }

    public static bool IsLikelyTocLine(string text)
    {
        return text.Contains('\t')
            || text.Contains("……", StringComparison.Ordinal)
            || text.Contains("......", StringComparison.Ordinal)
            || TocTailPattern().IsMatch(text) && TocEntryStartPattern().IsMatch(text.Trim());
    }

    public static Func<string, bool>? SemanticRolePredicate(string role)
    {
        return NormalizeTocRole(role).ToLowerInvariant() switch
        {
            "abstract.zh" => IsChineseAbstractHeading,
            "abstract.en" => IsEnglishAbstractHeading,
            "toc.title" => IsTocHeading,
            "references" => IsReferencesHeading,
            "keywords.zh" => IsChineseKeywords,
            "keywords.en" => IsEnglishKeywords,
            "acknowledgements" => IsAcknowledgementsHeading,
            "appendix" => IsAppendixHeading,
            "figurecaption" => IsFigureCaption,
            "tablecaption" => IsTableCaption,
            _ => null
        };
    }

    public static string NormalizeTocRole(string role)
    {
        return string.Equals(role, "toc", StringComparison.OrdinalIgnoreCase) ? "toc.title" : role;
    }

    public static string CreateExactTextPattern(string text)
    {
        return "^" + Regex.Escape(text.Trim()) + "$";
    }

    public static string NormalizeHeading(string text)
    {
        var normalized = text.Trim()
            .Trim(':', '：')
            .Replace(" ", "", StringComparison.Ordinal)
            .Replace("\t", "", StringComparison.Ordinal)
            .Replace("\u3000", "", StringComparison.Ordinal);

        while (normalized.Length > 0 && (char.IsDigit(normalized[0]) || normalized[0] is '.' or '．' or '、' or ')' or '）'))
        {
            normalized = normalized[1..];
        }

        return normalized.Trim().ToLowerInvariant();
    }

    private static bool IsLeftOrDefaultAligned(DocumentParagraph paragraph)
    {
        return string.IsNullOrWhiteSpace(paragraph.Format.Alignment)
            || string.Equals(paragraph.Format.Alignment, "left", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasFirstLineIndent(DocumentParagraph paragraph)
    {
        return paragraph.Format.FirstLineIndentTwips is not null
            && Math.Abs(paragraph.Format.FirstLineIndentTwips.Value) > 0;
    }

    private static int GetFontSize(DocumentParagraph paragraph)
    {
        return int.TryParse(paragraph.Format.RunFormat?.FontSizeHalfPoints, out var result)
            ? result
            : 0;
    }
}
