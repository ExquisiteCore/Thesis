using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Thesis.Core;
using Thesis.Schema;
using UglyToad.PdfPig;

namespace Thesis.Application.Ai;

/// <summary>
/// Local project literature store & bilingual RAG index powered by built-in PdfPig (PDF / BibTeX / TXT / Markdown).
/// Stores files under &lt;projectDir&gt;/literature/ and searchable chunks under .thesis/&lt;projectId&gt;/literature/index.json.
/// </summary>
public static partial class LiteratureLibraryStore
{
    private const int ChunkSize = 900;
    private const int ChunkOverlap = 140;
    private const int MaxChunksPerDocument = 400;

    [GeneratedRegex(@"\b(19\d{2}|20\d{2})\b")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"@\w+\s*\{\s*([^,\s]+)\s*,([\s\S]*?)\n\}", RegexOptions.Multiline)]
    private static partial Regex BibEntryRegex();

    [GeneratedRegex(@"(\w+)\s*=\s*(?:\{([^{}]*(?:\{[^{}]*\}[^{}]*)*)\}|""([^""]*)""|(\d+))", RegexOptions.IgnoreCase)]
    private static partial Regex BibFieldRegex();

    [GeneratedRegex(@"[a-zA-Z0-9][a-zA-Z0-9\-_]{1,}")]
    private static partial Regex LatinTokenRegex();

    [GeneratedRegex(@"[\u4e00-\u9fff]+")]
    private static partial Regex CjkSpanRegex();

    public static string IndexPathFor(OpenThesisProject project) =>
        Path.Combine(Path.GetDirectoryName(project.Path)!, ".thesis", project.Document.Id, "literature", "index.json");

    public static string FilesDirectoryFor(OpenThesisProject project) =>
        Path.Combine(Path.GetDirectoryName(project.Path)!, "literature");

    public static LiteratureLibraryIndex Load(OpenThesisProject project)
    {
        var path = IndexPathFor(project);
        if (!File.Exists(path)) return new LiteratureLibraryIndex();
        try
        {
            return ThesisJson.Deserialize<LiteratureLibraryIndex>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            return new LiteratureLibraryIndex();
        }
    }

    public static void Save(OpenThesisProject project, LiteratureLibraryIndex index)
    {
        var path = IndexPathFor(project);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        index.UpdatedAt = DateTimeOffset.UtcNow;
        using var lease = OutputPathLease.Acquire([path]);
        using var transaction = new FileOutputTransaction();
        File.WriteAllText(transaction.Stage(path), ThesisJson.Serialize(index));
        transaction.Commit();
    }

    public static IReadOnlyList<LiteratureDocument> Import(OpenThesisProject project, string sourcePath)
    {
        ArgumentNullException.ThrowIfNull(project);
        var fullSource = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullSource)) throw new FileNotFoundException("未找到指定的文献文件。", fullSource);

        var extension = Path.GetExtension(fullSource).ToLowerInvariant();
        if (extension is not (".pdf" or ".bib" or ".txt" or ".md" or ".markdown"))
            throw new InvalidDataException("目前支持导入 PDF、BibTeX（.bib）、TXT 或 Markdown（.md）文献资料。");

        var bytes = File.ReadAllBytes(fullSource);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var index = Load(project);

        var existing = index.Documents.Where(d => string.Equals(d.Sha256, sha, StringComparison.OrdinalIgnoreCase)).ToList();
        if (existing.Count > 0) return existing;

        var litDir = FilesDirectoryFor(project);
        Directory.CreateDirectory(litDir);
        var safeFileName = SanitizeFileName(Path.GetFileName(fullSource));
        var destPath = Path.Combine(litDir, $"{sha[..8]}-{safeFileName}");
        if (!File.Exists(destPath)) File.WriteAllBytes(destPath, bytes);
        var relativePath = Path.GetRelativePath(Path.GetDirectoryName(project.Path)!, destPath);

        var imported = extension switch
        {
            ".pdf" => [ParsePdfDocument(fullSource, relativePath, sha)],
            ".bib" => ParseBibDocuments(Encoding.UTF8.GetString(bytes), Path.GetFileName(fullSource), relativePath, sha),
            _ => [ParseTextDocument(Encoding.UTF8.GetString(bytes), Path.GetFileName(fullSource), extension.TrimStart('.'), relativePath, sha)]
        };

        foreach (var doc in imported)
        {
            if (string.IsNullOrWhiteSpace(doc.CitationGb7714))
                doc.CitationGb7714 = BuildGb7714Citation(doc);
            index.Documents.Add(doc);
        }

        Save(project, index);
        return imported;
    }

    public static bool UpdateMetadata(OpenThesisProject project, string documentId, string title, string authors, string year, string venue, string? citationOverride = null)
    {
        var index = Load(project);
        var doc = index.Documents.FirstOrDefault(d => d.Id == documentId);
        if (doc is null) return false;
        doc.Title = title.Trim();
        doc.Authors = authors.Trim();
        doc.Year = year.Trim();
        doc.Venue = venue.Trim();
        doc.CitationGb7714 = string.IsNullOrWhiteSpace(citationOverride) ? BuildGb7714Citation(doc) : citationOverride.Trim();
        Save(project, index);
        return true;
    }

    public static bool Remove(OpenThesisProject project, string documentId)
    {
        var index = Load(project);
        var removed = index.Documents.RemoveAll(d => d.Id == documentId);
        if (removed == 0) return false;
        Save(project, index);
        return true;
    }

    public static LiteratureDocument AddOrUpdateFromCnki(
        OpenThesisProject project,
        string title,
        string authors,
        string year,
        string venue,
        string citationGb7714,
        string? abstractText = null,
        string? sourceUrl = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        var cleanTitle = title.Trim();
        var key = $"{cleanTitle}|{authors.Trim()}|{year.Trim()}";
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var index = Load(project);
        var existing = index.Documents.FirstOrDefault(d => string.Equals(d.Sha256, sha, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(citationGb7714)) existing.CitationGb7714 = citationGb7714.Trim();
            if (!string.IsNullOrWhiteSpace(abstractText) && !existing.Chunks.Any(c => c.Text.Contains(abstractText.Trim(), StringComparison.Ordinal)))
            {
                existing.Chunks.Add(new LiteraturePageChunk { Page = 1, ChunkIndex = existing.Chunks.Count, Text = NormalizeWhitespace(abstractText) });
            }
            Save(project, index);
            return existing;
        }

        var doc = new LiteratureDocument
        {
            FileName = "cnki:" + (cleanTitle.Length <= 40 ? cleanTitle : cleanTitle[..40]),
            RelativePath = sourceUrl ?? "",
            Sha256 = sha,
            Format = "cnki",
            Title = cleanTitle,
            Authors = authors.Trim(),
            Year = year.Trim(),
            Venue = venue.Trim(),
            PageCount = 1
        };
        doc.CitationGb7714 = string.IsNullOrWhiteSpace(citationGb7714) ? BuildGb7714Citation(doc) : citationGb7714.Trim();
        var body = string.Join("\n", new[] { doc.Title, doc.Authors, doc.Venue, doc.Year, abstractText, doc.CitationGb7714 }.Where(s => !string.IsNullOrWhiteSpace(s)));
        doc.Chunks.Add(new LiteraturePageChunk { Page = 1, ChunkIndex = 0, Text = NormalizeWhitespace(body) });
        index.Documents.Add(doc);
        Save(project, index);
        return doc;
    }

    public static IReadOnlyList<LiteratureSearchHit> Search(OpenThesisProject project, string query, string? documentId = null, int maxResults = 6)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var index = Load(project);
        if (index.Documents.Count == 0) return [];

        var trimmedQuery = query.Trim();
        var terms = ExtractQueryTerms(trimmedQuery);
        if (terms.Count == 0) return [];

        var candidates = index.Documents.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(documentId))
            candidates = candidates.Where(d => string.Equals(d.Id, documentId, StringComparison.OrdinalIgnoreCase));

        var hits = new List<LiteratureSearchHit>();
        foreach (var doc in candidates)
        {
            var titleBoost = ScoreText(doc.Title + " " + doc.Authors + " " + doc.Venue, trimmedQuery, terms) * 1.5;
            foreach (var chunk in doc.Chunks)
            {
                var bodyScore = ScoreText(chunk.Text, trimmedQuery, terms);
                var total = bodyScore + (titleBoost * 0.25);
                if (total <= 0) continue;

                hits.Add(new LiteratureSearchHit(
                    doc.Id,
                    doc.Title,
                    doc.CitationGb7714,
                    chunk.Page,
                    Math.Round(total, 2),
                    BuildExcerpt(chunk.Text, trimmedQuery, terms)));
            }
        }

        return hits
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.Page)
            .Take(Math.Clamp(maxResults, 1, 20))
            .ToList();
    }

    public static string BuildGb7714Citation(LiteratureDocument doc)
    {
        var authors = string.IsNullOrWhiteSpace(doc.Authors) ? "佚名" : doc.Authors.Trim().TrimEnd('.');
        var title = string.IsNullOrWhiteSpace(doc.Title) ? Path.GetFileNameWithoutExtension(doc.FileName) : doc.Title.Trim().TrimEnd('.');
        var marker = doc.Format == "pdf" || !string.IsNullOrWhiteSpace(doc.Venue) ? "[J]" : "[EB/OL]";
        var venuePart = string.IsNullOrWhiteSpace(doc.Venue) ? "" : $". {doc.Venue.Trim().TrimEnd('.')}";
        var yearPart = string.IsNullOrWhiteSpace(doc.Year) ? "" : $", {doc.Year.Trim()}";
        return $"{authors}. {title}{marker}{venuePart}{yearPart}.";
    }

    private static LiteratureDocument ParsePdfDocument(string fullPath, string relativePath, string sha)
    {
        using var pdf = PdfDocument.Open(fullPath);
        var info = pdf.Information;
        var doc = new LiteratureDocument
        {
            FileName = Path.GetFileName(fullPath),
            RelativePath = relativePath,
            Sha256 = sha,
            Format = "pdf",
            Title = info.Title?.Trim() ?? "",
            Authors = info.Author?.Trim() ?? "",
            Year = ExtractYear(info.CreationDate) ?? ExtractYear(Path.GetFileName(fullPath)) ?? "",
            PageCount = pdf.NumberOfPages
        };

        var totalChunks = 0;
        foreach (var page in pdf.GetPages())
        {
            var raw = NormalizeWhitespace(page.Text);
            if (string.IsNullOrWhiteSpace(raw)) continue;

            if (page.Number == 1)
            {
                if (string.IsNullOrWhiteSpace(doc.Title))
                {
                    var firstLine = page.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .FirstOrDefault(l => l.Length >= 4 && l.Length <= 180);
                    doc.Title = firstLine ?? Path.GetFileNameWithoutExtension(fullPath);
                }
                if (string.IsNullOrWhiteSpace(doc.Year))
                {
                    doc.Year = ExtractYear(raw[..Math.Min(raw.Length, 500)]) ?? "";
                }
            }

            foreach (var (chunkIndex, text) in SliceChunks(raw))
            {
                if (totalChunks >= MaxChunksPerDocument) break;
                doc.Chunks.Add(new LiteraturePageChunk { Page = page.Number, ChunkIndex = chunkIndex, Text = text });
                totalChunks++;
            }
            if (totalChunks >= MaxChunksPerDocument) break;
        }

        if (string.IsNullOrWhiteSpace(doc.Title))
            doc.Title = Path.GetFileNameWithoutExtension(fullPath);
        doc.CitationGb7714 = BuildGb7714Citation(doc);
        return doc;
    }

    private static List<LiteratureDocument> ParseBibDocuments(string content, string fileName, string relativePath, string sha)
    {
        var results = new List<LiteratureDocument>();
        foreach (Match match in BibEntryRegex().Matches(content))
        {
            var key = match.Groups[1].Value.Trim();
            var body = match.Groups[2].Value;
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match field in BibFieldRegex().Matches(body))
            {
                var name = field.Groups[1].Value.Trim();
                var value = field.Groups[2].Success ? field.Groups[2].Value
                    : field.Groups[3].Success ? field.Groups[3].Value
                    : field.Groups[4].Value;
                fields[name] = NormalizeWhitespace(value.Replace("{", "", StringComparison.Ordinal).Replace("}", "", StringComparison.Ordinal));
            }

            var title = fields.GetValueOrDefault("title", key);
            var authors = fields.GetValueOrDefault("author", "");
            var year = fields.GetValueOrDefault("year", "");
            var venue = fields.GetValueOrDefault("journal", fields.GetValueOrDefault("booktitle", ""));
            var abstractText = fields.GetValueOrDefault("abstract", "");
            var chunkBody = string.Join("\n", new[] { title, authors, venue, year, abstractText }.Where(s => !string.IsNullOrWhiteSpace(s)));

            var doc = new LiteratureDocument
            {
                FileName = fileName,
                RelativePath = relativePath,
                Sha256 = sha,
                Format = "bib",
                Title = title,
                Authors = authors,
                Year = year,
                Venue = venue,
                PageCount = 1,
                Chunks = [new LiteraturePageChunk { Page = 1, ChunkIndex = 0, Text = chunkBody }]
            };
            doc.CitationGb7714 = BuildGb7714Citation(doc);
            results.Add(doc);
        }

        if (results.Count == 0)
            results.Add(ParseTextDocument(content, fileName, "bib", relativePath, sha));
        return results;
    }

    private static LiteratureDocument ParseTextDocument(string content, string fileName, string format, string relativePath, string sha)
    {
        var normalized = NormalizeWhitespace(content);
        var title = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault()?.TrimStart('#', ' ') ?? Path.GetFileNameWithoutExtension(fileName);
        if (title.Length > 120) title = title[..120];

        var doc = new LiteratureDocument
        {
            FileName = fileName,
            RelativePath = relativePath,
            Sha256 = sha,
            Format = format,
            Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(fileName) : title,
            Year = ExtractYear(fileName) ?? ExtractYear(normalized[..Math.Min(normalized.Length, 400)]) ?? "",
            PageCount = 1
        };
        foreach (var (chunkIndex, text) in SliceChunks(normalized).Take(MaxChunksPerDocument))
            doc.Chunks.Add(new LiteraturePageChunk { Page = 1, ChunkIndex = chunkIndex, Text = text });
        doc.CitationGb7714 = BuildGb7714Citation(doc);
        return doc;
    }

    private static IEnumerable<(int Index, string Text)> SliceChunks(string text)
    {
        if (text.Length <= ChunkSize)
        {
            yield return (0, text);
            yield break;
        }

        var step = ChunkSize - ChunkOverlap;
        var index = 0;
        for (var pos = 0; pos < text.Length; pos += step)
        {
            var length = Math.Min(ChunkSize, text.Length - pos);
            yield return (index++, text.Substring(pos, length));
            if (pos + length >= text.Length) break;
        }
    }

    private static HashSet<string> ExtractQueryTerms(string query)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in LatinTokenRegex().Matches(query)) terms.Add(m.Value.ToLowerInvariant());
        foreach (Match m in CjkSpanRegex().Matches(query))
        {
            var span = m.Value;
            if (span.Length <= 4) terms.Add(span);
            for (var i = 0; i < span.Length - 1; i++)
                terms.Add(span.Substring(i, 2));
            if (span.Length >= 3)
            {
                for (var i = 0; i < span.Length - 2; i++)
                    terms.Add(span.Substring(i, 3));
            }
        }
        return terms;
    }

    private static double ScoreText(string text, string rawQuery, HashSet<string> terms)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var score = 0d;
        if (rawQuery.Length >= 2 && text.Contains(rawQuery, StringComparison.OrdinalIgnoreCase))
            score += 8.0;

        foreach (var term in terms)
        {
            var hits = CountOccurrences(text, term);
            if (hits > 0)
            {
                var weight = term.Length >= 3 ? 2.0 : 1.0;
                score += weight * (1.0 + Math.Log(hits));
            }
        }
        return score;
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var pos = 0;
        while ((pos = haystack.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            pos += needle.Length;
            if (count >= 10) break;
        }
        return count;
    }

    private static string BuildExcerpt(string text, string rawQuery, HashSet<string> terms)
    {
        var anchor = text.IndexOf(rawQuery, StringComparison.OrdinalIgnoreCase);
        if (anchor < 0)
        {
            foreach (var term in terms.OrderByDescending(t => t.Length))
            {
                anchor = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (anchor >= 0) break;
            }
        }
        if (anchor < 0) anchor = 0;
        var start = Math.Max(0, anchor - 120);
        var length = Math.Min(360, text.Length - start);
        var prefix = start > 0 ? "…" : "";
        var suffix = start + length < text.Length ? "…" : "";
        return prefix + text.Substring(start, length).Trim() + suffix;
    }

    private static string? ExtractYear(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = YearRegex().Match(text);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string NormalizeWhitespace(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        var lastSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace) { sb.Append(' '); lastSpace = true; }
            }
            else
            {
                sb.Append(ch);
                lastSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length > 0 ? cleaned : "reference.pdf";
    }
}
