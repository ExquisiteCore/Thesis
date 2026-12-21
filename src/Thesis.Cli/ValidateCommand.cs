using Thesis.Application;
using Thesis.OpenXml;
using Thesis.Schema;
using Thesis.Session;
using static Thesis.Cli.CliCommandSupport;
using static Thesis.Cli.CliInputReader;

namespace Thesis.Cli;

internal static class ValidateCommand
{
    public static CliResult Execute(string[] args)
    {
        var workspace = OptionalOption(args, "--workspace");
        var doc = OptionalOption(args, "--doc");
        if (workspace is not null && doc is not null)
        {
            return Error("validate_source_ambiguous", "Specify either --workspace or --doc, not both.");
        }

        if (doc is not null)
        {
            return ValidateDocument(args, Path.GetFullPath(doc), sessionResult: null);
        }

        workspace ??= RequiredOption(args, "--workspace");
        return ValidateWorkspace(args, workspace);
    }

    private static CliResult ValidateWorkspace(string[] args, string workspace)
    {
        var inspect = SessionLifecycle.Inspect(workspace);
        if (!string.Equals(inspect.Status, "success", StringComparison.OrdinalIgnoreCase))
        {
            return inspect;
        }

        var documentPath = inspect.Document
            ?? throw new CliException("working_doc_missing", "Workspace inspect did not return a working document.");
        return ValidateDocument(args, documentPath, inspect);
    }

    private static CliResult ValidateDocument(string[] args, string documentPath, CliResult? sessionResult)
    {
        var profilePath = OptionalOption(args, "--profile");
        var hostOption = OptionalOption(args, "--host");
        var progId = OptionalOption(args, "--prog-id");
        if (!OpenXmlDocumentInspector.TryInspect(documentPath, out var map, out var diagnostic) || map is null)
        {
            return new CliResult
            {
                Status = "error",
                Workspace = sessionResult?.Workspace,
                Document = documentPath,
                Diagnostics = diagnostic is null ? [] : [diagnostic]
            };
        }

        if (profilePath is null)
        {
            if (sessionResult?.Workspace is null)
            {
                return Error("profile_missing", "Validate --doc requires --profile.");
            }

            profilePath = SessionPaths.FromWorkspace(sessionResult.Workspace).ProfileJson;
        }

        if (!TryReadProfile(profilePath, out var profile, out var profileError))
        {
            return profileError!;
        }

        NormalizeProfile(profile!);
        var result = new CliResult
        {
            Status = "success",
            Workspace = sessionResult?.Workspace,
            Document = documentPath,
            Session = sessionResult?.Session,
            Snapshots = sessionResult?.Snapshots ?? [],
            Validation = ProfileComplianceValidator.Validate(map, profile!)
        };

        AddFinalizationDiagnostic(map, result.Diagnostics);

        if (hostOption is not null || progId is not null || HasFlag(args, "--host-layout"))
        {
            var hostOptions = FinalizeCommand.ParseHostOptions(args, action: "validate", defaultHost: hostOption ?? "wps");
            hostOptions.ProgId = progId;
            result.HostApplication = FinalizeCommand.RunHostValidation(documentPath, hostOptions, result.Diagnostics);
            if (result.HostApplication is null)
            {
                result.Status = "error";
            }
        }

        return result;
    }

    private static void AddFinalizationDiagnostic(DocumentMap map, List<Diagnostic> diagnostics)
    {
        var plan = FinalizationPlanBuilder.Build(map);
        if (!plan.Required)
        {
            return;
        }

        diagnostics.Add(new Diagnostic
        {
            Severity = "warning",
            Code = "finalization_required",
            Message = "Document still requires Word/WPS finalization for fields, TOC page numbers, or true pagination.",
            Path = map.Path
        });
    }
}
