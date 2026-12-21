using Thesis.OpenXml;
using Thesis.Schema;
using Thesis.Session;
using static Thesis.Cli.CliCommandSupport;

namespace Thesis.Cli;

internal static class InspectCommand
{
    public static CliResult Execute(string[] args)
    {
        var workspace = OptionalOption(args, "--workspace");
        var doc = OptionalOption(args, "--doc");
        if (workspace is not null && doc is not null)
        {
            return Error("inspect_source_ambiguous", "Specify either --workspace or --doc, not both.");
        }

        if (doc is not null)
        {
            var fullDocPath = Path.GetFullPath(doc);
            if (!OpenXmlDocumentInspector.TryInspect(fullDocPath, out var documentMap, out var diagnostic) || documentMap is null)
            {
                return new CliResult
                {
                    Status = "error",
                    Document = fullDocPath,
                    Diagnostics = diagnostic is null ? [] : [diagnostic]
                };
            }

            return new CliResult
            {
                Status = "success",
                Document = fullDocPath,
                DocumentMap = documentMap
            };
        }

        workspace ??= RequiredOption(args, "--workspace");
        var result = SessionLifecycle.Inspect(workspace);
        if (string.Equals(result.Status, "success", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(result.Document))
        {
            if (OpenXmlDocumentInspector.TryInspect(result.Document, out var documentMap, out var diagnostic))
            {
                result.DocumentMap = documentMap;
            }
            else if (diagnostic is not null)
            {
                result.Diagnostics.Add(diagnostic);
            }
        }

        return result;
    }
}
