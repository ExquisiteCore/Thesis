using System.Collections.ObjectModel;
using Thesis.Application;
using Thesis.Application.Ai;
using Thesis.Schema;

namespace Thesis.Gui.ViewModels;

public sealed partial class WorkspaceViewModel
{
    private ILlmClient? llmClient;
    private bool ownsLlmClient;
    private IAiSecretStore? secretStore;
    private ICnkiSearchBridge? cnkiBridge;
    private CancellationTokenSource? agentJob;
    private bool agentRunning;
    private string agentStreamingReasoning = "";
    private string agentStreamingContent = "";
    private string agentStatusText = "配置 DeepSeek API Key 后，即可由题目生成大纲、逐章起草、润色与审稿。";

    public event EventHandler? AgentStateChanged;
    public event EventHandler? AgentStreamUpdated;

    public ObservableCollection<AgentSessionSummary> AgentSessions { get; } = [];
    public ObservableCollection<AgentTaskStep> AgentTaskPlan { get; } = [];
    public ObservableCollection<AgentToolTrace> LiveToolTraces { get; } = [];
    public ObservableCollection<AgentEditProposal> LiveProposals { get; } = [];
    public ObservableCollection<LiteratureDocument> Literature { get; } = [];
    public AgentSessionDocument? CurrentAgentSession { get; private set; }
    public ThesisAgentMemory AgentMemory { get; private set; } = new();

    public bool IsAgentRunning
    {
        get => agentRunning;
        private set
        {
            agentRunning = value;
            Notify();
            Notify(nameof(CanSendAgentPrompt));
            Notify(nameof(CanCancelAgent));
            AgentStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool CanSendAgentPrompt => HasProject && !IsAgentRunning;
    public bool CanCancelAgent => agentJob is { IsCancellationRequested: false };
    public string AgentStreamingReasoning => agentStreamingReasoning;
    public string AgentStreamingContent => agentStreamingContent;
    public string AgentStatusText
    {
        get => agentStatusText;
        private set { agentStatusText = value; Notify(); AgentStateChanged?.Invoke(this, EventArgs.Empty); }
    }

    public bool HasEffectiveApiKey => SecretStore.ResolveEffectiveApiKey(Preferences.Ai, out _) is not null;

    public string ApiKeySourceLabel
    {
        get
        {
            _ = SecretStore.ResolveEffectiveApiKey(Preferences.Ai, out var source);
            return source switch
            {
                "local" => "已通过本机 DPAPI 加密保存",
                "memory" => "测试密钥已载入",
                _ when source.StartsWith("env:", StringComparison.Ordinal) => $"使用环境变量 {source["env:".Length..]}",
                _ => "尚未配置 API Key"
            };
        }
    }

    public string AgentUsageSummary
    {
        get
        {
            var usage = CurrentAgentSession?.TotalUsage;
            if (usage is null || usage.TotalTokens == 0)
                return $"模型：{Preferences.Ai.Model} · {(Preferences.Ai.EnableThinking ? "深度思考已开" : "极速模式")}";

            var hitPercent = usage.PromptTokens > 0 ? $" · 缓存命中 {usage.CacheHitRate * 100:0}%" : "";
            var cost = DeepSeekPresets.EstimateCostUsd(Preferences.Ai.Model, usage);
            var costText = cost.HasValue ? $" · 约 ${cost.Value:0.0000}" : "";
            return $"{Preferences.Ai.Model} · {usage.TotalTokens:N0} tokens{hitPercent}{costText}";
        }
    }

    public string AgentMemorySummary
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(AgentMemory.ResearchGoal)) parts.Add("已记录研究目标");
            if (AgentMemory.Glossary.Count > 0) parts.Add($"术语 {AgentMemory.Glossary.Count} 条");
            if (AgentMemory.ReviewerPreferences.Count > 0) parts.Add($"偏好 {AgentMemory.ReviewerPreferences.Count} 条");
            return parts.Count == 0 ? "尚未沉淀项目长期记忆（Agent 会在写作中自动记录术语与偏好）" : string.Join(" · ", parts);
        }
    }

    private IAiSecretStore SecretStore => secretStore ??= new LocalAiSecretStore(
        userDataDirectory is null ? null : Path.Combine(userDataDirectory, "ai-secrets.dat"));

    private ILlmClient LlmClient
    {
        get
        {
            if (llmClient is null)
            {
                llmClient = new OpenAiCompatibleLlmClient();
                ownsLlmClient = true;
            }
            return llmClient;
        }
    }

    public void ConfigureAgentRuntime(
        ILlmClient? customClient = null,
        IAiSecretStore? customSecretStore = null,
        ICnkiSearchBridge? customCnkiBridge = null)
    {
        if (customClient is not null)
        {
            if (ownsLlmClient && llmClient is IDisposable disposable) disposable.Dispose();
            llmClient = customClient;
            ownsLlmClient = false;
        }
        if (customSecretStore is not null) secretStore = customSecretStore;
        if (customCnkiBridge is not null) cnkiBridge = customCnkiBridge;
        Notify(nameof(HasEffectiveApiKey));
        Notify(nameof(ApiKeySourceLabel));
    }

    private ICnkiSearchBridge CnkiBridge => cnkiBridge ??= new ProcessCnkiSearchBridge();

    public Task<(bool Available, string VersionOrError)> ProbeCnkiAsync(CancellationToken cancellationToken = default) =>
        CnkiBridge.ProbeAsync(cancellationToken);

    public Task<CnkiSearchOutcome> SearchCnkiAsync(CnkiSearchRequest request, CancellationToken cancellationToken = default) =>
        CnkiBridge.SearchAsync(request, cancellationToken);

    public Task<CnkiDetailOutcome> GetCnkiDetailAsync(string paperUrl, CancellationToken cancellationToken = default) =>
        CnkiBridge.GetDetailAsync(paperUrl, cancellationToken);

    public async Task<IReadOnlyList<LiteratureDocument>> ImportLiteratureAsync(string sourcePath)
    {
        if (opened is null) throw new InvalidOperationException("请先打开论文项目。");
        var imported = await Task.Run(() => LiteratureLibraryStore.Import(opened, sourcePath));
        RefreshLiteratureList();
        AgentStatusText = $"已导入 {imported.Count} 篇文献资料，Agent 写作时可直接检索并生成真实引文。";
        AgentStateChanged?.Invoke(this, EventArgs.Empty);
        return imported;
    }

    public LiteratureDocument? SaveCnkiPaperToLibrary(CnkiPaperEntry entry, string? abstractText = null)
    {
        if (opened is null) return null;
        var saved = LiteratureLibraryStore.AddOrUpdateFromCnki(
            opened, entry.Title, entry.Authors, entry.Year, entry.Source, entry.Citation, abstractText, entry.Url);
        RefreshLiteratureList();
        AgentStatusText = $"已收藏知网论文《{saved.Title}》到本地文献库。";
        AgentStateChanged?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    public void UpdateLiteratureMetadata(string documentId, string title, string authors, string year, string venue, string? citation = null)
    {
        if (opened is null) return;
        if (LiteratureLibraryStore.UpdateMetadata(opened, documentId, title, authors, year, venue, citation))
        {
            RefreshLiteratureList();
            AgentStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RemoveLiterature(string documentId)
    {
        if (opened is null) return;
        if (LiteratureLibraryStore.Remove(opened, documentId))
        {
            RefreshLiteratureList();
            AgentStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task AppendCitationToReferencesAsync(string citation)
    {
        if (opened is null || string.IsNullOrWhiteSpace(citation)) return;
        var clean = citation.Trim();
        if (opened.Document.Content.References.Contains(clean, StringComparer.OrdinalIgnoreCase))
        {
            AgentStatusText = "该条参考文献已在论文参考文献列表中。";
            return;
        }
        await SaveAsync();
        ProjectHistoryStore.Checkpoint(opened);
        Remember();
        opened.Document.Content.References.Add(clean);
        Changed();
        NotifyAll();
        ContentReloaded?.Invoke(this, EventArgs.Empty);
        await SaveAsync();
        AgentStatusText = "已将规范引文添加到「参考文献」章节。";
        Status = AgentStatusText;
    }

    public (string BeforeFull, string AfterFull, IReadOnlyList<AgentDiffLine> Lines) ComputeProposalDiff(AgentEditProposal proposal)
    {
        var (before, after) = AgentProposalDiff.BuildFullComparison(opened?.Document, Design, proposal);
        return (before, after, AgentProposalDiff.ComputeLineDiff(before, after));
    }

    public void SaveAiSettings(AiProviderSettings settings, string? newApiKey = null, bool clearStoredKey = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Preferences.Ai = ThesisJson.Clone(settings);
        Preferences.Save();
        if (clearStoredKey)
        {
            SecretStore.SaveApiKey(Preferences.Ai.Provider, null);
        }
        else if (!string.IsNullOrWhiteSpace(newApiKey))
        {
            SecretStore.SaveApiKey(Preferences.Ai.Provider, newApiKey);
        }
        Notify(nameof(HasEffectiveApiKey));
        Notify(nameof(ApiKeySourceLabel));
        Notify(nameof(AgentUsageSummary));
        AgentStatusText = HasEffectiveApiKey
            ? $"已保存 AI 设置（{Preferences.Ai.Model}）。"
            : "已保存设置；请填写 API Key 或设置 DEEPSEEK_API_KEY 环境变量。";
    }

    public Task<LlmConnectionCheckResult> TestAiConnectionAsync(AiProviderSettings settings, string? overrideApiKey = null, CancellationToken cancellationToken = default)
    {
        var key = !string.IsNullOrWhiteSpace(overrideApiKey)
            ? overrideApiKey.Trim()
            : SecretStore.ResolveEffectiveApiKey(settings, out _);
        if (string.IsNullOrWhiteSpace(key))
        {
            return Task.FromResult(new LlmConnectionCheckResult(false, "请先填写 API Key 或配置环境变量 DEEPSEEK_API_KEY。", 0));
        }

        return LlmClient.TestConnectionAsync(settings, key, cancellationToken);
    }

    public void LoadAgentSessions()
    {
        AgentSessions.Clear();
        AgentTaskPlan.Clear();
        LiveToolTraces.Clear();
        LiveProposals.Clear();
        Literature.Clear();
        CurrentAgentSession = null;
        AgentMemory = new ThesisAgentMemory();
        if (opened is null)
        {
            Notify(nameof(AgentUsageSummary));
            Notify(nameof(AgentMemorySummary));
            AgentStateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        AgentMemory = AgentMemoryStore.Load(opened);
        RefreshLiteratureList();
        foreach (var summary in AgentSessionStore.List(opened)) AgentSessions.Add(summary);
        if (AgentSessions.Count > 0)
        {
            CurrentAgentSession = AgentSessionStore.Load(opened, AgentSessions[0].Id) ?? new AgentSessionDocument();
        }
        else
        {
            CurrentAgentSession = new AgentSessionDocument();
        }

        SyncTaskPlanCollection();
        Notify(nameof(AgentUsageSummary));
        Notify(nameof(AgentMemorySummary));
        AgentStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void NewAgentSession()
    {
        if (IsAgentRunning) return;
        CurrentAgentSession = new AgentSessionDocument();
        AgentTaskPlan.Clear();
        LiveToolTraces.Clear();
        LiveProposals.Clear();
        agentStreamingReasoning = "";
        agentStreamingContent = "";
        AgentStatusText = "已开始新对话。可以直接要求从题目生成大纲、起草当前章节或分析审稿意见。";
        Notify(nameof(AgentUsageSummary));
        AgentStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SwitchAgentSession(string sessionId)
    {
        if (opened is null || IsAgentRunning) return;
        var loaded = AgentSessionStore.Load(opened, sessionId);
        if (loaded is null) return;
        CurrentAgentSession = loaded;
        SyncTaskPlanCollection();
        LiveToolTraces.Clear();
        LiveProposals.Clear();
        Notify(nameof(AgentUsageSummary));
        AgentStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DeleteAgentSession(string sessionId)
    {
        if (opened is null || IsAgentRunning) return;
        AgentSessionStore.Delete(opened, sessionId);
        var wasCurrent = CurrentAgentSession?.Id == sessionId;
        RefreshAgentSessionList();
        if (wasCurrent)
        {
            CurrentAgentSession = AgentSessions.Count > 0
                ? AgentSessionStore.Load(opened, AgentSessions[0].Id) ?? new AgentSessionDocument()
                : new AgentSessionDocument();
            SyncTaskPlanCollection();
        }
        Notify(nameof(AgentUsageSummary));
        AgentStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearAgentMemory()
    {
        if (opened is null) return;
        AgentMemory = new ThesisAgentMemory();
        AgentMemoryStore.Save(opened, AgentMemory);
        Notify(nameof(AgentMemorySummary));
        AgentStatusText = "已清空当前项目的 AI 长期记忆。";
    }

    public Task<AgentTurnResult?> GenerateOutlineFromTitleAsync(string? extraGuidance = null)
    {
        var title = string.IsNullOrWhiteSpace(Title) ? "未命名论文" : Title;
        return SendAgentPromptAsync(ThesisAgentPrompts.GenerateOutlineFromTitle(title, extraGuidance));
    }

    public Task<AgentTurnResult?> DraftCurrentSectionAsync(string? extraGuidance = null)
    {
        if (Selected is null) return Task.FromResult<AgentTurnResult?>(null);
        return SendAgentPromptAsync(ThesisAgentPrompts.DraftCurrentSection(Selected.Id, Selected.Label.Trim(), extraGuidance));
    }

    public Task<AgentTurnResult?> DraftPaperFromOutlineAsync(string? extraGuidance = null) =>
        SendAgentPromptAsync(ThesisAgentPrompts.DraftPaperFromOutline(extraGuidance), runCriticOnProposals: true);

    public Task<AgentTurnResult?> CritiquePaperWithAiAsync() =>
        SendAgentPromptAsync(ThesisAgentPrompts.CritiquePaper(), runCriticOnProposals: true, forceCritic: true);

    public Task<AgentTurnResult?> AuditLayoutWithAiAsync() =>
        SendAgentPromptAsync(ThesisAgentPrompts.AuditPdfLayout());

    public Task<AgentTurnResult?> RunInlineAiActionAsync(string action, string? selectionText = null)
    {
        if (Selected is null) return Task.FromResult<AgentTurnResult?>(null);
        return SendAgentPromptAsync(ThesisAgentPrompts.InlineAction(action, Selected.Id, Selected.Label.Trim(), selectionText), selectionText);
    }

    public Task<AgentTurnResult?> FixIssueWithAiAsync(ProjectIssue issue) =>
        SendAgentPromptAsync(ThesisAgentPrompts.FixProjectIssue(issue));

    public Task<AgentTurnResult?> ExtractTemplateRequirementsWithAiAsync() =>
        SendAgentPromptAsync(ThesisAgentPrompts.ExtractTemplateRequirements());

    public Task<AgentTurnResult?> ReviewAdvisorCommentsWithAiAsync(string comments) =>
        SendAgentPromptAsync(ThesisAgentPrompts.ApplyReviewerComments(comments), runCriticOnProposals: true);

    public async Task<AgentTurnResult?> SendAgentPromptAsync(
        string prompt,
        string? selectionText = null,
        bool runCriticOnProposals = false,
        bool forceCritic = false)
    {
        if (opened is null || IsAgentRunning || string.IsNullOrWhiteSpace(prompt)) return null;
        var apiKey = SecretStore.ResolveEffectiveApiKey(Preferences.Ai, out _);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            AgentStatusText = "尚未配置 API Key，请先在左侧「设置」页填入 DeepSeek API Key。";
            return null;
        }

        CurrentAgentSession ??= new AgentSessionDocument();
        IsAgentRunning = true;
        agentStreamingReasoning = "";
        agentStreamingContent = "";
        LiveToolTraces.Clear();
        LiveProposals.Clear();
        agentJob = new CancellationTokenSource();
        Notify(nameof(CanCancelAgent));
        AgentStatusText = $"正在调用 {Preferences.Ai.Model} 思考与分析…";

        var projectSnapshot = opened with { Document = ThesisJson.Clone(opened.Document) };
        var designSnapshot = Design is null ? null : ThesisJson.Clone(Design);
        var activeNode = Selected?.Id;
        var uiContext = SynchronizationContext.Current;
        void PostUi(Action action)
        {
            if (uiContext is not null) uiContext.Post(_ => action(), null);
            else action();
        }

        try
        {
            var orchestrator = new ThesisAgentOrchestrator(LlmClient, cnkiBridge: CnkiBridge);
            var callbacks = new AgentTurnCallbacks
            {
                OnReasoningDelta = delta => PostUi(() =>
                {
                    agentStreamingReasoning += delta;
                    AgentStreamUpdated?.Invoke(this, EventArgs.Empty);
                }),
                OnContentDelta = delta => PostUi(() =>
                {
                    agentStreamingContent += delta;
                    AgentStreamUpdated?.Invoke(this, EventArgs.Empty);
                }),
                OnToolCallStreaming = (toolName, argChars) => PostUi(() =>
                {
                    AgentStatusText = argChars > 0
                        ? $"正在起草结构化参数（{toolName} · 已接收 {argChars:N0} 字符）…"
                        : $"准备调用工具：{toolName}…";
                }),
                OnToolTrace = trace => PostUi(() =>
                {
                    LiveToolTraces.Add(trace);
                    AgentStatusText = $"执行工具：{trace.Summary}";
                    AgentStreamUpdated?.Invoke(this, EventArgs.Empty);
                }),
                OnProposalCreated = proposal => PostUi(() =>
                {
                    LiveProposals.Add(proposal);
                    AgentStreamUpdated?.Invoke(this, EventArgs.Empty);
                }),
                OnPlanUpdated = steps => PostUi(() =>
                {
                    AgentTaskPlan.Clear();
                    foreach (var step in steps) AgentTaskPlan.Add(step);
                    AgentStreamUpdated?.Invoke(this, EventArgs.Empty);
                }),
                OnMemoryUpdated = memory => PostUi(() =>
                {
                    AgentMemory = memory;
                    Notify(nameof(AgentMemorySummary));
                }),
                OnLiteratureUpdated = () => PostUi(RefreshLiteratureList),
                OnCriticCompleted = _ => PostUi(() => AgentStatusText = "答辩评审审校（Academic Critic）已完成。"),
                OnUsageUpdated = _ => PostUi(() => Notify(nameof(AgentUsageSummary)))
            };

            var result = await Task.Run(() => orchestrator.RunTurnAsync(
                projectSnapshot,
                designSnapshot,
                Preferences.Ai,
                apiKey,
                CurrentAgentSession,
                prompt,
                activeNode,
                selectionText,
                callbacks,
                latestPdfPath: PdfPath,
                runCriticOnProposals: runCriticOnProposals,
                forceCritic: forceCritic,
                cancellationToken: agentJob.Token), agentJob.Token);

            AgentSessionStore.Save(opened, CurrentAgentSession);
            RefreshAgentSessionList();
            SyncTaskPlanCollection();
            AgentStatusText = result.Proposals.Count > 0
                ? $"完成 · 生成 {result.Proposals.Count} 项待审阅提案，请查看差异后确认应用。"
                : "完成。";
            Notify(nameof(AgentUsageSummary));
            return result;
        }
        catch (OperationCanceledException)
        {
            AgentStatusText = "已取消本次 AI 任务。";
            return null;
        }
        catch (Exception ex)
        {
            AgentStatusText = "AI 调用失败：" + ex.GetBaseException().Message;
            ShowError(ex);
            return null;
        }
        finally
        {
            agentJob?.Dispose();
            agentJob = null;
            IsAgentRunning = false;
            Notify(nameof(CanCancelAgent));
            AgentStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void CancelAgent()
    {
        if (!CanCancelAgent) return;
        agentJob!.Cancel();
        Notify(nameof(CanCancelAgent));
        AgentStatusText = "正在取消 AI 任务…";
    }

    public Task<ProposalApplyOutcome> ApplyAgentProposalAsync(AgentEditProposal proposal, bool ignoreStaleCheck = false) =>
        ApplyAgentProposalWithSelectionAsync(proposal, null, ignoreStaleCheck);

    public async Task<ProposalApplyOutcome> ApplyAgentProposalWithSelectionAsync(
        AgentEditProposal proposal,
        IReadOnlySet<int>? selectedBlockIndices,
        bool ignoreStaleCheck = false)
    {
        if (opened is null || IsBusy) return new(false, "当前项目不可编辑或正有其他任务运行。");
        await SaveAsync();
        ProjectHistoryStore.Checkpoint(opened);
        Remember();

        var effectiveProposal = selectedBlockIndices is not null && proposal.Kind == "sectionBlocks"
            ? AgentProposalDiff.CloneWithSelectedBlocks(proposal, selectedBlockIndices)
            : proposal;

        var workingDesign = Design is null ? null : ThesisJson.Clone(Design);
        var outcome = AgentProposalApplier.Apply(opened.Document, workingDesign, effectiveProposal, ignoreStaleCheck);
        if (!outcome.Applied)
        {
            proposal.Status = effectiveProposal.Status;
            proposal.StatusMessage = effectiveProposal.StatusMessage;
            AgentStatusText = outcome.Message;
            AgentStateChanged?.Invoke(this, EventArgs.Empty);
            return outcome;
        }

        proposal.Status = "applied";
        proposal.StatusMessage = selectedBlockIndices is not null
            ? $"已应用选中的 {selectedBlockIndices.Count} 个内容块。"
            : outcome.Message;

        if (outcome.ModifiedTemplateDesign && workingDesign is not null)
        {
            await UseDesignAsync(workingDesign);
        }

        if (outcome.ModifiedContent)
        {
            RebuildOutline(outcome.SelectNodeId ?? Selected?.Id);
            Changed();
            NotifyAll();
            ContentReloaded?.Invoke(this, EventArgs.Empty);
            await SaveAsync();
        }

        if (CurrentAgentSession is not null)
        {
            AgentSessionStore.Save(opened, CurrentAgentSession);
        }
        AgentStatusText = proposal.StatusMessage ?? outcome.Message;
        Status = AgentStatusText;
        AgentStateChanged?.Invoke(this, EventArgs.Empty);
        return outcome;
    }

    public async Task<(int Applied, int Skipped)> ApplyAllPendingProposalsAsync(IEnumerable<AgentEditProposal> proposals)
    {
        var applied = 0;
        var skipped = 0;
        foreach (var proposal in proposals.Where(p => p.Status == "pending").ToList())
        {
            // When multiple proposals target different chapters in one turn, outline changes update hashes; allow section proposals sequentially.
            var outcome = await ApplyAgentProposalAsync(proposal, ignoreStaleCheck: applied > 0 && proposal.Kind == "sectionBlocks");
            if (outcome.Applied) applied++;
            else skipped++;
        }
        AgentStatusText = $"批量应用完成：成功 {applied} 项{(skipped > 0 ? $"，跳过 {skipped} 项" : "")}。可通过「恢复上次大纲快照」或历史页回退。";
        return (applied, skipped);
    }

    public void RejectAgentProposal(AgentEditProposal proposal)
    {
        proposal.Status = "rejected";
        proposal.StatusMessage = "已忽略该提案。";
        if (opened is not null && CurrentAgentSession is not null)
        {
            AgentSessionStore.Save(opened, CurrentAgentSession);
        }
        AgentStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshAgentSessionList()
    {
        AgentSessions.Clear();
        if (opened is null) return;
        foreach (var item in AgentSessionStore.List(opened)) AgentSessions.Add(item);
    }

    private void RefreshLiteratureList()
    {
        Literature.Clear();
        if (opened is null) return;
        foreach (var doc in LiteratureLibraryStore.Load(opened).Documents) Literature.Add(doc);
    }

    private void SyncTaskPlanCollection()
    {
        AgentTaskPlan.Clear();
        if (CurrentAgentSession is null) return;
        foreach (var step in CurrentAgentSession.TaskPlan) AgentTaskPlan.Add(step);
    }

    private void DisposeAgent()
    {
        agentJob?.Cancel();
        agentJob?.Dispose();
        agentJob = null;
        if (ownsLlmClient && llmClient is IDisposable disposable)
        {
            disposable.Dispose();
            llmClient = null;
        }
    }
}
