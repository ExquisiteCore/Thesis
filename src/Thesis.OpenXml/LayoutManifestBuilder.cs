using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Thesis.Schema;

namespace Thesis.OpenXml;

public static class LayoutManifestBuilder
{
    public static LayoutManifest Build(string path, IReadOnlyList<string> headings, HostApplicationReport? host = null)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        var pending = new List<string>();
        var formats = new Dictionary<string, string>();
        var entries = new List<LayoutHeadingEntry>();
        foreach (var block in doc.MainDocumentPart!.Document!.Body!.ChildElements)
        {
            if (block is Paragraph p)
            {
                var bookmark = p.Descendants<BookmarkStart>().FirstOrDefault(b => b.Name?.Value?.StartsWith("thesis_target_", StringComparison.Ordinal) == true)
                    ?? p.Descendants<BookmarkStart>().FirstOrDefault(b => b.Name?.Value?.StartsWith("thesis_heading_", StringComparison.Ordinal) == true);
                if (bookmark?.Name?.Value is string key)
                {
                    key = key.Replace("thesis_target_", "thesis_heading_", StringComparison.Ordinal);
                    pending.Add(key);
                    entries.Add(new LayoutHeadingEntry { Key = key, Text = string.Concat(p.Descendants<Text>().Select(t => t.Text)) });
                }
            }
            var section = block as SectionProperties ?? block.Descendants<SectionProperties>().LastOrDefault();
            if (section is null) continue;
            var format = section.GetFirstChild<PageNumberType>()?.Format?.InnerText ?? "decimal";
            foreach (var heading in pending) formats[heading] = format;
            pending.Clear();
        }
        return new LayoutManifest
        {
            Headings = [.. headings],
            HeadingEntries = entries,
            PageFormats = formats,
            HostPages = host?.BookmarkPages is null ? null : new Dictionary<string, HostBookmarkPage>(host.BookmarkPages)
        };
    }
}
