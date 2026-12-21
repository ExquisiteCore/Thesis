using System.Text.Json.Nodes;

namespace Thesis.Schema;

public sealed class AiProviderSettings
{
    public string Provider { get; set; } = "deepseek";
    public string BaseUrl { get; set; } = "https://api.deepseek.com";
    public string Model { get; set; } = "deepseek-flash";
    public bool EnableThinking { get; set; } = true;
    public string ReasoningEffort { get; set; } = "high";
    public double Temperature { get; set; } = 0.7;
    public int MaxToolSteps { get; set; } = 12;
    public int TimeoutSeconds { get; set; } = 180;
    public bool AutoAttachProjectContext { get; set; } = true;
    public bool AllowReadOnlyToolsAutomatically { get; set; } = true;
    public bool RequireApprovalForEdits { get; set; } = true;
}

public sealed class AiUsageStats
{
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public int CacheHitTokens { get; set; }
    public int CacheMissTokens { get; set; }

    public double CacheHitRate => PromptTokens > 0 ? (double)CacheHitTokens / PromptTokens : 0;

    public void Add(AiUsageStats other)
    {
        PromptTokens += other.PromptTokens;
        CompletionTokens += other.CompletionTokens;
        TotalTokens += other.TotalTokens;
        CacheHitTokens += other.CacheHitTokens;
        CacheMissTokens += other.CacheMissTokens;
    }
}

public sealed class AgentToolCall
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ArgumentsJson { get; set; } = "{}";
}

public sealed class AgentToolTrace
{
    public string CallId { get; set; } = "";
    public string ToolName { get; set; } = "";
    public string Summary { get; set; } = "";
    public long ElapsedMs { get; set; }
    public bool Succeeded { get; set; } = true;
}

public sealed class AgentTaskStep
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>pending | in_progress | done | blocked</summary>
    public string Status { get; set; } = "pending";
    public string? Note { get; set; }
}

public sealed class ThesisAgentMemory
{
    public string SchemaVersion { get; set; } = "1.0";
    public string ResearchGoal { get; set; } = "";
    public string WritingStyle { get; set; } = "";
    public Dictionary<string, string> Glossary { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> ReviewerPreferences { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AgentMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Role { get; set; } = "user"; // system | user | assistant | tool
    public string Content { get; set; } = "";
    public string? ReasoningContent { get; set; }
    public List<AgentToolCall> ToolCalls { get; set; } = [];
    public string? ToolCallId { get; set; }
    public string? ToolName { get; set; }
    public List<AgentToolTrace> ToolTraces { get; set; } = [];
    public List<AgentEditProposal> Proposals { get; set; } = [];
    public AgentCriticReport? CriticReport { get; set; }
    public AiUsageStats? Usage { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AgentCriticReport
{
    public string Summary { get; set; } = "";
    public List<string> Strengths { get; set; } = [];
    public List<string> Issues { get; set; } = [];
    public string SuggestedNextStep { get; set; } = "";
}

public sealed class LiteratureLibraryIndex
{
    public string SchemaVersion { get; set; } = "1.0";
    public List<LiteratureDocument> Documents { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class LiteratureDocument
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string FileName { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Format { get; set; } = "pdf"; // pdf | bib | txt | md
    public string Title { get; set; } = "";
    public string Authors { get; set; } = "";
    public string Year { get; set; } = "";
    public string Venue { get; set; } = "";
    public string CitationGb7714 { get; set; } = "";
    public int PageCount { get; set; }
    public List<LiteraturePageChunk> Chunks { get; set; } = [];
    public DateTimeOffset ImportedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class LiteraturePageChunk
{
    public int Page { get; set; }
    public int ChunkIndex { get; set; }
    public string Text { get; set; } = "";
}

public sealed record LiteratureSearchHit(
    string DocumentId,
    string Title,
    string CitationGb7714,
    int Page,
    double Score,
    string Excerpt);

public sealed record AgentDiffLine(string Kind, string Text); // unchanged | removed | added

public sealed class AgentSessionDocument
{
    public string SchemaVersion { get; set; } = "1.0";
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "新对话";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? CompactedSummary { get; set; }
    public int CompactedMessageCount { get; set; }
    public List<AgentTaskStep> TaskPlan { get; set; } = [];
    public AiUsageStats TotalUsage { get; set; } = new();
    public List<AgentMessage> Messages { get; set; } = [];
}

public sealed record AgentSessionSummary(string Id, string Title, DateTimeOffset UpdatedAt, int MessageCount, int TotalTokens);

public sealed class AgentEditProposal
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>outline | sectionBlocks | frontMatter | requirements</summary>
    public string Kind { get; set; } = "sectionBlocks";
    public string Title { get; set; } = "";
    public string Rationale { get; set; } = "";
    public string? NodeId { get; set; }
    public string? NodeLabel { get; set; }
    public string? ExpectedTargetHash { get; set; }
    public string BeforePreview { get; set; } = "";
    public string AfterPreview { get; set; } = "";
    /// <summary>pending | applied | rejected | stale</summary>
    public string Status { get; set; } = "pending";
    public string? StatusMessage { get; set; }

    // Payload for Kind == "sectionBlocks"
    public List<AgentBlockEditOperation> BlockOperations { get; set; } = [];

    // Payload for Kind == "outline"
    public bool ReplaceExistingOutline { get; set; }
    public List<AgentOutlineChapterSpec> OutlineChapters { get; set; } = [];

    // Payload for Kind == "frontMatter"
    public string? FrontMatterField { get; set; } // title | author | abstractZh | abstractEn | keywordsZh | keywordsEn | acknowledgements | references | coverField
    public string? CoverFieldKey { get; set; }
    public string? TextValue { get; set; }
    public List<string> ListValues { get; set; } = [];

    // Payload for Kind == "requirements"
    public List<ContentRequirement> Requirements { get; set; } = [];
}

public sealed class AgentBlockEditOperation
{
    /// <summary>replaceAll | replaceRange | insertAt | deleteRange | append</summary>
    public string Action { get; set; } = "replaceAll";
    public int StartIndex { get; set; }
    public int EndIndex { get; set; }
    public List<ThesisContentBlock> Blocks { get; set; } = [];
}

public sealed class AgentOutlineChapterSpec
{
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public int? TargetCharacters { get; set; }
    public List<AgentOutlineSectionSpec> Sections { get; set; } = [];
}

public sealed class AgentOutlineSectionSpec
{
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public int? TargetCharacters { get; set; }
}

public sealed class LlmToolDefinition
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public JsonObject ParametersSchema { get; set; } = [];
}
