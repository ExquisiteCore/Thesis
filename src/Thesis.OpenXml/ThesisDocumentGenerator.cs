using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Thesis.Core;
using Thesis.Schema;
using A = DocumentFormat.OpenXml.Drawing;
using WP = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace Thesis.OpenXml;

public static partial class ThesisDocumentGenerator
{
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();

    [GeneratedRegex(@"^第[一二三四五六七八九十百千万零〇两0-9Xx]+章", RegexOptions.CultureInvariant)]
    private static partial Regex ChapterHeadingPrefixPattern();

    [GeneratedRegex(@"^第[一二三四五六七八九十百千万零〇两0-9Xx]+章\s+\S.*$", RegexOptions.CultureInvariant)]
    private static partial Regex SpacedChapterTitlePattern();

    [GeneratedRegex(@"^(?<prefix>第[一二三四五六七八九十百千万零〇两0-9Xx]+章)(?<title>\S.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex CompactChapterTitlePattern();

    [GeneratedRegex(@"^\d{1,2}[\.．]\d{1,2}(?:[\.．]\d{1,2})?\s+\S+", RegexOptions.CultureInvariant)]
    private static partial Regex SectionTitlePattern();

    [GeneratedRegex(@"^\s*\[\d+\]\s*", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingReferenceNumberPattern();
    public static void Generate(ThesisContent content, TemplateProfile rules, string outputPath, bool chaptersOnly = false)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        using (var document = WordprocessingDocument.Create(outputPath, WordprocessingDocumentType.Document))
        {
            var mainPart = document.AddMainDocumentPart();
            mainPart.Document = new Document();
            var body = mainPart.Document.AppendChild(new Body());

            if (chaptersOnly) AppendChapters(mainPart, body, content.Chapters, rules, content.AssetDirectory);
            else AppendThesisContent(mainPart, body, content, rules, content.AssetDirectory);
            MarkDocumentFieldsDirty(mainPart);
            body.AppendChild(CreateSectionProperties(rules.PageSetup));
            mainPart.Document.Save();
        }

        NormalizeImagePackageTargets(outputPath);
    }

    public static void AssembleIntoTemplate(
        ThesisContent content,
        TemplateProfile rules,
        string templateCopyPath,
        IReadOnlyList<string>? frontMatterDocPaths = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentException.ThrowIfNullOrWhiteSpace(templateCopyPath);

        using (var document = WordprocessingDocument.Open(templateCopyPath, isEditable: true))
        {
            var mainPart = document.MainDocumentPart
                ?? throw new InvalidDataException("DOCX does not contain a main document part.");
            var wordDocument = mainPart.Document
                ?? throw new InvalidDataException("DOCX does not contain a document.");
            var body = wordDocument.Body
                ?? throw new InvalidDataException("DOCX does not contain a document body.");

            if (!TryReplaceTemplateThesisRange(mainPart, body, content, rules, frontMatterDocPaths ?? []))
            {
                var sectionProperties = body.Elements<SectionProperties>().LastOrDefault()?.CloneNode(deep: true) as SectionProperties
                    ?? CreateSectionProperties(rules.PageSetup);
                body.RemoveAllChildren();
                AppendFrontMatterDocuments(mainPart, body, frontMatterDocPaths ?? []);
                AppendThesisContent(mainPart, body, content, rules, content.AssetDirectory);
                body.AppendChild(sectionProperties);
            }

            MarkDocumentFieldsDirty(mainPart);
            wordDocument.Save();
        }

        NormalizeImagePackageTargets(templateCopyPath);
    }

    private static bool TryReplaceTemplateThesisRange(
        MainDocumentPart mainPart,
        Body body,
        ThesisContent content,
        TemplateProfile rules,
        IReadOnlyList<string> frontMatterDocPaths)
    {
        var blocks = body.Elements<OpenXmlElement>().ToList();
        var startIndex = FindThesisRangeStart(blocks);
        if (startIndex is null)
        {
            return false;
        }

        var sectionBreakIndex = FindThesisRangeSectionBreak(blocks, startIndex.Value);
        if (sectionBreakIndex is null)
        {
            return false;
        }

        var generatedBody = new Body();
        AppendThesisContent(mainPart, generatedBody, content, rules, content.AssetDirectory);
        var generatedBlocks = generatedBody.Elements<OpenXmlElement>()
            .Select(block => block.CloneNode(deep: true))
            .ToList();
        var sectionBreak = CreateSectionBreakBlock(blocks[sectionBreakIndex.Value]);
        var rewrittenBlocks = blocks
            .Take(startIndex.Value)
            .Select(block => block.CloneNode(deep: true))
            .Concat(ReadFrontMatterBlocks(mainPart, frontMatterDocPaths))
            .Concat(generatedBlocks)
            .Concat([sectionBreak])
            .ToList();

        body.RemoveAllChildren();
        foreach (var block in rewrittenBlocks)
        {
            body.AppendChild(block);
        }

        return true;
    }

    private static List<OpenXmlElement> ReadFrontMatterBlocks(MainDocumentPart targetMainPart, IReadOnlyList<string> frontMatterDocPaths)
    {
        var blocks = new List<OpenXmlElement>();
        foreach (var docPath in frontMatterDocPaths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            using var source = WordprocessingDocument.Open(Path.GetFullPath(docPath), isEditable: false);
            var sourceMainPart = source.MainDocumentPart
                ?? throw new InvalidDataException($"Front matter DOCX does not contain a main document part: {docPath}");
            var sourceBody = sourceMainPart.Document?.Body
                ?? throw new InvalidDataException($"Front matter DOCX does not contain a document body: {docPath}");

            foreach (var sourceBlock in sourceBody.Elements<OpenXmlElement>())
            {
                if (sourceBlock is SectionProperties)
                {
                    continue;
                }

                if (sourceBlock is Paragraph paragraph
                    && paragraph.ParagraphProperties?.SectionProperties is not null
                    && string.IsNullOrWhiteSpace(BlockText(paragraph))
                    && !paragraph.Descendants<Drawing>().Any())
                {
                    continue;
                }

                var clone = sourceBlock.CloneNode(deep: true);
                CopyReferencedParts(sourceMainPart, targetMainPart, clone);
                blocks.Add(clone);
            }
        }

        return blocks;
    }

    private static void AppendFrontMatterDocuments(
        MainDocumentPart targetMainPart,
        Body body,
        IReadOnlyList<string> frontMatterDocPaths)
    {
        foreach (var block in ReadFrontMatterBlocks(targetMainPart, frontMatterDocPaths))
        {
            body.AppendChild(block);
        }
    }

    private static void CopyReferencedParts(MainDocumentPart sourceMainPart, MainDocumentPart targetMainPart, OpenXmlElement block)
    {
        foreach (var drawing in block.Descendants<Drawing>())
        {
            var blip = drawing.Descendants<A.Blip>().FirstOrDefault();
            var oldRelationshipId = blip?.Embed?.Value;
            if (string.IsNullOrWhiteSpace(oldRelationshipId))
            {
                continue;
            }

            var sourcePart = sourceMainPart.GetPartById(oldRelationshipId);
            if (sourcePart is not ImagePart sourceImagePart)
            {
                continue;
            }

            var targetImagePart = targetMainPart.AddImagePart(sourceImagePart.ContentType);
            using (var stream = sourceImagePart.GetStream(FileMode.Open, FileAccess.Read))
            {
                targetImagePart.FeedData(stream);
            }

            blip!.Embed = targetMainPart.GetIdOfPart(targetImagePart);
        }
    }

    private static int? FindThesisRangeStart(List<OpenXmlElement> blocks)
    {
        for (var index = 0; index < blocks.Count; index++)
        {
            if (IsThesisStartAnchor(BlockText(blocks[index])))
            {
                return index;
            }
        }

        return null;
    }

    private static int? FindThesisRangeSectionBreak(List<OpenXmlElement> blocks, int startIndex)
    {
        var sectionBreakIndices = blocks
            .Select((block, index) => new { Block = block, Index = index })
            .Where(item => item.Index >= startIndex && HasSectionProperties(item.Block))
            .Select(item => item.Index)
            .ToList();
        if (sectionBreakIndices.Count == 0)
        {
            return null;
        }

        if (sectionBreakIndices.Count == 1)
        {
            return sectionBreakIndices[0];
        }

        var lastSectionBreakIndex = sectionBreakIndices[^1];
        var previousSectionBreakIndex = sectionBreakIndices[^2];
        return LooksLikeTemplateTailSection(blocks, previousSectionBreakIndex, lastSectionBreakIndex)
            ? previousSectionBreakIndex
            : lastSectionBreakIndex;
    }

    private static bool IsThesisStartAnchor(string text)
    {
        return ThesisTextHeuristics.IsChineseAbstractHeading(text)
            || ThesisTextHeuristics.IsEnglishAbstractHeading(text)
            || ThesisTextHeuristics.IsTocHeading(text)
            || IsChapterHeading(text);
    }

    private static bool IsChapterHeading(string text)
    {
        var normalized = WhitespacePattern().Replace(text, "");
        return ChapterHeadingPrefixPattern().IsMatch(normalized);
    }

    private static bool LooksLikeTemplateTailSection(List<OpenXmlElement> blocks, int previousSectionBreakIndex, int lastSectionBreakIndex)
    {
        var tailTexts = blocks
            .Skip(previousSectionBreakIndex + 1)
            .Take(lastSectionBreakIndex - previousSectionBreakIndex - 1)
            .Select(BlockText)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToList();

        return tailTexts.Count > 0 && !tailTexts.Any(IsThesisStartAnchor);
    }

    private static bool HasSectionProperties(OpenXmlElement block)
    {
        return block is SectionProperties || block.Descendants<SectionProperties>().Any();
    }

    private static OpenXmlElement CreateSectionBreakBlock(OpenXmlElement block)
    {
        if (block is SectionProperties sectionProperties)
        {
            return sectionProperties.CloneNode(deep: true);
        }

        var clonedSection = block.Descendants<SectionProperties>().LastOrDefault()?.CloneNode(deep: true) as SectionProperties;
        return clonedSection is null
            ? block.CloneNode(deep: true)
            : new Paragraph(new ParagraphProperties(clonedSection));
    }

    private static string BlockText(OpenXmlElement block)
    {
        return string.Concat(block.Descendants<Text>().Select(text => text.Text));
    }


    private static ParagraphFormatSample? ResolveParagraphFormat(TemplateProfile rules, string role, string? fallbackRole = null)
    {
        var roleFormat = rules.StyleRoles
            .Where(candidate => RoleMatches(candidate.Role, role))
            .OrderByDescending(candidate => candidate.Confidence)
            .Select(candidate => candidate.Format)
            .FirstOrDefault(candidate => candidate is not null);
        if (roleFormat is not null)
        {
            return roleFormat;
        }

        var policyFormat = rules.RolePolicies
            .Where(candidate => RoleMatches(candidate.Role, role))
            .OrderByDescending(candidate => candidate.Priority)
            .Select(candidate => candidate.Format)
            .FirstOrDefault(candidate => candidate is not null);
        if (policyFormat is not null)
        {
            return policyFormat;
        }

        return fallbackRole is null ? null : ResolveParagraphFormat(rules, fallbackRole);
    }

    private static ParagraphFormatSample? ResolveTableOfContentsTitleFormat(TemplateProfile rules)
    {
        var format = ResolveParagraphFormat(rules, "toc.title")
            ?? ResolveParagraphFormat(rules, "heading1");
        if (format is null)
        {
            return new ParagraphFormatSample { Alignment = "center" };
        }

        var clone = OpenXmlFormatMerger.Clone(format);
        clone.StyleId = null;
        return clone;
    }

    private static TableFormatSample? ResolveTableFormat(TemplateProfile rules)
    {
        return rules.TablePolicy.Default?.Format
            ?? rules.TableArchetypes
                .OrderByDescending(candidate => candidate.Confidence)
                .Select(candidate => candidate.Format)
                .FirstOrDefault(candidate => candidate is not null);
    }

    private static bool RoleMatches(string? candidate, string role)
    {
        return string.Equals(candidate, role, StringComparison.OrdinalIgnoreCase);
    }

    private static uint NextDrawingId(MainDocumentPart mainPart, Body body)
    {
        var documentMax = mainPart.Document?
            .Descendants<WP.DocProperties>()
            .Select(properties => properties.Id?.Value ?? 0U)
            .DefaultIfEmpty(0U)
            .Max() ?? 0U;
        var bodyMax = body
            .Descendants<WP.DocProperties>()
            .Select(properties => properties.Id?.Value ?? 0U)
            .DefaultIfEmpty(0U)
            .Max();
        return Math.Max(documentMax, bodyMax) + 1U;
    }

    private static string RequiredTitle(ThesisContent content)
    {
        return string.IsNullOrWhiteSpace(content.Title) ? "论文题目" : content.Title;
    }

    private static string ToChineseOrdinal(int value)
    {
        return value switch
        {
            1 => "一",
            2 => "二",
            3 => "三",
            4 => "四",
            5 => "五",
            6 => "六",
            7 => "七",
            8 => "八",
            9 => "九",
            10 => "十",
            _ => value.ToString()
        };
    }

    private static string FormatChapterTitle(string title, int chapterNumber)
    {
        var trimmed = title.Trim();
        if (HeadingTitleNormalizer.TryParseChapter(trimmed, out var parsedNumber, out var parsedTitle))
            return $"第{parsedNumber}章 {parsedTitle}";
        if (SpacedChapterTitlePattern().IsMatch(trimmed))
        {
            return trimmed;
        }

        var compactMatch = CompactChapterTitlePattern().Match(trimmed);
        if (compactMatch.Success)
        {
            return $"{compactMatch.Groups["prefix"].Value} {compactMatch.Groups["title"].Value}";
        }

        return $"第{ToChineseOrdinal(chapterNumber)}章 {trimmed}";
    }

    private static string FormatSectionTitle(string title, int chapterNumber, int sectionNumber)
    {
        var trimmed = title.Trim();
        return SectionTitlePattern().IsMatch(trimmed)
            ? trimmed
            : $"{chapterNumber}.{sectionNumber} {trimmed}";
    }

    private static string StripReferenceNumber(string text)
    {
        return LeadingReferenceNumberPattern().Replace(text.Trim(), "");
    }

    private static bool NeedsPreservedSpace(string text)
    {
        return text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]));
    }
}