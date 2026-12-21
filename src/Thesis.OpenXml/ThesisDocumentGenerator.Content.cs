using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Thesis.Core;
using Thesis.Schema;
using A = DocumentFormat.OpenXml.Drawing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using WP = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace Thesis.OpenXml;

public static partial class ThesisDocumentGenerator
{
    private static void AppendThesisContent(MainDocumentPart mainPart, Body body, ThesisContent content, TemplateProfile rules, string assetDirectory)
    {
        AppendParagraph(body, RequiredTitle(content), ResolveParagraphFormat(rules, "title"), "Title");
        AppendOptionalParagraph(body, content.Author, ResolveParagraphFormat(rules, "body"), "Normal");
        AppendAbstracts(body, content, rules);
        AppendTableOfContents(body, rules);
        AppendChapters(mainPart, body, content.Chapters, rules, assetDirectory);
        AppendReferences(body, content.References, rules);
        AppendAcknowledgements(body, content.Acknowledgements, rules);
    }

    private static void AppendAbstracts(Body body, ThesisContent content, TemplateProfile rules)
    {
        if (!string.IsNullOrWhiteSpace(content.AbstractZh) || content.KeywordsZh.Count > 0)
        {
            AppendParagraph(body, "摘要", ResolveParagraphFormat(rules, "abstract.zh", "heading1"), "Heading1");
            AppendOptionalParagraph(body, content.AbstractZh, ResolveParagraphFormat(rules, "body"), "Normal");
            AppendKeywords(body, "关键词：", content.KeywordsZh, ResolveParagraphFormat(rules, "keywords.zh", "body"));
        }

        if (!string.IsNullOrWhiteSpace(content.AbstractEn) || content.KeywordsEn.Count > 0)
        {
            AppendParagraph(body, "Abstract", ResolveParagraphFormat(rules, "abstract.en", "heading1"), "Heading1");
            AppendOptionalParagraph(body, content.AbstractEn, ResolveParagraphFormat(rules, "body"), "Normal");
            AppendKeywords(body, "Keywords: ", content.KeywordsEn, ResolveParagraphFormat(rules, "keywords.en", "body"));
        }
    }

    private static void AppendKeywords(Body body, string prefix, List<string> keywords, ParagraphFormatSample? format)
    {
        if (keywords.Count == 0)
        {
            return;
        }

        var separator = prefix.EndsWith('：') ? "；" : "; ";
        AppendParagraph(body, prefix + string.Join(separator, keywords.Where(keyword => !string.IsNullOrWhiteSpace(keyword))), format, "Normal");
    }

    private static void AppendChapters(MainDocumentPart mainPart, Body body, List<ThesisChapterContent> chapters, TemplateProfile rules, string assetDirectory = ".")
    {
        assetDirectory = Path.GetFullPath(assetDirectory);
        using var native = new NativeContentImporter(mainPart);
        var markdown = new MarkdownDocxWriter(mainPart, body, assetDirectory,
            (text, role) => AppendParagraph(body, text, ResolveParagraphFormat(rules, role, "body"), role.StartsWith("heading") ? "Heading" + role[^1] : "Normal"),
            block => AppendImageBlock(mainPart, body, block, rules, assetDirectory),
            table => AppendTables(body, [table], rules),
            block => native.Import(block, ResolveParagraphFormat(rules, block.Role ?? "body", "body"), ResolveTableFormat(rules)),
            block => AppendContentBlocks(mainPart, body, [block], [], [], rules, native, assetDirectory));
        for (var chapterIndex = 0; chapterIndex < chapters.Count; chapterIndex++)
        {
            var chapter = chapters[chapterIndex];
            var chapterNumber = chapterIndex + 1;
            AppendParagraph(body, FormatChapterTitle(chapter.Title, chapterNumber), ResolveParagraphFormat(rules, "heading1"), "Heading1");
            if (chapter.Markdown is not null) markdown.Append(chapter.Markdown);
            else AppendContentBlocks(mainPart, body, chapter.Blocks, chapter.Paragraphs, chapter.Tables, rules, native, assetDirectory);
            if (chapter.OrderedContentIncludesSections) continue; // Ordered chapter stream includes its subsection headings.

            for (var sectionIndex = 0; sectionIndex < chapter.Sections.Count; sectionIndex++)
            {
                var section = chapter.Sections[sectionIndex];
                AppendParagraph(body, FormatSectionTitle(section.Title, chapterNumber, sectionIndex + 1), ResolveParagraphFormat(rules, "heading2", "heading1"), "Heading2");
                if (section.Markdown is not null) markdown.Append(section.Markdown);
                else AppendContentBlocks(mainPart, body, section.Blocks, section.Paragraphs, section.Tables, rules, native, assetDirectory);
            }
        }
    }

    private static void AppendContentBlocks(
        MainDocumentPart mainPart,
        Body body,
        List<ThesisContentBlock> blocks,
        List<string> legacyParagraphs,
        List<ThesisTableContent> legacyTables,
        TemplateProfile rules,
        NativeContentImporter native,
        string assetDirectory)
    {
        if (blocks.Count == 0)
        {
            AppendBodyParagraphs(body, legacyParagraphs, rules);
            AppendTables(body, legacyTables, rules);
            return;
        }

        foreach (var block in blocks)
        {
            var type = string.IsNullOrWhiteSpace(block.Type) ? "paragraph" : block.Type.Trim();
            if (string.Equals(type, "paragraph", StringComparison.OrdinalIgnoreCase))
            {
                AppendContentParagraph(body, block, rules);
            }
            else if (string.Equals(type, "equation", StringComparison.OrdinalIgnoreCase))
            {
                var latex = block.Latex ?? block.Text ?? "";
                if (string.IsNullOrWhiteSpace(latex)) throw new InvalidDataException("Equation blocks require LaTeX source.");
                var paragraph = AppendParagraph(body, "", ResolveParagraphFormat(rules, "equation", "body"), "Normal");
                paragraph.Append(LatexOfficeMath.Create(latex));
                if (block.DisplayEquation)
                {
                    paragraph.ParagraphProperties ??= new ParagraphProperties();
                    paragraph.ParagraphProperties!.Justification = new Justification { Val = JustificationValues.Center };
                }
            }
            else if (string.Equals(type, "image", StringComparison.OrdinalIgnoreCase))
            {
                AppendImageBlock(mainPart, body, block, rules, assetDirectory);
            }
            else if (string.Equals(type, "table", StringComparison.OrdinalIgnoreCase) && block.Table is not null)
            {
                AppendTables(body, [block.Table], rules);
            }
            else if (string.Equals(type, "native", StringComparison.OrdinalIgnoreCase))
            {
                body.Append(native.Import(block, ResolveParagraphFormat(rules, block.Role ?? "body", "body"), ResolveTableFormat(rules)));
            }
            else throw new InvalidDataException($"Unknown content block type: {type}");
        }
    }

    private static void AppendContentParagraph(Body body, ThesisContentBlock block, TemplateProfile rules)
    {
        var role = block.ParagraphStyle?.Trim().ToLowerInvariant() switch
        {
            "heading1" => "heading1",
            "heading2" => "heading2",
            "heading3" => "heading3",
            _ => "body"
        };
        var fallbackStyle = role switch { "heading1" => "Heading1", "heading2" => "Heading2", "heading3" => "Heading3", _ => "Normal" };
        var paragraph = new Paragraph();
        var runs = block.Runs.Count > 0 ? block.Runs : [new ThesisTextRun { Text = block.Text ?? "" }];
        foreach (var item in runs)
        {
            if (string.IsNullOrEmpty(item.Text)) continue;
            var run = new Run();
            var properties = new RunProperties();
            if (item.Bold) properties.Append(new Bold());
            if (item.Italic) properties.Append(new Italic());
            if (item.Underline) properties.Append(new Underline { Val = UnderlineValues.Single });
            if (item.Strike) properties.Append(new Strike());
            if (item.Code) properties.Append(new RunFonts { Ascii = "Consolas", HighAnsi = "Consolas" });
            if (item.Superscript || item.Subscript)
                properties.Append(new VerticalTextAlignment { Val = item.Superscript ? VerticalPositionValues.Superscript : VerticalPositionValues.Subscript });
            if (properties.HasChildren) run.Append(properties);
            run.Append(new Text(item.Text) { Space = NeedsPreservedSpace(item.Text) ? SpaceProcessingModeValues.Preserve : null });
            paragraph.Append(run);
        }
        var format = ResolveParagraphFormat(rules, role);
        var effectiveFormat = format is null ? new ParagraphFormatSample { StyleId = fallbackStyle } : OpenXmlFormatMerger.Clone(format);
        effectiveFormat.StyleId ??= fallbackStyle;
        OpenXmlFormatApplier.ApplyParagraphFormat(paragraph, effectiveFormat);
        if (block.ListKind is "bullet" or "numbered")
        {
            var marker = block.ListKind == "bullet" ? "• " : "1. ";
            var prefix = new Run(new Text(marker));
            paragraph.InsertAt(prefix, 0);
            paragraph.ParagraphProperties ??= new ParagraphProperties();
            paragraph.ParagraphProperties.Indentation = new Indentation { Left = "360", Hanging = "240" };
        }
        body.Append(paragraph);
    }

    private static void AppendBodyParagraphs(Body body, List<string> paragraphs, TemplateProfile rules)
    {
        var format = ResolveParagraphFormat(rules, "body");
        foreach (var paragraph in paragraphs.Where(paragraph => !string.IsNullOrWhiteSpace(paragraph)))
        {
            AppendParagraph(body, paragraph, format, "Normal");
        }
    }

    private static void AppendTables(Body body, List<ThesisTableContent> tables, TemplateProfile rules)
    {
        foreach (var table in tables)
        {
            AppendOptionalParagraph(body, table.Caption, ResolveParagraphFormat(rules, "tableCaption", "body"), "Normal");
            body.AppendChild(CreateTable(table, ResolveTableFormat(rules)));
        }
    }

    private static void AppendImageBlock(MainDocumentPart mainPart, Body body, ThesisContentBlock block, TemplateProfile rules, string assetDirectory)
    {
        if (string.IsNullOrWhiteSpace(block.Path))
        {
            return;
        }

        var fullPath = Path.GetFullPath(block.Path, assetDirectory);
        if (!File.Exists(fullPath))
        {
            throw new InvalidDataException($"Image file not found: {fullPath}");
        }

        var imagePart = AddImagePart(mainPart, fullPath);
        var (widthEmu, heightEmu) = ResolveImageSize(block);
        body.AppendChild(CreateImageParagraph(
            mainPart.GetIdOfPart(imagePart),
            widthEmu,
            heightEmu,
            block.AltText ?? block.Caption ?? Path.GetFileName(fullPath),
            NextDrawingId(mainPart, body),
            ResolveParagraphFormat(rules, "figure", "body") ?? new ParagraphFormatSample { Alignment = "center" }));
        AppendOptionalParagraph(body, block.Caption, ResolveParagraphFormat(rules, "figureCaption", "body"), "Normal");
    }

    private static ImagePart AddImagePart(MainDocumentPart mainPart, string imagePath)
    {
        var imagePartType = Path.GetExtension(imagePath).ToLowerInvariant() switch
        {
            ".bmp" => ImagePartType.Bmp,
            ".gif" => ImagePartType.Gif,
            ".ico" => ImagePartType.Icon,
            ".jpeg" or ".jpg" => ImagePartType.Jpeg,
            ".png" => ImagePartType.Png,
            ".tif" or ".tiff" => ImagePartType.Tiff,
            _ => throw new InvalidDataException("Unsupported image format.")
        };

        var imagePart = mainPart.AddImagePart(imagePartType);
        using var stream = File.OpenRead(imagePath);
        imagePart.FeedData(stream);
        return imagePart;
    }


    private static (int WidthEmu, int HeightEmu) ResolveImageSize(ThesisContentBlock block)
    {
        var width = block.WidthEmu is > 0 ? block.WidthEmu.Value : 5_600_000;
        var height = block.HeightEmu is > 0 ? block.HeightEmu.Value : 2_956_000;
        return (width, height);
    }

    private static Paragraph CreateImageParagraph(
        string relationshipId,
        int widthEmu,
        int heightEmu,
        string altText,
        uint drawingId,
        ParagraphFormatSample format)
    {
        var drawing = new Drawing(
            new WP.Inline(
                new WP.Extent { Cx = widthEmu, Cy = heightEmu },
                new WP.EffectExtent { LeftEdge = 0, TopEdge = 0, RightEdge = 0, BottomEdge = 0 },
                new WP.DocProperties { Id = drawingId, Name = string.IsNullOrWhiteSpace(altText) ? $"Picture {drawingId}" : altText, Description = altText },
                new WP.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
                new A.Graphic(
                    new A.GraphicData(
                        new PIC.Picture(
                            new PIC.NonVisualPictureProperties(
                                new PIC.NonVisualDrawingProperties { Id = 0U, Name = string.IsNullOrWhiteSpace(altText) ? "Picture" : altText },
                                new PIC.NonVisualPictureDrawingProperties()),
                            new PIC.BlipFill(
                                new A.Blip { Embed = relationshipId },
                                new A.Stretch(new A.FillRectangle())),
                            new PIC.ShapeProperties(
                                new A.Transform2D(
                                    new A.Offset { X = 0, Y = 0 },
                                    new A.Extents { Cx = widthEmu, Cy = heightEmu }),
                                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                    { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
            {
                DistanceFromTop = 0U,
                DistanceFromBottom = 0U,
                DistanceFromLeft = 0U,
                DistanceFromRight = 0U
            });

        var paragraph = new Paragraph(new Run(drawing));
        OpenXmlFormatApplier.ApplyParagraphFormat(paragraph, OpenXmlFormatMerger.Clone(format));
        return paragraph;
    }

    private static void AppendReferences(Body body, List<string> references, TemplateProfile rules)
    {
        if (references.Count == 0)
        {
            return;
        }

        AppendParagraph(body, "参考文献", ResolveParagraphFormat(rules, "references", "heading1"), "Heading1");
        var format = ResolveParagraphFormat(rules, "referenceItem", "body");
        for (var index = 0; index < references.Count; index++)
        {
            AppendParagraph(body, $"[{index + 1}] {StripReferenceNumber(references[index])}", format, "Normal");
        }
    }

    private static void AppendTableOfContents(Body body, TemplateProfile rules)
    {
        AppendParagraph(body, "目录", ResolveTableOfContentsTitleFormat(rules), "");
        body.AppendChild(CreateTocParagraph("1-3"));
    }

    private static void AppendAcknowledgements(Body body, string? acknowledgements, TemplateProfile rules)
    {
        if (string.IsNullOrWhiteSpace(acknowledgements))
        {
            return;
        }

        AppendParagraph(body, "致谢", ResolveParagraphFormat(rules, "acknowledgements", "heading1"), "Heading1");
        AppendParagraph(body, acknowledgements, ResolveParagraphFormat(rules, "body"), "Normal");
    }

    private static void AppendOptionalParagraph(Body body, string? text, ParagraphFormatSample? format, string fallbackStyleId)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            AppendParagraph(body, text, format, fallbackStyleId);
        }
    }

    private static Paragraph AppendParagraph(Body body, string text, ParagraphFormatSample? format, string fallbackStyleId)
    {
        var paragraph = new Paragraph();
        paragraph.AppendChild(new Run(new Text(text)
        {
            Space = NeedsPreservedSpace(text) ? SpaceProcessingModeValues.Preserve : null
        }));

        var effectiveFormat = format is null
            ? new ParagraphFormatSample { StyleId = fallbackStyleId }
            : OpenXmlFormatMerger.Clone(format);
        effectiveFormat.StyleId ??= fallbackStyleId;
        OpenXmlFormatApplier.ApplyParagraphFormat(paragraph, effectiveFormat);
        body.AppendChild(paragraph);
        return paragraph;
    }

    private static Table CreateTable(ThesisTableContent content, TableFormatSample? format)
    {
        var table = new Table();
        if (content.Headers.Count > 0)
        {
            table.AppendChild(CreateTableRow(content.Headers));
        }

        foreach (var row in content.Rows)
        {
            table.AppendChild(CreateTableRow(row));
        }

        if (!table.Elements<TableRow>().Any())
        {
            table.AppendChild(CreateTableRow([""]));
        }

        if (format is not null)
        {
            OpenXmlFormatApplier.ApplyTableFormat(table, OpenXmlFormatMerger.Clone(format));
        }
        else
        {
            OpenXmlFormatApplier.EnsureTableGrid(table);
        }

        return table;
    }

    private static TableRow CreateTableRow(IEnumerable<string> cells)
    {
        var row = new TableRow();
        foreach (var cellText in cells)
        {
            row.AppendChild(new TableCell(new Paragraph(new Run(new Text(cellText ?? "")))));
        }

        return row;
    }

    private static SectionProperties CreateSectionProperties(ProfilePageSetup? pageSetup)
    {
        var section = new SectionProperties();
        if (pageSetup?.PageSize is not null)
        {
            var pageSize = new PageSize();
            if (pageSetup.PageSize.WidthTwips is not null)
            {
                pageSize.Width = (UInt32Value)(uint)pageSetup.PageSize.WidthTwips.Value;
            }

            if (pageSetup.PageSize.HeightTwips is not null)
            {
                pageSize.Height = (UInt32Value)(uint)pageSetup.PageSize.HeightTwips.Value;
            }

            if (string.Equals(pageSetup.PageSize.Orientation, "landscape", StringComparison.OrdinalIgnoreCase))
            {
                pageSize.Orient = PageOrientationValues.Landscape;
            }
            else if (string.Equals(pageSetup.PageSize.Orientation, "portrait", StringComparison.OrdinalIgnoreCase))
            {
                pageSize.Orient = PageOrientationValues.Portrait;
            }

            section.AppendChild(pageSize);
        }

        if (pageSetup?.Margins is not null)
        {
            var margins = new PageMargin();
            if (pageSetup.Margins.TopTwips is not null)
            {
                margins.Top = pageSetup.Margins.TopTwips.Value;
            }

            if (pageSetup.Margins.RightTwips is not null)
            {
                margins.Right = (UInt32Value)(uint)pageSetup.Margins.RightTwips.Value;
            }

            if (pageSetup.Margins.BottomTwips is not null)
            {
                margins.Bottom = pageSetup.Margins.BottomTwips.Value;
            }

            if (pageSetup.Margins.LeftTwips is not null)
            {
                margins.Left = (UInt32Value)(uint)pageSetup.Margins.LeftTwips.Value;
            }

            if (pageSetup.Margins.HeaderTwips is not null)
            {
                margins.Header = (UInt32Value)(uint)pageSetup.Margins.HeaderTwips.Value;
            }

            if (pageSetup.Margins.FooterTwips is not null)
            {
                margins.Footer = (UInt32Value)(uint)pageSetup.Margins.FooterTwips.Value;
            }

            if (pageSetup.Margins.GutterTwips is not null)
            {
                margins.Gutter = (UInt32Value)(uint)pageSetup.Margins.GutterTwips.Value;
            }

            section.AppendChild(margins);
        }

        return section;
    }

    private static Paragraph CreateTocParagraph(string levels)
    {
        return new Paragraph(
            new Run(new FieldChar { FieldCharType = FieldCharValues.Begin, Dirty = true }),
            new Run(new FieldCode($" TOC \\o \"{levels}\" \\h \\z \\u ") { Space = SpaceProcessingModeValues.Preserve }),
            new Run(new FieldChar { FieldCharType = FieldCharValues.Separate }),
            new Run(new Text("目录待更新")),
            new Run(new FieldChar { FieldCharType = FieldCharValues.End }));
    }

    private static void MarkDocumentFieldsDirty(MainDocumentPart mainPart)
    {
        var settingsPart = mainPart.DocumentSettingsPart ?? mainPart.AddNewPart<DocumentSettingsPart>();
        settingsPart.Settings ??= new Settings();
        settingsPart.Settings.RemoveAllChildren<UpdateFieldsOnOpen>();
        settingsPart.Settings.AppendChild(new UpdateFieldsOnOpen { Val = true });
        settingsPart.Settings.Save();
    }

}
