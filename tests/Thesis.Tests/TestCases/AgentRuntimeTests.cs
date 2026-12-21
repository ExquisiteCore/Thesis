using System.Net;
using System.Text;
using System.Text.Json;
using Thesis.Application;
using Thesis.Application.Ai;
using Thesis.Core;
using Thesis.Gui.ViewModels;
using Thesis.Schema;
using Xunit;

namespace Thesis.Tests;

public sealed class AgentRuntimeTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "thesis-agent-" + Guid.NewGuid().ToString("N"));
    public AgentRuntimeTests() => Directory.CreateDirectory(directory);
    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private OpenThesisProject CreateSampleProject(string fileName, string title, string author)
    {
        var projectPath = Path.Combine(directory, fileName);
        return ThesisProjectStore.Create(projectPath, new ThesisProject
        {
            Content = new ThesisContent
            {
                Title = title,
                Author = author,
                Chapters = [new ThesisChapterContent { Title = "第1章 绪论", Blocks = [new ThesisContentBlock { Text = "初始内容" }] }]
            }
        });
    }

    [Fact]
    public async Task DeepSeekClientStreamsThinkingToolCallsAndPreservesReasoningContent()
    {
        string? capturedBody = null;
        string? capturedAuth = null;
        var sse = string.Join("\n",
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"先检查论文大纲\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"，再制定计划。\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"我先读取大纲。\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"get_project_outline\",\"arguments\":\"{\"}}]}}]}",
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}",
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":200,\"total_tokens\":1200,\"prompt_cache_hit_tokens\":800,\"prompt_cache_miss_tokens\":200}}",
            "data: [DONE]",
            "");

        using var handler = new StubHttpHandler(async (req, ct) =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });
        using var client = new OpenAiCompatibleLlmClient(handler);

        var streamedReasoning = new StringBuilder();
        var streamedContent = new StringBuilder();
        var request = new LlmChatRequest
        {
            Settings = new AiProviderSettings
            {
                Provider = "deepseek",
                BaseUrl = "https://api.deepseek.com",
                Model = "deepseek-flash",
                EnableThinking = true,
                ReasoningEffort = "high"
            },
            ApiKey = "sk-secret-key",
            Messages =
            [
                new AgentMessage { Role = "system", Content = "system" },
                new AgentMessage { Role = "user", Content = "hi" },
                new AgentMessage
                {
                    Role = "assistant",
                    Content = "",
                    ReasoningContent = "prior thought",
                    ToolCalls = [new AgentToolCall { Id = "call_prev", Name = "get_project_outline", ArgumentsJson = "{}" }]
                },
                new AgentMessage { Role = "tool", ToolCallId = "call_prev", ToolName = "get_project_outline", Content = "{}" }
            ],
            Tools = [new LlmToolDefinition { Name = "get_project_outline", Description = "read outline" }]
        };

        var response = await client.CompleteAsync(request, delta =>
        {
            if (delta.ReasoningDelta is not null) streamedReasoning.Append(delta.ReasoningDelta);
            if (delta.ContentDelta is not null) streamedContent.Append(delta.ContentDelta);
        });

        Assert.Equal("Bearer sk-secret-key", capturedAuth);
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        Assert.Equal("deepseek-flash", root.GetProperty("model").GetString());
        Assert.Equal("enabled", root.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("high", root.GetProperty("reasoning_effort").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        var assistantMsg = root.GetProperty("messages")[2];
        Assert.Equal("prior thought", assistantMsg.GetProperty("reasoning_content").GetString());

        Assert.Equal("先检查论文大纲，再制定计划。", response.ReasoningContent);
        Assert.Equal(response.ReasoningContent, streamedReasoning.ToString());
        Assert.Equal("我先读取大纲。", response.Content);
        Assert.Equal(response.Content, streamedContent.ToString());
        var toolCall = Assert.Single(response.ToolCalls);
        Assert.Equal("call_1", toolCall.Id);
        Assert.Equal("get_project_outline", toolCall.Name);
        Assert.Equal("{}", toolCall.ArgumentsJson);
        Assert.Equal(1000, response.Usage.PromptTokens);
        Assert.Equal(800, response.Usage.CacheHitTokens);
        Assert.Equal(0.8, response.Usage.CacheHitRate, 3);
        Assert.True(DeepSeekPresets.EstimateCostUsd("deepseek-flash", response.Usage) > 0d);
    }

    [Fact]
    public async Task CustomOpenAiEndpointOmitsDeepSeekOnlyFields()
    {
        string? capturedBody = null;
        var json = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"OK\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"total_tokens\":12}}";
        using var handler = new StubHttpHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        using var client = new OpenAiCompatibleLlmClient(handler);
        var response = await client.CompleteAsync(new LlmChatRequest
        {
            Settings = new AiProviderSettings { Provider = "custom", BaseUrl = "https://api.example.com/v1", Model = "gpt-4.1", EnableThinking = true },
            ApiKey = "sk-custom",
            Messages = [new AgentMessage { Role = "user", Content = "ping" }],
            Tools = [],
            Stream = false
        });

        Assert.Equal("OK", response.Content);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.False(doc.RootElement.TryGetProperty("thinking", out _));
        Assert.False(doc.RootElement.TryGetProperty("reasoning_effort", out _));
    }

    [Fact]
    public void SecretStoreProtectsApiKeyAndWorkspacePreferencesNeverPersistSecrets()
    {
        var secretPath = Path.Combine(directory, "ai-secrets.dat");
        var secret = "sk-deepseek-super-secret-value-12345";
        var store = new LocalAiSecretStore(secretPath);
        store.SaveApiKey("deepseek", secret);

        Assert.True(File.Exists(secretPath));
        var rawFile = File.ReadAllText(secretPath);
        Assert.DoesNotContain(secret, rawFile, StringComparison.Ordinal);

        var reloaded = new LocalAiSecretStore(secretPath);
        Assert.Equal(secret, reloaded.ReadApiKey("deepseek"));
        Assert.Equal(secret, reloaded.ResolveEffectiveApiKey(new AiProviderSettings { Provider = "deepseek" }, out var source));
        Assert.Equal("local", source);

        var prefs = new WorkspacePreferences { Ai = new AiProviderSettings { Provider = "deepseek", Model = "deepseek-flash" } };
        var prefsJson = ThesisJson.Serialize(prefs);
        Assert.DoesNotContain("ApiKey", prefsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secret, prefsJson, StringComparison.Ordinal);

        reloaded.SaveApiKey("deepseek", null);
        Assert.Null(reloaded.ReadApiKey("deepseek"));

        // Also exercise the cross-platform AES-256-GCM path (used on Linux/macOS CI).
        var aesPath = Path.Combine(directory, "ai-secrets-aes.dat");
        var aesStore = new LocalAiSecretStore(aesPath, useDpapi: false);
        aesStore.SaveApiKey("deepseek", secret);
        Assert.DoesNotContain(secret, File.ReadAllText(aesPath), StringComparison.Ordinal);
        Assert.Equal(secret, new LocalAiSecretStore(aesPath, useDpapi: false).ReadApiKey("deepseek"));
    }

    [Fact]
    public async Task OrchestratorRunsMultiStepPlanOutlineMemoryAndSectionProposalFlow()
    {
        var project = CreateSampleProject("thesis.thesis.json", "基于深度学习的智能交通预测研究", "张三");
        var chapterId = project.Document.Content.Chapters[0].Id;
        var session = new AgentSessionDocument();
        var mockClient = new ScriptedLlmClient(
            // Step 1: update plan + inspect outline + store memory + propose outline
            req =>
            {
                Assert.Contains("基于深度学习的智能交通预测研究", req.Messages.First(m => m.Role == "user").Content, StringComparison.Ordinal);
                return new LlmChatResponse
                {
                    ReasoningContent = "先制定计划、查看现有结构、沉淀研究目标，并提出结构化大纲。",
                    ToolCalls =
                    [
                        new AgentToolCall
                        {
                            Id = "c1",
                            Name = "update_task_plan",
                            ArgumentsJson = """{"steps":[{"title":"规划论文大纲","status":"in_progress"},{"title":"起草绪论","status":"pending"}]}"""
                        },
                        new AgentToolCall { Id = "c2", Name = "get_project_outline", ArgumentsJson = "{}" },
                        new AgentToolCall
                        {
                            Id = "c3",
                            Name = "update_thesis_memory",
                            ArgumentsJson = """{"researchGoal":"构建高精度时空图神经网络交通流预测模型","glossary":{"STGNN":"时空图神经网络"}}"""
                        },
                        new AgentToolCall
                        {
                            Id = "c4",
                            Name = "propose_outline",
                            ArgumentsJson = """{"title":"生成5章标准学位论文大纲","rationale":"围绕时空图神经网络构建标准学位论文结构","replaceExisting":true,"chapters":[{"title":"第1章 绪论","sections":[{"title":"1.1 研究背景与意义"},{"title":"1.2 国内外研究现状"}]},{"title":"第2章 相关理论与方法","sections":[{"title":"2.1 时空图神经网络"}]}]}"""
                        }
                    ],
                    Usage = new AiUsageStats { PromptTokens = 500, CompletionTokens = 150, TotalTokens = 650, CacheHitTokens = 300 }
                };
            },
            // Step 2: verify reasoning_content was passed back in tool loop, validate latex, propose blocks
            req =>
            {
                var priorAssistant = req.Messages.Last(m => m.Role == "assistant");
                Assert.Equal("先制定计划、查看现有结构、沉淀研究目标，并提出结构化大纲。", priorAssistant.ReasoningContent);
                Assert.Contains(req.Messages, m => m.Role == "tool" && m.ToolCallId == "c4");
                return new LlmChatResponse
                {
                    ReasoningContent = "校验公式语法并起草绪论提案。",
                    ToolCalls =
                    [
                        new AgentToolCall { Id = "c5", Name = "validate_latex", ArgumentsJson = """{"latex":"\\hat{y}_t = f_\\theta(X_{t-T:t}, A)"}""" },
                        new AgentToolCall
                        {
                            Id = "c6",
                            Name = "propose_section_blocks",
                            ArgumentsJson = $$"""{"nodeId":"{{chapterId}}","title":"补充绪论段落与预测公式","rationale":"先写核心问题定义与公式","action":"replaceAll","blocks":[{"type":"paragraph","text":"城市交通流具有显著的时空相关性。"},{"type":"equation","latex":"\\hat{y}_t = f_\\theta(X_{t-T:t}, A)","caption":"交通流预测模型"}]}"""
                        }
                    ],
                    Usage = new AiUsageStats { PromptTokens = 900, CompletionTokens = 180, TotalTokens = 1080, CacheHitTokens = 750 }
                };
            },
            // Step 3: final answer
            _ => new LlmChatResponse
            {
                Content = "已生成完整论文大纲提案与第1章初稿提案，请在右侧卡片审阅后点击应用。",
                Usage = new AiUsageStats { PromptTokens = 1100, CompletionTokens = 40, TotalTokens = 1140, CacheHitTokens = 1000 }
            });

        var orchestrator = new ThesisAgentOrchestrator(mockClient);
        var result = await orchestrator.RunTurnAsync(
            project,
            design: null,
            new AiProviderSettings { Model = "deepseek-flash", MaxToolSteps = 8 },
            "sk-test",
            session,
            ThesisAgentPrompts.GenerateOutlineFromTitle("基于深度学习的智能交通预测研究"),
            activeNodeId: chapterId);

        Assert.Equal(2, result.Proposals.Count);
        Assert.Equal("outline", result.Proposals[0].Kind);
        Assert.Equal("sectionBlocks", result.Proposals[1].Kind);
        Assert.Equal(2, session.TaskPlan.Count);
        Assert.Equal(6, result.AssistantMessage.ToolTraces.Count);
        Assert.All(result.AssistantMessage.ToolTraces, t => Assert.True(t.Succeeded));

        var loadedMemory = AgentMemoryStore.Load(project);
        Assert.Contains("时空图神经网络", loadedMemory.ResearchGoal, StringComparison.Ordinal);
        Assert.Equal("时空图神经网络", loadedMemory.Glossary["STGNN"]);
    }

    [Fact]
    public async Task OrchestratorStopsDoomLoopGracefully()
    {
        var project = CreateSampleProject("loop.thesis.json", "防死循环测试", "李四");
        var session = new AgentSessionDocument();
        var calls = 0;
        var loopingClient = new ScriptedLlmClient(_ =>
        {
            calls++;
            if (calls <= 4)
            {
                return new LlmChatResponse
                {
                    ToolCalls = [new AgentToolCall { Id = $"call_{calls}", Name = "get_project_outline", ArgumentsJson = "{}" }]
                };
            }
            return new LlmChatResponse { Content = "已停止重复调用并汇总结果。" };
        });

        var orchestrator = new ThesisAgentOrchestrator(loopingClient);
        var result = await orchestrator.RunTurnAsync(
            project, null, new AiProviderSettings { MaxToolSteps = 8 }, "sk-test", session, "检查结构");

        Assert.True(calls <= 5);
        Assert.Contains("汇总", result.AssistantMessage.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void ProposalApplierEnforcesNativeProtectionLatexValidationAndStaleConflictChecks()
    {
        var project = CreateSampleProject("safety.thesis.json", "安全性测试", "王五");
        var chapter = project.Document.Content.Chapters[0];
        var nativeBlock = new ThesisContentBlock
        {
            Type = "native",
            SourceSha256 = "abc123",
            Text = "受保护的原稿表格"
        };
        chapter.Blocks = [new ThesisContentBlock { Text = "原始段落" }, nativeBlock];
        chapter.Markdown = null;

        // 1. Rejects mutating a chapter containing protected thesis-native block
        var dropNative = new AgentEditProposal
        {
            Kind = "sectionBlocks",
            NodeId = chapter.Id,
            ExpectedTargetHash = AgentProposalApplier.ComputeTargetHash(project.Document, "sectionBlocks", chapter.Id),
            BlockOperations = [new AgentBlockEditOperation { Action = "replaceAll", Blocks = [new ThesisContentBlock { Text = "替换正文" }] }]
        };
        var nativeOutcome = AgentProposalApplier.Apply(project.Document, null, dropNative);
        Assert.False(nativeOutcome.Applied);
        Assert.Contains("thesis-native", nativeOutcome.Message, StringComparison.Ordinal);
        Assert.Equal(2, chapter.Blocks.Count);

        // 2. Rejects invalid LaTeX
        chapter.Blocks = [new ThesisContentBlock { Text = "普通可编辑段落" }];
        var badLatex = new AgentEditProposal
        {
            Kind = "sectionBlocks",
            NodeId = chapter.Id,
            ExpectedTargetHash = AgentProposalApplier.ComputeTargetHash(project.Document, "sectionBlocks", chapter.Id),
            BlockOperations = [new AgentBlockEditOperation { Action = "append", Blocks = [new ThesisContentBlock { Type = "equation", Latex = @"\frac{1}" }] }]
        };
        var latexOutcome = AgentProposalApplier.Apply(project.Document, null, badLatex);
        Assert.False(latexOutcome.Applied);
        Assert.Contains("LaTeX", latexOutcome.Message, StringComparison.Ordinal);

        // 3. Detects stale hash when user edits concurrently
        var appendProposal = new AgentEditProposal
        {
            Kind = "sectionBlocks",
            NodeId = chapter.Id,
            ExpectedTargetHash = AgentProposalApplier.ComputeTargetHash(project.Document, "sectionBlocks", chapter.Id),
            BlockOperations = [new AgentBlockEditOperation { Action = "append", Blocks = [new ThesisContentBlock { Text = "新增学术段落" }] }]
        };
        chapter.Blocks[0] = new ThesisContentBlock { Text = "用户手动修改后的段落" };
        var conflictOutcome = AgentProposalApplier.Apply(project.Document, null, appendProposal);
        Assert.False(conflictOutcome.Applied);
        Assert.Equal("stale", appendProposal.Status);

        // 4. Succeeds when user explicitly forces apply after conflict
        var forcedOutcome = AgentProposalApplier.Apply(project.Document, null, appendProposal, ignoreStaleCheck: true);
        Assert.True(forcedOutcome.Applied);
        Assert.Equal("applied", appendProposal.Status);
        Assert.Equal(2, chapter.Blocks.Count);
    }

    [Fact]
    public async Task ViewModelAppliesAgentOutlineProposalWithCheckpointUndoAndSessionPersistence()
    {
        var projectPath = Path.Combine(directory, "vm-agent.thesis.json");
        using var vm = new WorkspaceViewModel(directory);
        await vm.CreateAsync(projectPath, "智能电网故障诊断方法研究", "赵六");

        var mockClient = new ScriptedLlmClient(
            _ => new LlmChatResponse
            {
                ReasoningContent = "根据题目规划三章演示大纲。",
                ToolCalls =
                [
                    new AgentToolCall
                    {
                        Id = "call_outline",
                        Name = "propose_outline",
                        ArgumentsJson = """{"title":"生成三章论文大纲","replaceExisting":true,"chapters":[{"title":"第1章 绪论","sections":[{"title":"1.1 研究背景"}]},{"title":"第2章 故障特征提取","sections":[{"title":"2.1 小波变换分析"}]},{"title":"第3章 实验验证与结论","sections":[]}]}"""
                    }
                ]
            },
            _ => new LlmChatResponse { Content = "已提交大纲提案，请确认。" });

        var secrets = new InMemoryAiSecretStore();
        secrets.SaveApiKey("deepseek", "sk-test");
        vm.ConfigureAgentRuntime(mockClient, secrets);

        var turn = await vm.GenerateOutlineFromTitleAsync("偏工程应用");
        Assert.NotNull(turn);
        var proposal = Assert.Single(turn!.Proposals);
        Assert.Equal("pending", proposal.Status);

        var outcome = await vm.ApplyAgentProposalAsync(proposal);
        Assert.True(outcome.Applied);
        Assert.True(vm.CanUndo);
        Assert.Contains(vm.Outline, item => item.Label.Contains("故障特征提取", StringComparison.Ordinal));
        vm.RefreshHistory();
        Assert.NotEmpty(vm.Versions);

        // Undo reverts outline cleanly
        vm.UndoStructure();
        Assert.DoesNotContain(vm.Outline, item => item.Label.Contains("故障特征提取", StringComparison.Ordinal));

        // Sessions reload cleanly in a fresh ViewModel
        using var reloaded = new WorkspaceViewModel(directory);
        await reloaded.OpenAsync(projectPath);
        Assert.Single(reloaded.AgentSessions);
        Assert.NotNull(reloaded.CurrentAgentSession);
        Assert.Equal(2, reloaded.CurrentAgentSession!.Messages.Count);

        var idToDelete = reloaded.CurrentAgentSession.Id;
        reloaded.NewAgentSession();
        Assert.NotEqual(idToDelete, reloaded.CurrentAgentSession.Id);
        reloaded.DeleteAgentSession(idToDelete);
        Assert.Empty(reloaded.AgentSessions);
    }

    [Fact]
    public async Task OrchestratorKeepsKvCachePrefixStableAndRespectsToolPolicyAndEquationPrompt()
    {
        Assert.Contains("LaTeX", ThesisAgentPrompts.InlineAction("equation", "c1", "绪论", "y=ax+b"), StringComparison.Ordinal);

        var project = CreateSampleProject("cache-prefix.thesis.json", "缓存前缀稳定性", "测试");
        var session = new AgentSessionDocument();
        var capturedRequests = new List<LlmChatRequest>();
        var mockClient = new ScriptedLlmClient(
            req => { capturedRequests.Add(req); return new LlmChatResponse { Content = "第一轮完成。" }; },
            req => { capturedRequests.Add(req); return new LlmChatResponse { Content = "第二轮完成。" }; });

        var orchestrator = new ThesisAgentOrchestrator(mockClient);
        await orchestrator.RunTurnAsync(project, null, new AiProviderSettings { AllowReadOnlyToolsAutomatically = false }, "sk-test", session, "第一轮问题", activeSelectionText: "选区A");

        // Mutate document between turns; Turn 2 should still keep system prompt #0 identical and attach volatile snapshot to the latest user turn.
        project.Document.Content.Chapters[0].Blocks.Add(new ThesisContentBlock { Text = "新增了很多新正文内容以改变全文字数" });
        await orchestrator.RunTurnAsync(project, null, new AiProviderSettings { AllowReadOnlyToolsAutomatically = false }, "sk-test", session, "第二轮问题", activeSelectionText: "选区B");

        Assert.Equal(2, capturedRequests.Count);
        Assert.Equal(capturedRequests[0].Messages[0].Content, capturedRequests[1].Messages[0].Content);
        Assert.Equal("system", capturedRequests[1].Messages[0].Role);
        Assert.Equal("user", capturedRequests[1].Messages[1].Role);
        Assert.Equal("第一轮问题", capturedRequests[1].Messages[1].Content);
        Assert.Equal("assistant", capturedRequests[1].Messages[2].Role);
        Assert.Contains("选区B", capturedRequests[1].Messages[3].Content, StringComparison.Ordinal);
        Assert.Contains(capturedRequests[0].Tools, t => t.Name == "propose_section_blocks");
        Assert.DoesNotContain(capturedRequests[0].Tools, t => t.Name == "read_section");
    }

    [Fact]
    public void LiteratureStoreImportsPdfAndBibTexDeduplicatesAndSearchesBilingually()
    {
        var project = CreateSampleProject("lit.thesis.json", "交通流预测", "测试");

        // Create a real PDF with PdfPig
        var pdfPath = Path.Combine(directory, "traffic-stgnn-2025.pdf");
        using (var builder = new UglyToad.PdfPig.Writer.PdfDocumentBuilder())
        {
            var font = builder.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
            var page = builder.AddPage(595, 842);
            page.AddText("Spatio-Temporal Graph Neural Networks for Traffic Forecasting", 16, new UglyToad.PdfPig.Core.PdfPoint(50, 760), font);
            page.AddText("Graph attention mechanism reduces MAE by 14.2 percent on METR-LA dataset.", 12, new UglyToad.PdfPig.Core.PdfPoint(50, 720), font);
            File.WriteAllBytes(pdfPath, builder.Build());
        }

        // Create a BibTeX file
        var bibPath = Path.Combine(directory, "refs.bib");
        File.WriteAllText(bibPath, """
            @article{zhang2024stgnn,
              title = {基于时空图神经网络的城市交通流预测综述},
              author = {张明 and 李华},
              journal = {计算机学报},
              year = {2024},
              abstract = {本文系统梳理了时空图卷积与注意力机制在智能交通预测中的最新进展。}
            }
            """, Encoding.UTF8);

        var pdfDocs = LiteratureLibraryStore.Import(project, pdfPath);
        Assert.Single(pdfDocs);
        // Re-importing the exact same PDF deduplicates via SHA-256
        var pdfDocsAgain = LiteratureLibraryStore.Import(project, pdfPath);
        Assert.Equal(pdfDocs[0].Id, pdfDocsAgain[0].Id);

        var bibDocs = LiteratureLibraryStore.Import(project, bibPath);
        Assert.Single(bibDocs);
        Assert.Contains("张明", bibDocs[0].CitationGb7714, StringComparison.Ordinal);
        Assert.Contains("计算机学报", bibDocs[0].CitationGb7714, StringComparison.Ordinal);

        var enHits = LiteratureLibraryStore.Search(project, "METR-LA attention");
        Assert.NotEmpty(enHits);
        Assert.Equal(pdfDocs[0].Id, enHits[0].DocumentId);

        var zhHits = LiteratureLibraryStore.Search(project, "时空图神经网络");
        Assert.NotEmpty(zhHits);
        Assert.Equal(bibDocs[0].Id, zhHits[0].DocumentId);
    }

    [Fact]
    public async Task OrchestratorRunsCnkiToolsLayoutAuditCriticAndSemanticCompaction()
    {
        var project = CreateSampleProject("flagship.thesis.json", "基于知识图谱的智能问答研究", "测试");
        var chapterId = project.Document.Content.Chapters[0].Id;

        // Generate a real PDF with one text element placed outside page width to trigger layout overflow detection
        var pdfPath = Path.Combine(directory, "candidate.pdf");
        using (var builder = new UglyToad.PdfPig.Writer.PdfDocumentBuilder())
        {
            var font = builder.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
            var page = builder.AddPage(595, 842);
            page.AddText("Normal line", 12, new UglyToad.PdfPig.Core.PdfPoint(60, 760), font);
            page.AddText("Overflowing table header extending past right margin", 12, new UglyToad.PdfPig.Core.PdfPoint(560, 720), font);
            File.WriteAllBytes(pdfPath, builder.Build());
        }

        var cnkiStub = new StubCnkiBridge();
        var session = new AgentSessionDocument();
        // Pre-fill 24 older dialog messages so semantic compaction triggers (>= 10 aged messages beyond last 14)
        for (var i = 0; i < 24; i++)
        {
            session.Messages.Add(new AgentMessage { Role = i % 2 == 0 ? "user" : "assistant", Content = $"历史第 {i + 1} 轮讨论关于知识图谱与实体链接的方法。" });
        }

        var llmCallCount = 0;
        var mockClient = new ScriptedLlmClient(
            // Call 1: Semantic compaction call (OverrideThinking == false, no tools)
            req =>
            {
                llmCallCount++;
                Assert.False(req.OverrideThinking);
                Assert.Empty(req.Tools);
                return new LlmChatResponse { Content = "已定稿：采用知识图谱问答架构；术语统一为 KGQA。" };
            },
            // Call 2: Agent step 1 calls cnki_search + cnki_detail + get_layout_audit + propose_section_blocks
            req =>
            {
                llmCallCount++;
                Assert.Contains("KGQA", req.Messages[^1].Content, StringComparison.Ordinal);
                return new LlmChatResponse
                {
                    ReasoningContent = "先检索知网文献并检查导出 PDF 的版面越界情况。",
                    ToolCalls =
                    [
                        new AgentToolCall { Id = "t1", Name = "cnki_search", ArgumentsJson = """{"query":"知识图谱 问答","size":5}""" },
                        new AgentToolCall { Id = "t2", Name = "cnki_detail", ArgumentsJson = """{"paperUrl":"https://kns.cnki.net/kcms2/article/abstract?v=test"}""" },
                        new AgentToolCall { Id = "t3", Name = "get_layout_audit", ArgumentsJson = "{}" },
                        new AgentToolCall
                        {
                            Id = "t4",
                            Name = "propose_section_blocks",
                            ArgumentsJson = $$"""{"nodeId":"{{chapterId}}","title":"补充知识图谱综述与引用","rationale":"基于知网文献补充研究现状","action":"replaceAll","blocks":[{"type":"paragraph","text":"知识图谱在智能问答中具有重要作用[1]。"},{"type":"paragraph","text":"第二段说明实验方案。"}]}"""
                        }
                    ]
                };
            },
            // Call 3: Agent final reply after tool results
            req =>
            {
                llmCallCount++;
                Assert.Contains(req.Messages, m => m.Role == "tool" && m.ToolName == "get_layout_audit" && m.Content.Contains("outside the page", StringComparison.Ordinal));
                return new LlmChatResponse { Content = "已基于知网文献生成修订提案，并检测到 PDF 存在越界文本。" };
            },
            // Call 4: Independent Academic Critic pass
            req =>
            {
                llmCallCount++;
                Assert.False(req.OverrideThinking);
                return new LlmChatResponse
                {
                    Content = """{"summary":"逻辑清晰，引用真实可靠。","strengths":["引用了知网真实文献"],"issues":["建议补充对比实验指标"],"suggestedNextStep":"继续起草第2章方法设计"}"""
                };
            });

        var orchestrator = new ThesisAgentOrchestrator(mockClient, cnkiBridge: cnkiStub);
        var result = await orchestrator.RunTurnAsync(
            project,
            design: null,
            new AiProviderSettings { Model = "deepseek-flash" },
            "sk-test",
            session,
            "检索知网并补充绪论，同时检查版面",
            activeNodeId: chapterId,
            latestPdfPath: pdfPath,
            runCriticOnProposals: true);

        Assert.Equal(4, llmCallCount);
        Assert.Equal("已定稿：采用知识图谱问答架构；术语统一为 KGQA。", session.CompactedSummary);
        Assert.Equal(11, session.CompactedMessageCount);
        Assert.NotNull(result.AssistantMessage.CriticReport);
        Assert.Contains("引用真实可靠", result.AssistantMessage.CriticReport!.Summary, StringComparison.Ordinal);
        Assert.Single(result.AssistantMessage.CriticReport.Issues);

        // Verify cnki_detail automatically saved paper + GB/T 7714 citation into local literature library
        var savedLit = LiteratureLibraryStore.Load(project).Documents;
        Assert.Contains(savedLit, d => d.Format == "cnki" && d.Title.Contains("知识图谱问答", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LineDiffAndPerBlockCherryPickingApplyOnlyCheckedBlocks()
    {
        var diff = AgentProposalDiff.ComputeLineDiff("第一段\n旧第二段\n第三段", "第一段\n新第二段\n新增段落\n第三段");
        Assert.Contains(diff, d => d.Kind == "unchanged" && d.Text == "第一段");
        Assert.Contains(diff, d => d.Kind == "removed" && d.Text == "旧第二段");
        Assert.Contains(diff, d => d.Kind == "added" && d.Text == "新第二段");
        Assert.Contains(diff, d => d.Kind == "added" && d.Text == "新增段落");

        var projectPath = Path.Combine(directory, "cherry.thesis.json");
        using var vm = new WorkspaceViewModel(directory);
        await vm.CreateAsync(projectPath, "分块勾选测试", "作者");
        var chapterId = vm.Outline.First(o => o.Kind == "chapter").Id;
        var proposal = new AgentEditProposal
        {
            Kind = "sectionBlocks",
            Title = "三块草案",
            NodeId = chapterId,
            BlockOperations =
            [
                new AgentBlockEditOperation
                {
                    Action = "replaceAll",
                    Blocks =
                    [
                        new ThesisContentBlock { Text = "保留第一段" },
                        new ThesisContentBlock { Text = "跳过第二段" },
                        new ThesisContentBlock { Type = "equation", Latex = @"a^2 + b^2 = c^2", DisplayEquation = true }
                    ]
                }
            ]
        };

        // Select only block 0 and block 2 (skip block 1)
        var outcome = await vm.ApplyAgentProposalWithSelectionAsync(proposal, new HashSet<int> { 0, 2 });
        Assert.True(outcome.Applied);
        Assert.Equal("applied", proposal.Status);
        Assert.Equal(2, vm.EditorBlocks.Count);
        Assert.Equal("保留第一段", ContentEditing.Text(vm.EditorBlocks[0]));
        Assert.Equal("equation", vm.EditorBlocks[1].Type);
    }

    private sealed class StubCnkiBridge : ICnkiSearchBridge
    {
        public Task<(bool Available, string VersionOrError)> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "cnki version 2.2.0"));

        public Task<CnkiSearchOutcome> SearchAsync(CnkiSearchRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CnkiSearchOutcome(
                true,
                0,
                "知网检索成功，返回 1 篇文献。",
                [
                    new CnkiPaperEntry
                    {
                        Seq = 1,
                        Title = "基于知识图谱问答的关键技术研究",
                        Authors = "王强, 刘敏",
                        Source = "软件学报",
                        Year = "2024",
                        Cited = "85",
                        Url = "https://kns.cnki.net/kcms2/article/abstract?v=test",
                        Citation = "[1] 王强, 刘敏. 基于知识图谱问答的关键技术研究[J]. 软件学报, 2024, 35(4): 1-15."
                    }
                ]));

        public Task<CnkiDetailOutcome> GetDetailAsync(string paperUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CnkiDetailOutcome(
                true,
                0,
                "已获取详情",
                "{}",
                "基于知识图谱问答的关键技术研究",
                "王强, 刘敏",
                "2024",
                "软件学报",
                "本文系统分析了面向复杂多跳问题的知识图谱问答方法。",
                "[1] 王强, 刘敏. 基于知识图谱问答的关键技术研究[J]. 软件学报, 2024, 35(4): 1-15."));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class ScriptedLlmClient(params Func<LlmChatRequest, LlmChatResponse>[] steps) : ILlmClient
    {
        private int index;

        public Task<LlmChatResponse> CompleteAsync(LlmChatRequest request, Action<LlmStreamDelta>? onDelta = null, CancellationToken cancellationToken = default)
        {
            var step = steps[Math.Min(index++, steps.Length - 1)];
            var response = step(request);
            if (!string.IsNullOrEmpty(response.ReasoningContent)) onDelta?.Invoke(new LlmStreamDelta(response.ReasoningContent, null));
            if (!string.IsNullOrEmpty(response.Content)) onDelta?.Invoke(new LlmStreamDelta(null, response.Content));
            return Task.FromResult(response);
        }

        public Task<LlmConnectionCheckResult> TestConnectionAsync(AiProviderSettings settings, string apiKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LlmConnectionCheckResult(true, "OK", 10));
    }
}
