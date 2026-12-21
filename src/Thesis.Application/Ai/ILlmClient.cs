using Thesis.Schema;

namespace Thesis.Application.Ai;

public sealed class LlmChatRequest
{
    public required AiProviderSettings Settings { get; init; }
    public required string ApiKey { get; init; }
    public required IReadOnlyList<AgentMessage> Messages { get; init; }
    public IReadOnlyList<LlmToolDefinition> Tools { get; init; } = [];
    public int? MaxTokens { get; init; }
    public bool Stream { get; init; } = true;
    public bool? OverrideThinking { get; init; }
}

public sealed record LlmStreamDelta(
    string? ReasoningDelta,
    string? ContentDelta,
    AiUsageStats? Usage = null,
    string? ActiveToolName = null,
    int ActiveToolArgumentsLength = 0);

public sealed class LlmChatResponse
{
    public string Content { get; set; } = "";
    public string? ReasoningContent { get; set; }
    public List<AgentToolCall> ToolCalls { get; set; } = [];
    public AiUsageStats Usage { get; set; } = new();
    public string? FinishReason { get; set; }
    public string? Model { get; set; }
}

public sealed record LlmConnectionCheckResult(bool Success, string Message, long LatencyMs, string? ResolvedModel = null);

public interface ILlmClient
{
    Task<LlmChatResponse> CompleteAsync(
        LlmChatRequest request,
        Action<LlmStreamDelta>? onDelta = null,
        CancellationToken cancellationToken = default);

    Task<LlmConnectionCheckResult> TestConnectionAsync(
        AiProviderSettings settings,
        string apiKey,
        CancellationToken cancellationToken = default);
}
