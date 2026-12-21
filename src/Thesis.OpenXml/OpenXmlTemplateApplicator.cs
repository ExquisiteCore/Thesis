using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Thesis.Schema;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace Thesis.OpenXml;

/// <summary>
/// Applies an explicit, reviewed zone plan without flattening source DOCX content to text.
/// The template package supplies stationery; source blocks retain tables, drawings and inline content.
/// </summary>
public static partial class OpenXmlTemplateApplicator
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    [GeneratedRegex(@"^第\s*[一二三四五六七八九十0-9]+\s*章")]
    private static partial Regex ChapterHeadingPattern();

    [GeneratedRegex(@"^\d+\.\d+\.\d+\s")]
    private static partial Regex Heading3Pattern();

    [GeneratedRegex(@"^\d+\.\d+\s")]
    private static partial Regex Heading2Pattern();

    [GeneratedRegex(@"^表\s*\d+[.－-]\d+")]
    private static partial Regex TableCaptionPattern();

    [GeneratedRegex(@"^图\s*\d+[.－-]\d+")]
    private static partial Regex FigureCaptionPattern();

    [GeneratedRegex(@"(\[\d+\]|\n)")]
    private static partial Regex CitationSplitPattern();

    [GeneratedRegex(@"^\[\d+\]$")]
    private static partial Regex CitationSegmentPattern();

    [GeneratedRegex(@"(?:^|;)\s*width:([\d.]+)pt", RegexOptions.IgnoreCase)]
    private static partial Regex VmlWidthPattern();

    [GeneratedRegex(@"(?:^|;)\s*height:([\d.]+)pt", RegexOptions.IgnoreCase)]
    private static partial Regex VmlHeightPattern();

    [GeneratedRegex(@"\bwidth:[\d.]+pt", RegexOptions.IgnoreCase)]
    private static partial Regex VmlWidthReplacePattern();

    [GeneratedRegex(@"\bheight:[\d.]+pt", RegexOptions.IgnoreCase)]
    private static partial Regex VmlHeightReplacePattern();

    public static TemplateApplicationReport Apply(string sourcePath, string templatePath, TemplateApplicationPlan plan, string outputPath)
    {
        var checkedPlan = TemplatePlanPreflight.Check(sourcePath, templatePath, plan);
        plan = checkedPlan.Plan;
        var sourceFull = Path.GetFullPath(sourcePath);
        var templateFull = Path.GetFullPath(templatePath);
        var outputFull = Path.GetFullPath(outputPath);
        ValidatePlan(sourceFull, templateFull, outputFull, plan);

        var temp = outputFull + ".template-" + Guid.NewGuid().ToString("N") + ".tmp";
        var report = new TemplateApplicationReport
        {
            Source = sourceFull,
            Template = templateFull,
            Output = outputFull,
            Preflight = checkedPlan.Report,
            PendingReviews = [.. plan.PendingReviews]
        };

        try
        {
            File.Copy(templateFull, temp, overwrite: false);
            File.SetAttributes(temp, File.GetAttributes(temp) & ~FileAttributes.ReadOnly);
            using (var source = WordprocessingDocument.Open(sourceFull, false))
            using (var output = WordprocessingDocument.Open(temp, true))
            {
                var sourceMain = source.MainDocumentPart ?? throw new InvalidDataException("Source has no main part.");
                var main = output.MainDocumentPart ?? throw new InvalidDataException("Template has no main part.");
                var sourceBlocks = sourceMain.Document?.Body?.ChildElements.ToArray() ?? throw new InvalidDataException("Source has no body.");
                var body = main.Document?.Body ?? throw new InvalidDataException("Template has no body.");
                var templateBlocks = body.ChildElements.Select(x => x.CloneNode(true)).ToArray();
                var sectionSamples = EffectiveSections(body);
                var tableSample = plan.TemplateTableIndex is int tableIndex ? ((Table)templateBlocks[tableIndex]).TableProperties : null;
                var usedSourceBlocks = new HashSet<int>();
                InstallStyles(main, plan);
                TemplateHeaderFieldTransfer.Remap(main, plan);
                var sourceTransfer = new OpenXmlSourceTransfer(sourceMain, main, "source_");
                body.RemoveAllChildren();
                var tocMarkers = new List<(Paragraph Marker, int ContentWidthTwips)>();
                var requestedWidth = plan.ContentWidthTwips;

                for (var blockIndex = 0; blockIndex < plan.Blocks.Count; blockIndex++)
                {
                    var block = plan.Blocks[blockIndex];
                    var (effectiveWidth, availableHeight) = ComputeSectionDimensions(plan, blockIndex, sectionSamples, requestedWidth);
                    switch (block.Type)
                    {
                        case "sourceRange":
                        case "templateRange":
                            ApplyRangeBlock(body, block, plan, sourceBlocks, templateBlocks, usedSourceBlocks, sourceTransfer, tableSample, effectiveWidth, availableHeight, report);
                            break;
                        case "paragraph":
                            body.Append(CreateParagraph(block.Text ?? "", block.Role ?? "body", plan));
                            break;
                        case "table":
                            body.Append(CreateTable(block, plan, effectiveWidth));
                            break;
                        case "image":
                            body.Append(CreateImage(main, block, plan));
                            break;
                        case "toc":
                            var marker = new Paragraph();
                            body.Append(marker);
                            tocMarkers.Add((marker, effectiveWidth));
                            break;
                        case "section":
                            ApplySectionBlock(main, body, block, plan, sectionSamples);
                            break;
                        default:
                            throw new ArgumentException($"Unknown plan block type: {block.Type}");
                    }
                }

                if (body.LastChild is not SectionProperties)
                    throw new ArgumentException("Plan must end with a final section block.");

                BuildToc(body, tocMarkers, plan, report);
                NormalizeDrawingIdsAndSizes(body, 0);
                FinalizePackageSettings(main);
                OpenXmlCompatibilityRepair.NormalizeAll(output);

                report.Tables = body.Descendants<Table>().Count();
                report.Drawings = body.Descendants<Drawing>().Count();
                report.Sections = body.Descendants<SectionProperties>().Count();
                report.Notes.Add("Native source blocks are retained; explicit plan replacements are editorial changes.");
                report.Notes.Add("Assembly status is separate from structural validation, rendered pagination and scholarly review.");
            }

            // Reopen before promotion, so an unreadable package never replaces an existing output.
            using (var verification = WordprocessingDocument.Open(temp, false))
                _ = verification.MainDocumentPart?.Document?.Body ?? throw new InvalidDataException("Generated document is unreadable.");

            File.Move(temp, outputFull, overwrite: true);
            report.AssemblyPassed = true;
            return report;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void ValidatePlan(string sourceFull, string templateFull, string outputFull, TemplateApplicationPlan plan)
    {
        if (new[] { sourceFull, templateFull }.Contains(outputFull, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Template application must not overwrite either input.");
        if (plan.SchemaVersion != "1.0" || plan.Blocks is null || plan.Blocks.Count == 0 || plan.Roles is null)
            throw new ArgumentException("A version 1.0 plan with blocks and roles is required.");
        if (plan.ContentWidthTwips <= 0 || plan.ContentWidthTwips > 20000)
            throw new ArgumentException("Content width must be between 1 and 20000 twips.");
        if (plan.Blocks.Any(x => x is null) || plan.Blocks.Count(x => x.FinalSection) != 1
            || plan.Blocks[^1].Type != "section" || !plan.Blocks[^1].FinalSection)
            throw new ArgumentException("The plan must contain exactly one final section, as its last block.");
    }

    private static (int ContentWidthTwips, int AvailableHeightTwips) ComputeSectionDimensions(
        TemplateApplicationPlan plan,
        int blockIndex,
        List<SectionProperties> sectionSamples,
        int requestedWidth)
    {
        var nextSection = plan.Blocks.Skip(blockIndex).FirstOrDefault(b => b.Type == "section");
        if (nextSection is null)
        {
            return (requestedWidth, int.MaxValue);
        }

        var layout = sectionSamples[nextSection.SectionTemplateIndex];
        var margins = layout.GetFirstChild<PageMargin>();
        var available = (int)(layout.GetFirstChild<PageSize>()?.Width?.Value ?? 11906)
            - (int)(margins?.Left?.Value ?? 0)
            - (int)(margins?.Right?.Value ?? 0)
            - (int)(margins?.Gutter?.Value ?? 0);
        var columns = nextSection.ColumnCount ?? layout.GetFirstChild<Columns>()?.ColumnCount?.Value ?? 1;
        var availableHeight = (int)(layout.GetFirstChild<PageSize>()?.Height?.Value ?? 16838)
            - (margins?.Top?.Value ?? 0)
            - (margins?.Bottom?.Value ?? 0)
            - 720;
        var gap = int.TryParse(layout.GetFirstChild<Columns>()?.Space?.Value, out var spacing) ? spacing : 720;
        var effectiveWidth = Math.Min(requestedWidth, Math.Max(1, (available - (columns - 1) * gap) / Math.Max(columns, 1)));
        return (effectiveWidth, availableHeight);
    }

    private static void ApplyRangeBlock(
        Body body,
        TemplateApplicationBlock block,
        TemplateApplicationPlan plan,
        OpenXmlElement[] sourceBlocks,
        OpenXmlElement[] templateBlocks,
        HashSet<int> usedSourceBlocks,
        OpenXmlSourceTransfer sourceTransfer,
        TableProperties? tableSample,
        int effectiveWidth,
        int availableHeight,
        TemplateApplicationReport report)
    {
        var isSource = block.Type == "sourceRange";
        var candidates = isSource ? sourceBlocks : templateBlocks;
        if (block.Start < 0 || block.End <= block.Start || block.End > candidates.Length)
            throw new ArgumentException($"Invalid {block.Type} [{block.Start}, {block.End}).");

        for (var i = block.Start; i < block.End; i++)
        {
            if (candidates[i] is SectionProperties) continue;
            if (isSource && !usedSourceBlocks.Add(i))
                throw new ArgumentException($"Source block {i} was included more than once.");

            var clone = candidates[i].CloneNode(true);
            RemoveReviewMarkup(clone);
            if (!isSource) TemplateSampleText.RemoveInstructionShapes(clone);
            foreach (var paragraph in Paragraphs(clone))
                paragraph.ParagraphProperties?.RemoveAllChildren<SectionProperties>();

            if (block.ParagraphTexts.TryGetValue(i, out var replacement))
            {
                if (clone is not Paragraph p) throw new ArgumentException("Paragraph text overrides require a paragraph block.");
                ReplaceParagraphText(p, replacement);
            }

            if (clone is Table coverTable)
            {
                foreach (var (address, value) in block.CellTexts)
                {
                    var coordinates = address.Split(',').Select(int.Parse).ToArray();
                    if (coordinates.Length != 2) throw new ArgumentException("Cell address must be row,column.");
                    var cell = coverTable.Elements<TableRow>().ElementAt(coordinates[0]).Elements<TableCell>().ElementAt(coordinates[1]);
                    var paragraph = cell.Elements<Paragraph>().FirstOrDefault() ?? cell.AppendChild(new Paragraph());
                    ReplaceParagraphText(paragraph, value);
                }
            }

            ReplaceText(clone, isSource ? plan.SourceTextReplacements : plan.TemplateTextReplacements);
            if (isSource)
            {
                sourceTransfer.Remap(clone);
                FormatBlock(clone, block.Role, plan, effectiveWidth, tableSample);
                NormalizeDrawingIdsAndSizes(clone, effectiveWidth, availableHeight);
                report.CopiedSourceBlocks.Add(i);
            }
            else if (block.Role is not null)
            {
                FormatBlock(clone, block.Role, plan, effectiveWidth, tableSample);
            }

            if (i == block.Start && block.PageBreakBefore && Paragraphs(clone).FirstOrDefault() is Paragraph firstParagraph)
            {
                firstParagraph.ParagraphProperties ??= new ParagraphProperties();
                firstParagraph.ParagraphProperties.PageBreakBefore = new PageBreakBefore();
            }

            body.Append(clone);
        }
    }

    private static void ApplySectionBlock(
        MainDocumentPart main,
        Body body,
        TemplateApplicationBlock block,
        TemplateApplicationPlan plan,
        List<SectionProperties> sectionSamples)
    {
        if (block.SectionTemplateIndex < 0 || block.SectionTemplateIndex >= sectionSamples.Count)
            throw new ArgumentException("Section sample index is outside the template.");

        var section = (SectionProperties)sectionSamples[block.SectionTemplateIndex].CloneNode(true);
        if (block.SectionBreakType is not null)
        {
            section.RemoveAllChildren<SectionType>();
            var sectionType = new SectionType();
            sectionType.SetAttribute(new OpenXmlAttribute("w", "val", W.NamespaceName, block.SectionBreakType));
            section.AddChild(sectionType, true);
        }

        if (block.ColumnCount.HasValue)
        {
            section.RemoveAllChildren<Columns>();
            section.AddChild(new Columns { ColumnCount = (short)block.ColumnCount.Value, Space = "720" }, true);
        }

        if (block.PageNumberFormat is not null)
        {
            section.RemoveAllChildren<PageNumberType>();
            var numbering = new PageNumberType();
            numbering.SetAttribute(new OpenXmlAttribute("w", "fmt", W.NamespaceName, block.PageNumberFormat));
            if (block.PageNumberStart.HasValue) numbering.Start = block.PageNumberStart.Value;
            section.AddChild(numbering, true);
        }

        if (block.ContinuePageNumbering && section.GetFirstChild<PageNumberType>() is PageNumberType pageNumbers)
            pageNumbers.Start = null;

        if (block.NoPageNumber) section.RemoveAllChildren<FooterReference>();
        else if (block.PageNumberFormat is not null) StaticPageFooter.Promote(main, section);

        if (!block.NoPageNumber && plan.NormalizePageFooters)
            NormalizeFooter(main, section, block.PageNumberFormat == "upperRoman");

        if (block.FinalSection)
        {
            body.Append(section);
        }
        else
        {
            var last = body.LastChild as Paragraph;
            if (last is null) { last = new Paragraph(); body.Append(last); }
            last.ParagraphProperties ??= new ParagraphProperties();
            if (last.ParagraphProperties.SectionProperties is not null)
                throw new ArgumentException("Two consecutive section boundaries require a content block between them.");
            last.ParagraphProperties.SectionProperties = section;
        }
    }

    private static void FinalizePackageSettings(MainDocumentPart main)
    {
        if (main.WordprocessingCommentsPart is not null) main.DeletePart(main.WordprocessingCommentsPart);
        var settings = main.DocumentSettingsPart ?? main.AddNewPart<DocumentSettingsPart>();
        settings.Settings ??= new Settings();
        settings.Settings.RemoveAllChildren<UpdateFieldsOnOpen>();
        settings.Settings.AddChild(new UpdateFieldsOnOpen { Val = true }, true);
        settings.Settings.RemoveAllChildren<TrackRevisions>();
        settings.Settings.Save();
        main.Document!.Save();
    }

    private static IEnumerable<Paragraph> Paragraphs(OpenXmlElement block) =>
        block is Paragraph p ? new[] { p }.Concat(block.Descendants<Paragraph>()) : block.Descendants<Paragraph>();

    private static List<SectionProperties> EffectiveSections(Body body)
    {
        var headers = new Dictionary<string, HeaderReference>();
        var footers = new Dictionary<string, FooterReference>();
        var result = new List<SectionProperties>();
        foreach (var original in body.Descendants<SectionProperties>())
        {
            foreach (var h in original.Elements<HeaderReference>()) headers[h.Type?.InnerText ?? "default"] = (HeaderReference)h.CloneNode(true);
            foreach (var f in original.Elements<FooterReference>()) footers[f.Type?.InnerText ?? "default"] = (FooterReference)f.CloneNode(true);
            var copy = (SectionProperties)original.CloneNode(true);
            copy.RemoveAllChildren<HeaderReference>(); copy.RemoveAllChildren<FooterReference>();
            foreach (var f in footers.Values.Reverse()) copy.PrependChild(f.CloneNode(true));
            foreach (var h in headers.Values.Reverse()) copy.PrependChild(h.CloneNode(true));
            result.Add(copy);
        }
        return result;
    }

    private static void RemoveReviewMarkup(OpenXmlElement block)
    {
        foreach (var el in block.Descendants().Where(x => x is CommentRangeStart or CommentRangeEnd or CommentReference or ProofError
            || x.LocalName is "lastRenderedPageBreak").ToArray()) el.Remove();
    }

    private static void ReplaceParagraphText(Paragraph paragraph, string text)
    {
        var format = paragraph.Elements<Run>().FirstOrDefault()?.RunProperties?.CloneNode(true) as RunProperties;
        foreach (var child in paragraph.ChildElements.Where(x => x is not ParagraphProperties).ToArray()) child.Remove();
        var run = new Run();
        if (format is not null) run.Append(format);
        run.Append(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
        paragraph.Append(run);
    }

    private static void ReplaceText(OpenXmlElement block, Dictionary<string, string> replacements)
    {
        foreach (var p in Paragraphs(block))
        {
            foreach (var pair in replacements)
            {
                var nodes = p.Descendants<Text>().Where(x => x.Ancestors<Paragraph>().FirstOrDefault() == p).ToList();
                var joined = string.Concat(nodes.Select(x => x.Text));
                var start = joined.IndexOf(pair.Key, StringComparison.Ordinal);
                if (start < 0) continue;
                if (nodes.Count == 1) { nodes[0].Text = joined.Replace(pair.Key, pair.Value, StringComparison.Ordinal); continue; }
                // Distribute replacements across original runs, preserving all other inline XML.
                while (start >= 0)
                {
                    var end = start + pair.Key.Length; var offset = 0; var inserted = false;
                    foreach (var node in nodes)
                    {
                        var value = node.Text; var next = offset + value.Length;
                        if (next > start && offset < end)
                        {
                            var prefix = value[..Math.Clamp(start - offset, 0, value.Length)];
                            var suffix = value[Math.Clamp(end - offset, 0, value.Length)..];
                            node.Text = prefix + (inserted ? "" : pair.Value) + suffix;
                            node.Space = SpaceProcessingModeValues.Preserve; inserted = true;
                        }
                        offset = next;
                    }
                    joined = string.Concat(nodes.Select(x => x.Text));
                    start = joined.IndexOf(pair.Key, start + pair.Value.Length, StringComparison.Ordinal);
                }
            }
        }
    }

    private static XElement Element(string name, params (string Name, object? Value)[] attributes) =>
        new(W + name, attributes.Where(a => a.Value is not null).Select(a => new XAttribute(W + a.Name, a.Value!)));

    private static XElement RunFormat(TemplateRoleFormat f) => new(W + "rPr",
        Element("rFonts", ("ascii", f.LatinFont), ("hAnsi", f.LatinFont), ("eastAsia", f.EastAsiaFont), ("cs", f.LatinFont)),
        Element("b", ("val", f.Bold ? "1" : "0")), Element("bCs", ("val", f.Bold ? "1" : "0")),
        Element("color", ("val", "000000")), Element("sz", ("val", f.SizeHalfPoints)), Element("szCs", ("val", f.SizeHalfPoints)),
        Element("lang", ("val", "en-US"), ("eastAsia", "zh-CN")));

    private static XElement ParagraphFormat(TemplateRoleFormat f) => new(W + "pPr",
        f.KeepNext ? Element("keepNext") : null, Element("widowControl"),
        Element("snapToGrid", ("val", "0")),
        Element("spacing", ("before", f.Before), ("after", f.After), ("line", f.Line), ("lineRule", f.LineRule)),
        Element("ind", ("firstLineChars", f.FirstLineChars == 0 ? null : f.FirstLineChars),
            ("left", f.LeftTwips == 0 ? null : f.LeftTwips), ("hanging", f.HangingTwips == 0 ? null : f.HangingTwips)),
        Element("jc", ("val", f.Alignment)), f.OutlineLevel.HasValue ? Element("outlineLvl", ("val", f.OutlineLevel.Value)) : null);

    private static void InstallStyles(MainDocumentPart main, TemplateApplicationPlan plan)
    {
        var part = main.StyleDefinitionsPart ?? main.AddNewPart<StyleDefinitionsPart>();
        part.Styles ??= new Styles();
        // WPS-authored templates can place uiPriority after qFormat. Repair its
        // schema order while retaining the supplied styles and their formatting.
        foreach (var existing in part.Styles.Elements<Style>())
        {
            var priority = existing.GetFirstChild<UIPriority>();
            if (priority is null) continue;
            priority.Remove();
            existing.AddChild(priority, true);
        }
        foreach (var (name, format) in plan.Roles)
        {
            if (format.SizeHalfPoints < 2 || format.SizeHalfPoints > 200 || format.Line <= 0)
                throw new ArgumentException($"Invalid font size or line spacing for role {name}.");
            var id = "Thesis_" + name;
            part.Styles.Elements<Style>().FirstOrDefault(s => s.StyleId == id)?.Remove();
            if (format.TemplateParagraphIndex.HasValue)
            {
                part.Styles.Append(TemplateRoleStyleBuilder.Build(main, id, format));
                continue;
            }
            var pPr = ParagraphFormat(format);
            if (format.PageBreakBefore)
            {
                var keep = pPr.Element(W + "keepNext");
                if (keep is null) pPr.AddFirst(Element("pageBreakBefore")); else keep.AddAfterSelf(Element("pageBreakBefore"));
            }
            var style = new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", id),
                Element("name", ("val", id)), Element("next", ("val", "Thesis_body")), Element("qFormat"), pPr, RunFormat(format));
            part.Styles.Append(new Style(style.ToString(SaveOptions.DisableFormatting)));
        }
        part.Styles.Save();
    }

    private static string GuessRole(Paragraph p)
    {
        var text = p.InnerText.Trim();
        if (ChapterHeadingPattern().IsMatch(text)) return "heading1";
        if (Heading3Pattern().IsMatch(text)) return "heading3";
        if (Heading2Pattern().IsMatch(text)) return "heading2";
        if (TableCaptionPattern().IsMatch(text)) return "tableCaption";
        if (FigureCaptionPattern().IsMatch(text)) return "figureCaption";
        if (p.Descendants<Drawing>().Any()) return "image";
        return "body";
    }

    private static void FormatBlock(OpenXmlElement block, string? role, TemplateApplicationPlan plan, int contentWidthTwips, TableProperties? tableSample = null)
    {
        if (block is Table table)
        {
            FormatTable(table, plan, contentWidthTwips, tableSample);
            return;
        }
        foreach (var paragraph in Paragraphs(block)) ApplyRole(paragraph, role ?? GuessRole(paragraph), plan);
    }

    private static void ApplyRole(Paragraph paragraph, string role, TemplateApplicationPlan plan)
    {
        if (!plan.Roles.TryGetValue(role, out var format)) throw new ArgumentException($"Undefined role: {role}.");
        var numbering = paragraph.ParagraphProperties?.NumberingProperties?.CloneNode(true);
        paragraph.ParagraphProperties = new ParagraphProperties(new ParagraphStyleId { Val = "Thesis_" + role });
        if (numbering is not null) paragraph.ParagraphProperties.AddChild(numbering, true);
        if (paragraph.Descendants<Drawing>().Any() || paragraph.Descendants().Any(e => e.LocalName == "object"))
        {
            paragraph.ParagraphProperties.SpacingBetweenLines = new SpacingBetweenLines { Line = "240", LineRule = LineSpacingRuleValues.Auto };
            paragraph.ParagraphProperties.Indentation = new Indentation { FirstLine = "0", Left = "0", Right = "0" };
        }
        foreach (var run in paragraph.Descendants<Run>())
        {
            var semantic = run.RunProperties?.ChildElements.Where(x => x is VerticalTextAlignment or SymbolChar
                || format.PreserveEmphasis && x is Bold or BoldComplexScript or Italic or ItalicComplexScript or Underline or Strike or DoubleStrike)
                .Select(x => x.CloneNode(true)).ToArray() ?? [];
            var rPr = format.TemplateParagraphIndex.HasValue ? new RunProperties() : new RunProperties(RunFormat(format).ToString(SaveOptions.DisableFormatting));
            foreach (var value in semantic)
            {
                foreach (var existing in rPr.ChildElements.Where(e => e.LocalName == value.LocalName).ToArray()) existing.Remove();
                rPr.AddChild(value, true);
            }
            run.RemoveAllChildren<RunProperties>();
            run.PrependChild(rPr);
        }
        foreach (var pageBreak in paragraph.Descendants<Break>().Where(x => x.Type?.Value == BreakValues.Page).ToArray()) pageBreak.Remove();
    }

    private static Paragraph CreateParagraph(string text, string role, TemplateApplicationPlan plan)
    {
        var p = new Paragraph();
        foreach (var segment in CitationSplitPattern().Split(text))
        {
            if (segment.Length == 0) continue;
            if (segment == "\n") { p.Append(new Run(new Break())); continue; }
            var run = new Run(new Text(segment) { Space = SpaceProcessingModeValues.Preserve });
            if (role != "reference" && CitationSegmentPattern().IsMatch(segment))
                run.RunProperties = new RunProperties(new VerticalTextAlignment { Val = VerticalPositionValues.Superscript });
            p.Append(run);
        }
        ApplyRole(p, role, plan);
        if (plan.Roles[role].BoldPrefix is string prefix && text.StartsWith(prefix, StringComparison.Ordinal))
        {
            var first = p.Elements<Run>().First();
            var value = first.GetFirstChild<Text>()!;
            var suffix = (Run)first.CloneNode(true);
            suffix.GetFirstChild<Text>()!.Text = value.Text[prefix.Length..];
            value.Text = prefix;
            first.RunProperties!.Bold = new Bold();
            first.RunProperties.BoldComplexScript = new BoldComplexScript();
            first.InsertAfterSelf(suffix);
        }
        return p;
    }

    private static Table CreateTable(TemplateApplicationBlock block, TemplateApplicationPlan plan, int contentWidthTwips)
    {
        if (block.Rows.Count == 0 || block.Rows.Any(x => x.Count != block.Rows[0].Count) || block.Rows[0].Count == 0)
            throw new ArgumentException("Table rows must have a consistent nonzero column count.");
        var widths = block.ColumnWidths.Count == block.Rows[0].Count ? block.ColumnWidths : Enumerable.Repeat(contentWidthTwips / block.Rows[0].Count, block.Rows[0].Count).ToList();
        var t = new Table(new TableProperties(new TableWidth { Type = TableWidthUnitValues.Dxa, Width = contentWidthTwips.ToString(CultureInfo.InvariantCulture) }),
            new TableGrid(widths.Select(x => new GridColumn { Width = x.ToString(CultureInfo.InvariantCulture) })));
        foreach (var row in block.Rows)
        {
            var r = new TableRow();
            for (var i = 0; i < row.Count; i++) r.Append(new TableCell(new TableCellProperties(new TableCellWidth { Type = TableWidthUnitValues.Dxa, Width = widths[i].ToString(CultureInfo.InvariantCulture) }), CreateParagraph(row[i], "table", plan)));
            t.Append(r);
        }
        FormatTable(t, plan, contentWidthTwips);
        return t;
    }

    private static void FormatTable(Table table, TemplateApplicationPlan plan, int contentWidthTwips, TableProperties? sample = null)
    {
        if (sample is not null) table.TableProperties = (TableProperties)sample.CloneNode(true);
        table.TableProperties ??= new TableProperties();
        table.TableProperties.TableWidth = new TableWidth { Type = TableWidthUnitValues.Dxa, Width = contentWidthTwips.ToString(CultureInfo.InvariantCulture) };
        table.TableProperties.TableJustification = new TableJustification { Val = TableRowAlignmentValues.Center };
        table.TableProperties.TableLayout = new TableLayout { Type = TableLayoutValues.Fixed };
        var grid = table.GetFirstChild<TableGrid>();
        if (grid is not null)
        {
            var columns = grid.Elements<GridColumn>().ToList();
            var sum = columns.Sum(c => int.TryParse(c.Width?.Value, out var width) ? width : 1);
            foreach (var col in columns)
                col.Width = Math.Max(1, (int)Math.Round((int.TryParse(col.Width?.Value, out var width) ? width : 1) * (double)contentWidthTwips / Math.Max(sum, 1))).ToString(CultureInfo.InvariantCulture);
        }
        foreach (var row in table.Elements<TableRow>())
        {
            row.TableRowProperties ??= new TableRowProperties();
            row.TableRowProperties.RemoveAllChildren<TableRowHeight>();
            foreach (var cell in row.Elements<TableCell>())
            {
                foreach (var p in cell.Descendants<Paragraph>()) ApplyRole(p, "table", plan);
            }
        }
    }

    private static void NormalizeFooter(MainDocumentPart main, SectionProperties section, bool roman)
    {
        // Some supplied templates store PAGE in a floating text box. Preserve the field,
        // but place it in an ordinary centered paragraph so different renderers agree.
        var existing = section.Elements<FooterReference>().FirstOrDefault(x => x.Type?.Value == HeaderFooterValues.Default);
        if (existing is null) return;
        var old = main.GetPartById(existing.Id!) as FooterPart;
        var fields = old?.Footer?.Descendants<FieldCode>().Any(x => x.Text.Contains("PAGE", StringComparison.OrdinalIgnoreCase)) == true;
        if (!fields) return;
        var footer = main.AddNewPart<FooterPart>();
        var format = new TemplateRoleFormat { EastAsiaFont = roman ? "宋体" : "Times New Roman", SizeHalfPoints = 18, Alignment = "center", Line = 240 };
        var p = new Paragraph(new ParagraphProperties(ParagraphFormat(format).ToString(SaveOptions.DisableFormatting)));
        foreach (var child in FieldRuns(" PAGE ", roman ? "I" : "1", format)) p.Append(child);
        footer.Footer = new Footer(p); footer.Footer.Save();
        section.RemoveAllChildren<FooterReference>();
        // AddChild resolves the shared header/footer choice by replacing existing
        // header references. Insert into the ordered reference group explicitly.
        var reference = new FooterReference { Type = HeaderFooterValues.Default, Id = main.GetIdOfPart(footer) };
        var lastHeader = section.Elements<HeaderReference>().LastOrDefault();
        if (lastHeader is null) section.PrependChild(reference);
        else section.InsertAfter(reference, lastHeader);
    }

    private static List<Run> FieldRuns(string code, string cached, TemplateRoleFormat? format = null)
    {
        Run Make(OpenXmlElement child) => format is null ? new Run(child) : new Run(new RunProperties(RunFormat(format).ToString(SaveOptions.DisableFormatting)), child);
        return
        [
            Make(new FieldChar { FieldCharType = FieldCharValues.Begin }),
            Make(new FieldCode(code) { Space = SpaceProcessingModeValues.Preserve }),
            Make(new FieldChar { FieldCharType = FieldCharValues.Separate }),
            Make(new Text(cached) { Space = SpaceProcessingModeValues.Preserve }),
            Make(new FieldChar { FieldCharType = FieldCharValues.End })
        ];
    }

    private static Paragraph CreateImage(MainDocumentPart main, TemplateApplicationBlock block, TemplateApplicationPlan plan)
    {
        if (block.ImagePath is null || block.ImageWidthEmu <= 0 || block.ImageHeightEmu <= 0
            || block.ImageWidthEmu > 20000000 || block.ImageHeightEmu > 20000000)
            throw new ArgumentException("An image block requires a local PNG/JPEG path and positive dimensions up to 20000000 EMU.");
        var type = Path.GetExtension(block.ImagePath).ToLowerInvariant() switch
        {
            ".png" => ImagePartType.Png,
            ".jpg" or ".jpeg" => ImagePartType.Jpeg,
            _ => throw new ArgumentException("Image blocks accept PNG and JPEG files.")
        };
        var image = main.AddImagePart(type);
        using (var stream = File.OpenRead(block.ImagePath)) image.FeedData(stream);
        var picture = new PIC.Picture(
            new PIC.NonVisualPictureProperties(new PIC.NonVisualDrawingProperties { Id = 0, Name = Path.GetFileName(block.ImagePath) }, new PIC.NonVisualPictureDrawingProperties()),
            new PIC.BlipFill(new A.Blip { Embed = main.GetIdOfPart(image) }, new A.Stretch(new A.FillRectangle())),
            new PIC.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = block.ImageWidthEmu, Cy = block.ImageHeightEmu }), new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }));
        var inline = new DW.Inline(new DW.Extent { Cx = block.ImageWidthEmu, Cy = block.ImageHeightEmu },
            new DW.DocProperties { Id = 1, Name = Path.GetFileName(block.ImagePath), Description = block.Text ?? "" },
            new A.Graphic(new A.GraphicData(picture) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }));
        var paragraph = new Paragraph(new Run(new Drawing(inline)));
        ApplyRole(paragraph, block.Role ?? "image", plan);
        return paragraph;
    }

    private static void BuildToc(Body body, List<(Paragraph Marker, int ContentWidthTwips)> markers, TemplateApplicationPlan plan, TemplateApplicationReport report)
    {
        var headings = body.Elements<Paragraph>().Where(p =>
        {
            if (string.IsNullOrWhiteSpace(string.Concat(p.Descendants<Text>().Select(t => t.Text)))) return false;
            var role = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value?.Replace("Thesis_", "", StringComparison.Ordinal);
            return role is not null && plan.Roles.TryGetValue(role, out var f) && f.OutlineLevel is >= 0 and <= 2;
        }).ToList();
        var nextBookmarkId = body.Descendants<BookmarkStart>().Select(b => long.TryParse(b.Id?.Value, out var n) ? n : 0).DefaultIfEmpty(9999).Max() + 1;
        for (var i = 0; i < headings.Count; i++)
        {
            var p = headings[i];
            var id = (nextBookmarkId + i * 2).ToString(CultureInfo.InvariantCulture);
            var headingStart = new BookmarkStart { Id = id, Name = "thesis_heading_" + i };
            p.InsertAfter(headingStart, p.ParagraphProperties!);
            var targetId = (nextBookmarkId + i * 2 + 1).ToString(CultureInfo.InvariantCulture);
            p.InsertAfter(new BookmarkStart { Id = targetId, Name = "thesis_target_" + i }, headingStart);
            p.Append(new BookmarkEnd { Id = targetId });
            p.Append(new BookmarkEnd { Id = id });
            report.Headings.Add(p.InnerText);
        }
        foreach (var (marker, tocWidthTwips) in markers)
        {
            var toc = new SdtContentBlock();
            for (var i = 0; i < headings.Count; i++)
            {
                var heading = headings[i];
                var headingRole = heading.ParagraphProperties!.ParagraphStyleId!.Val!.Value!.Replace("Thesis_", "", StringComparison.Ordinal);
                var level = plan.Roles[headingRole].OutlineLevel!.Value;
                var role = "toc" + (level + 1);
                var p = CreateParagraph(heading.InnerText, role, plan);
                p.ParagraphProperties!.Tabs = new Tabs(new TabStop { Val = TabStopValues.Right, Leader = TabStopLeaderCharValues.Dot, Position = tocWidthTwips });
                p.Append(new Run(new TabChar()));
                var value = plan.TocPages.GetValueOrDefault("thesis_heading_" + i, plan.TocPages.GetValueOrDefault(heading.InnerText, "0"));
                var pageFormat = new TemplateRoleFormat { SizeHalfPoints = 24 };
                foreach (var run in FieldRuns($" PAGEREF thesis_heading_{i} \\h ", value, pageFormat)) p.Append(run);
                if (i == 0)
                {
                    var tocStyles = string.Join(",", plan.Roles.Where(r => r.Value.OutlineLevel is >= 0 and <= 2)
                        .OrderBy(r => r.Value.OutlineLevel).ThenBy(r => r.Key, StringComparer.Ordinal).Select(r => $"Thesis_{r.Key},{r.Value.OutlineLevel + 1}"));
                    var preamble = new[] { new Run(new FieldChar { FieldCharType = FieldCharValues.Begin }), new Run(new FieldCode($" TOC \\t \"{tocStyles}\" \\h \\z ") { Space = SpaceProcessingModeValues.Preserve }), new Run(new FieldChar { FieldCharType = FieldCharValues.Separate }) };
                    foreach (var run in preamble.Reverse()) p.InsertAfter(run, p.ParagraphProperties!);
                }
                if (i == headings.Count - 1) p.Append(new Run(new FieldChar { FieldCharType = FieldCharValues.End }));
                toc.Append(p);
            }
            if (marker.ParagraphProperties?.SectionProperties is SectionProperties endingSection && toc.LastChild is Paragraph lastEntry)
            {
                lastEntry.ParagraphProperties ??= new ParagraphProperties();
                lastEntry.ParagraphProperties.SectionProperties = (SectionProperties)endingSection.CloneNode(true);
            }
            marker.InsertBeforeSelf(new SdtBlock(new SdtProperties(new SdtContentDocPartObject(new DocPartGallery { Val = "Table of Contents" }, new DocPartUnique())), toc));
            marker.Remove();
        }
    }

    private static void NormalizeDrawingIdsAndSizes(OpenXmlElement body, int contentWidth, int contentHeight = int.MaxValue)
    {
        uint id = 1;
        var maxWidth = contentWidth > 0 ? contentWidth * 635L : long.MaxValue;
        foreach (var property in body.Descendants<DW.DocProperties>()) property.Id = id++;
        foreach (var drawing in body.Descendants<Drawing>())
        {
            var extent = drawing.Descendants<DW.Extent>().FirstOrDefault();
            if (extent?.Cx?.Value is not long width || extent.Cy?.Value is not long height || width <= 0 || height <= 0) continue;
            var scale = Math.Min(1, Math.Min((double)maxWidth / width, contentHeight * 635.0 / height));
            if (scale >= 1) continue;
            var newWidth = Math.Max(1, (long)Math.Floor(width * scale));
            var newHeight = Math.Max(1, (long)Math.Floor(height * scale));
            extent.Cx = newWidth; extent.Cy = newHeight;
            foreach (var x in drawing.Descendants<A.Extents>()) { x.Cx = newWidth; x.Cy = newHeight; }
        }
        if (contentWidth <= 0) return;
        foreach (var shape in body.Descendants().Where(e => e.LocalName == "shape" && e.NamespaceUri == "urn:schemas-microsoft-com:vml"))
        {
            var style = shape.GetAttributes().FirstOrDefault(a => a.LocalName == "style");
            if (style.Value is null) continue;
            var widthMatch = VmlWidthPattern().Match(style.Value);
            var heightMatch = VmlHeightPattern().Match(style.Value);
            if (!widthMatch.Success || !heightMatch.Success) continue;
            var width = double.Parse(widthMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            var height = double.Parse(heightMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            var limit = contentWidth / 20.0;
            var scale = Math.Min(1, Math.Min(limit / width, contentHeight / 20.0 / height));
            if (scale >= 1) continue;
            var value = VmlWidthReplacePattern().Replace(style.Value, "width:" + (width * scale).ToString("0.###", CultureInfo.InvariantCulture) + "pt");
            value = VmlHeightReplacePattern().Replace(value, "height:" + (height * scale).ToString("0.###", CultureInfo.InvariantCulture) + "pt");
            shape.SetAttribute(new OpenXmlAttribute(style.Prefix, style.LocalName, style.NamespaceUri, value));
        }
    }
}
