using Thesis.Application;
using Thesis.Core;
using Thesis.Host;
using Thesis.OpenXml;
using Thesis.Schema;
using Thesis.Session;
using static Thesis.Cli.CliCommandSupport;

namespace Thesis.Cli;

internal static class FinalizeCommand
{
    public static CliResult BuildPlan(string[] args)
    {
        var doc = RequiredOption(args, "--doc");
        var fullDocPath = Path.GetFullPath(doc);
        if (!OpenXmlDocumentInspector.TryInspect(fullDocPath, out var map, out var diagnostic) || map is null)
        {
            return new CliResult
            {
                Status = "error",
                Document = fullDocPath,
                Diagnostics = diagnostic is null ? [] : [diagnostic]
            };
        }

        var plan = FinalizationPlanBuilder.Build(map);
        var result = new CliResult
        {
            Status = "success",
            Document = map.Path,
            FinalizationPlan = plan
        };

        if (plan.Required && plan.Steps.Any(step =>
            step.Required && string.Equals(step.Capability, "hostApplication", StringComparison.Ordinal)))
        {
            result.Diagnostics.Add(new Diagnostic
            {
                Severity = plan.Required ? "warning" : "info",
                Code = "finalization_requires_host_application",
                Message = "True pagination, TOC page numbers, and field values require Word/WPS or another layout-capable host application."
            });
        }

        return result;
    }

    public static CliResult Apply(string[] args)
    {
        var workspace = OptionalOption(args, "--workspace");
        var doc = OptionalOption(args, "--doc");
        if (workspace is not null && doc is not null)
        {
            return Error("finalize_source_ambiguous", "Specify either --workspace or --doc, not both.");
        }

        if (workspace is null && doc is null)
        {
            return Error("finalize_source_missing", "Specify either --workspace or --doc.");
        }

        if (workspace is not null)
        {
            return SessionLifecycle.RunWithWorkingDocumentLock(
                workspace,
                "before-finalize-apply",
                workingDocument => ApplyToDocument(args, workingDocument, allowInPlace: true));
        }

        return ApplyToDirectDocument(args, doc!);
    }

    internal static HostApplicationOptions ParseHostOptions(string[] args, string action, string defaultHost)
    {
        return new HostApplicationOptions
        {
            Action = action,
            RequestedHost = OptionalOption(args, "--host") ?? defaultHost,
            ProgId = OptionalOption(args, "--prog-id"),
            Visible = HasFlag(args, "--visible"),
            KeepOpen = HasFlag(args, "--keep-open"),
            UpdateFields = !HasFlag(args, "--skip-fields"),
            UpdateTableOfContents = !HasFlag(args, "--skip-toc"),
            Repaginate = !HasFlag(args, "--skip-repaginate"),
            Save = !HasFlag(args, "--no-save")
        };
    }

    internal static HostApplicationReport? RunHostValidation(
        string documentPath,
        HostApplicationOptions hostOptions,
        List<Diagnostic> diagnostics)
    {
        try
        {
            return new WpsComAutomationHost().ValidateLayout(documentPath, hostOptions);
        }
        catch (HostApplicationException ex)
        {
            diagnostics.Add(new Diagnostic
            {
                Severity = "error",
                Code = ex.Code,
                Message = ex.Message,
                Path = documentPath
            });
            return null;
        }
    }

    private static CliResult ApplyToDirectDocument(string[] args, string doc)
    {
        var output = OptionalOption(args, "--out");
        var inPlace = HasFlag(args, "--in-place");
        if (output is not null && inPlace)
        {
            return Error("finalize_output_ambiguous", "Specify either --out or --in-place, not both.");
        }

        if (output is null && !inPlace)
        {
            return Error("finalize_output_missing", "Direct finalize --doc requires --out or explicit --in-place.");
        }

        var sourcePath = Path.GetFullPath(doc);
        var outputPath = output is null ? sourcePath : Path.GetFullPath(output);
        if (output is not null && SamePath(outputPath, sourcePath))
        {
            return Error("finalize_output_refused", "Finalize output path must not overwrite the source document unless --in-place is used.");
        }

        var parent = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
        {
            return Error("finalize_output_directory_missing", $"Finalize output directory not found: {parent}");
        }

        try
        {
            using var transaction = new FileOutputTransaction();
            var staged = transaction.Stage(outputPath);
            File.Copy(sourcePath, staged);
            var result = ApplyToDocument(args, staged, allowInPlace: true);
            result.Document = sourcePath;
            result.OutputPath = outputPath;
            if (string.Equals(result.Status, "success", StringComparison.OrdinalIgnoreCase))
            {
                transaction.Commit();
                if (result.HostApplication is not null) result.HostApplication.Document = outputPath;
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CliResult
            {
                Status = "error",
                Document = sourcePath,
                OutputPath = outputPath,
                Diagnostics =
                [
                    new Diagnostic
                    {
                        Severity = "error",
                        Code = "finalize_copy_failed",
                        Message = $"Finalize source could not be copied: {ex.Message}",
                        Path = outputPath
                    }
                ]
            };
        }
    }

    private static CliResult ApplyToDocument(string[] args, string doc, bool allowInPlace)
    {
        var fullDocPath = Path.GetFullPath(doc);
        if (!allowInPlace)
        {
            return Error("finalize_output_missing", "Finalize requires --out or explicit --in-place.");
        }

        if (!OpenXmlDocumentInspector.TryInspect(fullDocPath, out var map, out var diagnostic) || map is null)
        {
            return new CliResult
            {
                Status = "error",
                Document = fullDocPath,
                Diagnostics = diagnostic is null ? [] : [diagnostic]
            };
        }

        var result = new CliResult
        {
            Status = "success",
            Document = map.Path,
            FinalizationPlan = FinalizationPlanBuilder.Build(map)
        };

        var hostOptions = ParseHostOptions(args, action: "finalize", defaultHost: "wps");
        var report = RunHostFinalization(fullDocPath, hostOptions, result.Diagnostics);
        if (report is null)
        {
            result.Status = "error";
        }
        else
        {
            result.HostApplication = report;
            OpenXmlFinalizationMetadata.MarkHostFinalized(
                fullDocPath,
                report,
                result.FinalizationPlan.Reasons);
        }

        return result;
    }

    private static HostApplicationReport? RunHostFinalization(
        string documentPath,
        HostApplicationOptions hostOptions,
        List<Diagnostic> diagnostics)
    {
        try
        {
            return DocumentFinalizer.FinalizeWithOffice(documentPath, hostOptions);
        }
        catch (HostApplicationException ex)
        {
            diagnostics.Add(new Diagnostic
            {
                Severity = "error",
                Code = ex.Code,
                Message = ex.Message,
                Path = documentPath
            });
            return null;
        }
    }
}
