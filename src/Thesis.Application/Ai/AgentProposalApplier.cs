using System.Security.Cryptography;
using System.Text;
using Thesis.Core;
using Thesis.Schema;

namespace Thesis.Application.Ai;

public sealed record ProposalApplyOutcome(
    bool Applied,
    string Message,
    bool ModifiedContent = false,
    bool ModifiedTemplateDesign = false,
    string? SelectNodeId = null);

/// <summary>
/// Validates and applies structured Agent proposals with conflict checks, native-block protection, and LaTeX validation.
/// </summary>
public static class AgentProposalApplier
{
    public static string ComputeTargetHash(ThesisProject project, string kind, string? nodeId, string? frontMatterField = null, string? coverFieldKey = null)
    {
        var content = project.Content;
        var payload = kind switch
        {
            "outline" => ThesisJson.Serialize(content.Chapters.Select(c => new { c.Id, c.Title, Sections = c.Sections.Select(s => new { s.Id, s.Title }) })),
            "sectionBlocks" => ComputeSectionSnapshot(content, nodeId),
            "frontMatter" => ComputeFrontMatterSnapshot(project, frontMatterField, coverFieldKey),
            "requirements" => "requirements",
            _ => ""
        };
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    public static string FormatBlocksPreview(IReadOnlyList<ThesisContentBlock> blocks, int maxLength = 700)
    {
        if (blocks.Count == 0) return "（空）";
        var sb = new StringBuilder();
        for (var i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            var line = b.Type switch
            {
                "table" when b.Table is { } t => $"[表格 {t.Rows.Count}×{t.Headers.Count}] {t.Caption ?? string.Join(" | ", t.Headers)}",
                "equation" => $"[公式] {b.Latex ?? b.Text ?? ""}",
                "image" => $"[图片] {b.Caption ?? b.AltText ?? b.Path ?? ""}",
                "native" => $"[原稿保护对象] {b.Text ?? b.Role ?? ""}",
                _ => (b.ParagraphStyle is "heading1" or "heading2" or "heading3" ? $"[{b.ParagraphStyle}] " : "") + ContentEditing.Text(b)
            };
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(line);
            if (sb.Length >= maxLength)
            {
                sb.Length = maxLength;
                sb.Append('…');
                break;
            }
        }
        return sb.ToString();
    }

    public static ProposalApplyOutcome Apply(
        ThesisProject project,
        TemplateDesign? design,
        AgentEditProposal proposal,
        bool ignoreStaleCheck = false)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(proposal);

        if (proposal.Status == "applied")
            return new(false, "该提案已应用，无需重复操作。");

        if (!ignoreStaleCheck && !string.IsNullOrWhiteSpace(proposal.ExpectedTargetHash) && proposal.Kind != "requirements")
        {
            var currentHash = ComputeTargetHash(project, proposal.Kind, proposal.NodeId, proposal.FrontMatterField, proposal.CoverFieldKey);
            if (!string.Equals(currentHash, proposal.ExpectedTargetHash, StringComparison.OrdinalIgnoreCase))
            {
                proposal.Status = "stale";
                proposal.StatusMessage = "目标内容在生成提案后已被修改，请重新让 AI 基于最新正文生成建议。";
                return new(false, proposal.StatusMessage);
            }
        }

        return proposal.Kind switch
        {
            "outline" => ApplyOutline(project, proposal),
            "sectionBlocks" => ApplySectionBlocks(project, proposal),
            "frontMatter" => ApplyFrontMatter(project, proposal),
            "requirements" => ApplyRequirements(design, proposal),
            _ => new(false, $"不支持的提案类型：{proposal.Kind}")
        };
    }

    private static ProposalApplyOutcome ApplyOutline(ThesisProject project, AgentEditProposal proposal)
    {
        if (proposal.OutlineChapters.Count == 0)
            return new(false, "大纲提案为空，未执行修改。");

        var content = project.Content;
        var existingByTitle = content.Chapters
            .GroupBy(c => NormalizeKey(c.Title), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var builtChapters = new List<ThesisChapterContent>();
        foreach (var chapterSpec in proposal.OutlineChapters)
        {
            if (string.IsNullOrWhiteSpace(chapterSpec.Title)) continue;
            existingByTitle.TryGetValue(NormalizeKey(chapterSpec.Title), out var existing);

            var chapter = existing is not null && proposal.ReplaceExistingOutline
                ? ThesisJson.Clone(existing)
                : new ThesisChapterContent { Title = chapterSpec.Title.Trim() };
            chapter.Title = chapterSpec.Title.Trim();

            if (!string.IsNullOrWhiteSpace(chapterSpec.Summary) && !HasAuthoredBody(chapter))
            {
                var hint = chapterSpec.TargetCharacters is > 0
                    ? $"【写作要点（建议约 {chapterSpec.TargetCharacters} 字）】{chapterSpec.Summary.Trim()}"
                    : $"【写作要点】{chapterSpec.Summary.Trim()}";
                chapter.Blocks.Add(new ThesisContentBlock { Type = "paragraph", ParagraphStyle = "body", Text = hint });
            }

            var existingSections = chapter.Sections
                .GroupBy(s => NormalizeKey(s.Title), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            if (chapterSpec.Sections.Count > 0 && !chapter.OrderedContentIncludesSections)
            {
                var nextSections = new List<ThesisSectionContent>();
                foreach (var secSpec in chapterSpec.Sections)
                {
                    if (string.IsNullOrWhiteSpace(secSpec.Title)) continue;
                    existingSections.TryGetValue(NormalizeKey(secSpec.Title), out var existingSection);
                    var section = existingSection is not null
                        ? ThesisJson.Clone(existingSection)
                        : new ThesisSectionContent { Title = secSpec.Title.Trim() };
                    section.Title = secSpec.Title.Trim();
                    if (!string.IsNullOrWhiteSpace(secSpec.Summary) && !HasAuthoredSectionBody(section))
                    {
                        var hint = secSpec.TargetCharacters is > 0
                            ? $"【写作要点（建议约 {secSpec.TargetCharacters} 字）】{secSpec.Summary.Trim()}"
                            : $"【写作要点】{secSpec.Summary.Trim()}";
                        section.Blocks.Add(new ThesisContentBlock { Type = "paragraph", ParagraphStyle = "body", Text = hint });
                    }
                    nextSections.Add(section);
                }
                chapter.Sections = nextSections;
            }

            builtChapters.Add(chapter);
        }

        if (proposal.ReplaceExistingOutline)
        {
            // Keep any existing chapter that already has substantial user-authored content and wasn't matched.
            var builtKeys = builtChapters.Select(c => NormalizeKey(c.Title)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var preserved = content.Chapters.Where(c => !builtKeys.Contains(NormalizeKey(c.Title)) && HasAuthoredBody(c)).ToList();
            content.Chapters = [.. builtChapters, .. preserved];
        }
        else
        {
            // Remove untouched default placeholder chapter "绪论" if empty.
            if (content.Chapters.Count == 1 && content.Chapters[0] is { Title: "绪论", Sections.Count: 0 } placeholder && !HasAuthoredBody(placeholder))
            {
                content.Chapters.Clear();
            }
            content.Chapters.AddRange(builtChapters);
        }

        project.PlanPath = null;
        proposal.Status = "applied";
        proposal.StatusMessage = $"已更新论文大纲，共 {content.Chapters.Count} 章。";
        return new(true, proposal.StatusMessage, ModifiedContent: true, SelectNodeId: builtChapters.FirstOrDefault()?.Id);
    }

    private static ProposalApplyOutcome ApplySectionBlocks(ThesisProject project, AgentEditProposal proposal)
    {
        if (string.IsNullOrWhiteSpace(proposal.NodeId))
            return new(false, "提案缺少目标章节标识。");

        // Validate every proposed equation before mutating anything.
        foreach (var op in proposal.BlockOperations)
        {
            foreach (var block in op.Blocks)
            {
                if (block.Type == "native")
                    return new(false, "AI 提案不得伪造或修改原稿保护对象（thesis-native）。");
                if (block.Type == "equation" && !string.IsNullOrWhiteSpace(block.Latex))
                {
                    try { _ = LatexMath.Parse(block.Latex); }
                    catch (InvalidDataException ex) { return new(false, $"提案包含语法无效的 LaTeX 公式：{ex.Message}"); }
                }
            }
        }

        if (proposal.NodeId is "abstract.zh" or "abstract.en" or "references" or "acknowledgements")
        {
            return ApplyFrontNodeAsBlocks(project, proposal);
        }

        var (chapter, section) = FindNode(project.Content, proposal.NodeId);
        if (chapter is null)
            return new(false, $"未找到目标节点：{proposal.NodeId}");
        if (chapter.OrderedContentIncludesSections)
            return new(false, "目标章节处于原稿顺序保护状态，请先在工具栏将其转换为 Markdown 或新建可编辑章节。");

        var blocks = section is not null
            ? ContentEditing.Read(section.Paragraphs, section.Blocks, section.Tables)
            : ContentEditing.Read(chapter.Paragraphs, chapter.Blocks, chapter.Tables);

        if (blocks.Any(b => b.Type == "native"))
            return new(false, "目标节点包含受保护的原稿 Word 对象（thesis-native），AI 禁止直接改写该节点。");

        foreach (var op in proposal.BlockOperations)
        {
            var normalizedBlocks = op.Blocks.Select(NormalizeBlock).ToList();
            switch (op.Action)
            {
                case "replaceAll":
                    blocks = normalizedBlocks;
                    break;
                case "append":
                    blocks.AddRange(normalizedBlocks);
                    break;
                case "insertAt":
                    var insertIndex = Math.Clamp(op.StartIndex, 0, blocks.Count);
                    blocks.InsertRange(insertIndex, normalizedBlocks);
                    break;
                case "replaceRange":
                    var start = Math.Clamp(op.StartIndex, 0, blocks.Count);
                    var end = Math.Clamp(op.EndIndex, start, blocks.Count);
                    blocks.RemoveRange(start, end - start);
                    blocks.InsertRange(start, normalizedBlocks);
                    break;
                case "deleteRange":
                    var delStart = Math.Clamp(op.StartIndex, 0, blocks.Count);
                    var delEnd = Math.Clamp(op.EndIndex, delStart, blocks.Count);
                    blocks.RemoveRange(delStart, delEnd - delStart);
                    break;
                default:
                    return new(false, $"不支持的块编辑操作：{op.Action}");
            }
        }

        if (section is not null)
        {
            section.Markdown = null;
            section.Paragraphs.Clear();
            section.Tables.Clear();
            section.Blocks = blocks;
        }
        else
        {
            chapter.Markdown = null;
            chapter.Paragraphs.Clear();
            chapter.Tables.Clear();
            chapter.Blocks = blocks;
        }

        project.PlanPath = null;
        proposal.Status = "applied";
        proposal.StatusMessage = $"已更新「{proposal.NodeLabel ?? (section?.Title ?? chapter.Title)}」（共 {blocks.Count} 个内容块）。";
        return new(true, proposal.StatusMessage, ModifiedContent: true, SelectNodeId: proposal.NodeId);
    }

    private static ProposalApplyOutcome ApplyFrontNodeAsBlocks(ThesisProject project, AgentEditProposal proposal)
    {
        var lines = proposal.BlockOperations.SelectMany(o => o.Blocks).Select(ContentEditing.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        var joined = string.Join("\n", lines);
        switch (proposal.NodeId)
        {
            case "abstract.zh": project.Content.AbstractZh = joined; break;
            case "abstract.en": project.Content.AbstractEn = joined; break;
            case "acknowledgements": project.Content.Acknowledgements = joined; break;
            case "references": project.Content.References = lines; break;
        }
        project.PlanPath = null;
        proposal.Status = "applied";
        proposal.StatusMessage = $"已更新「{proposal.NodeLabel ?? proposal.NodeId}」。";
        return new(true, proposal.StatusMessage, ModifiedContent: true, SelectNodeId: proposal.NodeId);
    }

    private static ProposalApplyOutcome ApplyFrontMatter(ThesisProject project, AgentEditProposal proposal)
    {
        var content = project.Content;
        switch (proposal.FrontMatterField)
        {
            case "title": content.Title = proposal.TextValue?.Trim() ?? content.Title; break;
            case "author": content.Author = proposal.TextValue?.Trim(); break;
            case "abstractZh": content.AbstractZh = proposal.TextValue ?? ""; break;
            case "abstractEn": content.AbstractEn = proposal.TextValue ?? ""; break;
            case "acknowledgements": content.Acknowledgements = proposal.TextValue ?? ""; break;
            case "keywordsZh": content.KeywordsZh = proposal.ListValues.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList(); break;
            case "keywordsEn": content.KeywordsEn = proposal.ListValues.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList(); break;
            case "references": content.References = proposal.ListValues.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList(); break;
            case "coverField":
                if (string.IsNullOrWhiteSpace(proposal.CoverFieldKey)) return new(false, "缺少封面字段名称。");
                project.CoverFields[proposal.CoverFieldKey] = proposal.TextValue ?? "";
                break;
            default:
                return new(false, $"不支持的前置信息字段：{proposal.FrontMatterField}");
        }

        project.PlanPath = null;
        proposal.Status = "applied";
        proposal.StatusMessage = $"已更新「{proposal.Title}」。";
        var targetNode = proposal.FrontMatterField switch
        {
            "abstractZh" => "abstract.zh",
            "abstractEn" => "abstract.en",
            "references" => "references",
            "acknowledgements" => "acknowledgements",
            _ => null
        };
        return new(true, proposal.StatusMessage, ModifiedContent: true, SelectNodeId: targetNode);
    }

    private static ProposalApplyOutcome ApplyRequirements(TemplateDesign? design, AgentEditProposal proposal)
    {
        if (design is null)
            return new(false, "当前项目尚未关联模板设计，请先在「模板」页导入学校模板或使用通用模板。");
        if (proposal.Requirements.Count == 0)
            return new(false, "未包含有效的学校要求规则。");

        foreach (var req in proposal.Requirements)
        {
            if (string.IsNullOrWhiteSpace(req.Id)) continue;
            design.Requirements.RemoveAll(existing => string.Equals(existing.Id, req.Id, StringComparison.OrdinalIgnoreCase));
            design.Requirements.Add(ThesisJson.Clone(req));
        }

        proposal.Status = "applied";
        proposal.StatusMessage = $"已写入 {proposal.Requirements.Count} 条学校内容要求规则。";
        return new(true, proposal.StatusMessage, ModifiedTemplateDesign: true);
    }

    private static ThesisContentBlock NormalizeBlock(ThesisContentBlock raw)
    {
        var copy = ThesisJson.Clone(raw);
        if (string.IsNullOrWhiteSpace(copy.Type)) copy.Type = "paragraph";
        if (copy.Type == "paragraph")
        {
            copy.ParagraphStyle ??= "body";
            if (copy.Runs.Count == 0 && !string.IsNullOrEmpty(copy.Text))
            {
                copy.Runs = [new ThesisTextRun { Text = copy.Text }];
            }
            else if (copy.Runs.Count > 0)
            {
                copy.Text = string.Concat(copy.Runs.Select(r => r.Text));
            }
        }
        else if (copy.Type == "equation")
        {
            copy.DisplayEquation = true;
            copy.Latex ??= copy.Text ?? "";
        }
        return copy;
    }

    private static (ThesisChapterContent? Chapter, ThesisSectionContent? Section) FindNode(ThesisContent content, string nodeId)
    {
        foreach (var chapter in content.Chapters)
        {
            if (chapter.Id == nodeId) return (chapter, null);
            foreach (var section in chapter.Sections)
            {
                if (section.Id == nodeId) return (chapter, section);
            }
        }
        return (null, null);
    }

    private static string ComputeSectionSnapshot(ThesisContent content, string? nodeId)
    {
        if (nodeId is null) return "";
        if (nodeId == "abstract.zh") return content.AbstractZh ?? "";
        if (nodeId == "abstract.en") return content.AbstractEn ?? "";
        if (nodeId == "acknowledgements") return content.Acknowledgements ?? "";
        if (nodeId == "references") return string.Join("\n", content.References);
        var (chapter, section) = FindNode(content, nodeId);
        if (chapter is null) return "";
        if (section is not null)
            return section.Markdown ?? ThesisJson.Serialize(ContentEditing.Read(section.Paragraphs, section.Blocks, section.Tables));
        return chapter.Markdown ?? ThesisJson.Serialize(ContentEditing.Read(chapter.Paragraphs, chapter.Blocks, chapter.Tables));
    }

    private static string ComputeFrontMatterSnapshot(ThesisProject project, string? field, string? coverKey) => field switch
    {
        "title" => project.Content.Title,
        "author" => project.Content.Author ?? "",
        "abstractZh" => project.Content.AbstractZh ?? "",
        "abstractEn" => project.Content.AbstractEn ?? "",
        "acknowledgements" => project.Content.Acknowledgements ?? "",
        "keywordsZh" => string.Join(";", project.Content.KeywordsZh),
        "keywordsEn" => string.Join(";", project.Content.KeywordsEn),
        "references" => string.Join("\n", project.Content.References),
        "coverField" => coverKey is not null && project.CoverFields.TryGetValue(coverKey, out var value) ? value : "",
        _ => ""
    };

    private static bool HasAuthoredBody(ThesisChapterContent chapter) =>
        !string.IsNullOrWhiteSpace(chapter.Markdown)
        || chapter.Paragraphs.Any(p => !string.IsNullOrWhiteSpace(p))
        || chapter.Tables.Count > 0
        || chapter.Blocks.Any(b => b.Type != "paragraph" || !string.IsNullOrWhiteSpace(ContentEditing.Text(b)))
        || chapter.Sections.Any(HasAuthoredSectionBody);

    private static bool HasAuthoredSectionBody(ThesisSectionContent section) =>
        !string.IsNullOrWhiteSpace(section.Markdown)
        || section.Paragraphs.Any(p => !string.IsNullOrWhiteSpace(p))
        || section.Tables.Count > 0
        || section.Blocks.Any(b => b.Type != "paragraph" || !string.IsNullOrWhiteSpace(ContentEditing.Text(b)));

    private static string NormalizeKey(string title) =>
        HeadingTitleNormalizer.TryParseChapter(title.Trim(), out _, out var clean) ? clean : title.Trim();
}
