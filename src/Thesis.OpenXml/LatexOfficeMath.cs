using System.Xml.Linq;
using DocumentFormat.OpenXml.Math;
using Thesis.Core;

namespace Thesis.OpenXml;

internal static class LatexOfficeMath
{
    private static readonly XNamespace M = "http://schemas.openxmlformats.org/officeDocument/2006/math";

    public static OfficeMath Create(string source) =>
        new(new XElement(M + "oMath", Write(LatexMath.Parse(source), style: null)).ToString(SaveOptions.DisableFormatting));

    private static IEnumerable<XElement> Write(MathNode node, string? style)
    {
        XElement Element(string name, MathNode value, string? inheritedStyle = null) =>
            new(M + name, Write(value, inheritedStyle));

        switch (node)
        {
            case MathText text:
                if (text.Value.Length == 0) yield break;
                yield return CreateRun(text.Value, style);
                break;

            case MathSequence sequence:
                foreach (var child in sequence.Children)
                {
                    foreach (var element in Write(child, style)) yield return element;
                }
                break;

            case MathStyled styled:
                foreach (var element in Write(styled.Content, styled.Style)) yield return element;
                break;

            case MathFraction fraction:
                var fPr = fraction.NoBar
                    ? new XElement(M + "fPr", new XElement(M + "type", new XAttribute(M + "val", "noBar")))
                    : null;
                yield return new XElement(M + "f", fPr, Element("num", fraction.Numerator, style), Element("den", fraction.Denominator, style));
                break;

            case MathRadical radical:
                yield return new XElement(M + "rad",
                    new XElement(M + "radPr", new XElement(M + "degHide", new XAttribute(M + "val", radical.Degree is null ? "1" : "0"))),
                    radical.Degree is null ? new XElement(M + "deg") : Element("deg", radical.Degree, style),
                    Element("e", radical.Value, style));
                break;

            case MathScript script when script.Superscript is not null && script.Subscript is not null:
                yield return new XElement(M + "sSubSup",
                    Element("e", script.Value, style),
                    Element("sub", script.Subscript, style),
                    Element("sup", script.Superscript, style));
                break;

            case MathScript script:
                yield return new XElement(M + (script.Superscript is null ? "sSub" : "sSup"),
                    Element("e", script.Value, style),
                    Element(script.Superscript is null ? "sub" : "sup", script.Superscript ?? script.Subscript!, style));
                break;

            case MathDelimiter delimiter:
                yield return new XElement(M + "d",
                    new XElement(M + "dPr",
                        new XElement(M + "begChr", new XAttribute(M + "val", delimiter.Open)),
                        new XElement(M + "endChr", new XAttribute(M + "val", delimiter.Close))),
                    Element("e", delimiter.Content, style));
                break;

            case MathNary nary:
                var naryPr = new XElement(M + "naryPr",
                    new XElement(M + "chr", new XAttribute(M + "val", nary.Operator)),
                    new XElement(M + "limLoc", new XAttribute(M + "val", nary.LimitsUnderOver ? "undOvr" : "subSup")),
                    new XElement(M + "grow", new XAttribute(M + "val", "1")),
                    new XElement(M + "subHide", new XAttribute(M + "val", nary.Subscript is null ? "1" : "0")),
                    new XElement(M + "supHide", new XAttribute(M + "val", nary.Superscript is null ? "1" : "0")));
                yield return new XElement(M + "nary",
                    naryPr,
                    nary.Subscript is null ? new XElement(M + "sub") : Element("sub", nary.Subscript, style),
                    nary.Superscript is null ? new XElement(M + "sup") : Element("sup", nary.Superscript, style),
                    Element("e", nary.Body, style));
                break;

            case MathAccent accent:
                yield return new XElement(M + "acc",
                    new XElement(M + "accPr", new XElement(M + "chr", new XAttribute(M + "val", accent.Accent))),
                    Element("e", accent.Content, style));
                break;

            case MathBar bar:
                yield return new XElement(M + "bar",
                    new XElement(M + "barPr", new XElement(M + "pos", new XAttribute(M + "val", bar.Top ? "top" : "bot"))),
                    Element("e", bar.Content, style));
                break;

            case MathMatrix matrix:
                var columns = Math.Max(1, matrix.Rows.Max(r => r.Count));
                var rows = matrix.Rows.Select(row =>
                {
                    var cells = new List<XElement>(columns);
                    for (var c = 0; c < columns; c++)
                    {
                        cells.Add(c < row.Count ? Element("e", row[c], style) : new XElement(M + "e"));
                    }
                    return new XElement(M + "mr", cells);
                });
                yield return new XElement(M + "m", rows);
                break;

            case MathEquationArray array:
                yield return new XElement(M + "eqArr", array.Lines.Select(line => Element("e", line, style)));
                break;
        }
    }

    private static XElement CreateRun(string value, string? style)
    {
        var rPr = style switch
        {
            "normal" => new XElement(M + "rPr", new XElement(M + "nor")),
            "bold" => new XElement(M + "rPr", new XElement(M + "sty", new XAttribute(M + "val", "b"))),
            "italic" => new XElement(M + "rPr", new XElement(M + "sty", new XAttribute(M + "val", "i"))),
            "double-struck" => new XElement(M + "rPr",
                new XElement(M + "scr", new XAttribute(M + "val", "double-struck")),
                new XElement(M + "sty", new XAttribute(M + "val", "p"))),
            "script" => new XElement(M + "rPr", new XElement(M + "scr", new XAttribute(M + "val", "script"))),
            _ => null
        };
        return new XElement(M + "r", rPr, new XElement(M + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), value));
    }
}
