using System.Text.Json.Nodes;
using DocumentFormat.OpenXml.Wordprocessing;
using Thesis.Schema;

namespace Thesis.OpenXml;

public static partial class OpenXmlMicroEditor
{
    private static OperationResult SetParagraphStyle(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        bool writeChanges)
    {
        var styleId = OpenXmlOperationJson.GetString(operation.Format, "styleId", out var formatError);
        if (formatError is not null)
        {
            return OperationError(operation, formatError);
        }

        if (string.IsNullOrWhiteSpace(styleId))
        {
            return OperationError(operation, "style_id_missing");
        }

        if (!context.ParagraphStyleIds.Contains(styleId))
        {
            return OperationError(operation, "paragraph_style_missing");
        }

        if (!TryResolveTargets(context, options, operation, ResolvedTargetKind.Paragraph, out var targets, out var reason))
        {
            return OperationError(operation, reason);
        }

        var result = OperationSuccess(operation, writeChanges ? "applied" : "preview");
        foreach (var target in targets.Cast<ResolvedParagraphTarget>())
        {
            var paragraph = target.Paragraph;
            var before = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
            if (writeChanges)
            {
                var properties = GetOrCreateParagraphProperties(paragraph);
                var paragraphStyle = properties.ParagraphStyleId;
                if (paragraphStyle is null)
                {
                    paragraphStyle = new ParagraphStyleId();
                    properties.PrependChild(paragraphStyle);
                }

                paragraphStyle.Val = styleId;
            }

            result.Matches.Add(target.ToMatchInfo(before ?? "", styleId));
        }

        return result;
    }

    private static OperationResult SetRunFormat(OpenXmlEditContext context, ThesisOperation operation, bool writeChanges)
    {
        var singleRun = new RunOptions
        {
            CreateSnapshot = false,
            StopOnError = true,
            RequireSingleMatch = true,
            TrackChanges = false
        };
        if (!TryResolveTargets(context, singleRun, operation, ResolvedTargetKind.Run, out var targets, out var reason))
        {
            return OperationError(operation, reason);
        }

        var target = (ResolvedRunTarget)targets.Single();
        var run = target.Run;
        var size = OpenXmlOperationJson.GetString(operation.Format, "fontSizeHalfPoints", out var formatError);
        if (formatError is not null)
        {
            return OperationError(operation, formatError);
        }

        if (size is not null && !OpenXmlOperationFormatBuilder.IsValidHalfPointSize(size))
        {
            return OperationError(operation, "font_size_invalid");
        }

        var before = OpenXmlFormatReader.RunPreview(run);
        if (writeChanges)
        {
            var properties = GetOrCreateRunProperties(run);
            if (!ApplyBooleanRunProperty(properties, operation.Format, "bold", () => new Bold(), properties.GetFirstChild<Bold>(), out var boldError))
            {
                return OperationError(operation, boldError);
            }

            if (!ApplyBooleanRunProperty(properties, operation.Format, "italic", () => new Italic(), properties.GetFirstChild<Italic>(), out var italicError))
            {
                return OperationError(operation, italicError);
            }

            if (size is not null)
            {
                properties.FontSize ??= new FontSize();
                properties.FontSize.Val = size;
            }
        }

        var result = OperationSuccess(operation, writeChanges ? "applied" : "preview");
        result.Matches.Add(target.ToMatchInfo(before, OpenXmlFormatReader.FormatPreview(operation.Format)));
        return result;
    }


    private static OperationResult WriteBlock(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        bool writeChanges)
    {
        if (operation.Text is null)
        {
            return OperationError(operation, "text_missing");
        }

        var position = GetWriteBlockPosition(operation.Format, out var positionError);
        if (positionError is not null)
        {
            return OperationError(operation, positionError);
        }

        if (!TryCreateRoleParagraphFormat(context, operation, out var format, out var formatError))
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
                if (position == "replace")
                {
                    target.Paragraph.InsertAfterSelf(paragraph);
                    target.Paragraph.Remove();
                }
                else
                {
                    InsertRelativeTo(target.Paragraph, paragraph, position);
                }

                context.RefreshResolver();
            }

            result.Matches.Add(target.ToMatchInfo(target.Paragraph.InnerText, operation.Text));
        }

        return result;
    }


    private static OperationResult ApplyProfileRole(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        bool writeChanges)
    {
        if (!TryCreateRoleParagraphFormat(context, operation, out var format, out var formatError))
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
            var before = OpenXmlFormatReader.ParagraphFormatPreview(target.Paragraph);
            if (writeChanges)
            {
                OpenXmlFormatApplier.ApplyParagraphFormat(target.Paragraph, format);
            }

            var after = writeChanges
                ? OpenXmlFormatReader.ParagraphFormatPreview(target.Paragraph)
                : OpenXmlFormatReader.FormatPreview(OpenXmlFormatMerger.MergeParagraphFormat(OpenXmlFormatReader.ReadParagraphFormat(target.Paragraph), format));
            result.Matches.Add(target.ToMatchInfo(before, after));
        }

        return result;
    }


    private static bool TryCreateOperationParagraphFormat(
        OpenXmlEditContext context,
        JsonNode? operationFormat,
        out ParagraphFormatSample format,
        out string error)
    {
        return OpenXmlOperationFormatBuilder.TryCreateEffectiveFormat(
            context.ParagraphStyleIds,
            new ParagraphFormatSample(),
            operationFormat,
            out format,
            out error);
    }

    private static string GetWriteBlockPosition(JsonNode? format, out string? error)
    {
        var position = OpenXmlOperationJson.GetString(format, "position", out error) ?? "after";
        if (error is not null)
        {
            return "after";
        }

        if (position is not "before" and not "after" and not "replace")
        {
            error = "target_value_invalid";
            return "after";
        }

        return position;
    }

    private static bool TryCreateRoleParagraphFormat(
        OpenXmlEditContext context,
        ThesisOperation operation,
        out ParagraphFormatSample format,
        out string error)
    {
        format = new ParagraphFormatSample();
        error = "";

        var profileFormat = ProfileRoleResolver.FindRoleFormat(
            context.Profile,
            context.ProfileOverrides,
            operation.Role,
            out var roleError);
        if (roleError is not null)
        {
            error = roleError;
            return false;
        }

        if (profileFormat is null)
        {
            error = "profile_role_format_missing";
            return false;
        }

        return OpenXmlOperationFormatBuilder.TryCreateEffectiveFormat(
            context.ParagraphStyleIds,
            profileFormat,
            operation.Format,
            out format,
            out error);
    }

}
