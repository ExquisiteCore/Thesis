using Thesis.Core;
using Thesis.Schema;

namespace Thesis.Application.Ai;

/// <summary>Cross-session per-project memory: research goal, terminology glossary, and advisor style rules.</summary>
public static class AgentMemoryStore
{
    public static string FilePathFor(OpenThesisProject project) =>
        Path.Combine(Path.GetDirectoryName(project.Path)!, ".thesis", project.Document.Id, "agent-memory.json");

    public static ThesisAgentMemory Load(OpenThesisProject project)
    {
        var path = FilePathFor(project);
        if (!File.Exists(path)) return new ThesisAgentMemory();
        try
        {
            var memory = ThesisJson.Deserialize<ThesisAgentMemory>(File.ReadAllText(path));
            memory.Glossary ??= new(StringComparer.OrdinalIgnoreCase);
            memory.ReviewerPreferences ??= [];
            return memory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return new ThesisAgentMemory();
        }
    }

    public static void Save(OpenThesisProject project, ThesisAgentMemory memory)
    {
        var path = FilePathFor(project);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        memory.UpdatedAt = DateTimeOffset.UtcNow;
        using var lease = OutputPathLease.Acquire([path]);
        using var transaction = new FileOutputTransaction();
        File.WriteAllText(transaction.Stage(path), ThesisJson.Serialize(memory));
        transaction.Commit();
    }
}
