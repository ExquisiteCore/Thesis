using System.Text.Json;
using System.Text.Json.Nodes;
using Thesis.Core;
using Thesis.Schema;

namespace Thesis.Application.Ai;

public sealed class AgentToolContext
{
    public required OpenThesisProject Project { get; init; }
    public TemplateDesign? Design { get; init; }
    public required AgentSessionDocument Session { get; init; }
    public required ThesisAgentMemory Memory { get; init; }
    public string? ActiveNodeId { get; init; }
    public string? ActiveSelectionText { get; init; }
    public string? LatestPdfPath { get; init; }
    public ICnkiSearchBridge? CnkiBridge { get; init; }
    public List<AgentEditProposal> Proposals { get; } = [];
    public Action<IReadOnlyList<AgentTaskStep>>? OnPlanUpdated { get; init; }
    public Action<ThesisAgentMemory>? OnMemoryUpdated { get; init; }
    public Action? OnLiteratureUpdated { get; init; }
}

public sealed record AgentToolExecutionResult(string OutputJson, string TraceSummary, bool Succeeded = true, AgentEditProposal? Proposal = null);

public interface IAgentTool
{
    LlmToolDefinition Definition { get; }
    bool IsReadOnly { get; }
    Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken);
}

/// <summary>Plugin-style tool registry modeled after DeepSeek Harness: read tools observe state, write tools emit reviewable proposals.</summary>
public sealed class ThesisAgentToolRegistry
{
    private readonly Dictionary<string, IAgentTool> tools = new(StringComparer.Ordinal);

    public static ThesisAgentToolRegistry CreateDefault()
    {
        var registry = new ThesisAgentToolRegistry();
        registry.Register(new GetProjectOutlineTool());
        registry.Register(new ReadSectionTool());
        registry.Register(new SearchProjectTool());
        registry.Register(new GetTemplateRulesTool());
        registry.Register(new RunProjectChecksTool());
        registry.Register(new ValidateLatexTool());
        registry.Register(new ListLiteratureTool());
        registry.Register(new SearchLiteratureTool());
        registry.Register(new CnkiSearchTool());
        registry.Register(new CnkiDetailTool());
        registry.Register(new GetLayoutAuditTool());
        registry.Register(new UpdateTaskPlanTool());
        registry.Register(new UpdateThesisMemoryTool());
        registry.Register(new ProposeOutlineTool());
        registry.Register(new ProposeSectionBlocksTool());
        registry.Register(new ProposeFrontMatterTool());
        registry.Register(new ProposeRequirementsTool());
        return registry;
    }

    public void Register(IAgentTool tool) => tools[tool.Definition.Name] = tool;

    public IReadOnlyList<LlmToolDefinition> GetDefinitions(bool includeReadOnly = true) =>
        tools.Values.Where(t => includeReadOnly || !t.IsReadOnly).Select(t => t.Definition).ToArray();

    public IAgentTool? Resolve(string name) => tools.GetValueOrDefault(name);

    internal static JsonObject Schema(JsonObject properties, params string[] required)
    {
        var req = new JsonArray();
        foreach (var item in required) req.Add(item);
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = req
        };
    }

    internal static JsonObject Prop(string type, string description) => new()
    {
        ["type"] = type,
        ["description"] = description
    };

    internal static string? OptionalString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    internal static int? OptionalInt(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var prop) && prop.TryGetInt32(out var value)
            ? value
            : null;

    internal static bool OptionalBool(JsonElement element, string name, bool fallback = false) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : fallback;

    private sealed class GetProjectOutlineTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "get_project_outline",
            Description = "获取当前论文的题目、作者、摘要/关键词状态、参考文献数与完整大纲结构（含每章/小节的 nodeId、字数与保护状态）。",
            ParametersSchema = Schema([])
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var content = context.Project.Document.Content;
            var payload = new
            {
                content.Title,
                content.Author,
                TotalCharacters = ContentEditing.CountNonWhitespaceCharacters(content),
                HasAbstractZh = !string.IsNullOrWhiteSpace(content.AbstractZh),
                AbstractZhChars = (content.AbstractZh ?? "").Count(c => !char.IsWhiteSpace(c)),
                content.KeywordsZh,
                HasAbstractEn = !string.IsNullOrWhiteSpace(content.AbstractEn),
                content.KeywordsEn,
                ReferenceCount = content.References.Count,
                HasAcknowledgements = !string.IsNullOrWhiteSpace(content.Acknowledgements),
                ActiveNodeId = context.ActiveNodeId,
                Chapters = content.Chapters.Select(c => new
                {
                    NodeId = c.Id,
                    c.Title,
                    Protected = c.OrderedContentIncludesSections || c.Blocks.Any(b => b.Type == "native"),
                    UsesMarkdown = c.Markdown is not null,
                    BlockCount = ContentEditing.Read(c.Paragraphs, c.Blocks, c.Tables).Count,
                    Sections = c.Sections.Select(s => new
                    {
                        NodeId = s.Id,
                        s.Title,
                        Protected = c.OrderedContentIncludesSections || s.Blocks.Any(b => b.Type == "native"),
                        BlockCount = ContentEditing.Read(s.Paragraphs, s.Blocks, s.Tables).Count
                    })
                })
            };
            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(payload),
                $"读取大纲（{content.Chapters.Count} 章，全文 {payload.TotalCharacters:N0} 字）"));
        }
    }

    private sealed class ReadSectionTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "read_section",
            Description = "按 nodeId 读取指定章节、小节或前置区域（abstract.zh / abstract.en / references / acknowledgements）的结构化块内容。",
            ParametersSchema = Schema(new JsonObject
            {
                ["nodeId"] = Prop("string", "节点 ID，来自 get_project_outline 或前置区域标识 abstract.zh / abstract.en / references / acknowledgements。")
            }, "nodeId")
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var nodeId = OptionalString(arguments, "nodeId") ?? context.ActiveNodeId ?? "";
            var content = context.Project.Document.Content;
            if (nodeId is "abstract.zh" or "abstract.en" or "references" or "acknowledgements")
            {
                object front = nodeId switch
                {
                    "abstract.zh" => new { NodeId = nodeId, Title = "中文摘要", Text = content.AbstractZh ?? "" },
                    "abstract.en" => new { NodeId = nodeId, Title = "英文摘要", Text = content.AbstractEn ?? "" },
                    "references" => new { NodeId = nodeId, Title = "参考文献", Items = content.References },
                    _ => new { NodeId = nodeId, Title = "致谢", Text = content.Acknowledgements ?? "" }
                };
                return Task.FromResult(new AgentToolExecutionResult(ThesisJson.Serialize(front), $"读取「{nodeId}」"));
            }

            foreach (var chapter in content.Chapters)
            {
                if (chapter.Id == nodeId)
                {
                    var blocks = ContentEditing.Read(chapter.Paragraphs, chapter.Blocks, chapter.Tables);
                    var data = new
                    {
                        NodeId = chapter.Id,
                        Kind = "chapter",
                        chapter.Title,
                        Protected = chapter.OrderedContentIncludesSections || blocks.Any(b => b.Type == "native"),
                        chapter.Markdown,
                        Blocks = blocks.Select((b, index) => SummarizeBlock(index, b))
                    };
                    return Task.FromResult(new AgentToolExecutionResult(ThesisJson.Serialize(data), $"读取章节「{chapter.Title}」（{blocks.Count} 块）"));
                }

                foreach (var section in chapter.Sections)
                {
                    if (section.Id != nodeId) continue;
                    var blocks = ContentEditing.Read(section.Paragraphs, section.Blocks, section.Tables);
                    var data = new
                    {
                        NodeId = section.Id,
                        Kind = "section",
                        ParentChapter = chapter.Title,
                        section.Title,
                        Protected = chapter.OrderedContentIncludesSections || blocks.Any(b => b.Type == "native"),
                        section.Markdown,
                        Blocks = blocks.Select((b, index) => SummarizeBlock(index, b))
                    };
                    return Task.FromResult(new AgentToolExecutionResult(ThesisJson.Serialize(data), $"读取小节「{section.Title}」（{blocks.Count} 块）"));
                }
            }

            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new { Error = $"Node not found: {nodeId}" }),
                $"未找到节点 {nodeId}",
                Succeeded: false));
        }

        private static object SummarizeBlock(int index, ThesisContentBlock b) => new
        {
            Index = index,
            b.Type,
            b.ParagraphStyle,
            b.ListKind,
            b.ListLevel,
            Text = b.Type == "paragraph" ? ContentEditing.Text(b) : b.Text,
            b.Latex,
            b.Caption,
            Table = b.Table is null ? null : new { b.Table.Caption, b.Table.Headers, b.Table.Rows },
            ReadOnlyNative = b.Type == "native"
        };
    }

    private sealed class SearchProjectTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "search_project",
            Description = "在整篇论文的标题、正文、摘要与参考文献中按关键词检索，返回匹配位置与上下文片段。",
            ParametersSchema = Schema(new JsonObject
            {
                ["query"] = Prop("string", "要检索的关键词或短语")
            }, "query")
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var query = OptionalString(arguments, "query")?.Trim() ?? "";
            if (query.Length == 0)
                return Task.FromResult(new AgentToolExecutionResult("{\"matches\":[]}", "检索关键词为空"));

            var content = context.Project.Document.Content;
            var matches = new List<object>();

            void MatchText(string nodeId, string label, int? blockIndex, string? text)
            {
                if (string.IsNullOrWhiteSpace(text) || matches.Count >= 30) return;
                var idx = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return;
                var start = Math.Max(0, idx - 30);
                var len = Math.Min(text.Length - start, query.Length + 80);
                matches.Add(new { NodeId = nodeId, Label = label, BlockIndex = blockIndex, Snippet = text.Substring(start, len) });
            }

            MatchText("abstract.zh", "中文摘要", null, content.AbstractZh);
            MatchText("abstract.en", "英文摘要", null, content.AbstractEn);
            MatchText("acknowledgements", "致谢", null, content.Acknowledgements);
            for (var i = 0; i < content.References.Count; i++) MatchText("references", "参考文献", i, content.References[i]);

            foreach (var chapter in content.Chapters)
            {
                MatchText(chapter.Id, chapter.Title, null, chapter.Title);
                var cBlocks = ContentEditing.Read(chapter.Paragraphs, chapter.Blocks, chapter.Tables);
                for (var i = 0; i < cBlocks.Count; i++) MatchText(chapter.Id, chapter.Title, i, ContentEditing.Text(cBlocks[i]));
                if (chapter.Markdown is not null) MatchText(chapter.Id, chapter.Title, null, chapter.Markdown);
                foreach (var section in chapter.Sections)
                {
                    MatchText(section.Id, section.Title, null, section.Title);
                    var sBlocks = ContentEditing.Read(section.Paragraphs, section.Blocks, section.Tables);
                    for (var i = 0; i < sBlocks.Count; i++) MatchText(section.Id, section.Title, i, ContentEditing.Text(sBlocks[i]));
                    if (section.Markdown is not null) MatchText(section.Id, section.Title, null, section.Markdown);
                }
            }

            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new { Query = query, Matches = matches }),
                $"全篇检索「{query}」命中 {matches.Count} 处"));
        }
    }

    private sealed class GetTemplateRulesTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "get_template_rules",
            Description = "读取当前论文模板设计、字体排版角色、封面字段、模板批注/说明与学校内容要求（requirements）。",
            ParametersSchema = Schema([])
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var design = context.Design;
            var payload = new
            {
                TemplateName = design?.Name ?? "未配置模板设计",
                CoverFields = context.Project.Document.CoverFields,
                Notes = design?.ReviewNotes ?? [],
                Roles = design?.Roles.Select(r => new { r.Role, r.Name, r.Font, r.LatinFont, r.Size, r.LineSpacing, r.Alignment, r.Bold, r.Confidence, r.Confirmed }) ?? [],
                Requirements = design?.Requirements ?? []
            };
            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(payload),
                $"读取模板规则（{design?.Requirements.Count ?? 0} 条学校要求）"));
        }
    }

    private sealed class RunProjectChecksTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "run_project_checks",
            Description = "运行内置内容与模板预检（空摘要、空章节、公式语法错误、占位标题、素材缺失、学校内容要求等）。",
            ParametersSchema = Schema([])
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var issues = ProjectChecks.Check(context.Project);
            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new { IssueCount = issues.Count, Issues = issues }),
                $"运行项目预检（发现 {issues.Count} 项）"));
        }
    }

    private sealed class ValidateLatexTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "validate_latex",
            Description = "验证 LaTeX 公式能否被 Thesis 解析器无损转换为 Word 原生 OMML 数学对象。",
            ParametersSchema = Schema(new JsonObject
            {
                ["latex"] = Prop("string", "不含外层 $ 或 $$ 的纯 LaTeX 公式源码")
            }, "latex")
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var latex = OptionalString(arguments, "latex") ?? "";
            try
            {
                _ = LatexMath.Parse(latex);
                return Task.FromResult(new AgentToolExecutionResult(
                    ThesisJson.Serialize(new { Valid = true, Latex = latex }),
                    "校验 LaTeX 公式通过"));
            }
            catch (InvalidDataException ex)
            {
                return Task.FromResult(new AgentToolExecutionResult(
                    ThesisJson.Serialize(new { Valid = false, Error = ex.Message }),
                    $"公式语法有误：{ex.Message}",
                    Succeeded: false));
            }
        }
    }

    private sealed class ProposeOutlineTool : IAgentTool
    {
        public bool IsReadOnly => false;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "propose_outline",
            Description = "向用户提交一份结构化论文大纲提案（含章节、小节、每节写作要点与建议字数）。不会直接覆盖文档，待用户在界面审阅确认后生效。",
            ParametersSchema = Schema(new JsonObject
            {
                ["title"] = Prop("string", "本次大纲提案的简要标题"),
                ["rationale"] = Prop("string", "大纲设计思路与结构说明"),
                ["replaceExisting"] = Prop("boolean", "true 表示替换现有空白/占位大纲（已有正文内容的章节仍会保留），false 表示在末尾追加章节"),
                ["chapters"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "按顺序排列的章列表",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["title"] = Prop("string", "章标题，例如：第1章 绪论"),
                            ["summary"] = Prop("string", "本章核心内容与写作要点"),
                            ["targetCharacters"] = Prop("integer", "建议字数（可选）"),
                            ["sections"] = new JsonObject
                            {
                                ["type"] = "array",
                                ["items"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["properties"] = new JsonObject
                                    {
                                        ["title"] = Prop("string", "小节标题，例如：1.1 研究背景与意义"),
                                        ["summary"] = Prop("string", "本小节写作要点"),
                                        ["targetCharacters"] = Prop("integer", "建议字数（可选）")
                                    },
                                    ["required"] = new JsonArray("title")
                                }
                            }
                        },
                        ["required"] = new JsonArray("title")
                    }
                }
            }, "title", "chapters")
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var chapters = new List<AgentOutlineChapterSpec>();
            if (arguments.TryGetProperty("chapters", out var chaptersEl) && chaptersEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var ch in chaptersEl.EnumerateArray())
                {
                    var spec = new AgentOutlineChapterSpec
                    {
                        Title = OptionalString(ch, "title")?.Trim() ?? "",
                        Summary = OptionalString(ch, "summary")?.Trim() ?? "",
                        TargetCharacters = OptionalInt(ch, "targetCharacters")
                    };
                    if (ch.TryGetProperty("sections", out var secsEl) && secsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var sec in secsEl.EnumerateArray())
                        {
                            var secTitle = OptionalString(sec, "title")?.Trim() ?? "";
                            if (secTitle.Length == 0) continue;
                            spec.Sections.Add(new AgentOutlineSectionSpec
                            {
                                Title = secTitle,
                                Summary = OptionalString(sec, "summary")?.Trim() ?? "",
                                TargetCharacters = OptionalInt(sec, "targetCharacters")
                            });
                        }
                    }
                    if (spec.Title.Length > 0) chapters.Add(spec);
                }
            }

            if (chapters.Count == 0)
            {
                return Task.FromResult(new AgentToolExecutionResult("{\"error\":\"chapters 不能为空\"}", "大纲提案缺少章节", Succeeded: false));
            }

            var before = string.Join("\n", context.Project.Document.Content.Chapters.Select(c =>
                c.Title + (c.Sections.Count > 0 ? "\n  " + string.Join("\n  ", c.Sections.Select(s => s.Title)) : "")));
            var after = string.Join("\n", chapters.Select(c =>
                c.Title + (c.Sections.Count > 0 ? "\n  " + string.Join("\n  ", c.Sections.Select(s => s.Title)) : "")));

            var proposal = new AgentEditProposal
            {
                Kind = "outline",
                Title = OptionalString(arguments, "title") ?? "建议论文大纲",
                Rationale = OptionalString(arguments, "rationale") ?? "",
                ReplaceExistingOutline = OptionalBool(arguments, "replaceExisting", fallback: true),
                ExpectedTargetHash = AgentProposalApplier.ComputeTargetHash(context.Project.Document, "outline", null),
                BeforePreview = string.IsNullOrWhiteSpace(before) ? "（尚无章节）" : before,
                AfterPreview = after,
                OutlineChapters = chapters
            };
            context.Proposals.Add(proposal);

            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new { ProposalId = proposal.Id, Status = "queued_for_review", ChapterCount = chapters.Count }),
                $"生成大纲提案「{proposal.Title}」（{chapters.Count} 章）",
                Proposal: proposal));
        }
    }

    private sealed class ProposeSectionBlocksTool : IAgentTool
    {
        public bool IsReadOnly => false;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "propose_section_blocks",
            Description = "针对指定章节/小节提交结构化正文修改提案（支持段落、三级小标题、列表、规范表格与经过验证的 LaTeX 公式块）。不会直接写入文件，待用户审阅差异后一键应用。",
            ParametersSchema = Schema(new JsonObject
            {
                ["nodeId"] = Prop("string", "目标章或小节的 nodeId（来自 get_project_outline）"),
                ["title"] = Prop("string", "本次修改提案的简短标题"),
                ["rationale"] = Prop("string", "修改说明与理由"),
                ["action"] = Prop("string", "编辑模式：replaceAll（整节重写/起草）、replaceRange（替换 [startIndex, endIndex)）、insertAt（在 startIndex 插入）、append（追加到末尾）、deleteRange（删除 [startIndex, endIndex)）"),
                ["startIndex"] = Prop("integer", "起始块索引（replaceRange / insertAt / deleteRange 时使用）"),
                ["endIndex"] = Prop("integer", "结束块索引，左闭右开（replaceRange / deleteRange 时使用）"),
                ["blocks"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "新内容块列表",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["type"] = Prop("string", "paragraph | table | equation"),
                            ["text"] = Prop("string", "段落纯文本（type=paragraph 时使用）"),
                            ["paragraphStyle"] = Prop("string", "body | heading3（type=paragraph 时可选）"),
                            ["listKind"] = Prop("string", "bullet | numbered（列表项时可选）"),
                            ["listLevel"] = Prop("integer", "列表层级 0-2（可选）"),
                            ["latex"] = Prop("string", "纯 LaTeX 公式源码，不含 $ 符号（type=equation 时使用）"),
                            ["caption"] = Prop("string", "表题或公式说明（可选）"),
                            ["headers"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "表头列（type=table 时使用）" },
                            ["rows"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } }, ["description"] = "数据行二维数组（type=table 时使用）" }
                        },
                        ["required"] = new JsonArray("type")
                    }
                }
            }, "nodeId", "title", "action")
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var nodeId = OptionalString(arguments, "nodeId") ?? context.ActiveNodeId ?? "";
            var action = OptionalString(arguments, "action") ?? "replaceAll";
            var startIndex = OptionalInt(arguments, "startIndex") ?? 0;
            var endIndex = OptionalInt(arguments, "endIndex") ?? 0;

            var (label, existingBlocks, isProtected) = InspectTargetNode(context.Project.Document.Content, nodeId);
            if (label is null)
                return Task.FromResult(new AgentToolExecutionResult("{\"error\":\"未找到目标节点\"}", $"目标节点不存在：{nodeId}", Succeeded: false));
            if (isProtected)
                return Task.FromResult(new AgentToolExecutionResult("{\"error\":\"目标节点包含受保护的原稿对象，不能直接修改\"}", $"节点「{label}」受保护", Succeeded: false));

            var parsedBlocks = new List<ThesisContentBlock>();
            if (arguments.TryGetProperty("blocks", out var blocksEl) && blocksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in blocksEl.EnumerateArray())
                {
                    var type = OptionalString(item, "type") ?? "paragraph";
                    if (type == "native")
                        return Task.FromResult(new AgentToolExecutionResult("{\"error\":\"禁止生成 native 块\"}", "拒绝伪造 native 块", Succeeded: false));

                    if (type == "equation")
                    {
                        var latex = (OptionalString(item, "latex") ?? OptionalString(item, "text") ?? "").Trim().Trim('$');
                        try { _ = LatexMath.Parse(latex); }
                        catch (InvalidDataException ex)
                        {
                            return Task.FromResult(new AgentToolExecutionResult(
                                ThesisJson.Serialize(new { Error = $"公式语法无效，请修正后重试：{ex.Message}", Latex = latex }),
                                $"拒绝语法无效公式：{ex.Message}",
                                Succeeded: false));
                        }
                        parsedBlocks.Add(new ThesisContentBlock
                        {
                            Type = "equation",
                            Latex = latex,
                            DisplayEquation = true,
                            Caption = OptionalString(item, "caption")
                        });
                    }
                    else if (type == "table")
                    {
                        var headers = ReadStringArray(item, "headers");
                        var rows = ReadStringMatrix(item, "rows");
                        if (headers.Count == 0 && rows.Count > 0) { headers = rows[0]; rows = rows.Skip(1).ToList(); }
                        parsedBlocks.Add(new ThesisContentBlock
                        {
                            Type = "table",
                            Table = new ThesisTableContent
                            {
                                Caption = OptionalString(item, "caption"),
                                Headers = headers,
                                Rows = rows
                            }
                        });
                    }
                    else
                    {
                        var text = OptionalString(item, "text") ?? "";
                        parsedBlocks.Add(new ThesisContentBlock
                        {
                            Type = "paragraph",
                            Text = text,
                            ParagraphStyle = OptionalString(item, "paragraphStyle") ?? "body",
                            ListKind = OptionalString(item, "listKind"),
                            ListLevel = OptionalInt(item, "listLevel"),
                            Runs = [new ThesisTextRun { Text = text }]
                        });
                    }
                }
            }

            var beforeSlice = action switch
            {
                "replaceRange" or "deleteRange" when existingBlocks.Count > 0 =>
                    existingBlocks.Skip(Math.Clamp(startIndex, 0, existingBlocks.Count))
                        .Take(Math.Max(0, Math.Clamp(endIndex, startIndex, existingBlocks.Count) - Math.Clamp(startIndex, 0, existingBlocks.Count)))
                        .ToList(),
                "insertAt" or "append" => [],
                _ => existingBlocks
            };

            var proposal = new AgentEditProposal
            {
                Kind = "sectionBlocks",
                Title = OptionalString(arguments, "title") ?? $"更新「{label}」",
                Rationale = OptionalString(arguments, "rationale") ?? "",
                NodeId = nodeId,
                NodeLabel = label,
                ExpectedTargetHash = AgentProposalApplier.ComputeTargetHash(context.Project.Document, "sectionBlocks", nodeId),
                BeforePreview = AgentProposalApplier.FormatBlocksPreview(beforeSlice),
                AfterPreview = AgentProposalApplier.FormatBlocksPreview(parsedBlocks),
                BlockOperations =
                [
                    new AgentBlockEditOperation
                    {
                        Action = action,
                        StartIndex = startIndex,
                        EndIndex = endIndex,
                        Blocks = parsedBlocks
                    }
                ]
            };
            context.Proposals.Add(proposal);

            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new { ProposalId = proposal.Id, Status = "queued_for_review", Target = label, BlockCount = parsedBlocks.Count }),
                $"生成正文提案「{proposal.Title}」（{parsedBlocks.Count} 块）",
                Proposal: proposal));
        }

        private static (string? Label, List<ThesisContentBlock> Blocks, bool Protected) InspectTargetNode(ThesisContent content, string nodeId)
        {
            if (nodeId == "abstract.zh") return ("中文摘要", [new() { Text = content.AbstractZh ?? "" }], false);
            if (nodeId == "abstract.en") return ("英文摘要", [new() { Text = content.AbstractEn ?? "" }], false);
            if (nodeId == "acknowledgements") return ("致谢", [new() { Text = content.Acknowledgements ?? "" }], false);
            if (nodeId == "references") return ("参考文献", content.References.Select(r => new ThesisContentBlock { Text = r }).ToList(), false);

            foreach (var chapter in content.Chapters)
            {
                if (chapter.Id == nodeId)
                {
                    var blocks = ContentEditing.Read(chapter.Paragraphs, chapter.Blocks, chapter.Tables);
                    return (chapter.Title, blocks, chapter.OrderedContentIncludesSections || blocks.Any(b => b.Type == "native"));
                }
                foreach (var section in chapter.Sections)
                {
                    if (section.Id != nodeId) continue;
                    var blocks = ContentEditing.Read(section.Paragraphs, section.Blocks, section.Tables);
                    return (section.Title, blocks, chapter.OrderedContentIncludesSections || blocks.Any(b => b.Type == "native"));
                }
            }
            return (null, [], false);
        }

        private static List<string> ReadStringArray(JsonElement element, string name)
        {
            var list = new List<string>();
            if (element.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray()) list.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.ToString());
            }
            return list;
        }

        private static List<List<string>> ReadStringMatrix(JsonElement element, string name)
        {
            var matrix = new List<List<string>>();
            if (element.TryGetProperty(name, out var rows) && rows.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in rows.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Array) continue;
                    var cells = new List<string>();
                    foreach (var cell in row.EnumerateArray()) cells.Add(cell.ValueKind == JsonValueKind.String ? cell.GetString() ?? "" : cell.ToString());
                    matrix.Add(cells);
                }
            }
            return matrix;
        }
    }

    private sealed class ProposeFrontMatterTool : IAgentTool
    {
        public bool IsReadOnly => false;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "propose_front_matter",
            Description = "提交论文前置信息修订提案：题目、作者、中英文摘要、关键词、致谢、参考文献或封面字段。",
            ParametersSchema = Schema(new JsonObject
            {
                ["field"] = Prop("string", "title | author | abstractZh | abstractEn | keywordsZh | keywordsEn | acknowledgements | references | coverField"),
                ["title"] = Prop("string", "提案标题"),
                ["rationale"] = Prop("string", "修改原因"),
                ["coverFieldKey"] = Prop("string", "field=coverField 时的占位符或原文键"),
                ["textValue"] = Prop("string", "字符串字段的值"),
                ["listValues"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "关键词或参考文献数组" }
            }, "field", "title")
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var field = OptionalString(arguments, "field") ?? "";
            var coverKey = OptionalString(arguments, "coverFieldKey");
            var textValue = OptionalString(arguments, "textValue");
            var listValues = new List<string>();
            if (arguments.TryGetProperty("listValues", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } v) listValues.Add(v);
            }

            var content = context.Project.Document.Content;
            var before = field switch
            {
                "title" => content.Title,
                "author" => content.Author ?? "",
                "abstractZh" => content.AbstractZh ?? "",
                "abstractEn" => content.AbstractEn ?? "",
                "acknowledgements" => content.Acknowledgements ?? "",
                "keywordsZh" => string.Join("；", content.KeywordsZh),
                "keywordsEn" => string.Join("; ", content.KeywordsEn),
                "references" => string.Join("\n", content.References),
                "coverField" => coverKey is not null ? context.Project.Document.CoverFields.GetValueOrDefault(coverKey, "") : "",
                _ => ""
            };
            var after = listValues.Count > 0 ? string.Join(field == "references" ? "\n" : "；", listValues) : textValue ?? "";

            var proposal = new AgentEditProposal
            {
                Kind = "frontMatter",
                Title = OptionalString(arguments, "title") ?? $"更新 {field}",
                Rationale = OptionalString(arguments, "rationale") ?? "",
                FrontMatterField = field,
                CoverFieldKey = coverKey,
                TextValue = textValue,
                ListValues = listValues,
                ExpectedTargetHash = AgentProposalApplier.ComputeTargetHash(context.Project.Document, "frontMatter", null, field, coverKey),
                BeforePreview = string.IsNullOrWhiteSpace(before) ? "（空）" : before,
                AfterPreview = string.IsNullOrWhiteSpace(after) ? "（空）" : after
            };
            context.Proposals.Add(proposal);

            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new { ProposalId = proposal.Id, Status = "queued_for_review", Field = field }),
                $"生成前置信息提案「{proposal.Title}」",
                Proposal: proposal));
        }
    }

    private sealed class ProposeRequirementsTool : IAgentTool
    {
        public bool IsReadOnly => false;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "propose_requirements",
            Description = "根据学校模板说明与规范提交可执行的内容检查规则草案（sectionCharacters / keywords / journalReferences / requiredText）。",
            ParametersSchema = Schema(new JsonObject
            {
                ["title"] = Prop("string", "提案标题"),
                ["rationale"] = Prop("string", "规则提取依据"),
                ["requirements"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["id"] = Prop("string", "规则唯一英文标识，例如 abstract-keywords"),
                            ["kind"] = Prop("string", "sectionCharacters | keywords | journalReferences | requiredText"),
                            ["startAnchor"] = Prop("string", "起始标题锚点（可选）"),
                            ["endAnchor"] = Prop("string", "结束标题锚点（可选）"),
                            ["minimum"] = Prop("integer", "最小数量/字数（可选）"),
                            ["maximum"] = Prop("integer", "最大数量/字数（可选）"),
                            ["text"] = Prop("string", "必须包含的文字（requiredText 使用）"),
                            ["evidence"] = Prop("string", "学校模板条款依据")
                        },
                        ["required"] = new JsonArray("id", "kind", "evidence")
                    }
                }
            }, "title", "requirements")
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var list = new List<ContentRequirement>();
            if (arguments.TryGetProperty("requirements", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var id = OptionalString(item, "id")?.Trim() ?? "";
                    var kind = OptionalString(item, "kind")?.Trim() ?? "";
                    if (id.Length == 0 || kind.Length == 0) continue;
                    list.Add(new ContentRequirement
                    {
                        Id = id,
                        Kind = kind,
                        StartAnchor = OptionalString(item, "startAnchor"),
                        EndAnchor = OptionalString(item, "endAnchor"),
                        Minimum = OptionalInt(item, "minimum"),
                        Maximum = OptionalInt(item, "maximum"),
                        Text = OptionalString(item, "text"),
                        Evidence = OptionalString(item, "evidence") ?? ""
                    });
                }
            }

            if (list.Count == 0)
                return Task.FromResult(new AgentToolExecutionResult("{\"error\":\"requirements 不能为空\"}", "规则草案为空", Succeeded: false));

            var proposal = new AgentEditProposal
            {
                Kind = "requirements",
                Title = OptionalString(arguments, "title") ?? "模板内容要求规则草案",
                Rationale = OptionalString(arguments, "rationale") ?? "",
                BeforePreview = $"现有 {context.Design?.Requirements.Count ?? 0} 条要求",
                AfterPreview = string.Join("\n", list.Select(r => $"• {r.Id} ({r.Kind}): min={r.Minimum?.ToString() ?? "-"}, max={r.Maximum?.ToString() ?? "-"} — {r.Evidence}")),
                Requirements = list
            };
            context.Proposals.Add(proposal);

            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new { ProposalId = proposal.Id, Status = "queued_for_review", RuleCount = list.Count }),
                $"生成 {list.Count} 条学校要求规则草案",
                Proposal: proposal));
        }
    }

    private sealed class UpdateTaskPlanTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "update_task_plan",
            Description = "为复杂任务创建或更新显式执行步骤清单（pending / in_progress / done / blocked），让作者实时了解 Agent 规划与进度。",
            ParametersSchema = Schema(new JsonObject
            {
                ["steps"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["id"] = Prop("string", "步骤编号，例如 s1"),
                            ["title"] = Prop("string", "简短步骤名称"),
                            ["status"] = Prop("string", "pending | in_progress | done | blocked"),
                            ["note"] = Prop("string", "可选进展说明")
                        },
                        ["required"] = new JsonArray("title", "status")
                    }
                }
            }, "steps")
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var steps = new List<AgentTaskStep>();
            if (arguments.TryGetProperty("steps", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                var idx = 1;
                foreach (var item in arr.EnumerateArray())
                {
                    var title = OptionalString(item, "title")?.Trim() ?? "";
                    if (title.Length == 0) continue;
                    var status = OptionalString(item, "status")?.Trim().ToLowerInvariant() ?? "pending";
                    if (status is not ("pending" or "in_progress" or "done" or "blocked")) status = "pending";
                    steps.Add(new AgentTaskStep
                    {
                        Id = OptionalString(item, "id")?.Trim() is { Length: > 0 } id ? id : $"s{idx}",
                        Title = title,
                        Status = status,
                        Note = OptionalString(item, "note")?.Trim()
                    });
                    idx++;
                }
            }

            context.Session.TaskPlan = steps;
            context.OnPlanUpdated?.Invoke(steps);
            var done = steps.Count(s => s.Status == "done");
            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new { Updated = true, Total = steps.Count, Done = done }),
                $"更新任务计划（{done}/{steps.Count} 完成）"));
        }
    }

    private sealed class UpdateThesisMemoryTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "update_thesis_memory",
            Description = "沉淀本篇论文的跨会话长期记忆：研究目标、统一术语中英文译法、导师偏好的写作风格与规范约束。",
            ParametersSchema = Schema(new JsonObject
            {
                ["researchGoal"] = Prop("string", "论文核心研究问题与创新点概述（可选）"),
                ["writingStyle"] = Prop("string", "学术语态、格式或风格偏好（可选）"),
                ["glossary"] = new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = "需要全篇统一的术语词典（键为术语，值为规范表述或英文对照）"
                },
                ["addPreference"] = Prop("string", "新增一条导师审稿偏好或写作红线（可选）")
            })
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var memory = context.Memory;
            if (OptionalString(arguments, "researchGoal") is { Length: > 0 } goal) memory.ResearchGoal = goal.Trim();
            if (OptionalString(arguments, "writingStyle") is { Length: > 0 } style) memory.WritingStyle = style.Trim();
            if (arguments.TryGetProperty("glossary", out var glossaryEl) && glossaryEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in glossaryEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } val)
                        memory.Glossary[prop.Name.Trim()] = val.Trim();
                }
            }
            if (OptionalString(arguments, "addPreference") is { Length: > 0 } pref
                && !memory.ReviewerPreferences.Contains(pref.Trim(), StringComparer.Ordinal))
            {
                memory.ReviewerPreferences.Add(pref.Trim());
            }

            AgentMemoryStore.Save(context.Project, memory);
            context.OnMemoryUpdated?.Invoke(memory);
            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new { Saved = true, GlossaryCount = memory.Glossary.Count, Preferences = memory.ReviewerPreferences.Count }),
                $"更新论文长期记忆（术语 {memory.Glossary.Count} 条）"));
        }
    }

    private sealed class ListLiteratureTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "list_literature",
            Description = "列出当前论文项目已导入的本地参考文献（PDF / BibTeX / 笔记 / 已收藏知网论文）及其 GB/T 7714 引文格式。",
            ParametersSchema = Schema([])
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var index = LiteratureLibraryStore.Load(context.Project);
            var items = index.Documents.Select(d => new
            {
                d.Id,
                d.Title,
                d.Authors,
                d.Year,
                d.Venue,
                d.Format,
                d.PageCount,
                d.CitationGb7714
            }).ToArray();

            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new { Count = items.Length, Documents = items }),
                $"查看本地文献库（{items.Length} 篇）"));
        }
    }

    private sealed class SearchLiteratureTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "search_literature",
            Description = "在当前项目已导入的本地 PDF、BibTeX、笔记和知网收藏文献中检索关键词或研究概念，返回带页码的真实摘录与 GB/T 7714 引文。",
            ParametersSchema = Schema(new JsonObject
            {
                ["query"] = Prop("string", "检索词或概念（支持中英文）"),
                ["documentId"] = Prop("string", "限定某篇文献 ID（可选）"),
                ["maxResults"] = Prop("integer", "最多返回条数，默认 6")
            }, "query")
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var query = OptionalString(arguments, "query") ?? "";
            var docId = OptionalString(arguments, "documentId");
            var max = OptionalInt(arguments, "maxResults") ?? 6;
            var hits = LiteratureLibraryStore.Search(context.Project, query, docId, max);
            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new { Query = query, HitCount = hits.Count, Hits = hits }),
                $"检索本地文献「{query}」（命中 {hits.Count} 条）"));
        }
    }

    private sealed class CnkiSearchTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "cnki_search",
            Description = "通过本机已安装的知网检索 CLI（ExquisiteCore/cnki-search）检索中国知网真实学术论文，支持按主题/标题/作者、年份、核心期刊/CSSCI/SCI/硕博论文筛选，并可免登录直接导出官方 GB/T 7714-2025 引文。绝不编造不存在的文献。",
            ParametersSchema = Schema(new JsonObject
            {
                ["query"] = Prop("string", "知网检索关键词（多词以空格分隔）"),
                ["field"] = Prop("string", "topic（默认）| keyword | title | author | abstract | fulltext | doi"),
                ["sort"] = Prop("string", "relevance（默认）| date | cited | downloads"),
                ["fromYear"] = Prop("integer", "起始年份，例如 2020（可选）"),
                ["toYear"] = Prop("integer", "结束年份，例如 2026（可选）"),
                ["docType"] = Prop("string", "journal | master | phd | conference（可选，逗号分隔）"),
                ["source"] = Prop("string", "core | cssci | sci | ei | cscd | wjci | ami（可选，逗号分隔）"),
                ["size"] = Prop("integer", "返回篇数 1-20，默认 10"),
                ["citationOnly"] = Prop("boolean", "true 表示直接导出知网官方 GB/T 7714-2025 引文列表"),
                ["saveToLibrary"] = Prop("boolean", "true 表示将检索结果同步收藏到项目本地文献库以便复用（默认 false）")
            }, "query")
        };

        public async Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var bridge = context.CnkiBridge ?? new ProcessCnkiSearchBridge();
            var request = new CnkiSearchRequest
            {
                Query = OptionalString(arguments, "query") ?? "",
                Field = OptionalString(arguments, "field") ?? "topic",
                Sort = OptionalString(arguments, "sort") ?? "relevance",
                FromYear = OptionalInt(arguments, "fromYear"),
                ToYear = OptionalInt(arguments, "toYear"),
                DocType = OptionalString(arguments, "docType"),
                Source = OptionalString(arguments, "source"),
                Size = Math.Clamp(OptionalInt(arguments, "size") ?? 10, 1, 20),
                CitationOnly = OptionalBool(arguments, "citationOnly", fallback: false)
            };

            var outcome = await bridge.SearchAsync(request, cancellationToken).ConfigureAwait(false);
            if (!outcome.Succeeded)
            {
                return new AgentToolExecutionResult(
                    ThesisJson.Serialize(new { outcome.Succeeded, outcome.ExitCode, Error = outcome.Message }),
                    $"知网检索未完成：{outcome.Message}",
                    Succeeded: false);
            }

            if (OptionalBool(arguments, "saveToLibrary", fallback: false) && outcome.Results.Count > 0)
            {
                foreach (var entry in outcome.Results)
                {
                    LiteratureLibraryStore.AddOrUpdateFromCnki(
                        context.Project,
                        entry.Title,
                        entry.Authors,
                        entry.Year,
                        entry.Source,
                        entry.Citation,
                        sourceUrl: entry.Url);
                }
                context.OnLiteratureUpdated?.Invoke();
            }

            return new AgentToolExecutionResult(
                ThesisJson.Serialize(new
                {
                    outcome.Message,
                    Count = outcome.Results.Count,
                    Citations = outcome.RawCitations,
                    Results = outcome.Results.Select(r => new { r.Seq, r.Title, r.Authors, r.Source, r.Year, r.Issue, r.DocType, r.Cited, r.Url, r.Citation })
                }),
                $"知网检索「{request.Query}」（{outcome.Results.Count} 篇）");
        }
    }

    private sealed class CnkiDetailTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "cnki_detail",
            Description = "针对 cnki_search 返回的原始 paperUrl 获取知网论文详情（摘要、关键词、期刊卷期页码与官方 GB/T 7714-2025 引文），并自动存入项目本地文献库以供后续引用。",
            ParametersSchema = Schema(new JsonObject
            {
                ["paperUrl"] = Prop("string", "cnki_search 返回的原始详情链接 url（切勿手工拼接）")
            }, "paperUrl")
        };

        public async Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var url = OptionalString(arguments, "paperUrl") ?? "";
            var bridge = context.CnkiBridge ?? new ProcessCnkiSearchBridge();
            var detail = await bridge.GetDetailAsync(url, cancellationToken).ConfigureAwait(false);
            if (!detail.Succeeded)
            {
                return new AgentToolExecutionResult(
                    ThesisJson.Serialize(new { detail.Succeeded, detail.ExitCode, Error = detail.Message }),
                    $"获取知网详情失败：{detail.Message}",
                    Succeeded: false);
            }

            if (!string.IsNullOrWhiteSpace(detail.Title))
            {
                LiteratureLibraryStore.AddOrUpdateFromCnki(
                    context.Project,
                    detail.Title,
                    detail.Authors,
                    detail.Year,
                    detail.Venue,
                    detail.Citation,
                    detail.Abstract,
                    url);
                context.OnLiteratureUpdated?.Invoke();
            }

            return new AgentToolExecutionResult(
                ThesisJson.Serialize(new
                {
                    detail.Title,
                    detail.Authors,
                    detail.Year,
                    detail.Venue,
                    detail.Abstract,
                    detail.Citation
                }),
                $"获取知网详情《{(detail.Title.Length > 0 ? detail.Title : "论文")}》并入库");
        }
    }

    private sealed class GetLayoutAuditTool : IAgentTool
    {
        public bool IsReadOnly => true;
        public LlmToolDefinition Definition { get; } = new()
        {
            Name = "get_layout_audit",
            Description = "分析当前项目最新导出的校样 PDF 真实版面（页数、越界文字/图片、孤行标题、目录页码核对），用于发现排版问题并提出针对性精简或表格调整提案。",
            ParametersSchema = Schema([])
        };

        public Task<AgentToolExecutionResult> ExecuteAsync(AgentToolContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            var pdfPath = ResolveLatestPdfPath(context);
            if (pdfPath is null)
            {
                return Task.FromResult(new AgentToolExecutionResult(
                    ThesisJson.Serialize(new
                    {
                        HasPdf = false,
                        Message = "尚未找到已导出的校样 PDF。请提示作者先点击右上角「导出论文 → 导出校样（DOCX 和 PDF）」后再进行版面诊断。"
                    }),
                    "检查 PDF 版面（尚未导出校样 PDF）"));
            }

            var content = context.Project.Document.Content;
            var manifest = new LayoutManifest();
            foreach (var ch in content.Chapters)
            {
                if (!string.IsNullOrWhiteSpace(ch.Title)) manifest.Headings.Add(ch.Title);
                foreach (var sec in ch.Sections)
                    if (!string.IsNullOrWhiteSpace(sec.Title)) manifest.Headings.Add(sec.Title);
            }

            var facts = PdfLayoutAudit.Analyze(pdfPath, manifest, cancellationToken);
            return Task.FromResult(new AgentToolExecutionResult(
                ThesisJson.Serialize(new
                {
                    HasPdf = true,
                    PdfFile = Path.GetFileName(pdfPath),
                    facts.PageCount,
                    ErrorCount = facts.Errors.Count,
                    Errors = facts.Errors.Take(30).ToArray(),
                    ReviewItems = facts.ReviewItems.Take(20).ToArray(),
                    TocPageCount = facts.TocPages.Count
                }),
                $"版面审计：{facts.PageCount} 页，{facts.Errors.Count} 处版面问题"));
        }

        private static string? ResolveLatestPdfPath(AgentToolContext context)
        {
            if (!string.IsNullOrWhiteSpace(context.LatestPdfPath) && File.Exists(context.LatestPdfPath))
                return context.LatestPdfPath;

            var projectDir = Path.GetDirectoryName(context.Project.Path);
            if (string.IsNullOrWhiteSpace(projectDir)) return null;

            var jobsDir = Path.Combine(projectDir, ".thesis", "jobs");
            if (Directory.Exists(jobsDir))
            {
                var latestJobPdf = Directory.EnumerateFiles(jobsDir, "*.pdf", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (latestJobPdf is not null) return latestJobPdf;
            }

            return Directory.EnumerateFiles(projectDir, "*.pdf", SearchOption.TopDirectoryOnly)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
    }
}
