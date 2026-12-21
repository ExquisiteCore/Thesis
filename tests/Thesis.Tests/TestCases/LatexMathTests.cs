using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using Thesis.Core;
using Thesis.OpenXml;
using Thesis.Schema;
using Xunit;

namespace Thesis.Tests;

public sealed class LatexMathTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "thesis-math-" + Guid.NewGuid().ToString("N"));
    public LatexMathTests() => Directory.CreateDirectory(directory);
    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

    private string GenerateDocxWithEquations(params string[] equations)
    {
        var output = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".docx");
        var blocks = equations.Select(eq => new ThesisContentBlock
        {
            Type = "equation",
            Latex = eq,
            DisplayEquation = true
        }).ToList();
        var content = new ThesisContent
        {
            Title = "公式验证",
            Chapters = [new ThesisChapterContent { Title = "公式章", Blocks = blocks }]
        };
        ThesisDocumentGenerator.Generate(content, new TemplateProfile(), output);
        return output;
    }

    [Fact]
    public void ParsesDelimitersNaryAccentsBarsStylesAndMatrices()
    {
        var nary = Assert.IsType<MathNary>(LatexMath.Parse(@"\sum_{i=1}^{n} x_i"));
        Assert.Equal("∑", nary.Operator);
        Assert.True(nary.LimitsUnderOver);
        Assert.NotNull(nary.Subscript);
        Assert.NotNull(nary.Superscript);

        var integral = Assert.IsType<MathNary>(LatexMath.Parse(@"\int_{0}^{\infty} e^{-x}"));
        Assert.Equal("∫", integral.Operator);
        Assert.False(integral.LimitsUnderOver);

        var delimited = Assert.IsType<MathDelimiter>(LatexMath.Parse(@"\left( \frac{a}{b} \right)"));
        Assert.Equal("(", delimited.Open);
        Assert.Equal(")", delimited.Close);
        Assert.IsType<MathFraction>(delimited.Content);

        var accent = Assert.IsType<MathAccent>(LatexMath.Parse(@"\hat{x}"));
        Assert.Equal("\u0302", accent.Accent);

        var bar = Assert.IsType<MathBar>(LatexMath.Parse(@"\overline{AB}"));
        Assert.True(bar.Top);

        var pmatrix = Assert.IsType<MathDelimiter>(LatexMath.Parse(@"\begin{pmatrix} 1 & 2 \\ 3 & 4 \end{pmatrix}"));
        Assert.Equal("(", pmatrix.Open);
        Assert.Equal(")", pmatrix.Close);
        var matrix = Assert.IsType<MathMatrix>(pmatrix.Content);
        Assert.Equal(2, matrix.Rows.Count);
        Assert.Equal(2, matrix.Rows[0].Count);

        var cases = Assert.IsType<MathDelimiter>(LatexMath.Parse(@"\begin{cases} x, & x \ge 0 \\ -x, & x < 0 \end{cases}"));
        Assert.Equal("{", cases.Open);
        Assert.Equal("", cases.Close);
        Assert.IsType<MathMatrix>(cases.Content);

        var aligned = Assert.IsType<MathEquationArray>(LatexMath.Parse(@"\begin{aligned} a &= b + c \\ d &= e \end{aligned}"));
        Assert.Equal(2, aligned.Lines.Count);

        var binom = Assert.IsType<MathDelimiter>(LatexMath.Parse(@"\binom{n}{k}"));
        var noBarFrac = Assert.IsType<MathFraction>(binom.Content);
        Assert.True(noBarFrac.NoBar);

        var styled = Assert.IsType<MathStyled>(LatexMath.Parse(@"\mathbb{R}"));
        Assert.Equal("double-struck", styled.Style);
    }

    [Fact]
    public void GeneratedOmmlElementsPassOpenXmlSchemaValidation()
    {
        var equations = new[]
        {
            @"\sum_{i=1}^{n} \frac{x_i^2}{n} = \overline{x^2}",
            @"\int_{0}^{\infty} \left( \frac{1}{1 + x^2} \right) dx = \frac{\pi}{2}",
            @"\mathbf{A} = \begin{bmatrix} a_{11} & a_{12} \\ a_{21} & a_{22} \end{bmatrix}, \hat{\theta} \in \mathbb{R}^{n}",
            @"f(x) = \begin{cases} x^2, & x \ge 0 \\ -x, & x < 0 \end{cases}",
            @"\begin{aligned} y &= \vec{w}^T \vec{x} + b \\ \mathcal{L} &= \binom{n}{k} p^k (1-p)^{n-k} \end{aligned}",
            @"\underline{z} = \sqrt[3]{\tilde{\alpha} + \dot{\beta}}"
        };

        var docx = GenerateDocxWithEquations(equations);
        using var document = WordprocessingDocument.Open(docx, false);
        var validator = new OpenXmlValidator(FileFormatVersions.Office2013);
        var errors = validator.Validate(document).ToList();
        Assert.Empty(errors);

        var xml = document.MainDocumentPart!.Document!.OuterXml;
        Assert.Contains(":nary", xml);
        Assert.Contains(":d>", xml);
        Assert.Contains(":acc", xml);
        Assert.Contains(":bar", xml);
        Assert.Contains(":m>", xml);
        Assert.Contains(":eqArr", xml);
        Assert.Contains("noBar", xml);
        Assert.Contains("double-struck", xml);
    }

    [Fact]
    public void RejectsMalformedDelimitersAndEnvironmentsSafely()
    {
        Assert.Throws<InvalidDataException>(() => LatexMath.Parse(@"\left( x + 1"));
        Assert.Throws<InvalidDataException>(() => LatexMath.Parse(@"x + 1 \right)"));
        Assert.Throws<InvalidDataException>(() => LatexMath.Parse(@"\begin{pmatrix} 1 & 2 \end{bmatrix}"));
        Assert.Throws<InvalidDataException>(() => LatexMath.Parse(@"\begin{unknownenv} x \end{unknownenv}"));
        Assert.Throws<InvalidDataException>(() => LatexMath.Parse(new string('x', 16001)));
    }
}
