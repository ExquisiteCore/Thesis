using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Thesis.Core;
using Thesis.Schema;

namespace Thesis.Application.Ai;

public sealed class AgentTurnCallbacks
{
    public Action<string>? OnReasoningDelta { get; init; }
    public Action<string>? OnContentDelta { get; init; }
    public Action<string, int>? OnToolCallStreaming { get; init; }
    public Action<AgentToolTrace>? OnToolTrace { get; init; }
    public Action<AgentEditProposal>? OnProposalCreated { get; init; }
    public Action<IReadOnlyList<AgentTaskStep>>? OnPlanUpdated { get; init; }
    public Action<ThesisAgentMemory>? OnMemoryUpdated { get; init; }
    public Action? OnLiteratureUpdated { get; init; }
    public Action<AgentCriticReport>? OnCriticCompleted { get; init; }
    public Action<AiUsageStats>? OnUsageUpdated { get; init; }
}

public sealed class AgentTurnResult
{
    public required AgentMessage AssistantMessage { get; init; }
    public List<AgentEditProposal> Proposals { get; init; } = [];
    public AiUsageStats TurnUsage { get; init; } = new();
    public int ToolStepsExecuted { get; init; }
}

/// <summary>
/// Multi-step agentic orchestrator optimized for DeepSeek V4.1-Flash / V4-Pro:
/// keeps a cache-friendly static prefix, passes reasoning_content back across tool loops,
/// executes read-only tools autonomously, and emits structured diff proposals for human approval.
/// </summary>
public sealed class ThesisAgentOrchestrator(
    ILlmClient client,
    ThesisAgentToolRegistry? registry = null,
    ICnkiSearchBridge? cnkiBridge = null)
{
    private readonly ThesisAgentToolRegistry tools = registry ?? ThesisAgentToolRegistry.CreateDefault();
    private readonly ICnkiSearchBridge? cnki = cnkiBridge;

    public async Task<AgentTurnResult> RunTurnAsync(
        OpenThesisProject project,
        TemplateDesign? design,
        AiProviderSettings settings,
        string apiKey,
        AgentSessionDocument session,
        string userPrompt,
        string? activeNodeId = null,
        string? activeSelectionText = null,
        AgentTurnCallbacks? callbacks = null,
        string? latestPdfPath = null,
        bool runCriticOnProposals = false,
        bool forceCritic = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(userPrompt);

        var userMessage = new AgentMessage { Role = "user", Content = userPrompt.Trim() };
        session.Messages.Add(userMessage);
        if (session.Title == "新对话" && session.Messages.Count(m => m.Role == "user") == 1)
        {
            var compact = userPrompt.Trim().Replace('\r', ' ').Replace('\n', ' ');
            session.Title = compact.Length <= 24 ? compact : compact[..24] + "…";
        }

        var memory = AgentMemoryStore.Load(project);
        await CompactOlderHistorySemanticallyAsync(settings, apiKey, session, cancellationToken).ConfigureAwait(false);

        var toolContext = new AgentToolContext
        {
            Project = project,
            Design = design,
            Session = session,
            Memory = memory,
            ActiveNodeId = activeNodeId,
            ActiveSelectionText = activeSelectionText,
            LatestPdfPath = latestPdfPath,
            CnkiBridge = cnki,
            OnPlanUpdated = callbacks?.OnPlanUpdated,
            OnMemoryUpdated = callbacks?.OnMemoryUpdated,
            OnLiteratureUpdated = callbacks?.OnLiteratureUpdated
        };

        var workingMessages = BuildWireMessages(project, design, memory, settings, session, activeNodeId, activeSelectionText);
        var toolDefinitions = tools.GetDefinitions(includeReadOnly: settings.AllowReadOnlyToolsAutomatically);

        var turnUsage = new AiUsageStats();
        var traces = new List<AgentToolTrace>();
        var combinedReasoning = new StringBuilder();
        var finalContent = new StringBuilder();
        var maxSteps = Math.Clamp(settings.MaxToolSteps, 1, 24);
        var executedSteps = 0;
        var recentCallSignatures = new Queue<string>();
        var consecutiveFailures = 0;

        for (var step = 1; step <= maxSteps; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await client.CompleteAsync(
                new LlmChatRequest
                {
                    Settings = settings,
                    ApiKey = apiKey,
                    Messages = workingMessages,
                    Tools = toolDefinitions,
                    Stream = true
                },
                delta =>
                {
                    if (!string.IsNullOrEmpty(delta.ReasoningDelta)) callbacks?.OnReasoningDelta?.Invoke(delta.ReasoningDelta);
                    if (!string.IsNullOrEmpty(delta.ContentDelta)) callbacks?.OnContentDelta?.Invoke(delta.ContentDelta);
                    if (!string.IsNullOrEmpty(delta.ActiveToolName)) callbacks?.OnToolCallStreaming?.Invoke(delta.ActiveToolName, delta.ActiveToolArgumentsLength);
                },
                cancellationToken).ConfigureAwait(false);

            turnUsage.Add(response.Usage);
            callbacks?.OnUsageUpdated?.Invoke(turnUsage);

            if (!string.IsNullOrEmpty(response.ReasoningContent))
            {
                if (combinedReasoning.Length > 0) combinedReasoning.AppendLine("\n---");
                combinedReasoning.Append(response.ReasoningContent);
            }

            if (response.ToolCalls.Count == 0)
            {
                if (!string.IsNullOrEmpty(response.Content)) finalContent.Append(response.Content);
                break;
            }

            executedSteps++;
            // Append exact assistant tool-call turn WITH reasoning_content for DeepSeek thinking-mode continuity.
            workingMessages.Add(new AgentMessage
            {
                Role = "assistant",
                Content = response.Content,
                ReasoningContent = response.ReasoningContent,
                ToolCalls = response.ToolCalls
            });

            foreach (var call in response.ToolCalls)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var signature = $"{call.Name}:{call.ArgumentsJson}";
                var repeatedCount = recentCallSignatures.Count(s => string.Equals(s, signature, StringComparison.Ordinal));
                recentCallSignatures.Enqueue(signature);
                if (recentCallSignatures.Count > 6) recentCallSignatures.Dequeue();

                var sw = Stopwatch.StartNew();
                AgentToolExecutionResult execution;
                if (repeatedCount >= 2)
                {
                    execution = new AgentToolExecutionResult(
                        ThesisJson.Serialize(new { Error = "检测到重复调用完全相同的工具参数（Doom-Loop 护栏触发）。请直接总结已有信息或换用提案工具向作者汇报。" }),
                        $"熔断重复调用 {call.Name}",
                        Succeeded: false);
                }
                else
                {
                    var tool = tools.Resolve(call.Name);
                    if (tool is null)
                    {
                        execution = new AgentToolExecutionResult(
                            ThesisJson.Serialize(new { Error = $"Unknown tool: {call.Name}" }),
                            $"未知工具 {call.Name}",
                            Succeeded: false);
                    }
                    else
                    {
                        try
                        {
                            using var argDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                            execution = await tool.ExecuteAsync(toolContext, argDoc.RootElement, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
                        {
                            execution = new AgentToolExecutionResult(
                                ThesisJson.Serialize(new { Error = ex.Message }),
                                $"{call.Name} 参数错误：{ex.Message}",
                                Succeeded: false);
                        }
                    }
                }
                sw.Stop();
                consecutiveFailures = execution.Succeeded ? 0 : consecutiveFailures + 1;

                var trace = new AgentToolTrace
                {
                    CallId = call.Id,
                    ToolName = call.Name,
                    Summary = execution.TraceSummary,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Succeeded = execution.Succeeded
                };
                traces.Add(trace);
                callbacks?.OnToolTrace?.Invoke(trace);

                if (execution.Proposal is not null)
                {
                    callbacks?.OnProposalCreated?.Invoke(execution.Proposal);
                }

                workingMessages.Add(new AgentMessage
                {
                    Role = "tool",
                    ToolCallId = call.Id,
                    ToolName = call.Name,
                    Content = execution.OutputJson
                });
            }

            if (consecutiveFailures >= 3)
            {
                workingMessages.Add(new AgentMessage
                {
                    Role = "user",
                    Content = "系统提示：连续多次工具执行失败，请停止重试并直接向作者说明遇到的问题或给出可行建议。"
                });
            }

            if (step == maxSteps)
            {
                finalContent.Append($"已完成 {maxSteps} 步工具协作，请在下方审阅已生成的修改提案；如需继续扩展其他章节，请直接告知。");
            }
        }

        AgentCriticReport? criticReport = null;
        if ((forceCritic || (runCriticOnProposals && toolContext.Proposals.Count > 0)) && !cancellationToken.IsCancellationRequested)
        {
            var (report, criticUsage) = await RunAcademicCriticAsync(
                project, design, memory, settings, apiKey, toolContext.Proposals, cancellationToken).ConfigureAwait(false);
            if (criticUsage is not null)
            {
                turnUsage.Add(criticUsage);
                callbacks?.OnUsageUpdated?.Invoke(turnUsage);
            }
            if (report is not null)
            {
                criticReport = report;
                callbacks?.OnCriticCompleted?.Invoke(report);
            }
        }

        var assistantMessage = new AgentMessage
        {
            Role = "assistant",
            Content = finalContent.Length > 0
                ? finalContent.ToString()
                : toolContext.Proposals.Count > 0
                    ? $"已为你准备好 {toolContext.Proposals.Count} 项结构化修改提案，请在下方查看差异并决定是否应用。"
                    : "已完成分析。",
            ReasoningContent = combinedReasoning.Length > 0 ? combinedReasoning.ToString() : null,
            ToolTraces = traces,
            Proposals = [.. toolContext.Proposals],
            CriticReport = criticReport,
            Usage = turnUsage
        };

        session.Messages.Add(assistantMessage);
        session.TotalUsage.Add(turnUsage);

        return new AgentTurnResult
        {
            AssistantMessage = assistantMessage,
            Proposals = toolContext.Proposals,
            TurnUsage = turnUsage,
            ToolStepsExecuted = executedSteps
        };
    }

    public async Task<(AgentCriticReport? Report, AiUsageStats? Usage)> RunAcademicCriticAsync(
        OpenThesisProject project,
        TemplateDesign? design,
        ThesisAgentMemory memory,
        AiProviderSettings settings,
        string apiKey,
        IReadOnlyList<AgentEditProposal> draftProposals,
        CancellationToken cancellationToken = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"论文题目：{project.Document.Content.Title}");
        if (!string.IsNullOrWhiteSpace(memory.ResearchGoal)) sb.AppendLine($"研究目标：{memory.ResearchGoal}");
        if (memory.Glossary.Count > 0)
            sb.AppendLine("统一术语表：" + string.Join("；", memory.Glossary.Select(kv => $"{kv.Key}={kv.Value}")));
        if (design is not null && design.Requirements.Count > 0)
            sb.AppendLine("学校要求：" + string.Join("；", design.Requirements.Select(r => $"{r.Id}({r.Kind}, min={r.Minimum}, max={r.Maximum})")));

        if (draftProposals.Count > 0)
        {
            sb.AppendLine("\n【本次新起草的待审阅提案】");
            foreach (var p in draftProposals)
            {
                sb.AppendLine($"- 提案「{p.Title}」({p.Kind}, 目标={p.NodeLabel ?? p.NodeId ?? "全局"})");
                sb.AppendLine(p.AfterPreview);
            }
        }
        else
        {
            sb.AppendLine("\n【当前论文各章现状摘要】");
            foreach (var ch in project.Document.Content.Chapters)
            {
                var blocks = ContentEditing.Read(ch.Paragraphs, ch.Blocks, ch.Tables);
                sb.AppendLine($"## {ch.Title}（{blocks.Count} 块）");
                sb.AppendLine(AgentProposalApplier.FormatBlocksPreview(blocks, 500));
            }
        }

        try
        {
            var response = await client.CompleteAsync(
                new LlmChatRequest
                {
                    Settings = settings,
                    ApiKey = apiKey,
                    Messages =
                    [
                        new AgentMessage
                        {
                            Role = "system",
                            Content = """
                                你是严谨的高校学位论文答辩评审专家（Academic Critic），负责独立审校刚起草或已有的论文内容。
                                请严格按以下 JSON 对象格式输出（不要输出 Markdown 围栏以外的多余文字）：
                                {
                                  "summary": "一句话总体评价",
                                  "strengths": ["优点1", "优点2"],
                                  "issues": ["具体可改进问题1（指出章节、逻辑、术语一致性或待核实引文/数据）"],
                                  "suggestedNextStep": "建议作者下一步最优先微调或起草的动作"
                                }
                                """
                        },
                        new AgentMessage { Role = "user", Content = sb.ToString() }
                    ],
                    Tools = [],
                    Stream = false,
                    OverrideThinking = false,
                    MaxTokens = 1200
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var report = ParseCriticReport(response.Content);
            return (report, response.Usage);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, null);
        }
    }

    private static AgentCriticReport ParseCriticReport(string raw)
    {
        var trimmed = raw.Trim();
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            var json = trimmed[start..(end + 1)];
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var report = new AgentCriticReport
                {
                    Summary = root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? "" : "",
                    SuggestedNextStep = root.TryGetProperty("suggestedNextStep", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : ""
                };
                if (root.TryGetProperty("strengths", out var st) && st.ValueKind == JsonValueKind.Array)
                    foreach (var item in st.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } v) report.Strengths.Add(v);
                if (root.TryGetProperty("issues", out var iss) && iss.ValueKind == JsonValueKind.Array)
                    foreach (var item in iss.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } v) report.Issues.Add(v);
                if (!string.IsNullOrWhiteSpace(report.Summary) || report.Issues.Count > 0) return report;
            }
            catch (JsonException) { }
        }
        return new AgentCriticReport { Summary = trimmed };
    }

    private async Task CompactOlderHistorySemanticallyAsync(
        AiProviderSettings settings,
        string apiKey,
        AgentSessionDocument session,
        CancellationToken cancellationToken)
    {
        var dialogMessages = session.Messages.Where(m => m.Role is "user" or "assistant").ToList();
        const int keepRecent = 14;
        var compactTarget = dialogMessages.Count - keepRecent;
        if (compactTarget <= session.CompactedMessageCount) return;

        var newlyAged = dialogMessages.Skip(session.CompactedMessageCount).Take(compactTarget - session.CompactedMessageCount).ToList();
        var agedChars = newlyAged.Sum(m => m.Content.Length);

        // Trigger LLM semantic compaction when substantial uncompacted history accumulates (>= 10 messages or >= 12,000 chars).
        if (newlyAged.Count >= 10 || agedChars >= 12_000)
        {
            try
            {
                var transcript = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(session.CompactedSummary))
                {
                    transcript.AppendLine("【既有历史摘要】");
                    transcript.AppendLine(session.CompactedSummary);
                    transcript.AppendLine();
                }
                transcript.AppendLine("【新增待归档对话】");
                foreach (var item in newlyAged)
                {
                    var body = item.Content.Length <= 800 ? item.Content : item.Content[..800] + "…";
                    var statuses = item.Proposals.Count > 0
                        ? " | 提案：" + string.Join("；", item.Proposals.Select(p => $"{p.Title}({p.Status})"))
                        : "";
                    transcript.AppendLine($"[{item.Role}] {body}{statuses}");
                }

                var summaryResponse = await client.CompleteAsync(
                    new LlmChatRequest
                    {
                        Settings = settings,
                        ApiKey = apiKey,
                        Messages =
                        [
                            new AgentMessage
                            {
                                Role = "system",
                                Content = "请将以下论文协作历史压缩为不超过 600 字的结构化中文工作记忆，仅保留：1）已定稿的结构/内容决策；2）作者采纳与拒绝的偏好；3）未完成待办约定。严禁编造新事实。"
                            },
                            new AgentMessage { Role = "user", Content = transcript.ToString() }
                        ],
                        Tools = [],
                        Stream = false,
                        OverrideThinking = false,
                        MaxTokens = 700
                    },
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(summaryResponse.Content))
                {
                    session.CompactedSummary = summaryResponse.Content.Trim();
                    session.CompactedMessageCount = compactTarget;
                    session.TotalUsage.Add(summaryResponse.Usage);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fall back smoothly to deterministic compaction.
            }
        }

        CompactOlderHistoryDeterministic(session, newlyAged, compactTarget);
    }

    private static void CompactOlderHistoryDeterministic(AgentSessionDocument session, List<AgentMessage> newlyAged, int compactTarget)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(session.CompactedSummary))
        {
            sb.AppendLine(session.CompactedSummary);
        }
        foreach (var item in newlyAged)
        {
            var snippet = item.Content.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (snippet.Length > 120) snippet = snippet[..120] + "…";
            var applied = item.Proposals.Count(p => p.Status == "applied");
            var rejected = item.Proposals.Count(p => p.Status == "rejected");
            var suffix = applied > 0 || rejected > 0 ? $"（已应用 {applied} 项，已忽略 {rejected} 项）" : "";
            sb.AppendLine($"- [{item.Role}] {snippet}{suffix}");
        }
        var summary = sb.ToString().Trim();
        session.CompactedSummary = summary.Length <= 2400 ? summary : summary[^2400..];
        session.CompactedMessageCount = compactTarget;
    }

    private static List<AgentMessage> BuildWireMessages(
        OpenThesisProject project,
        TemplateDesign? design,
        ThesisAgentMemory memory,
        AiProviderSettings settings,
        AgentSessionDocument session,
        string? activeNodeId,
        string? activeSelectionText)
    {
        // Keep prefix #0 (static system prompt) + historical messages append-only so DeepSeek KV prefix cache hits stay high.
        var wire = new List<AgentMessage>
        {
            new() { Role = "system", Content = BuildStableSystemPrompt() }
        };

        var history = session.Messages.Where(m => m.Role is "user" or "assistant").TakeLast(14).ToList();
        if (history.Count == 0) return wire;

        for (var i = 0; i < history.Count - 1; i++)
        {
            var item = history[i];
            var content = item.Content;
            if (item.Role == "assistant" && item.Proposals.Count > 0)
            {
                var statuses = string.Join("；", item.Proposals.Select(p => $"{p.Title}({p.Status})"));
                content = string.IsNullOrWhiteSpace(content)
                    ? $"[提案状态：{statuses}]"
                    : $"{content}\n[提案状态：{statuses}]";
            }
            wire.Add(new AgentMessage
            {
                Role = item.Role,
                Content = content
            });
        }

        // Attach volatile per-turn context (outline, word count, memory, selection) right on the latest turn so prior prefix stays cached.
        var latest = history[^1];
        var latestContent = settings.AutoAttachProjectContext
            ? BuildProjectContextSnapshot(project, design, memory, session, activeNodeId, activeSelectionText) + "\n\n【本轮用户指令】\n" + latest.Content
            : latest.Content;
        wire.Add(new AgentMessage
        {
            Role = latest.Role,
            Content = latestContent
        });

        return wire;
    }

    /// <summary>Static system prompt kept stable at prefix #0 to maximize DeepSeek automatic context caching.</summary>
    private static string BuildStableSystemPrompt() => """
        你是 Thesis 论文工作台内置的学术写作与排版协作 Agent。

        工作流架构（Plan → Observe → Verify → Propose）：
        1. 面对多步复杂任务（如从题目生成完整大纲、按大纲起草多章、落实多条导师审稿意见），先调用 update_task_plan 建立清晰的步骤清单，并在每完成一步时更新状态。
        2. 动手修改或起草前，先调用只读工具（get_project_outline、read_section、get_template_rules、run_project_checks、search_project）获取精确事实与上下文，避免凭空猜测。
        3. 若发现论文的核心研究目标、关键专业术语中英文译法或导师明确的写作偏好，调用 update_thesis_memory 沉淀到项目长期记忆，保证全篇术语与风格一致。
        4. 所有对论文的写入都必须通过结构化提案工具（propose_outline、propose_section_blocks、propose_front_matter、propose_requirements）提交给作者审阅确认，绝不要让用户手动复制大段文本。
        5. 真实文献与学术诚信红线：撰写国内外研究现状或需要引文支撑时，先用 list_literature / search_literature 检索项目本地 PDF/BibTeX 文献库，或调用 cnki_search / cnki_detail 通过本机知网 CLI 获取真实论文与官方 GB/T 7714-2025 引文；严禁凭空编造不存在的文献作者/期刊/页码/DOI 或编造虚假实验结果数据。若本地库与知网均未找到真实依据，必须明确用【待补充真实文献】或【待填入实测数据】占位并提醒作者核实。
        6. 版面闭环诊断：当用户反馈排版越界、孤行标题、页数超标或要求复核导出 PDF 时，先调用 get_layout_audit 读取真实 PDF 审计事实，再提出针对性精简或表格调整提案。
        7. 公式规范：所有数学公式均以纯 LaTeX 源码通过 type="equation" 块提交（不要包含外层 $ 或 $$），并先调用 validate_latex 确认可无损转为 Word 原生 OMML（支持分式、根式、上下标、\left...\right、\sum/\int 等大型运算符、\hat/\bar/\vec/\overline、matrix/pmatrix/bmatrix/cases/aligned 等）。
        8. 表格规范：需要展示对比指标或实验设计时，使用 type="table" 块提供清晰表头 headers、数据行 rows 与规范表题 caption。
        9. 保护原稿对象：遇到标记为 ReadOnlyNative=true 或 Protected=true 的章节/块时，绝不覆盖，向用户说明原因并建议新建章节或先在界面解锁。
        10. 默认使用严谨、克制、客观的中文学术书面语回复（英文摘要除外）；提交提案后简明总结改动要点与建议作者重点微调之处。
        """;

    private static string BuildProjectContextSnapshot(
        OpenThesisProject project,
        TemplateDesign? design,
        ThesisAgentMemory memory,
        AgentSessionDocument session,
        string? activeNodeId,
        string? activeSelectionText)
    {
        var content = project.Document.Content;
        var sb = new StringBuilder();
        sb.AppendLine("【当前论文快照】");
        sb.AppendLine($"题目：{content.Title}");
        if (!string.IsNullOrWhiteSpace(content.Author)) sb.AppendLine($"作者：{content.Author}");
        if (design is not null) sb.AppendLine($"模板：{design.Name}（已配置 {design.Requirements.Count} 条学校要求）");
        sb.AppendLine($"全文字数：{ContentEditing.CountNonWhitespaceCharacters(content):N0} 字符");
        var litCount = LiteratureLibraryStore.Load(project).Documents.Count;
        if (litCount > 0) sb.AppendLine($"本地文献库：已导入 {litCount} 篇真实参考文献（可调用 list_literature / search_literature 检索引用）");

        if (!string.IsNullOrWhiteSpace(memory.ResearchGoal) || !string.IsNullOrWhiteSpace(memory.WritingStyle)
            || memory.Glossary.Count > 0 || memory.ReviewerPreferences.Count > 0)
        {
            sb.AppendLine("【项目长期记忆】");
            if (!string.IsNullOrWhiteSpace(memory.ResearchGoal)) sb.AppendLine($"研究目标：{memory.ResearchGoal}");
            if (!string.IsNullOrWhiteSpace(memory.WritingStyle)) sb.AppendLine($"写作风格：{memory.WritingStyle}");
            if (memory.Glossary.Count > 0)
                sb.AppendLine("统一术语：" + string.Join("；", memory.Glossary.Take(20).Select(kv => $"{kv.Key}={kv.Value}")));
            if (memory.ReviewerPreferences.Count > 0)
                sb.AppendLine("导师/规范偏好：" + string.Join("；", memory.ReviewerPreferences.Take(10)));
        }

        if (!string.IsNullOrWhiteSpace(session.CompactedSummary))
        {
            sb.AppendLine("【早期对话摘要】");
            sb.AppendLine(session.CompactedSummary);
        }

        sb.AppendLine("大纲概览：");
        foreach (var ch in content.Chapters)
        {
            var marker = ch.Id == activeNodeId ? " ← 当前选中" : "";
            sb.AppendLine($"- [{ch.Id}] {ch.Title}{marker}");
            foreach (var sec in ch.Sections)
            {
                var secMarker = sec.Id == activeNodeId ? " ← 当前选中" : "";
                sb.AppendLine($"  - [{sec.Id}] {sec.Title}{secMarker}");
            }
        }
        if (activeNodeId is "abstract.zh" or "abstract.en" or "references" or "acknowledgements")
            sb.AppendLine($"当前编辑区域：{activeNodeId}");
        if (!string.IsNullOrWhiteSpace(activeSelectionText))
        {
            var clipped = activeSelectionText.Length <= 2000 ? activeSelectionText : activeSelectionText[..2000] + "…";
            sb.AppendLine("【用户在编辑器中当前选中的文本】");
            sb.AppendLine(clipped);
        }
        return sb.ToString();
    }
}

public static class ThesisAgentPrompts
{
    public static string GenerateOutlineFromTitle(string title, string? extraGuidance = null)
    {
        var guidance = string.IsNullOrWhiteSpace(extraGuidance) ? "" : $"\n补充要求：{extraGuidance.Trim()}";
        return $"""
            请围绕论文题目《{title}》，先调用 get_project_outline 和 get_template_rules 了解现有模板与学校要求，然后调用 propose_outline 生成一份结构严谨、层次分明的完整毕业/学术论文大纲（包含 5–6 章及对应二级小节、每节核心写作要点与建议字数），便于我审阅微调后逐章撰写。{guidance}
            """;
    }

    public static string DraftCurrentSection(string nodeId, string label, string? extraGuidance = null)
    {
        var guidance = string.IsNullOrWhiteSpace(extraGuidance) ? "" : $"\n补充要求：{extraGuidance.Trim()}";
        return $"""
            请先读取整篇大纲（get_project_outline）、当前目标节点 [{nodeId}]「{label}」（read_section）以及模板要求（get_template_rules），结合上下文逻辑为「{label}」起草高质量的学术正文初稿，并通过 propose_section_blocks 提交结构化提案。
            要求：逻辑连贯、分段合理；适合处可加入三级小标题（heading3）、关键概念公式（请先 validate_latex）或对比表格（table）；涉及真实文献与实测数据时明确标注【待补充】占位，方便我后续微调。{guidance}
            """;
    }

    public static string DraftPaperFromOutline(string? extraGuidance = null)
    {
        var guidance = string.IsNullOrWhiteSpace(extraGuidance) ? "" : $"\n补充要求：{extraGuidance.Trim()}";
        return $"""
            请先调用 get_project_outline 和 get_template_rules 检查当前大纲与学校要求。
            1. 如果目前只有空占位章节（如仅有空“绪论”），请先调用 propose_outline 按论文题目生成完整大纲，并同步为中文摘要/关键词生成 propose_front_matter 提案。
            2. 如果大纲已存在，请依次对尚未填写正文（或仅有写作要点占位）的前 3 个核心章节/小节调用 propose_section_blocks 起草结构化初稿（含段落、必要公式与表格），同时补充中文摘要与关键词提案（如为空），最后告诉我下一步可以继续起草哪些剩余章节。{guidance}
            """;
    }

    public static string InlineAction(string action, string nodeId, string label, string? selectionText)
    {
        var scope = string.IsNullOrWhiteSpace(selectionText)
            ? $"当前节点 [{nodeId}]「{label}」的正文"
            : $"我在节点 [{nodeId}]「{label}」中选中的这段文本";
        return action switch
        {
            "polish" => $"请先读取 [{nodeId}]（read_section），将{scope}润色为更严谨流畅的中文学术表达，保持原意与数据不变，并通过 propose_section_blocks 提交精确修改提案。",
            "expand" => $"请先读取 [{nodeId}]（read_section），围绕{scope}从机理分析、逻辑论证与学术细节角度进行充实扩写（不要编造虚假数据或文献），并通过 propose_section_blocks 提交修改提案。",
            "condense" => $"请先读取 [{nodeId}]（read_section），对{scope}去冗余、精简压缩表达、提升信息密度，并通过 propose_section_blocks 提交修改提案。",
            "proofread" => $"请先读取 [{nodeId}]（read_section），全面检查{scope}的错别字、语病、标点、术语一致性与学术表达规范，并通过 propose_section_blocks 提交修订提案。",
            "formula" or "equation" => $"请先读取 [{nodeId}]（read_section），将{scope}涉及的数学关系整理为规范的 LaTeX 公式块，先用 validate_latex 校验通过，再通过 propose_section_blocks 插入/更新到合适位置。",
            "table" => $"请先读取 [{nodeId}]（read_section），将{scope}中的对比信息或指标整理为规范的学术三线表（含表题与清晰列头），通过 propose_section_blocks 插入到合适位置。",
            _ => $"请阅读 [{nodeId}]「{label}」并协助优化。"
        };
    }

    public static string FixProjectIssue(ProjectIssue issue) =>
        $"""
        内容与模板预检报告了以下问题，请协助定位并给出可直接应用的修复提案：
        - 级别：{issue.SeverityLabel}
        - 标题：{issue.Title}
        - 详情：{issue.Message}
        - 关联节点：{issue.NodeId ?? "全局"}
        请先用只读工具核实上下文（如公式语法错误请验证修复后的 LaTeX），再通过合适的提案工具提交修复建议。
        """;

    public static string ExtractTemplateRequirements() =>
        """
        请调用 get_template_rules 与 get_project_outline，仔细阅读当前模板的识别说明（Notes）与已有规则，提取出明确可量化的学校内容要求（如摘要/结论字数范围、中英文关键词数量、期刊参考文献篇数、必含条款文本），并通过 propose_requirements 提交可审阅的规则草案。
        """;

    public static string CritiquePaper() =>
        """
        请以高校学位论文答辩评审专家视角，先调用 get_project_outline、get_template_rules、run_project_checks 与 list_literature，并抽查各核心章节正文（read_section），重点审查：
        1. 论文整体逻辑闭环（题目→研究问题→方法→实验→结论是否前后呼应）；
        2. 全篇术语、符号与中英文缩略语一致性；
        3. 引文依据是否充分（若本地库或知网可补充真实文献，请一并指出或检索）；
        4. 是否满足学校模板的内容要求与字数标准。
        若发现明确可落地的修改点，请直接提交结构化修订提案（propose_section_blocks / propose_front_matter）。
        """;

    public static string AuditPdfLayout() =>
        """
        请先调用 get_layout_audit 读取最新导出校样 PDF 的真实版面诊断报告，并结合 get_project_outline 和相关章节正文（read_section），分析是否存在孤行标题、表格或文字越界、目录页码不一致或篇幅失衡问题；针对能通过文字精简、拆分长表或调整段落解决的问题，直接提交可审阅的结构化修订提案。
        """;

    public static string ApplyReviewerComments(string comments) =>
        $"""
        以下是导师/审稿人的修改意见，请你：
        1. 使用 get_project_outline、search_project 与 read_section 精准定位每条意见对应的章节与段落；
        2. 针对每条意见分别调用 propose_section_blocks 或 propose_front_matter 提交结构化修订提案（每条提案清晰标明回应哪一条审稿意见）；
        3. 若某条意见需要作者补充真实实验数据或文献，在总结中明确列出待人工补充清单。

        【导师审稿意见】
        {comments.Trim()}
        """;
}
