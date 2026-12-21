using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Thesis.Schema;
using A = DocumentFormat.OpenXml.Drawing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using WP = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace Thesis.OpenXml;

public static partial class OpenXmlMicroEditor
{
    private static OperationResult InsertParagraph(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        bool writeChanges)
    {
        if (operation.Text is null)
        {
            return OperationError(operation, "text_missing");
        }

        var position = OpenXmlOperationJson.GetPosition(operation.Format, defaultValue: "after", out var positionError);
        if (positionError is not null)
        {
            return OperationError(operation, positionError);
        }

        if (!TryCreateOperationParagraphFormat(context, operation.Format, out var format, out var formatError))
        {
            return OperationError(operation, formatError);
        }

        if (!TryResolveTargets(context, options, operation, ResolvedTargetKind.Paragraph, out var targets, out var reason))
        {
            return OperationError(operation, reason);
        }

        var result = OperationSuccess(operation, writeChanges ? "applied" : "preview");
        foreach (var target in targets.Cast<ResolvedParagraphTarget>())
        {
            if (writeChanges)
            {
                var paragraph = CreateTextParagraph(operation.Text, format);
                InsertRelativeTo(target.Paragraph, paragraph, position);
                context.RefreshResolver();
            }

            result.Matches.Add(target.ToMatchInfo(target.Paragraph.InnerText, operation.Text));
        }

        return result;
    }


    private static OperationResult DeleteParagraph(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        bool writeChanges)
    {
        if (!TryResolveTargets(context, options, operation, ResolvedTargetKind.Paragraph, out var targets, out var reason))
        {
            return OperationError(operation, reason);
        }

        var result = OperationSuccess(operation, writeChanges ? "applied" : "preview");
        foreach (var target in targets.Cast<ResolvedParagraphTarget>().OrderByDescending(target => target.ParagraphIndex))
        {
            var before = target.Paragraph.InnerText;
            if (writeChanges)
            {
                target.Paragraph.Remove();
                context.RefreshResolver();
            }

            result.Matches.Add(target.ToMatchInfo(before, ""));
        }

        return result;
    }

    private static OperationResult MoveParagraph(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        bool writeChanges)
    {
        var position = OpenXmlOperationJson.GetPosition(operation.Format, defaultValue: "after", out var positionError);
        if (positionError is not null)
        {
            return OperationError(operation, positionError);
        }

        var anchorNode = operation.Format?["anchor"];
        if (anchorNode is null)
        {
            return OperationError(operation, "target_value_invalid");
        }

        if (!TryResolveTargets(context, options, operation, ResolvedTargetKind.Paragraph, out var targets, out var reason))
        {
            return OperationError(operation, reason);
        }

        var anchorResolution = context.Resolver.Resolve(anchorNode, SingleMatchOptions());
        if (!anchorResolution.Success)
        {
            return OperationError(operation, anchorResolution.ErrorCode!);
        }

        if (anchorResolution.Matches.Any(match => match.Kind != ResolvedTargetKind.Paragraph))
        {
            return OperationError(operation, "target_type_unsupported");
        }

        var anchor = (ResolvedParagraphTarget)anchorResolution.Matches.Single();
        if (targets.Any(target => ReferenceEquals(((ResolvedParagraphTarget)target).Paragraph, anchor.Paragraph)))
        {
            return OperationError(operation, "target_value_invalid");
        }

        var result = OperationSuccess(operation, writeChanges ? "applied" : "preview");
        foreach (var target in targets.Cast<ResolvedParagraphTarget>())
        {
            var before = target.Paragraph.InnerText;
            if (writeChanges)
            {
                target.Paragraph.Remove();
                InsertRelativeTo(anchor.Paragraph, target.Paragraph, position);
                context.RefreshResolver();
            }

            result.Matches.Add(target.ToMatchInfo(before, $"{position}:{anchor.Paragraph.InnerText}"));
        }

        return result;
    }

    private static OperationResult InsertPageBreak(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        bool writeChanges)
    {
        var position = OpenXmlOperationJson.GetPosition(operation.Format, defaultValue: "after", out var positionError);
        if (positionError is not null)
        {
            return OperationError(operation, positionError);
        }

        if (!TryResolveTargets(context, options, operation, ResolvedTargetKind.Paragraph, out var targets, out var reason))
        {
            return OperationError(operation, reason);
        }

        var result = OperationSuccess(operation, writeChanges ? "applied" : "preview");
        foreach (var target in targets.Cast<ResolvedParagraphTarget>())
        {
            if (writeChanges)
            {
                var paragraph = new Paragraph(new Run(new Break { Type = BreakValues.Page }));
                InsertRelativeTo(target.Paragraph, paragraph, position);
                context.RefreshResolver();
            }

            result.Matches.Add(target.ToMatchInfo(target.Paragraph.InnerText, "pageBreak"));
        }

        return result;
    }

    private static OperationResult AddBookmark(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        bool writeChanges)
    {
        var name = OpenXmlOperationJson.GetString(operation.Format, "name", out var nameError);
        if (nameError is not null || string.IsNullOrWhiteSpace(name) || !IsValidBookmarkName(name))
        {
            return OperationError(operation, nameError ?? "target_value_invalid");
        }

        if (context.Body.Descendants<BookmarkStart>().Any(bookmark =>
            string.Equals(bookmark.Name?.Value, name, StringComparison.Ordinal)))
        {
            return OperationError(operation, "bookmark_exists");
        }

        if (!TryResolveTargets(context, options, operation, ResolvedTargetKind.Paragraph, out var targets, out var reason))
        {
            return OperationError(operation, reason);
        }

        var result = OperationSuccess(operation, writeChanges ? "applied" : "preview");
        var bookmarkId = NextBookmarkId(context.Body);
        foreach (var target in targets.Cast<ResolvedParagraphTarget>())
        {
            if (writeChanges)
            {
                AddBookmarkToParagraph(target.Paragraph, name, bookmarkId++);
            }

            result.Matches.Add(target.ToMatchInfo(target.Paragraph.InnerText, name));
        }

        return result;
    }

    private static OperationResult AddFootnote(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        bool writeChanges)
    {
        if (operation.Text is null)
        {
            return OperationError(operation, "text_missing");
        }

        if (!TryResolveTargets(context, options, operation, ResolvedTargetKind.Paragraph, out var targets, out var reason))
        {
            return OperationError(operation, reason);
        }

        var result = OperationSuccess(operation, writeChanges ? "applied" : "preview");
        var nextFootnoteId = writeChanges ? NextFootnoteId(EnsureFootnotesPart(context.MainPart)) : 1;
        foreach (var target in targets.Cast<ResolvedParagraphTarget>())
        {
            if (writeChanges)
            {
                var footnotesPart = EnsureFootnotesPart(context.MainPart);
                var footnoteId = nextFootnoteId++;
                AddFootnoteBody(footnotesPart, footnoteId, operation.Text);
                AddFootnoteReference(target.Paragraph, footnoteId);
            }

            result.Matches.Add(target.ToMatchInfo(target.Paragraph.InnerText, operation.Text));
        }

        return result;
    }


    private static OperationResult InsertImage(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        bool writeChanges)
    {
        var imagePath = OpenXmlOperationJson.GetString(operation.Format, "imagePath", out var imagePathError);
        if (imagePathError is not null || string.IsNullOrWhiteSpace(imagePath))
        {
            return OperationError(operation, imagePathError ?? "target_value_invalid");
        }

        var widthEmu = OpenXmlOperationJson.GetInt(operation.Format, "widthEmu", out var widthError);
        var heightEmu = OpenXmlOperationJson.GetInt(operation.Format, "heightEmu", out var heightError);
        if (widthError is not null || heightError is not null || widthEmu is null || heightEmu is null || widthEmu <= 0 || heightEmu <= 0)
        {
            return OperationError(operation, widthError ?? heightError ?? "target_value_invalid");
        }

        var position = OpenXmlOperationJson.GetPosition(operation.Format, defaultValue: "after", out var positionError);
        if (positionError is not null)
        {
            return OperationError(operation, positionError);
        }

        var fullImagePath = Path.GetFullPath(imagePath);
        if (!File.Exists(fullImagePath))
        {
            return OperationError(operation, "image_not_found");
        }

        var altText = OpenXmlOperationJson.GetString(operation.Format, "altText", out var altTextError) ?? "";
        if (altTextError is not null)
        {
            return OperationError(operation, altTextError);
        }

        if (!TryCreateOperationParagraphFormat(context, operation.Format, out var format, out var formatError))
        {
            return OperationError(operation, formatError);
        }

        if (!TryResolveTargets(context, options, operation, ResolvedTargetKind.Paragraph, out var targets, out var reason))
        {
            return OperationError(operation, reason);
        }

        var result = OperationSuccess(operation, writeChanges ? "applied" : "preview");
        foreach (var target in targets.Cast<ResolvedParagraphTarget>())
        {
            if (writeChanges)
            {
                var imagePart = AddImagePart(context.MainPart, fullImagePath);
                var relationshipId = context.MainPart.GetIdOfPart(imagePart);
                var paragraph = CreateImageParagraph(
                    relationshipId,
                    widthEmu.Value,
                    heightEmu.Value,
                    altText,
                    NextDrawingId(context.MainPart),
                    format);
                InsertRelativeTo(target.Paragraph, paragraph, position);
                context.RefreshResolver();
            }

            result.Matches.Add(target.ToMatchInfo(target.Paragraph.InnerText, fullImagePath));
        }

        return result;
    }


    private static Paragraph CreateTextParagraph(string text, ParagraphFormatSample format)
    {
        var paragraph = new Paragraph(new Run(new Text(text)
        {
            Space = NeedsPreservedSpace(text) ? SpaceProcessingModeValues.Preserve : null
        }));
        OpenXmlFormatApplier.ApplyParagraphFormat(paragraph, format);
        return paragraph;
    }

    private static void InsertRelativeTo(Paragraph anchor, Paragraph paragraph, string position)
    {
        if (position == "before")
        {
            anchor.InsertBeforeSelf(paragraph);
        }
        else
        {
            anchor.InsertAfterSelf(paragraph);
        }
    }

    private static bool IsValidBookmarkName(string name)
    {
        return name.Length <= 40
            && (char.IsLetter(name[0]) || name[0] == '_')
            && name.All(character => char.IsLetterOrDigit(character) || character == '_');
    }

    private static int NextBookmarkId(Body body)
    {
        return body
            .Descendants<BookmarkStart>()
            .Select(bookmark => bookmark.Id?.Value)
            .Select(value => int.TryParse(value, out var id) ? id : 0)
            .DefaultIfEmpty(0)
            .Max() + 1;
    }

    private static void AddBookmarkToParagraph(Paragraph paragraph, string name, int id)
    {
        var bookmarkId = id.ToString();
        var start = new BookmarkStart { Name = name, Id = bookmarkId };
        var end = new BookmarkEnd { Id = bookmarkId };
        var firstContent = paragraph.ChildElements.FirstOrDefault(child => child is not ParagraphProperties);
        if (firstContent is null)
        {
            paragraph.AppendChild(start);
            paragraph.AppendChild(end);
            return;
        }

        firstContent.InsertBeforeSelf(start);
        paragraph.AppendChild(end);
    }

    private static FootnotesPart EnsureFootnotesPart(MainDocumentPart mainPart)
    {
        var part = mainPart.FootnotesPart ?? mainPart.AddNewPart<FootnotesPart>();
        if (part.Footnotes is null)
        {
            part.Footnotes = new Footnotes();
        }

        EnsureSpecialFootnote(part.Footnotes, -1, FootnoteEndnoteValues.Separator);
        EnsureSpecialFootnote(part.Footnotes, 0, FootnoteEndnoteValues.ContinuationSeparator);
        part.Footnotes.Save();
        return part;
    }

    private static void EnsureSpecialFootnote(Footnotes footnotes, int id, FootnoteEndnoteValues type)
    {
        if (footnotes.Elements<Footnote>().Any(footnote => footnote.Id?.Value == id))
        {
            return;
        }

        footnotes.AppendChild(new Footnote(
            new Paragraph(new Run(new SeparatorMark())))
        {
            Id = id,
            Type = type
        });
    }

    private static int NextFootnoteId(FootnotesPart part)
    {
        var next = part.Footnotes!
            .Elements<Footnote>()
            .Select(footnote => footnote.Id?.Value ?? 0)
            .DefaultIfEmpty(0)
            .Max() + 1;
        return checked((int)next);
    }

    private static void AddFootnoteBody(FootnotesPart part, int id, string text)
    {
        part.Footnotes!.AppendChild(new Footnote(
            new Paragraph(
                new Run(new FootnoteReferenceMark()),
                new Run(new Text(text)
                {
                    Space = NeedsPreservedSpace(text) ? SpaceProcessingModeValues.Preserve : null
                })))
        {
            Id = id
        });
        part.Footnotes.Save();
    }

    private static void AddFootnoteReference(Paragraph paragraph, int id)
    {
        paragraph.AppendChild(new Run(new FootnoteReference { Id = id }));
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

        var part = mainPart.AddImagePart(imagePartType);
        using var stream = File.OpenRead(imagePath);
        part.FeedData(stream);
        return part;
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
        OpenXmlFormatApplier.ApplyParagraphFormat(paragraph, format);
        return paragraph;
    }

}
