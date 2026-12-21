using Thesis.Schema;

namespace Thesis.Application.Ai;

public sealed record AiModelPreset(string Id, string Label, string Description, bool SupportsThinking);

public static class DeepSeekPresets
{
    public const string DefaultBaseUrl = "https://api.deepseek.com";
    public const string DefaultModel = "deepseek-flash";

    public static IReadOnlyList<AiModelPreset> Models { get; } =
    [
        new("deepseek-flash", "DeepSeek-V4.1-Flash (deepseek-flash)", "推荐主力 · 1M 上下文、快速高性价比、原生支持深度思考、工具调用与前缀缓存", true),
        new("deepseek-v4-pro", "DeepSeek-V4-Pro (deepseek-v4-pro)", "旗舰推理 · 1M 上下文、适合复杂论文架构规划、深度论证与精细审稿", true),
        new("deepseek-chat", "DeepSeek Chat (deepseek-chat)", "通用对话兼容别名", true),
        new("deepseek-reasoner", "DeepSeek Reasoner (deepseek-reasoner)", "推理模式兼容别名", true)
    ];

    public static bool IsDeepSeekProvider(AiProviderSettings settings)
    {
        if (string.Equals(settings.Provider, "deepseek", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri)
            && uri.Host.EndsWith("deepseek.com", StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeChatCompletionsEndpoint(string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ArgumentException("请先在设置中填写 API Base URL。");
        }

        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http"))
        {
            throw new ArgumentException("API Base URL 必须是以 https:// 或 http:// 开头的有效地址。");
        }

        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        // DeepSeek accepts both https://api.deepseek.com/chat/completions and /v1/chat/completions.
        return uri.Host.EndsWith("deepseek.com", StringComparison.OrdinalIgnoreCase) || trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? trimmed + "/chat/completions"
            : trimmed + "/v1/chat/completions";
    }

    public static double? EstimateCostUsd(string model, AiUsageStats usage)
    {
        var normalized = model.Trim().ToLowerInvariant();
        // Standard peak rates per 1M tokens from api-docs.deepseek.com (off-peak is 50% lower).
        (double HitPerMillion, double MissPerMillion, double OutPerMillion)? rates = normalized switch
        {
            "deepseek-flash" or "deepseek-v4-flash" or "deepseek-v4.1-flash" => (0.006, 0.30, 1.20),
            "deepseek-v4-pro" => (0.044, 1.32, 3.96),
            _ => null
        };
        if (rates is null) return null;
        var hit = Math.Max(0, usage.CacheHitTokens);
        var miss = usage.CacheMissTokens > 0 ? usage.CacheMissTokens : Math.Max(0, usage.PromptTokens - hit);
        return (hit * rates.Value.HitPerMillion + miss * rates.Value.MissPerMillion + usage.CompletionTokens * rates.Value.OutPerMillion) / 1_000_000.0;
    }
}
