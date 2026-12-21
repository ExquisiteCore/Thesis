using Thesis.Core;
using Thesis.Schema;

namespace Thesis.Application.Ai;

/// <summary>Persists Agent chat sessions under .thesis/&lt;projectId&gt;/agent-sessions/ without altering project fingerprints.</summary>
public static class AgentSessionStore
{
    private const int MaxSessionsPerProject = 50;

    public static string DirectoryFor(OpenThesisProject project) =>
        Path.Combine(Path.GetDirectoryName(project.Path)!, ".thesis", project.Document.Id, "agent-sessions");

    public static string FilePathFor(OpenThesisProject project, string sessionId) =>
        Path.Combine(DirectoryFor(project), SanitizeId(sessionId) + ".json");

    public static IReadOnlyList<AgentSessionSummary> List(OpenThesisProject project)
    {
        var directory = DirectoryFor(project);
        if (!Directory.Exists(directory)) return [];
        var summaries = new List<AgentSessionSummary>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(MaxSessionsPerProject))
        {
            try
            {
                var doc = ThesisJson.Deserialize<AgentSessionDocument>(File.ReadAllText(path));
                var visibleCount = doc.Messages.Count(m => m.Role is "user" or "assistant");
                summaries.Add(new AgentSessionSummary(doc.Id, doc.Title, doc.UpdatedAt, visibleCount, doc.TotalUsage.TotalTokens));
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
            }
        }
        return summaries;
    }

    public static AgentSessionDocument? Load(OpenThesisProject project, string sessionId)
    {
        var path = FilePathFor(project, sessionId);
        if (!File.Exists(path)) return null;
        return ThesisJson.Deserialize<AgentSessionDocument>(File.ReadAllText(path));
    }

    public static void Save(OpenThesisProject project, AgentSessionDocument session)
    {
        var directory = DirectoryFor(project);
        Directory.CreateDirectory(directory);
        session.UpdatedAt = DateTimeOffset.UtcNow;
        var path = FilePathFor(project, session.Id);
        using var lease = OutputPathLease.Acquire([path]);
        using var transaction = new FileOutputTransaction();
        File.WriteAllText(transaction.Stage(path), ThesisJson.Serialize(session));
        transaction.Commit();
        Prune(directory, MaxSessionsPerProject);
    }

    public static void Delete(OpenThesisProject project, string sessionId)
    {
        var path = FilePathFor(project, sessionId);
        if (File.Exists(path)) File.Delete(path);
    }

    private static void Prune(string directory, int maxKeep)
    {
        foreach (var stale in Directory.EnumerateFiles(directory, "*.json")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Skip(maxKeep))
        {
            try { File.Delete(stale); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string SanitizeId(string id)
    {
        var clean = new string(id.Where(char.IsLetterOrDigit).ToArray());
        return clean.Length > 0 ? clean : Guid.NewGuid().ToString("N");
    }
}
