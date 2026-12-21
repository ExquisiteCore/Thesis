using Thesis.OpenXml;
using Thesis.Schema;
using Thesis.Session;
using static Thesis.Cli.CliCommandSupport;
using static Thesis.Cli.CliInputReader;
using static Thesis.Cli.DocumentBuildCommands;
using static Thesis.Cli.ProfileCommands;

namespace Thesis.Cli;

public static class ThesisCli
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        CliResult result;
        var exitCode = 0;

        try
        {
            result = Dispatch(args);
            if (!string.Equals(result.Status, "success", StringComparison.OrdinalIgnoreCase))
            {
                exitCode = 1;
            }
        }
        catch (CliException ex)
        {
            result = Error(ex.Code, ex.Message);
            exitCode = 1;
        }
        catch (Exception ex)
        {
            result = Error("unhandled_error", ex.Message);
            exitCode = 1;
        }

        output.WriteLine(ThesisJson.Serialize(result));
        return exitCode;
    }

    private static CliResult Dispatch(string[] args) => args switch
    {
        [] or ["--help"] or ["-h"] or ["help"] => Help(GeneralUsage()),
        ["operations", "--help"] or ["operations", "-h"] or ["operations", "help"] => Help(OperationsUsage()),
        ["finalize-all", "--help"] or ["finalize-all", "-h"] or ["finalize-all", "help"] => Help(FinalizeAllUsage()),

        // Unified project & template composition pipeline
        ["project", .. var projectArgs] => ProjectCommand.Execute(projectArgs),
        ["apply-template" or "compose", .. var templateArgs] => DispatchCompose(args[0], templateArgs),
        ["template-plan", .. var planArgs] => TemplatePlanCommand.Execute(planArgs),
        ["delivery-review", .. var reviewArgs] => DeliveryReviewCommand.Execute(reviewArgs),
        ["doctor", .. var doctorArgs] => DoctorCommand.Execute(doctorArgs),
        ["document-convert", .. var convertArgs] => DocumentConvertCommand.Execute(convertArgs),
        ["internal-host-finalize", .. var workerArgs] => OfficeWorkerCommand.Execute(workerArgs),

        // Shared inspection & content extraction
        ["inspect", .. var inspectArgs] => InspectCommand.Execute(inspectArgs),
        ["content", "extract", .. var contentExtractArgs] => ContentExtractCommand.Execute(contentExtractArgs),

        // Legacy profile, micro-edit, session & reference workflows (retained for backward compatibility)
        ["finalize-all", .. var finalizeAllArgs] when finalizeAllArgs.Contains("--plan") =>
            ApplyTemplateCommand.Execute([.. finalizeAllArgs, "--require-ready", "true"]),
        ["finalize-all", .. var finalizeAllArgs] => LegacyWorkflowCommands.FinalizeAll(finalizeAllArgs),
        ["apply", .. var applyArgs] => LegacyWorkflowCommands.ApplyOneShot(applyArgs),
        ["validate", .. var validateArgs] => ValidateCommand.Execute(validateArgs),
        ["profile", "extract", .. var profileArgs] => ExtractProfile(profileArgs),
        ["profile", "explain", .. var explainArgs] => ExplainProfile(explainArgs),
        ["profile", "diff", .. var diffArgs] => DiffProfiles(diffArgs),
        ["rules", "merge", .. var rulesArgs] => LegacyWorkflowCommands.MergeRules(rulesArgs),
        ["rehearsal", "compare", .. var rehearsalArgs] => LegacyWorkflowCommands.CompareRehearsal(rehearsalArgs),
        ["assemble", .. var assembleArgs] => AssembleDocument(assembleArgs),
        ["generate", .. var generateArgs] => GenerateDocument(generateArgs),
        ["operations", "list"] => LegacyWorkflowCommands.ListOperations(),
        ["operations", "sample", .. var operationArgs] => LegacyWorkflowCommands.CreateOperationSample(operationArgs),
        ["finalize", "plan", .. var finalizePlanArgs] => FinalizeCommand.BuildPlan(finalizePlanArgs),
        ["finalize", "apply", .. var finalizeApplyArgs] => FinalizeCommand.Apply(finalizeApplyArgs),
        ["session", "init", .. var initArgs] => SessionInitializer.Initialize(
            RequiredOption(initArgs, "--doc"),
            RequiredOption(initArgs, "--profile"),
            RequiredOption(initArgs, "--workspace")),
        ["run", .. var runArgs] => DispatchSessionRun(runArgs),
        ["snapshot", .. var snapshotArgs] => SessionLifecycle.Snapshot(
            RequiredOption(snapshotArgs, "--workspace"),
            RequiredOption(snapshotArgs, "--name")),
        ["rollback", .. var rollbackArgs] => SessionLifecycle.Rollback(
            RequiredOption(rollbackArgs, "--workspace"),
            RequiredOption(rollbackArgs, "--snapshot")),
        ["export", .. var exportArgs] => SessionLifecycle.Export(
            RequiredOption(exportArgs, "--workspace"),
            RequiredOption(exportArgs, "--out")),
        _ => throw new CliException("unknown_command", "Unknown command.")
    };

    private static CliResult DispatchCompose(string command, string[] templateArgs)
    {
        if (command == "compose" && !templateArgs.Contains("--require-ready") && templateArgs is not (["--help"] or ["-h"]))
        {
            templateArgs = [.. templateArgs, "--require-ready", "true"];
        }

        return ApplyTemplateCommand.Execute(templateArgs);
    }

    private static CliResult DispatchSessionRun(string[] runArgs)
    {
        var workspace = RequiredOption(runArgs, "--workspace");
        var requestPath = RequiredOption(runArgs, "--request");
        if (!TryReadRequest(requestPath, out var request, out var requestError))
        {
            return requestError!;
        }

        request.Options ??= new RunOptions();
        request.Operations ??= [];
        return SessionLifecycle.Run(workspace, request, OpenXmlMicroEditor.Apply);
    }

    private static CliResult Help(string message) => new()
    {
        Status = "success",
        Diagnostics =
        [
            new Diagnostic
            {
                Severity = "info",
                Code = "help",
                Message = message
            }
        ]
    };

    private static string GeneralUsage() => string.Join(
        Environment.NewLine,
        "Thesis DOCX CLI usage:",
        "  # Preferred unified project & template pipeline",
        "  project (create|inspect|update|compose) --help    Shared desktop/Agent project workflow",
        "  compose (--doc <source.docx> | --content <content.json>) --template <template.docx> [--plan <plan.json>] --out <final.docx> [--render-config <render.json> --pdf <final.pdf>] [--require-ready true|false]",
        "  apply-template --doc <source.docx> --template <template.docx> --plan <plan.json> --out <output.docx> [--report <report.json>] [--render-config <render.json> --pdf <output.pdf>] [--workdir <directory>]",
        "  template-plan analyze --template <template.docx> --out <analysis.json>",
        "  template-plan draft --doc <source.docx> --template <template.docx> --out <draft.json>",
        "  template-plan bind|inspect --doc <source.docx> --template <template.docx> --plan <plan.json> --out <result.json>",
        "  delivery-review --doc <candidate.docx> --pdf <candidate.pdf> --report <candidate.json> --review <review.json> --out <final.docx> --out-pdf <final.pdf> --out-report <final.json>",
        "  doctor --render-config <render.json>",
        "  document-convert --doc <source.doc> --out <converted.docx> [--host wps|word|auto]",
        "  inspect --doc <docx>",
        "  content extract --doc <source.docx> --out <content.json> [--report <report.json>]",
        "  # Legacy profile, micro-edit & session workflows (compatibility)",
        "  session init --doc <source.docx> --profile <profile.json> --workspace <dir>",
        "  profile extract --doc <template.docx> --out <profile.json>",
        "  profile explain --profile <profile.json>",
        "  rules merge --profile <profile.json> --project <project-rules.json> --out <final-rules.json>",
        "  finalize-all --template <template.docx> [--front-matter-doc <docx>] --content <content.json> --project-rules <project-rules.json> --out <final.docx> --workdir <dir> [--reference <reference.docx>] [--skip-host-finalize]",
        "  rehearsal compare --candidate <docx> --reference <docx> --profile <profile.json> [--out <report.json>]",
        "  assemble --doc <template.docx> [--front-matter-doc <docx>] --content <content.json> --profile <final-rules.json> --out <thesis.docx>",
        "  generate --content <content.json> --rules <final-rules.json> --out <thesis.docx>",
        "  run --workspace <dir> --request <request.json>",
        "  apply --doc <source.docx> --profile <profile.json> --request <request.json> --out <output.docx>",
        "  validate --doc <docx> --profile <profile.json>",
        "  validate --workspace <dir> [--host-layout]",
        "  finalize plan --doc <docx>",
        "  finalize apply --doc <docx> --out <output.docx>",
        "  finalize apply --doc <docx> --in-place",
        "  finalize apply --workspace <dir>",
        "  operations list",
        "  operations sample --op <operation>");

    private static string FinalizeAllUsage() => string.Join(
        Environment.NewLine,
        "Finalize-all usage:",
        "  finalize-all --template <template.docx> [--front-matter-doc <docx>] --content <content.json> --project-rules <project-rules.json> --out <final.docx> --workdir <dir> [--reference <reference.docx>] [--skip-host-finalize] [--host wps|word|auto] [--prog-id <com.prog.id>]",
        "  Repeat --front-matter-doc to insert task books, proposal reports, or other front-matter DOCX files before the thesis body.",
        "Artifacts written to --workdir:",
        "  profile.json, final-rules.json, assembled.docx, candidate.docx, validate-before-finalize.json, host-finalization.json, validate-after-finalize.json, rehearsal-report.json, final-audit.json, repair-plan.json, manual-checklist.md",
        "Readiness:",
        "  final-audit.ready=true only when validation passes, WPS/Word finalization is current, and reference rehearsal approves the candidate.",
        "  --out is written only when final-audit.ready=true; otherwise inspect workdir candidate.docx and audit artifacts.");

    private static string OperationsUsage() => string.Join(
        Environment.NewLine,
        "Operation catalog usage:",
        "  operations list",
        "  operations sample --op <operation>",
        "Targets commonly use:",
        "  { \"type\": \"paragraphIndex\", \"index\": 0 }",
        "  { \"type\": \"paragraphText\", \"text\": \"摘要\", \"match\": \"exact|contains|regex\" }",
        "  { \"type\": \"tableIndex\", \"index\": 0 }",
        "  { \"type\": \"tableCell\", \"tableIndex\": 0, \"rowIndex\": 0, \"cellIndex\": 0 }",
        "  { \"type\": \"sectionRange\", \"start\": <target>, \"end\": <target>, \"includeStart\": false }");
}

internal sealed class CliException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
