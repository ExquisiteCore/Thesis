using System.Text.Json.Nodes;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Thesis.Schema;
using WP = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace Thesis.OpenXml;

public static partial class OpenXmlMicroEditor
{
    public static DocumentEditResult Apply(string docxPath, OperationRequest request)
    {
        return Apply(docxPath, request, profile: null);
    }

    public static DocumentEditResult Apply(string docxPath, OperationRequest request, TemplateProfile? profile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(docxPath);
        ArgumentNullException.ThrowIfNull(request);

        if (request.Operations.Count == 0)
        {
            return new DocumentEditResult();
        }

        if (request.Mode is RequestMode.DryRun or RequestMode.ValidateOnly)
        {
            return Edit(docxPath, request, profile, writeChanges: false);
        }

        var fullPath = Path.GetFullPath(docxPath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("Document path has no parent directory.");
        var tempPath = Path.Combine(directory, Path.GetFileName(fullPath) + ".run-" + Guid.NewGuid().ToString("N") + ".tmp");

        try
        {
            var baselineValidationErrors = GetValidationErrors(fullPath);
            File.Copy(fullPath, tempPath);
            var result = Edit(tempPath, request, profile, writeChanges: true);
            if (HasError(result))
            {
                return result;
            }

            if (!HasAppliedOperation(result))
            {
                return result;
            }

            OpenXmlDocumentInspector.Inspect(tempPath);
            var validation = ValidatePackage(tempPath, baselineValidationErrors);
            if (validation is not null)
            {
                MarkAppliedOperationsAsPreview(result);
                result.Diagnostics.Add(validation);
                return result;
            }

            File.Move(tempPath, fullPath, overwrite: true);
            OpenXmlFinalizationMetadata.Clear(fullPath);
            return result;
        }
        catch (Exception ex) when (IsExpectedEditFailure(ex))
        {
            return Error("document_edit_failed", $"Working document could not be edited: {ex.Message}", fullPath);
        }
        finally
        {
            DeleteIfExists(tempPath);
        }
    }

    private static DocumentEditResult Edit(string docxPath, OperationRequest request, TemplateProfile? profile, bool writeChanges)
    {
        try
        {
            using var document = WordprocessingDocument.Open(Path.GetFullPath(docxPath), isEditable: writeChanges);
            var mainPart = document.MainDocumentPart
                ?? throw new InvalidDataException("DOCX does not contain a main document part.");
            var wordDocument = mainPart.Document
                ?? throw new InvalidDataException("DOCX does not contain a document.");
            var body = wordDocument.Body
                ?? throw new InvalidDataException("DOCX does not contain a document body.");

            var context = new OpenXmlEditContext(
                mainPart,
                body,
                ReadParagraphStyles(mainPart),
                ReadStyleOutlineLevels(mainPart),
                profile,
                request.ProfileOverrides);
            var result = new DocumentEditResult();

            foreach (var operation in request.Operations)
            {
                var operationResult = ApplyOperation(context, request.Options, operation, writeChanges);
                result.Operations.Add(operationResult);
                if (operationResult.Status == "error")
                {
                    result.Diagnostics.Add(new Diagnostic
                    {
                        Severity = "error",
                        Code = operationResult.Reason ?? "operation_failed",
                        Message = $"Operation failed: {operation.Id ?? operation.Op ?? "unnamed"}"
                    });

                    if (request.Options.StopOnError)
                    {
                        break;
                    }
                }
            }

            if (writeChanges && HasError(result))
            {
                MarkAppliedOperationsAsPreview(result);
            }
            else if (writeChanges && HasAppliedOperation(result))
            {
                wordDocument.Save();
            }

            return result;
        }
        catch (Exception ex) when (IsExpectedEditFailure(ex))
        {
            return Error("document_edit_failed", $"Working document could not be edited: {ex.Message}", Path.GetFullPath(docxPath));
        }
    }

    private static OperationResult ApplyOperation(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        bool writeChanges)
    {
        return operation.Op switch
        {
            "resolveTarget" => ResolveTarget(context, options, operation),
            "replaceParagraphText" => ReplaceParagraphText(context, options, operation, writeChanges),
            "setParagraphStyle" => SetParagraphStyle(context, options, operation, writeChanges),
            "setParagraphFormat" => SetParagraphFormat(context, options, operation, writeChanges),
            "copyParagraphFormat" => CopyParagraphFormat(context, options, operation, writeChanges),
            "clearDirectFormatting" => ClearDirectFormatting(context, options, operation, writeChanges),
            "setPageBreakBefore" => SetPageBreakBefore(context, options, operation, writeChanges),
            "setRunFormat" => SetRunFormat(context, operation, writeChanges),
            "replaceText" => ReplaceText(context, options, operation, writeChanges),
            "replaceRegex" => ReplaceRegex(context, options, operation, writeChanges),
            "insertTextBefore" => InsertTextBefore(context, options, operation, writeChanges),
            "insertTextAfter" => InsertTextAfter(context, options, operation, writeChanges),
            "deleteText" => DeleteText(context, options, operation, writeChanges),
            "writeBlock" => WriteBlock(context, options, operation, writeChanges),
            "insertParagraph" => InsertParagraph(context, options, operation, writeChanges),
            "deleteParagraph" => DeleteParagraph(context, options, operation, writeChanges),
            "moveParagraph" => MoveParagraph(context, options, operation, writeChanges),
            "insertPageBreak" => InsertPageBreak(context, options, operation, writeChanges),
            "addBookmark" => AddBookmark(context, options, operation, writeChanges),
            "addFootnote" => AddFootnote(context, options, operation, writeChanges),
            "applyProfilePageSetup" => ApplyProfilePageSetup(context, operation, writeChanges),
            "applyProfileRole" => ApplyProfileRole(context, options, operation, writeChanges),
            "applyProfileTable" => ApplyProfileTable(context, options, operation, writeChanges),
            "setTableBorders" => SetTableBorders(context, options, operation, writeChanges),
            "setTableCellText" => SetTableCellText(context, options, operation, writeChanges),
            "setTableCellFormat" => SetTableCellFormat(context, options, operation, writeChanges),
            "setTableColumnWidth" => SetTableColumnWidth(context, options, operation, writeChanges),
            "setTableRowHeader" => SetTableRowHeader(context, options, operation, writeChanges),
            "insertTableRow" => InsertTableRow(context, options, operation, writeChanges),
            "deleteTableRow" => DeleteTableRow(context, options, operation, writeChanges),
            "insertTableColumn" => InsertTableColumn(context, options, operation, writeChanges),
            "deleteTableColumn" => DeleteTableColumn(context, options, operation, writeChanges),
            "applyThreeLineTable" => ApplyThreeLineTable(context, options, operation, writeChanges),
            "insertTable" => InsertTable(context, options, operation, writeChanges),
            "deleteTable" => DeleteTable(context, options, operation, writeChanges),
            "mergeCells" => MergeCells(context, options, operation, writeChanges),
            "splitCell" => SplitCell(context, options, operation, writeChanges),
            "insertImage" => InsertImage(context, options, operation, writeChanges),
            "insertCaption" => InsertCaption(context, options, operation, writeChanges),
            "insertTocField" => InsertTocField(context, options, operation, writeChanges),
            "markTocNeedsUpdate" => MarkTocNeedsUpdate(context, operation, writeChanges),
            "updateSimpleFields" => UpdateSimpleFields(context, operation, writeChanges),
            "normalizeRuns" => NormalizeRuns(context, options, operation, writeChanges),
            "removeExtraSpaces" => RemoveExtraSpaces(context, options, operation, writeChanges),
            "normalizeChinesePunctuationSpacing" => NormalizeChinesePunctuationSpacing(context, options, operation, writeChanges),
            "removeDuplicatePageBreaks" => RemoveDuplicatePageBreaks(context, operation, writeChanges),
            "ensureRoleOrder" => EnsureRoleOrder(context, operation, writeChanges),
            "setHeaderFooterText" => SetHeaderFooterText(context, operation, writeChanges),
            "insertPageNumber" => InsertPageNumber(context, operation, writeChanges),
            "replaceReferences" => ReplaceReferences(context, options, operation, writeChanges),
            "insertReferenceItem" => InsertReferenceItem(context, options, operation, writeChanges),
            "applyReferenceFormat" => ApplyReferenceFormat(context, options, operation, writeChanges),
            "normalizeReferences" => NormalizeReferences(context, options, operation, writeChanges),
            null or "" => OperationError(operation, "operation_missing"),
            _ => OperationError(operation, "operation_unknown")
        };
    }

    private static OperationResult ResolveTarget(OpenXmlEditContext context, RunOptions options, ThesisOperation operation)
    {
        var resolution = context.Resolver.Resolve(operation.Target, options);
        if (!resolution.Success)
        {
            return OperationError(operation, resolution.ErrorCode!);
        }

        var result = OperationSuccess(operation, "preview");
        result.Matches.AddRange(resolution.Matches.Select(match => match.ToMatchInfo()));
        return result;
    }

    private static OperationResult ReplaceParagraphText(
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
        foreach (var target in targets.Cast<ResolvedParagraphTarget>())
        {
            var paragraph = target.Paragraph;
            var before = paragraph.InnerText;
            if (writeChanges)
            {
                if (HasUnsupportedParagraphContent(paragraph))
                {
                    return OperationError(operation, "paragraph_structure_unsupported");
                }

                ReplaceParagraphRuns(paragraph, operation.Text);
            }

            result.Matches.Add(target.ToMatchInfo(before, operation.Text));
        }

        return result;
    }


    private static bool TryResolveTargets(
        OpenXmlEditContext context,
        RunOptions options,
        ThesisOperation operation,
        ResolvedTargetKind acceptedKind,
        out List<ResolvedTarget> matches,
        out string reason)
    {
        matches = [];
        reason = "";

        var resolution = context.Resolver.Resolve(operation.Target, options);
        if (!resolution.Success)
        {
            reason = resolution.ErrorCode!;
            return false;
        }

        if (resolution.Matches.Any(match => match.Kind != acceptedKind))
        {
            reason = "target_type_unsupported";
            return false;
        }

        matches = resolution.Matches;
        return true;
    }


    private static RunOptions SingleMatchOptions()
    {
        return new RunOptions
        {
            CreateSnapshot = false,
            StopOnError = true,
            RequireSingleMatch = true,
            TrackChanges = false
        };
    }

    private static string? LowerInnerText(OpenXmlElement? element)
    {
        return string.IsNullOrWhiteSpace(element?.InnerText) ? null : element.InnerText.ToLowerInvariant();
    }

    private static uint NextDrawingId(MainDocumentPart mainPart)
    {
        var maxId = mainPart.Document!
            .Descendants<WP.DocProperties>()
            .Select(properties => properties.Id?.Value ?? 0U)
            .DefaultIfEmpty(0U)
            .Max();
        return maxId + 1U;
    }

    private static int? ToInt(StringValue? value)
    {
        return int.TryParse(value?.Value, out var result) ? result : null;
    }

    private static int? ToInt(UInt32Value? value)
    {
        return value is null ? null : checked((int)value.Value);
    }

    private static int? ToInt(Int32Value? value)
    {
        return value?.Value;
    }

    private static void ReplaceParagraphRuns(Paragraph paragraph, string text)
    {
        var firstRunProperties = paragraph.Descendants<Run>()
            .FirstOrDefault()?
            .RunProperties?
            .CloneNode(deep: true) as RunProperties;
        var paragraphContent = paragraph.ChildElements
            .Where(child => child is not ParagraphProperties)
            .ToList();
        foreach (var child in paragraphContent)
        {
            child.Remove();
        }

        var replacement = new Run();
        if (firstRunProperties is not null)
        {
            replacement.AppendChild(firstRunProperties);
        }

        replacement.AppendChild(new Text(text)
        {
            Space = NeedsPreservedSpace(text) ? SpaceProcessingModeValues.Preserve : null
        });
        paragraph.AppendChild(replacement);
    }

    private static ParagraphProperties GetOrCreateParagraphProperties(Paragraph paragraph)
    {
        if (paragraph.ParagraphProperties is not null)
        {
            return paragraph.ParagraphProperties;
        }

        var properties = new ParagraphProperties();
        paragraph.PrependChild(properties);
        return properties;
    }

    private static RunProperties GetOrCreateRunProperties(Run run)
    {
        if (run.RunProperties is not null)
        {
            return run.RunProperties;
        }

        var properties = new RunProperties();
        run.PrependChild(properties);
        return properties;
    }

    private static bool ApplyBooleanRunProperty<T>(
        RunProperties properties,
        JsonNode? format,
        string propertyName,
        Func<T> create,
        T? existing,
        out string error)
        where T : OpenXmlElement
    {
        error = "";
        var value = OpenXmlOperationJson.GetBool(format, propertyName, out var valueError);
        if (valueError is not null)
        {
            error = valueError;
            return false;
        }

        if (value is null)
        {
            return true;
        }

        if (value.Value)
        {
            if (existing is null)
            {
                properties.AppendChild(create());
            }
        }
        else
        {
            existing?.Remove();
        }

        return true;
    }

    private static void MarkAppliedOperationsAsPreview(DocumentEditResult result)
    {
        foreach (var operation in result.Operations.Where(operation => operation.Status == "applied"))
        {
            operation.Status = "preview";
        }
    }

    private static OperationResult OperationSuccess(ThesisOperation operation, string status)
    {
        return new OperationResult
        {
            Id = operation.Id,
            Status = status
        };
    }

    private static OperationResult OperationError(ThesisOperation operation, string reason)
    {
        return new OperationResult
        {
            Id = operation.Id,
            Status = "error",
            Reason = reason
        };
    }

    private static DocumentEditResult Error(string code, string message, string path)
    {
        return new DocumentEditResult
        {
            Diagnostics =
            [
                new Diagnostic
                {
                    Severity = "error",
                    Code = code,
                    Message = message,
                    Path = path
                }
            ]
        };
    }

    private static HashSet<string> ReadParagraphStyles(MainDocumentPart mainPart)
    {
        return mainPart.StyleDefinitionsPart?.Styles?
            .Elements<Style>()
            .Where(style => string.Equals(style.Type?.InnerText, "paragraph", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(style.StyleId?.Value))
            .Select(style => style.StyleId!.Value!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? [];
    }

    private static Dictionary<string, int> ReadStyleOutlineLevels(MainDocumentPart mainPart)
    {
        return mainPart.StyleDefinitionsPart?.Styles?
            .Elements<Style>()
            .Select(style => new
            {
                StyleId = style.StyleId?.Value,
                OutlineLevel = style.GetFirstChild<StyleParagraphProperties>()?.GetFirstChild<OutlineLevel>()?.Val?.Value
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.StyleId) && item.OutlineLevel is not null)
            .ToDictionary(item => item.StyleId!, item => item.OutlineLevel!.Value, StringComparer.OrdinalIgnoreCase)
            ?? [];
    }

    private static bool HasUnsupportedParagraphContent(Paragraph paragraph)
    {
        return paragraph.ChildElements.Any(child => child is not ParagraphProperties and not Run);
    }

    private static bool HasUnsupportedTextRewriteContent(Paragraph paragraph)
    {
        return HasUnsupportedParagraphContent(paragraph)
            || paragraph.Elements<Run>().Any(run => run.ChildElements.Any(child => child is not RunProperties and not Text));
    }

    private static bool NeedsPreservedSpace(string text)
    {
        return text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]));
    }

    private static Diagnostic? ValidatePackage(string path, HashSet<string> baselineErrors)
    {
        using var document = WordprocessingDocument.Open(path, isEditable: false);
        var firstNewError = new OpenXmlValidator()
            .Validate(document)
            .FirstOrDefault(error => !baselineErrors.Contains(ValidationSignature(error)));
        if (firstNewError is null)
        {
            return null;
        }

        return new Diagnostic
        {
            Severity = "error",
            Code = "document_validation_failed",
            Message = $"Edited document failed OpenXML validation at {firstNewError.Path?.XPath ?? "unknown path"}: {firstNewError.Description}",
            Path = Path.GetFullPath(path)
        };
    }

    private static HashSet<string> GetValidationErrors(string path)
    {
        using var document = WordprocessingDocument.Open(path, isEditable: false);
        return new OpenXmlValidator()
            .Validate(document)
            .Select(ValidationSignature)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string ValidationSignature(ValidationErrorInfo error)
    {
        return $"{error.Path?.XPath}|{error.Description}";
    }

    private static bool HasError(DocumentEditResult result)
    {
        return result.Diagnostics.Any(diagnostic => string.Equals(diagnostic.Severity, "error", StringComparison.OrdinalIgnoreCase))
            || result.Operations.Any(operation => operation.Status == "error");
    }

    private static bool HasAppliedOperation(DocumentEditResult result)
    {
        return result.Operations.Any(operation => string.Equals(operation.Status, "applied", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsExpectedEditFailure(Exception ex)
    {
        return ex is InvalidDataException
            or FileFormatException
            or OpenXmlPackageException
            or IOException
            or UnauthorizedAccessException;
    }

    private static void DeleteIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }


}
