using Thesis.Core;
using Thesis.OpenXml;
using Thesis.Schema;
using Markdig.Syntax;

namespace Thesis.Application;

public static class ProjectChecks
{
    public static List<ProjectIssue> Check(OpenThesisProject project)
    {
        var result = new List<ProjectIssue>(); var content = project.Document.Content;
        if (string.IsNullOrWhiteSpace(content.Title)) result.Add(new("error", "论文题目为空", "请填写题目。"));
        if (string.IsNullOrWhiteSpace(content.AbstractZh)) result.Add(new("warning", "中文摘要为空", "检查学校是否要求摘要。", "abstract.zh"));
        if (content.References.Count == 0) result.Add(new("warning", "尚无参考文献", "请录入引用过的文献。", "references"));
        if (content.Chapters.Count == 0) result.Add(new("error", "尚无正文章节", "先创建章节或导入正文。"));
        foreach (var chapter in content.Chapters)
        {
            CheckEquations(chapter.Id, chapter.Markdown, chapter.Blocks, result);
            foreach (var section in chapter.Sections)
                CheckEquations(section.Id, section.Markdown, section.Blocks, result);
            if (string.IsNullOrWhiteSpace(chapter.Title)) result.Add(new("error", "章节标题为空", "请填写章节名称。", chapter.Id));
            if (!HasBody(chapter.Markdown, chapter.Paragraphs, chapter.Blocks, chapter.Tables) &&
                !chapter.Sections.Any(section => HasBody(section.Markdown, section.Paragraphs, section.Blocks, section.Tables)))
                result.Add(new("warning", "章节只有标题，尚未填写正文", chapter.Title, chapter.Id));
            if (HasTitlePlaceholder(chapter.Title))
                result.Add(new("warning", "章节标题有待替换的文字", chapter.Title, chapter.Id));
            foreach (var section in chapter.Sections.Where(section => HasTitlePlaceholder(section.Title)
                || section.Blocks.Any(block => block.ParagraphStyle == "heading3" && HasTitlePlaceholder(ContentEditing.Text(block)))))
                result.Add(new("warning", "小节标题有待替换的文字", section.Title, section.Id));
        }
        try
        {
            foreach (var asset in ContentPaths.Assets(content)) if (!File.Exists(asset)) result.Add(new("error", "素材缺失", asset));
        }
        catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException or InvalidDataException) { result.Add(new("error", "Markdown 资源描述有误", ex.Message)); }
        var template = ThesisProjectStore.Resolve(project, project.Document.TemplatePath);
        if (template is null || !File.Exists(template)) result.Add(new("error", "模板缺失", "选择学校模板，或使用通用模板。"));
        if (ThesisProjectStore.Resolve(project, project.Document.TemplateDesignPath) is { } designPath)
        {
            try
            {
                var design = TemplateLibraryStore.Load(designPath);
                var bodyRole = design.Roles.FirstOrDefault(r => r.Role == "body");
                var unconfirmed = design.Roles.Where(r => r.Confidence < .5 && !r.Confirmed).ToArray();
                if (unconfirmed.Length > 0)
                {
                    var fallback = bodyRole is null ? "通用正文格式" : $"正文格式（{bodyRole.Font}，{bodyRole.Size:g} 磅）";
                    var details = string.Join("；", unconfirmed.Select(role =>
                    {
                        var sample = role.SampleText?.Trim() ?? "";
                        if (sample.Length > 36) sample = sample[..36] + "…";
                        return $"{role.Name}：{(sample.Length == 0 ? "未找到匹配样本段落" : $"样本“{sample}”")}";
                    }));
                    var firstRole = unconfirmed[0];
                    result.Add(new("warning", $"有 {unconfirmed.Length} 项模板格式需要核对",
                        $"{details}。这些位置目前会暂用{fallback}。点击此项可跳转模板工作台，从样本段落重新指定格式。",
                        "template:" + firstRole.Role));
                }
                if (design.Requirements.Count == 0)
                {
                    result.Add(new("info", "学校内容要求尚未配置", "字数、关键词和文献数量尚未核验。", "template:requirements"));
                }
                else
                {
                    var directory = Path.Combine(Path.GetTempPath(), "ThesisCheck", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
                    try
                    {
                        var doc = Path.Combine(directory, "check.docx"); ThesisDocumentGenerator.Generate(content, new(), doc);
                        foreach (var requirement in ContentRequirementAudit.Check(doc, design.Requirements).Where(r => !r.Passed))
                            result.Add(new("error", "学校要求未满足：" + requirement.Id, requirement.Message + "\n依据：" + requirement.Evidence));
                    }
                    finally { Directory.Delete(directory, true); }
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or System.Text.Json.JsonException) { result.Add(new("error", "模板或正文检查失败", ex.Message)); }
        }
        return result;
    }

    private static bool HasBody(string? markdown, List<string> paragraphs, List<ThesisContentBlock> blocks, List<ThesisTableContent> tables) =>
        !string.IsNullOrWhiteSpace(markdown) || paragraphs.Any(text => !string.IsNullOrWhiteSpace(text)) || tables.Count > 0
        || blocks.Any(block => block.Type switch
        {
            "paragraph" => block.ParagraphStyle is not ("heading1" or "heading2" or "heading3")
                && !string.IsNullOrWhiteSpace(ContentEditing.Text(block)),
            "native" => block.Role is not ("heading1" or "heading2" or "heading3"),
            _ => true
        });

    private static bool HasTitlePlaceholder(string title) => title.Contains("**", StringComparison.Ordinal)
        || title.Contains("【举例】", StringComparison.Ordinal)
        || title.Contains("{{", StringComparison.Ordinal);

    private static void CheckEquations(string nodeId, string? markdown, List<ThesisContentBlock> blocks, List<ProjectIssue> result)
    {
        var hasValidEquation = false;
        void ValidateLatex(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return;
            try
            {
                _ = LatexMath.Parse(source);
                hasValidEquation = true;
            }
            catch (InvalidDataException ex)
            {
                result.Add(new("error", "LaTeX 公式语法错误", ex.Message, nodeId));
            }
        }

        if (!string.IsNullOrWhiteSpace(markdown))
        {
            var document = MarkdownSupport.Parse(markdown);
            foreach (var inline in document.Descendants<Markdig.Extensions.Mathematics.MathInline>())
                ValidateLatex(inline.Content.ToString());
            foreach (var block in document.Descendants<Markdig.Extensions.Mathematics.MathBlock>())
                ValidateLatex(block.Lines.ToString());
        }

        foreach (var block in blocks)
        {
            if (block.Type == "equation" && block.Latex is not null) ValidateLatex(block.Latex);
        }

        if (hasValidEquation)
        {
            result.Add(new("info", "包含 LaTeX 公式", "导出 DOCX 时将自动转换为 Word 原生 OMML 公式；复杂排版与字体请在最终 PDF 中核对。", nodeId));
        }
    }
}
