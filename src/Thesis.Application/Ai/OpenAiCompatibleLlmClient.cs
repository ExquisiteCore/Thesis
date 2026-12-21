using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Thesis.Schema;

namespace Thesis.Application.Ai;

/// <summary>
/// Pure .NET OpenAI-compatible client with first-class DeepSeek V4.1-Flash / V4-Pro support:
/// SSE streaming, thinking-mode toggle, reasoning_content pass-through on tool loops, and cache-hit usage telemetry.
/// </summary>
public sealed class OpenAiCompatibleLlmClient : ILlmClient, IDisposable
{
    private readonly HttpClient httpClient;
    private readonly bool ownsClient;

    public OpenAiCompatibleLlmClient(HttpMessageHandler? handler = null)
    {
        httpClient = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        httpClient.Timeout = Timeout.InfiniteTimeSpan;
        ownsClient = true;
    }

    public OpenAiCompatibleLlmClient(HttpClient httpClient)
    {
        this.httpClient = httpClient;
        ownsClient = false;
    }

    public async Task<LlmChatResponse> CompleteAsync(
        LlmChatRequest request,
        Action<LlmStreamDelta>? onDelta = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            throw new InvalidOperationException("尚未配置 API Key，请先在「设置」页填写 DeepSeek API Key 或设置 DEEPSEEK_API_KEY 环境变量。");
        if (string.IsNullOrWhiteSpace(request.Settings.Model))
            throw new ArgumentException("请先在设置中指定模型名称（例如 deepseek-flash）。");

        var endpoint = DeepSeekPresets.NormalizeChatCompletionsEndpoint(request.Settings.BaseUrl);
        var payloadJson = BuildRequestPayload(request).ToJsonString();

        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.Settings.TimeoutSeconds, 15, 600));
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        const int maxAttempts = 2;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                };
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.ApiKey.Trim());
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(request.Stream ? "text/event-stream" : "application/json"));

                using var response = await httpClient.SendAsync(
                    httpRequest,
                    request.Stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                    linkedCts.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
                    if (attempt < maxAttempts && response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(900 * attempt), linkedCts.Token).ConfigureAwait(false);
                        continue;
                    }
                    throw new IOException(FormatHttpError(response.StatusCode, errorBody));
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
                if (request.Stream && mediaType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    return await ReadSseResponseAsync(response, onDelta, linkedCts.Token).ConfigureAwait(false);
                }

                var body = await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
                var parsed = ParseJsonResponse(body);
                if (onDelta is not null)
                {
                    if (!string.IsNullOrEmpty(parsed.ReasoningContent)) onDelta(new LlmStreamDelta(parsed.ReasoningContent, null));
                    if (!string.IsNullOrEmpty(parsed.Content)) onDelta(new LlmStreamDelta(null, parsed.Content, parsed.Usage));
                }
                return parsed;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                throw new IOException($"模型响应超时（>{(int)timeout.TotalSeconds} 秒）。可在设置中调大超时时间或切换为 deepseek-flash。");
            }
        }
    }

    public async Task<LlmConnectionCheckResult> TestConnectionAsync(
        AiProviderSettings settings,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var probeSettings = ThesisJson.Clone(settings);
            probeSettings.TimeoutSeconds = Math.Min(Math.Clamp(probeSettings.TimeoutSeconds, 15, 60), 30);
            var response = await CompleteAsync(
                new LlmChatRequest
                {
                    Settings = probeSettings,
                    ApiKey = apiKey,
                    Messages = [new AgentMessage { Role = "user", Content = "Reply OK." }],
                    MaxTokens = 16,
                    Stream = false,
                    OverrideThinking = false
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            var resolved = string.IsNullOrWhiteSpace(response.Model) ? settings.Model : response.Model;
            return new LlmConnectionCheckResult(
                true,
                $"连接成功 · 模型 {resolved} · 延迟 {stopwatch.ElapsedMilliseconds} ms",
                stopwatch.ElapsedMilliseconds,
                resolved);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return new LlmConnectionCheckResult(false, "连接测试已取消。", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ArgumentException or InvalidOperationException or JsonException)
        {
            stopwatch.Stop();
            return new LlmConnectionCheckResult(false, ex.Message, stopwatch.ElapsedMilliseconds);
        }
    }

    public static JsonObject BuildRequestPayload(LlmChatRequest request)
    {
        var settings = request.Settings;
        var isDeepSeek = DeepSeekPresets.IsDeepSeekProvider(settings);
        var thinkingEnabled = request.OverrideThinking ?? settings.EnableThinking;

        var payload = new JsonObject
        {
            ["model"] = settings.Model.Trim(),
            ["stream"] = request.Stream
        };

        if (request.Stream)
        {
            payload["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        if (request.MaxTokens is > 0)
        {
            payload["max_tokens"] = request.MaxTokens.Value;
        }

        if (isDeepSeek)
        {
            payload["thinking"] = new JsonObject { ["type"] = thinkingEnabled ? "enabled" : "disabled" };
            if (thinkingEnabled && !string.IsNullOrWhiteSpace(settings.ReasoningEffort)
                && settings.ReasoningEffort is "low" or "medium" or "high" or "max")
            {
                payload["reasoning_effort"] = settings.ReasoningEffort;
            }
        }

        // DeepSeek thinking models ignore or reject temperature in strict reasoning configs; send only when non-thinking or custom provider.
        if (!isDeepSeek || !thinkingEnabled)
        {
            payload["temperature"] = Math.Clamp(settings.Temperature, 0.0, 2.0);
        }

        var messagesArray = new JsonArray();
        foreach (var message in request.Messages)
        {
            var entry = new JsonObject
            {
                ["role"] = message.Role
            };

            if (message.Role == "tool")
            {
                entry["tool_call_id"] = message.ToolCallId ?? "";
                entry["content"] = message.Content;
            }
            else if (message.Role == "assistant" && message.ToolCalls.Count > 0)
            {
                entry["content"] = string.IsNullOrEmpty(message.Content) ? null : message.Content;
                // Critical DeepSeek contract: in thinking mode, reasoning_content MUST be passed back on assistant tool turns.
                if (isDeepSeek && (thinkingEnabled || message.ReasoningContent is not null))
                {
                    entry["reasoning_content"] = message.ReasoningContent ?? "";
                }

                var calls = new JsonArray();
                foreach (var call in message.ToolCalls)
                {
                    calls.Add(new JsonObject
                    {
                        ["id"] = call.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson
                        }
                    });
                }
                entry["tool_calls"] = calls;
            }
            else
            {
                entry["content"] = message.Content;
                if (message.Role == "assistant" && isDeepSeek && message.ReasoningContent is not null)
                {
                    entry["reasoning_content"] = message.ReasoningContent;
                }
            }

            messagesArray.Add(entry);
        }
        payload["messages"] = messagesArray;

        if (request.Tools.Count > 0)
        {
            var toolsArray = new JsonArray();
            foreach (var tool in request.Tools)
            {
                toolsArray.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = tool.ParametersSchema.DeepClone()
                    }
                });
            }
            payload["tools"] = toolsArray;
            payload["tool_choice"] = "auto";
        }

        return payload;
    }

    private static async Task<LlmChatResponse> ReadSseResponseAsync(
        HttpResponseMessage response,
        Action<LlmStreamDelta>? onDelta,
        CancellationToken cancellationToken)
    {
        var result = new LlmChatResponse();
        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var toolCallBuffers = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var data = line["data:".Length..].Trim();
            if (data.Length == 0) continue;
            if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) break;

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String)
            {
                result.Model = modelEl.GetString();
            }

            if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                result.Usage = ParseUsage(usageEl);
                onDelta?.Invoke(new LlmStreamDelta(null, null, result.Usage));
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                continue;
            }

            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var finishEl) && finishEl.ValueKind == JsonValueKind.String)
            {
                result.FinishReason = finishEl.GetString();
            }

            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? reasoningChunk = null;
            string? contentChunk = null;

            if (delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
            {
                reasoningChunk = rc.GetString();
                if (!string.IsNullOrEmpty(reasoningChunk)) reasoningBuilder.Append(reasoningChunk);
            }

            if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
            {
                contentChunk = c.GetString();
                if (!string.IsNullOrEmpty(contentChunk)) contentBuilder.Append(contentChunk);
            }

            string? activeToolName = null;
            var activeToolArgsLen = 0;

            if (delta.TryGetProperty("tool_calls", out var tcArray) && tcArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tcArray.EnumerateArray())
                {
                    var index = item.TryGetProperty("index", out var idx) && idx.TryGetInt32(out var n) ? n : toolCallBuffers.Count;
                    if (!toolCallBuffers.TryGetValue(index, out var entry))
                    {
                        entry = ("", "", new StringBuilder());
                    }

                    if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && idEl.GetString() is { Length: > 0 } id)
                    {
                        entry.Id = id;
                    }

                    if (item.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                    {
                        if (fn.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String && nameEl.GetString() is { Length: > 0 } name)
                        {
                            entry.Name += name;
                            activeToolName = entry.Name;
                            activeToolArgsLen = entry.Args.Length;
                        }
                        if (fn.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String && argsEl.GetString() is { Length: > 0 } argsPart)
                        {
                            var prevBucket = entry.Args.Length / 256;
                            entry.Args.Append(argsPart);
                            if (entry.Args.Length / 256 != prevBucket || activeToolName is not null)
                            {
                                activeToolName = entry.Name;
                                activeToolArgsLen = entry.Args.Length;
                            }
                        }
                    }

                    toolCallBuffers[index] = entry;
                }
            }

            if (reasoningChunk is not null || contentChunk is not null || activeToolName is not null)
            {
                onDelta?.Invoke(new LlmStreamDelta(reasoningChunk, contentChunk, null, activeToolName, activeToolArgsLen));
            }
        }

        result.Content = contentBuilder.ToString();
        result.ReasoningContent = reasoningBuilder.Length > 0 ? reasoningBuilder.ToString() : null;
        foreach (var (_, entry) in toolCallBuffers)
        {
            if (string.IsNullOrWhiteSpace(entry.Name)) continue;
            result.ToolCalls.Add(new AgentToolCall
            {
                Id = string.IsNullOrWhiteSpace(entry.Id) ? "call_" + Guid.NewGuid().ToString("N")[..12] : entry.Id,
                Name = entry.Name,
                ArgumentsJson = entry.Args.Length == 0 ? "{}" : entry.Args.ToString()
            });
        }

        return result;
    }

    private static LlmChatResponse ParseJsonResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var result = new LlmChatResponse();

        if (root.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String)
            result.Model = modelEl.GetString();

        if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            result.Usage = ParseUsage(usageEl);

        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            return result;

        var choice = choices[0];
        if (choice.TryGetProperty("finish_reason", out var finishEl) && finishEl.ValueKind == JsonValueKind.String)
            result.FinishReason = finishEl.GetString();

        if (choice.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
        {
            if (msg.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
                result.Content = contentEl.GetString() ?? "";
            if (msg.TryGetProperty("reasoning_content", out var rcEl) && rcEl.ValueKind == JsonValueKind.String)
                result.ReasoningContent = rcEl.GetString();
            if (msg.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    var id = call.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    if (!call.TryGetProperty("function", out var fn)) continue;
                    var name = fn.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                    var args = fn.TryGetProperty("arguments", out var argsEl) ? argsEl.GetString() ?? "{}" : "{}";
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        result.ToolCalls.Add(new AgentToolCall { Id = id, Name = name, ArgumentsJson = args });
                    }
                }
            }
        }

        return result;
    }

    private static AiUsageStats ParseUsage(JsonElement usage)
    {
        static int ReadInt(JsonElement element, string name) =>
            element.TryGetProperty(name, out var prop) && prop.TryGetInt32(out var value) ? value : 0;

        var stats = new AiUsageStats
        {
            PromptTokens = ReadInt(usage, "prompt_tokens"),
            CompletionTokens = ReadInt(usage, "completion_tokens"),
            TotalTokens = ReadInt(usage, "total_tokens"),
            CacheHitTokens = ReadInt(usage, "prompt_cache_hit_tokens"),
            CacheMissTokens = ReadInt(usage, "prompt_cache_miss_tokens")
        };

        if (stats.CacheHitTokens == 0 && usage.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            stats.CacheHitTokens = ReadInt(details, "cached_tokens");
            if (stats.CacheMissTokens == 0 && stats.PromptTokens >= stats.CacheHitTokens)
                stats.CacheMissTokens = stats.PromptTokens - stats.CacheHitTokens;
        }

        return stats;
    }

    private static string FormatHttpError(HttpStatusCode status, string body)
    {
        var detail = ExtractErrorMessage(body);
        var hint = status switch
        {
            HttpStatusCode.Unauthorized => "API Key 无效或已过期，请检查设置中的密钥。",
            HttpStatusCode.PaymentRequired => "API 账户余额不足，请检查 DeepSeek 控制台额度。",
            HttpStatusCode.NotFound => "模型名称或接口地址无效（DeepSeek 推荐使用 deepseek-flash 或 deepseek-v4-pro）。",
            HttpStatusCode.TooManyRequests => "请求过于频繁或触发限流，请稍后重试。",
            _ => $"接口返回 HTTP {(int)status}。"
        };
        return string.IsNullOrWhiteSpace(detail) ? hint : $"{hint} 详情：{detail}";
    }

    private static string ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var msg))
                    return msg.GetString() ?? "";
                if (error.ValueKind == JsonValueKind.String)
                    return error.GetString() ?? "";
            }
        }
        catch (JsonException) { }
        return body.Length <= 300 ? body : body[..300];
    }

    public void Dispose()
    {
        if (ownsClient) httpClient.Dispose();
    }
}
