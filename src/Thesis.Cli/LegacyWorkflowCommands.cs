using Thesis.Application;
using Thesis.Core;
using Thesis.OpenXml;
using Thesis.Profile;
using Thesis.Schema;
using static Thesis.Cli.CliCommandSupport;
using static Thesis.Cli.CliInputReader;

namespace Thesis.Cli;

internal static class LegacyWorkflowCommands
{
    public static CliResult ApplyOneShot(string[] args)
    {
        var doc = RequiredOption(args, "--doc");
        var profilePath = RequiredOption(args, "--profile");
        var requestPath = RequiredOption(args, "--request");
        var outputPath = RequiredOption(args, "--out");
        var fullDocPath = Path.GetFullPath(doc);
        var fullOutputPath = Path.GetFullPath(outputPath);

        if (SamePath(fullOutputPath, fullDocPath))
        {
            return Error("apply_output_refused", "Apply output path must not overwrite the source document.");
        }

        var parent = Path.GetDirectoryName(fullOutputPath);
        if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
        {
            return Error("apply_output_directory_missing", $"Apply output directory not found: {parent}");
        }

        if (!TryReadProfile(profilePath, out var profile, out var profileError))
        {
            return profileError!;
        }

        NormalizeProfile(profile!);
        OperationRequest request;
        try
        {
            request = ThesisJson.Deserialize<OperationRequest>(File.ReadAllText(requestPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return new CliResult
            {
                Status = "error",
                Document = fullDocPath,
                OutputPath = fullOutputPath,
                Diagnostics =
                [
                    new Diagnostic
                    {
                        Severity = "error",
                        Code = "request_invalid",
                        Message = $"Request JSON could not be read: {ex.Message}",
                        Path = Path.GetFullPath(requestPath)
                    }
                ]
            };
        }

        request.Options ??= new RunOptions();
        request.Operations ??= [];
        request.Mode = RequestMode.Execute;
        request.Options.CreateSnapshot = false;

        try
        {
            using var transaction = new FileOutputTransaction();
            var staged = transaction.Stage(fullOutputPath);
            File.Copy(fullDocPath, staged, overwrite: true);
            var edit = OpenXmlMicroEditor.Apply(staged, request, profile);
            var result = new CliResult
            {
                Status = edit.Diagnostics.Any(diagnostic => string.Equals(diagnostic.Severity, "error", StringComparison.OrdinalIgnoreCase))
                    ? "error"
                    : "success",
                RequestId = request.RequestId,
                Mode = request.Mode,
                Document = fullDocPath,
                OutputPath = fullOutputPath,
                Operations = edit.Operations,
                Diagnostics = edit.Diagnostics
            };

            if (!string.Equals(result.Status, "success", StringComparison.OrdinalIgnoreCase))
            {
                return result;
            }

            transaction.Commit();
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new CliResult
            {
                Status = "error",
                RequestId = request.RequestId,
                Mode = request.Mode,
                Document = fullDocPath,
                OutputPath = fullOutputPath,
                Diagnostics =
                [
                    new Diagnostic
                    {
                        Severity = "error",
                        Code = "apply_failed",
                        Message = $"Apply failed: {ex.Message}",
                        Path = fullDocPath
                    }
                ]
            };
        }
    }

    public static CliResult MergeRules(string[] args)
    {
        var profilePath = RequiredOption(args, "--profile");
        var projectPath = RequiredOption(args, "--project");
        var outputPath = RequiredOption(args, "--out");
        var fullOutputPath = Path.GetFullPath(outputPath);
        var parent = Path.GetDirectoryName(fullOutputPath);
        if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
        {
            return Error("rules_output_directory_missing", $"Rules output directory not found: {parent}");
        }

        if (SamePath(fullOutputPath, profilePath) || SamePath(fullOutputPath, projectPath))
        {
            return Error("rules_output_refused", "Rules output path must not overwrite input rule files.");
        }

        if (!TryReadProfile(profilePath, out var profile, out var profileError))
        {
            return profileError!;
        }

        if (!TryReadProjectRules(projectPath, out var projectRules, out var projectError))
        {
            return projectError!;
        }

        NormalizeProfile(profile!);
        var merged = ProjectRulesMerger.Merge(profile!, projectRules!);
        File.WriteAllText(fullOutputPath, ThesisJson.Serialize(merged));
        return new CliResult
        {
            Status = "success",
            OutputPath = fullOutputPath,
            Diagnostics =
            [
                new Diagnostic
                {
                    Severity = "info",
                    Code = "rules_merged",
                    Message = "Template profile and project rules were merged into final rules.",
                    Path = fullOutputPath
                }
            ]
        };
    }

    public static CliResult CompareRehearsal(string[] args)
    {
        var candidatePath = Path.GetFullPath(RequiredOption(args, "--candidate"));
        var referencePath = Path.GetFullPath(RequiredOption(args, "--reference"));
        var profilePath = RequiredOption(args, "--profile");
        var outputPath = OptionalOption(args, "--out");
        if (outputPath is not null)
        {
            outputPath = Path.GetFullPath(outputPath);
            var parent = Path.GetDirectoryName(outputPath);
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
            {
                return Error("rehearsal_output_directory_missing", $"Rehearsal output directory not found: {parent}");
            }

            if (SamePath(outputPath, candidatePath)
                || SamePath(outputPath, referencePath)
                || SamePath(outputPath, profilePath))
            {
                return Error("rehearsal_output_refused", "Rehearsal output path must not overwrite input files.");
            }
        }

        if (!OpenXmlDocumentInspector.TryInspect(candidatePath, out var candidateMap, out var candidateDiagnostic)
            || candidateMap is null)
        {
            return new CliResult
            {
                Status = "error",
                Document = candidatePath,
                OutputPath = outputPath,
                Diagnostics = candidateDiagnostic is null ? [] : [candidateDiagnostic]
            };
        }

        if (!OpenXmlDocumentInspector.TryInspect(referencePath, out var referenceMap, out var referenceDiagnostic)
            || referenceMap is null)
        {
            return new CliResult
            {
                Status = "error",
                Document = candidatePath,
                OutputPath = outputPath,
                Diagnostics = referenceDiagnostic is null ? [] : [referenceDiagnostic]
            };
        }

        if (!TryReadProfile(profilePath, out var profile, out var profileError))
        {
            return profileError!;
        }

        NormalizeProfile(profile!);
        var validation = ProfileComplianceValidator.Validate(candidateMap, profile!);
        var report = RehearsalComparisonBuilder.Build(candidateMap, referenceMap, validation);
        if (outputPath is not null)
        {
            File.WriteAllText(outputPath, ThesisJson.Serialize(report));
        }

        return new CliResult
        {
            Status = "success",
            Document = candidatePath,
            OutputPath = outputPath,
            RehearsalComparison = report,
            Diagnostics = report.Diagnostics
        };
    }

    public static CliResult ListOperations() => new()
    {
        Status = "success",
        OperationsCatalog = OperationCatalog.List()
    };

    public static CliResult CreateOperationSample(string[] args)
    {
        var op = RequiredOption(args, "--op");
        var sample = OperationCatalog.CreateSample(op);
        if (sample is null)
        {
            return Error("operation_unknown", $"Unknown operation: {op}");
        }

        return new CliResult
        {
            Status = "success",
            OperationSample = sample
        };
    }

    public static CliResult FinalizeAll(string[] args)
    {
        try
        {
            var parseError = FinalizeAllCommand.TryParse(args, out var options);
            if (parseError is not null)
            {
                return parseError;
            }

            return FinalizeAllCommand.Execute(options);
        }
        catch (ArgumentException ex)
        {
            return FinalizeAllCommand.Error(ex.Message, $"Missing value for {ex.Message}.");
        }
    }
}
