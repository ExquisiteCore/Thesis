using Thesis.OpenXml;

namespace Thesis.Tests;

public sealed class CliOneShotCommandTests
{
    [Fact(DisplayName = "CLI apply runs request and exports DOCX without manual session")]
    public void CliApplyRunsRequestAndExportsDocxWithoutManualSession()
    {
        using var temp = new TempDirectory();
        var docx = Path.Combine(temp.Path, "source.docx");
        var profile = Path.Combine(temp.Path, "profile.json");
        var request = Path.Combine(temp.Path, "request.json");
        var output = Path.Combine(temp.Path, "out.docx");
        WriteFixtureDocx(docx);
        File.WriteAllText(profile, "{}");
        File.WriteAllText(
            request,
            """
            {
              "requestId": "one-shot",
              "operations": [
                {
                  "id": "replace-abstract",
                  "op": "replaceParagraphText",
                  "target": { "type": "paragraphText", "text": "中文摘要", "match": "exact" },
                  "text": "新的中文摘要"
                }
              ]
            }
            """);

        var (exitCode, result) = RunCli(["apply", "--doc", docx, "--profile", profile, "--request", request, "--out", output]);

        AssertEqual(0, exitCode);
        AssertEqual("success", result.Status);
        AssertEqual("one-shot", result.RequestId);
        AssertEqual(Path.GetFullPath(docx), result.Document);
        AssertEqual(Path.GetFullPath(output), result.OutputPath);
        AssertEqual(true, File.Exists(output));
        AssertEqual("applied", result.Operations[0].Status);
        AssertEqual("中文摘要", OpenXmlDocumentInspector.Inspect(docx).Paragraphs[0].Text);
        AssertEqual("新的中文摘要", OpenXmlDocumentInspector.Inspect(output).Paragraphs[0].Text);
    }

    [Fact(DisplayName = "CLI apply validates options and does not overwrite source")]
    public void CliApplyValidatesOptionsAndDoesNotOverwriteSource()
    {
        using var temp = new TempDirectory();
        var docx = Path.Combine(temp.Path, "source.docx");
        var profile = Path.Combine(temp.Path, "profile.json");
        var request = Path.Combine(temp.Path, "request.json");
        WriteFixtureDocx(docx);
        File.WriteAllText(profile, "{}");
        File.WriteAllText(request, """{"operations":[]}""");

        var missing = RunCli(["apply", "--doc", docx, "--profile", profile, "--request", request]);
        AssertEqual(1, missing.ExitCode);
        AssertEqual("missing_option", missing.Result.Diagnostics[0].Code);

        var overwrite = RunCli(["apply", "--doc", docx, "--profile", profile, "--request", request, "--out", docx]);
        AssertEqual(1, overwrite.ExitCode);
        AssertEqual("apply_output_refused", overwrite.Result.Diagnostics[0].Code);
        AssertEqual("中文摘要", OpenXmlDocumentInspector.Inspect(docx).Paragraphs[0].Text);
    }

    [Fact(DisplayName = "CLI validate supports direct doc and profile")]
    public void CliValidateSupportsDirectDocAndProfile()
    {
        using var temp = new TempDirectory();
        var docx = Path.Combine(temp.Path, "source.docx");
        var profilePath = Path.Combine(temp.Path, "profile.json");
        WriteFormattedFixtureDocx(docx);
        var profile = TemplateProfileBuilder.Build(OpenXmlDocumentInspector.Inspect(docx), "doc");
        File.WriteAllText(profilePath, ThesisJson.Serialize(profile));

        var (exitCode, result) = RunCli(["validate", "--doc", docx, "--profile", profilePath]);

        AssertEqual(0, exitCode);
        AssertEqual("success", result.Status);
        AssertEqual(Path.GetFullPath(docx), result.Document);
        AssertEqual(true, result.Validation is not null);
        AssertEqual(true, result.Validation!.CheckedParagraphs > 0);
        AssertEqual(true, result.Validation.CheckedTables > 0);
    }

    [Fact(DisplayName = "CLI direct commands reject invalid profile shape")]
    public void CliDirectCommandsRejectInvalidProfileShape()
    {
        using var temp = new TempDirectory();
        var docx = Path.Combine(temp.Path, "source.docx");
        var profilePath = Path.Combine(temp.Path, "profile.json");
        var request = Path.Combine(temp.Path, "request.json");
        var output = Path.Combine(temp.Path, "out.docx");
        WriteFixtureDocx(docx);
        File.WriteAllText(
            profilePath,
            """
            {
              "schemaVersion": "1.0",
              "profileKind": "templateProfile",
              "rolePolicies": [
                {
                  "role": "heading1",
                  "match": null
                }
              ]
            }
            """);
        File.WriteAllText(request, """{"operations":[]}""");

        var validate = RunCli(["validate", "--doc", docx, "--profile", profilePath]);
        AssertEqual(1, validate.ExitCode);
        AssertEqual("error", validate.Result.Status);
        AssertEqual("profile_invalid", validate.Result.Diagnostics[0].Code);

        var apply = RunCli(["apply", "--doc", docx, "--profile", profilePath, "--request", request, "--out", output]);
        AssertEqual(1, apply.ExitCode);
        AssertEqual("error", apply.Result.Status);
        AssertEqual("profile_invalid", apply.Result.Diagnostics[0].Code);
    }

    [Fact(DisplayName = "CLI profile extract returns explanation summary")]
    public void CliProfileExtractReturnsExplanationSummary()
    {
        using var temp = new TempDirectory();
        var docx = Path.Combine(temp.Path, "source.docx");
        var outputPath = Path.Combine(temp.Path, "profile.json");
        WriteFixtureDocx(docx);

        var (exitCode, result) = RunCli(["profile", "extract", "--doc", docx, "--out", outputPath]);

        AssertEqual(0, exitCode);
        AssertEqual("success", result.Status);
        AssertEqual(Path.GetFullPath(outputPath), result.ProfileExplanation!.ProfilePath);
        AssertEqual(true, result.ProfileExplanation.RoleSummaries.Any(role => role.Role == "abstract.zh"));
        AssertEqual(true, result.ProfileExplanation.SourceEvidence.ParagraphCount > 0);
    }
}
