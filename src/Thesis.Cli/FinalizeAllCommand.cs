using Thesis.Application;
using Thesis.Schema;

namespace Thesis.Cli;

internal static class FinalizeAllCommand
{
    public static CliResult? TryParse(string[] args, out FinalizeAllOptions options)
    {
        options = new FinalizeAllOptions();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string Next(string code)
            {
                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException(code);
                }

                return args[++i];
            }

            switch (arg)
            {
                case "--template":
                    options.TemplatePath = Next("finalize_all_template_missing");
                    break;
                case "--content":
                    options.ContentPath = Next("finalize_all_content_missing");
                    break;
                case "--project-rules":
                    options.ProjectRulesPath = Next("finalize_all_project_rules_missing");
                    break;
                case "--reference":
                    options.ReferencePath = Next("finalize_all_reference_missing");
                    break;
                case "--out":
                    options.OutputPath = Next("finalize_all_output_missing");
                    break;
                case "--workdir":
                    options.Workdir = Next("finalize_all_workdir_missing");
                    break;
                case "--front-matter-doc":
                    options.FrontMatterDocPaths.Add(Next("finalize_all_front_matter_doc_missing"));
                    break;
                case "--skip-host-finalize":
                    options.SkipHostFinalize = true;
                    break;
                case "--host":
                    options.RequestedHost = Next("finalize_all_host_missing");
                    break;
                case "--prog-id":
                    options.ProgId = Next("finalize_all_prog_id_missing");
                    break;
                default:
                    return Error("finalize_all_unknown_option", $"Unknown finalize-all option: {arg}");
            }
        }

        return LegacyFinalizeAllService.Validate(options);
    }

    public static CliResult Execute(FinalizeAllOptions options) => LegacyFinalizeAllService.Execute(options);

    public static CliResult Error(string code, string message) => LegacyFinalizeAllService.Error(code, message);
}