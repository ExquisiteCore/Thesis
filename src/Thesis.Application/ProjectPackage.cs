using System.IO.Compression;
using Thesis.Core;
using Thesis.Schema;

namespace Thesis.Application;

/// <summary>Portable project archives contain project inputs, never machine-specific render executables.</summary>
public static class ProjectPackage
{
    private const int MaxArchiveEntries = 20_000;
    private const long MaxArchiveBytes = 1024L * 1024 * 1024;

    public static void Export(OpenThesisProject opened, string output)
    {
        output = Path.GetFullPath(output);
        if (FileOutputTransaction.PathComparer.Equals(output, opened.Path)) throw new ArgumentException("项目包请保存为独立的 zip 文件。");
        ContentPaths.ProtectAssets(opened.Document.Content, output);
        foreach (var input in new[] { opened.Document.TemplatePath, opened.Document.TemplateDesignPath, opened.Document.PlanPath, opened.Document.RulesPath, opened.Document.RenderConfigPath })
            if (ThesisProjectStore.Resolve(opened, input) is { } resolved && FileOutputTransaction.PathComparer.Equals(output, resolved)) throw new ArgumentException("项目包请保存在模板、方案和配置之外的独立路径。");
        var temporary = Path.Combine(Path.GetTempPath(), "ThesisPackage", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            var doc = ThesisJson.Clone(opened.Document);
            string Copy(string path) => MarkdownProjectFormat.CopyAsset(path, Path.Combine(temporary, "assets"));
            foreach (var block in ContentPaths.Blocks(doc.Content))
            {
                if (block.Path is not null) block.Path = Copy(block.Path);
                if (block.SourcePath is not null) block.SourcePath = Copy(block.SourcePath);
            }
            MarkdownProjectFormat.Transform(doc.Content, text => MarkdownSupport.RewriteAssets(text, doc.Content.AssetDirectory,
                path => Path.GetRelativePath(temporary, Copy(path))));
            doc.Content.AssetDirectory = temporary;
            string? Asset(string? path) => ThesisProjectStore.Resolve(opened, path) is { } resolved ? Path.GetRelativePath(temporary, Copy(resolved)) : null;
            doc.TemplatePath = Asset(doc.TemplatePath);
            doc.RulesPath = Asset(doc.RulesPath);
            // Source-bound plans and local render software configuration must be regenerated at the destination.
            doc.PlanPath = null;
            doc.RenderConfigPath = null;
            if (ThesisProjectStore.Resolve(opened, doc.TemplateDesignPath) is { } designPath)
                doc.TemplateDesignPath = Path.GetRelativePath(temporary, TemplateLibraryStore.Save(TemplateLibraryStore.Load(designPath), Path.Combine(temporary, "templates")));
            var projectPath = Path.Combine(temporary, "paper.thesis.json");
            ThesisProjectStore.Create(projectPath, doc);
            using var lease = OutputPathLease.Acquire([output]);
            using var transaction = new FileOutputTransaction();
            var staged = transaction.Stage(output);
            ZipFile.CreateFromDirectory(temporary, staged);
            transaction.Commit();
        }
        finally { Directory.Delete(temporary, true); }
    }

    public static string Import(string archive, string directory) =>
        ImportCore(archive, directory, MaxArchiveBytes);

    internal static string ImportCore(string archive, string directory, long maxUncompressedBytes)
    {
        var normalizedDirectory = NormalizeDirectoryPath(directory);
        if (Directory.Exists(normalizedDirectory) && Directory.EnumerateFileSystemEntries(normalizedDirectory).Any())
            throw new IOException("请选择一个新的空目录来解包项目。");

        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > MaxArchiveEntries)
            throw new InvalidDataException($"项目包超出 {MaxArchiveEntries} 个文件的限制。");

        long declaredBytes = 0;
        foreach (var entry in zip.Entries)
        {
            if (entry.Length < 0 || entry.Length > maxUncompressedBytes - declaredBytes)
                throw new InvalidDataException("项目包超出解压体积限制。");
            declaredBytes += entry.Length;

            ValidateEntryName(normalizedDirectory, entry.FullName);
        }

        if (zip.GetEntry("paper.thesis.json") is null)
            throw new InvalidDataException("项目包缺少 paper.thesis.json。");

        var stage = normalizedDirectory + ".import-" + Guid.NewGuid().ToString("N");
        using var lease = OutputPathLease.Acquire([normalizedDirectory]);
        Directory.CreateDirectory(stage);
        try
        {
            ExtractBounded(zip, stage, maxUncompressedBytes);
            var project = ThesisProjectStore.Open(Path.Combine(stage, "paper.thesis.json"));
            void CheckPath(string value)
            {
                var path = Path.GetFullPath(value, stage);
                if (!IsPathInside(stage, path) || !File.Exists(path))
                    throw new InvalidDataException("项目包引用了包外或缺失的资源：" + Path.GetFileName(path));
            }
            foreach (var value in ContentPaths.Assets(project.Document.Content)) CheckPath(value);
            foreach (var value in new[] { project.Document.TemplatePath, project.Document.TemplateDesignPath, project.Document.RulesPath, project.Document.PlanPath, project.Document.RenderConfigPath }.OfType<string>()) CheckPath(value);
            if (ThesisProjectStore.Resolve(project, project.Document.TemplateDesignPath) is { } designPath)
            {
                var design = TemplateLibraryStore.Load(designPath);
                CheckPath(design.SourcePath);
            }
            if (Directory.Exists(normalizedDirectory)) Directory.Delete(normalizedDirectory, false);
            Directory.Move(stage, normalizedDirectory);
            return Path.Combine(normalizedDirectory, "paper.thesis.json");
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }

    private static void ExtractBounded(ZipArchive zip, string stage, long maxBytes)
    {
        long totalExtracted = 0;
        var buffer = new byte[81920];
        foreach (var entry in zip.Entries)
        {
            var destination = ValidateEntryName(stage, entry.FullName);
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalExtracted += read;
                if (totalExtracted > maxBytes)
                    throw new InvalidDataException("项目包实际解压体积超出安全限制。");
                output.Write(buffer, 0, read);
            }
        }
    }

    private static string ValidateEntryName(string baseDirectory, string entryFullName)
    {
        var relative = entryFullName.Replace('\\', '/');
        if (relative.Contains(':') || relative.StartsWith('/'))
            throw new InvalidDataException("项目包包含目录外路径。");
        var destination = Path.GetFullPath(Path.Combine(baseDirectory, relative));
        if (!IsPathInside(baseDirectory, destination))
            throw new InvalidDataException("项目包包含目录外路径。");
        return destination;
    }

    private static string NormalizeDirectoryPath(string directory)
    {
        var full = Path.GetFullPath(directory);
        var root = Path.GetPathRoot(full);
        return string.Equals(full, root, FileOutputTransaction.PathComparer == StringComparer.OrdinalIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? full
            : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsPathInside(string baseDirectory, string candidatePath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = baseDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? baseDirectory
            : baseDirectory + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(prefix, comparison);
    }
}
