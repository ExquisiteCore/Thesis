using System.IO.Compression;
using System.Xml.Linq;

namespace Thesis.OpenXml;

public static partial class ThesisDocumentGenerator
{
    private static void NormalizeImagePackageTargets(string docxPath)
    {
        using var archive = ZipFile.Open(docxPath, ZipArchiveMode.Update);
        var relationshipParts = ReadRelationshipParts(archive);
        if (relationshipParts.Count == 0)
        {
            return;
        }

        var movedEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in relationshipParts)
        {
            foreach (var relationship in part.Relationships)
            {
                var type = relationship.Attribute("Type")?.Value;
                if (type is null
                    || !type.EndsWith("/image", StringComparison.OrdinalIgnoreCase)
                    || !string.IsNullOrWhiteSpace(relationship.Attribute("TargetMode")?.Value))
                {
                    continue;
                }

                var target = relationship.Attribute("Target")?.Value;
                if (string.IsNullOrWhiteSpace(target))
                {
                    continue;
                }

                var sourceEntryName = ResolveRelationshipTarget(part.SourcePartEntryName, target);
                if (sourceEntryName is null)
                {
                    continue;
                }

                var sourceEntry = archive.GetEntry(sourceEntryName);
                if (sourceEntry is null)
                {
                    continue;
                }

                var targetEntryName = ResolveNormalizedMediaEntry(archive, movedEntries, sourceEntryName);
                var normalizedTarget = RelativeRelationshipTarget(part.SourcePartEntryName, targetEntryName);
                if (!string.Equals(target, normalizedTarget, StringComparison.Ordinal))
                {
                    relationship.SetAttributeValue("Target", normalizedTarget);
                    part.Changed = true;
                }
            }
        }

        foreach (var (sourceEntryName, targetEntryName) in movedEntries)
        {
            if (string.Equals(sourceEntryName, targetEntryName, StringComparison.OrdinalIgnoreCase)
                || AnyRelationshipTargetsEntry(relationshipParts, sourceEntryName))
            {
                continue;
            }

            archive.GetEntry(sourceEntryName)?.Delete();
            RemoveContentTypeOverride(archive, sourceEntryName);
        }

        foreach (var part in relationshipParts.Where(part => part.Changed))
        {
            part.Entry.Delete();
            var newEntry = archive.CreateEntry(part.EntryName);
            using var writer = new StreamWriter(newEntry.Open());
            part.Document.Save(writer, SaveOptions.DisableFormatting);
        }
    }

    private static List<RelationshipPart> ReadRelationshipParts(ZipArchive archive)
    {
        XNamespace rels = "http://schemas.openxmlformats.org/package/2006/relationships";
        var parts = new List<RelationshipPart>();
        foreach (var entry in archive.Entries.Where(entry => entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            XDocument document;
            using (var reader = new StreamReader(entry.Open()))
            {
                document = XDocument.Load(reader);
            }

            var relationships = document.Root?.Elements(rels + "Relationship").ToList() ?? [];
            if (relationships.Count == 0)
            {
                continue;
            }

            parts.Add(new RelationshipPart(
                entry.FullName,
                entry,
                SourcePartEntryName(entry.FullName),
                document,
                relationships));
        }

        return parts;
    }

    private static string SourcePartEntryName(string relationshipsEntryName)
    {
        var normalized = relationshipsEntryName.Replace('\\', '/');
        if (string.Equals(normalized, "_rels/.rels", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        const string marker = "/_rels/";
        var markerIndex = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0 || !normalized.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        var prefix = normalized[..markerIndex];
        var fileName = normalized[(markerIndex + marker.Length)..^".rels".Length];
        return string.IsNullOrWhiteSpace(prefix) ? fileName : $"{prefix}/{fileName}";
    }

    private static string? ResolveRelationshipTarget(string sourcePartEntryName, string target)
    {
        var normalizedTarget = Uri.UnescapeDataString(target.Replace('\\', '/'));
        if (normalizedTarget.Contains("://", StringComparison.Ordinal) || normalizedTarget.StartsWith('#'))
        {
            return null;
        }

        if (normalizedTarget.StartsWith('/'))
        {
            return NormalizePackageEntryName(normalizedTarget.TrimStart('/'));
        }

        var sourceDirectory = PackageDirectory(sourcePartEntryName);
        return NormalizePackageEntryName(string.IsNullOrWhiteSpace(sourceDirectory)
            ? normalizedTarget
            : $"{sourceDirectory}/{normalizedTarget}");
    }

    private static string ResolveNormalizedMediaEntry(
        ZipArchive archive,
        Dictionary<string, string> movedEntries,
        string sourceEntryName)
    {
        if (IsWordMediaEntry(sourceEntryName))
        {
            return sourceEntryName;
        }

        if (movedEntries.TryGetValue(sourceEntryName, out var existingTarget))
        {
            return existingTarget;
        }

        var sourceEntry = archive.GetEntry(sourceEntryName)
            ?? throw new InvalidDataException($"Image package part not found: {sourceEntryName}");
        var targetEntryName = UniqueMediaEntryName(archive, Path.GetFileName(sourceEntryName), sourceEntryName);
        var targetEntry = archive.CreateEntry(targetEntryName);
        using (var sourceStream = sourceEntry.Open())
        using (var targetStream = targetEntry.Open())
        {
            sourceStream.CopyTo(targetStream);
        }

        EnsureContentTypeForMovedPart(archive, sourceEntryName, targetEntryName);
        movedEntries[sourceEntryName] = targetEntryName;
        return targetEntryName;
    }

    private static bool IsWordMediaEntry(string entryName)
    {
        return entryName.StartsWith("word/media/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AnyRelationshipTargetsEntry(List<RelationshipPart> relationshipParts, string entryName)
    {
        return relationshipParts
            .SelectMany(part => part.Relationships.Select(relationship => new { Part = part, Relationship = relationship }))
            .Where(item => string.IsNullOrWhiteSpace(item.Relationship.Attribute("TargetMode")?.Value))
            .Select(item => ResolveRelationshipTarget(item.Part.SourcePartEntryName, item.Relationship.Attribute("Target")?.Value ?? ""))
            .Any(target => string.Equals(target, entryName, StringComparison.OrdinalIgnoreCase));
    }

    private static string UniqueMediaEntryName(ZipArchive archive, string fileName, string sourceEntryName)
    {
        var normalizedSource = sourceEntryName.Replace('\\', '/');
        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var candidate = "word/media/" + fileName;
        if (archive.GetEntry(candidate) is null
            || string.Equals(candidate, normalizedSource, StringComparison.OrdinalIgnoreCase))
        {
            return candidate;
        }

        for (var index = 1; ; index++)
        {
            candidate = $"word/media/{baseName}_{index}{extension}";
            if (archive.GetEntry(candidate) is null
                || string.Equals(candidate, normalizedSource, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }
    }

    private static void EnsureContentTypeForMovedPart(ZipArchive archive, string sourceEntryName, string targetEntryName)
    {
        var contentTypesEntry = archive.GetEntry("[Content_Types].xml");
        if (contentTypesEntry is null)
        {
            return;
        }

        XDocument contentTypesDocument;
        using (var reader = new StreamReader(contentTypesEntry.Open()))
        {
            contentTypesDocument = XDocument.Load(reader);
        }

        var root = contentTypesDocument.Root;
        if (root is null)
        {
            return;
        }

        XNamespace types = "http://schemas.openxmlformats.org/package/2006/content-types";
        var targetPartName = "/" + targetEntryName;
        if (root.Elements(types + "Override").Any(element =>
            string.Equals(element.Attribute("PartName")?.Value, targetPartName, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var sourcePartName = "/" + sourceEntryName;
        var sourceOverride = root.Elements(types + "Override").FirstOrDefault(element =>
            string.Equals(element.Attribute("PartName")?.Value, sourcePartName, StringComparison.OrdinalIgnoreCase));
        var contentType = sourceOverride?.Attribute("ContentType")?.Value;

        var extension = Path.GetExtension(targetEntryName).TrimStart('.');
        if (string.IsNullOrWhiteSpace(contentType)
            && !string.IsNullOrWhiteSpace(extension)
            && root.Elements(types + "Default").Any(element =>
                string.Equals(element.Attribute("Extension")?.Value, extension, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(contentType))
        {
            contentType = ImageContentTypeForExtension(extension);
        }

        if (string.IsNullOrWhiteSpace(contentType))
        {
            return;
        }

        root.Add(new XElement(
            types + "Override",
            new XAttribute("PartName", targetPartName),
            new XAttribute("ContentType", contentType)));

        contentTypesEntry.Delete();
        var newEntry = archive.CreateEntry("[Content_Types].xml");
        using var writer = new StreamWriter(newEntry.Open());
        contentTypesDocument.Save(writer, SaveOptions.DisableFormatting);
    }

    private static void RemoveContentTypeOverride(ZipArchive archive, string sourceEntryName)
    {
        var contentTypesEntry = archive.GetEntry("[Content_Types].xml");
        if (contentTypesEntry is null)
        {
            return;
        }

        XDocument contentTypesDocument;
        using (var reader = new StreamReader(contentTypesEntry.Open()))
        {
            contentTypesDocument = XDocument.Load(reader);
        }

        var root = contentTypesDocument.Root;
        if (root is null)
        {
            return;
        }

        XNamespace types = "http://schemas.openxmlformats.org/package/2006/content-types";
        var sourcePartName = "/" + sourceEntryName;
        var sourceOverrides = root.Elements(types + "Override")
            .Where(element => string.Equals(element.Attribute("PartName")?.Value, sourcePartName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (sourceOverrides.Count == 0)
        {
            return;
        }

        foreach (var sourceOverride in sourceOverrides)
        {
            sourceOverride.Remove();
        }

        contentTypesEntry.Delete();
        var newEntry = archive.CreateEntry("[Content_Types].xml");
        using var writer = new StreamWriter(newEntry.Open());
        contentTypesDocument.Save(writer, SaveOptions.DisableFormatting);
    }

    private static string RelativeRelationshipTarget(string sourcePartEntryName, string targetEntryName)
    {
        var sourceDirectory = PackageDirectory(sourcePartEntryName);
        var relative = string.IsNullOrWhiteSpace(sourceDirectory)
            ? targetEntryName
            : Path.GetRelativePath(sourceDirectory, targetEntryName);
        return relative.Replace('\\', '/');
    }

    private static string PackageDirectory(string entryName)
    {
        var normalized = entryName.Replace('\\', '/');
        var separator = normalized.LastIndexOf('/');
        return separator < 0 ? "" : normalized[..separator];
    }

    private static string NormalizePackageEntryName(string value)
    {
        var segments = new List<string>();
        foreach (var segment in value.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                continue;
            }

            segments.Add(segment);
        }

        return string.Join("/", segments);
    }

    private static string? ImageContentTypeForExtension(string extension)
    {
        return extension.ToLowerInvariant() switch
        {
            "bmp" => "image/bmp",
            "gif" => "image/gif",
            "ico" => "image/x-icon",
            "jpeg" or "jpg" => "image/jpeg",
            "png" => "image/png",
            "tif" or "tiff" => "image/tiff",
            _ => null
        };
    }

    private sealed class RelationshipPart(
        string entryName,
        ZipArchiveEntry entry,
        string sourcePartEntryName,
        XDocument document,
        List<XElement> relationships)
    {
        public string EntryName { get; } = entryName;

        public ZipArchiveEntry Entry { get; } = entry;

        public string SourcePartEntryName { get; } = sourcePartEntryName;

        public XDocument Document { get; } = document;

        public List<XElement> Relationships { get; } = relationships;

        public bool Changed { get; set; }
    }

}
