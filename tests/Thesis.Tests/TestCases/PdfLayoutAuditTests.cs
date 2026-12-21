using Thesis.Application;
using Thesis.Schema;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace Thesis.Tests;

public sealed class PdfLayoutAuditTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "thesis-pdf-audit-" + Guid.NewGuid().ToString("N"));
    public PdfLayoutAuditTests() => Directory.CreateDirectory(directory);
    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    private string FilePath(string name) => Path.Combine(directory, name);

    private LayoutFacts Audit((double X, double Y, string Text)[][] pages, LayoutManifest manifest)
    {
        using var writer = new PdfDocumentBuilder();
        var font = writer.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var lines in pages)
        {
            var page = writer.AddPage(595, 842);
            foreach (var line in lines) page.AddText(line.Text, 11, new PdfPoint(line.X, 842 - line.Y), font);
        }
        var path = FilePath(Guid.NewGuid().ToString("N") + ".pdf");
        File.WriteAllBytes(path, writer.Build());
        return PdfLayoutAudit.Analyze(path, manifest);
    }

    [Fact]
    public void AcceptsWpsNumberInDashPageFormat()
    {
        var result = Audit(
            [[(72, 90, "Chapter one"), (72, 130, "Authored body"), (285, 800, "- 1 -")]],
            new LayoutManifest { Headings = ["Chapter one"], PageFormats = new() { ["Chapter one"] = "numberInDash" } });
        Assert.Empty(result.Errors);
        Assert.Equal("1", result.TocPages["Chapter one"]);
    }

    [Fact]
    public void NormalPageWithEllipsisSentencesIsNotMisclassifiedAsToc()
    {
        var facts = Audit(
            [[(70, 100, "Chapter one"), (70, 150, "One... then two."), (70, 180, "More... text."), (290, 810, "1")]],
            new LayoutManifest { Headings = ["Chapter one"], PageFormats = new() { ["Chapter one"] = "decimal" } });
        Assert.Empty(facts.Errors);
        Assert.Equal("1", facts.TocPages["Chapter one"]);
    }

    [Fact]
    public void UsesRenderedFooterAndIgnoresBottomTableNumbers()
    {
        var facts = Audit(
            [[(70, 100, "Heading"), (70, 150, "Body"), (150, 730, "41"), (290, 810, "- 17 -")]],
            new LayoutManifest { Headings = ["Heading"] });
        Assert.Empty(facts.Errors);
        Assert.Equal("17", facts.TocPages["Heading"]);
    }

    [Fact]
    public void DecoratedFooterAndLowBodyLineAreSupported()
    {
        var facts = Audit(
            [[(70, 700, "Heading"), (70, 755, "Body follows the heading."), (290, 810, "- 17 -")]],
            new LayoutManifest { Headings = ["Heading"], PageFormats = new() { ["Heading"] = "decimal" } });
        Assert.Empty(facts.Errors);
        Assert.Equal("17", facts.TocPages["Heading"]);
    }

    [Fact]
    public void RejectsOrphansMissingLabelsAmbiguityAndOverflow()
    {
        Assert.Contains(Audit([[(70, 680, "Heading"), (290, 810, "1")]], new() { Headings = ["Heading"] }).Errors, e => e.Contains("no following body"));
        Assert.Contains(Audit([[(70, 100, "Heading"), (70, 150, "Body")]], new() { Headings = ["Heading"] }).Errors, e => e.Contains("label is missing"));
        Assert.Contains(Audit([[(70, 100, "Heading"), (290, 810, "1")], [(70, 100, "Heading"), (290, 810, "2")]], new() { Headings = ["Heading"] }).Errors, e => e.Contains("2 matches"));
        Assert.Contains(Audit([[(590, 100, "Overflow")]], new()).Errors, e => e.Contains("outside"));
    }

    [Fact]
    public void UsesSectionFormatsAndOfficeBookmarksForRepeatedHeadings()
    {
        var roman = Audit(
            [
                [(70, 100, "Abstract"), (70, 150, "Body"), (290, 810, "I")],
                [(70, 100, "Abstract"), (70, 150, "Table"), (290, 810, "1")]
            ],
            new LayoutManifest { Headings = ["Abstract"], PageFormats = new() { ["Abstract"] = "upperRoman" } });
        Assert.Empty(roman.Errors);
        Assert.Equal("I", roman.TocPages["Abstract"]);

        var host = Audit(
            [
                [(70, 100, "Summary"), (70, 150, "Body"), (290, 810, "1")],
                [(70, 100, "Summary"), (70, 150, "Body"), (290, 810, "2")]
            ],
            new LayoutManifest
            {
                HeadingEntries = [new() { Key = "a", Text = "Summary" }, new() { Key = "b", Text = "Summary" }],
                HostPages = new() { ["a"] = new() { PhysicalPage = 1 }, ["b"] = new() { PhysicalPage = 2 } }
            });
        Assert.Empty(host.Errors);
        Assert.Equal("1", host.TocPages["a"]);
        Assert.Equal("2", host.TocPages["b"]);
    }

    [Fact]
    public void RenderConfigurationAcceptsAndIgnoresLegacyPythonPath()
    {
        var fakeOffice = FilePath("soffice.exe");
        File.WriteAllText(fakeOffice, "stub");
        var configPath = FilePath("render.json");
        File.WriteAllText(configPath, ThesisJson.Serialize(new LayoutRenderConfig
        {
            Engine = "libreoffice",
            LibreOfficePath = fakeOffice,
            PythonPath = "nonexistent-legacy-python.exe",
            TimeoutSeconds = 60,
            MaxPasses = 3
        }));
        var loaded = RenderConfiguration.Load(configPath);
        Assert.Equal("libreoffice", loaded.Engine);
        Assert.Equal("nonexistent-legacy-python.exe", loaded.PythonPath);
    }
}
