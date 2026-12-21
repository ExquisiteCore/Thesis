using Thesis.Core;
using Thesis.Schema;

namespace Thesis.Application.Ai;

/// <summary>
/// Pure .NET line-level LCS diff engine and per-block selection helper for Agent edit proposals.
/// </summary>
public static class AgentProposalDiff
{
    private const int MaxLcsMatrixCells = 160_000;

    public static IReadOnlyList<AgentDiffLine> ComputeLineDiff(string? beforeText, string? afterText)
    {
        var before = SplitLines(beforeText);
        var after = SplitLines(afterText);
        if (before.Length == 0 && after.Length == 0) return [];
        if (before.Length == 0) return after.Select(line => new AgentDiffLine("added", line)).ToList();
        if (after.Length == 0) return before.Select(line => new AgentDiffLine("removed", line)).ToList();

        // Trim identical prefix/suffix to shrink the LCS core.
        var prefix = 0;
        while (prefix < before.Length && prefix < after.Length && string.Equals(before[prefix], after[prefix], StringComparison.Ordinal))
            prefix++;

        var suffix = 0;
        while (suffix < before.Length - prefix && suffix < after.Length - prefix
            && string.Equals(before[before.Length - 1 - suffix], after[after.Length - 1 - suffix], StringComparison.Ordinal))
            suffix++;

        var result = new List<AgentDiffLine>(before.Length + after.Length);
        for (var i = 0; i < prefix; i++) result.Add(new AgentDiffLine("unchanged", before[i]));

        var midBefore = before.AsSpan(prefix, before.Length - prefix - suffix);
        var midAfter = after.AsSpan(prefix, after.Length - prefix - suffix);

        if ((long)midBefore.Length * midAfter.Length <= MaxLcsMatrixCells)
        {
            AppendLcsDiff(midBefore, midAfter, result);
        }
        else
        {
            foreach (var line in midBefore) result.Add(new AgentDiffLine("removed", line));
            foreach (var line in midAfter) result.Add(new AgentDiffLine("added", line));
        }

        for (var i = 0; i < suffix; i++) result.Add(new AgentDiffLine("unchanged", before[before.Length - suffix + i]));
        return result;
    }

    public static (string BeforeFull, string AfterFull) BuildFullComparison(
        ThesisProject? project,
        TemplateDesign? design,
        AgentEditProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (project is null) return (proposal.BeforePreview, proposal.AfterPreview);

        if (proposal.Kind == "outline")
        {
            var before = string.Join("\n", project.Content.Chapters.Select(c =>
                c.Title + (c.Sections.Count > 0 ? "\n  " + string.Join("\n  ", c.Sections.Select(s => s.Title)) : "")));
            var after = string.Join("\n", proposal.OutlineChapters.Select(c =>
                c.Title + (c.Sections.Count > 0 ? "\n  " + string.Join("\n  ", c.Sections.Select(s => s.Title)) : "")));
            return (before, after);
        }

        if (proposal.Kind == "sectionBlocks" && !string.IsNullOrWhiteSpace(proposal.NodeId))
        {
            var existing = ReadNodeBlocks(project.Content, proposal.NodeId);
            var before = FormatAllBlocks(existing);
            var proposed = proposal.BlockOperations.SelectMany(op => op.Blocks).ToList();
            var after = FormatAllBlocks(proposed);
            return (before, after);
        }

        if (proposal.Kind == "requirements")
        {
            var before = design is null || design.Requirements.Count == 0
                ? ""
                : string.Join("\n", design.Requirements.Select(r => $"{r.Id} ({r.Kind}): min={r.Minimum?.ToString() ?? "-"}, max={r.Maximum?.ToString() ?? "-"} — {r.Evidence}"));
            var after = string.Join("\n", proposal.Requirements.Select(r => $"{r.Id} ({r.Kind}): min={r.Minimum?.ToString() ?? "-"}, max={r.Maximum?.ToString() ?? "-"} — {r.Evidence}"));
            return (before, after);
        }

        return (proposal.BeforePreview, proposal.AfterPreview);
    }

    public static string FormatBlockSingleLine(ThesisContentBlock block) => block.Type switch
    {
        "table" when block.Table is { } t => $"[表格 {t.Rows.Count}×{t.Headers.Count}] {t.Caption ?? string.Join(" | ", t.Headers)}",
        "equation" => $"[公式] {block.Latex ?? block.Text ?? ""}",
        "image" => $"[图片] {block.Caption ?? block.AltText ?? block.Path ?? ""}",
        "native" => $"[原稿保护对象] {block.Text ?? ""}",
        _ => (block.ParagraphStyle is "heading1" or "heading2" or "heading3" ? $"[{block.ParagraphStyle}] " : "") + ContentEditing.Text(block)
    };

    public static AgentEditProposal CloneWithSelectedBlocks(AgentEditProposal proposal, IReadOnlySet<int> selectedIndices)
    {
        var copy = ThesisJson.Clone(proposal);
        if (copy.Kind != "sectionBlocks") return copy;

        var globalIndex = 0;
        foreach (var op in copy.BlockOperations)
        {
            var filtered = new List<ThesisContentBlock>();
            foreach (var block in op.Blocks)
            {
                if (selectedIndices.Contains(globalIndex)) filtered.Add(block);
                globalIndex++;
            }
            op.Blocks = filtered;
        }
        copy.AfterPreview = AgentProposalApplier.FormatBlocksPreview(copy.BlockOperations.SelectMany(o => o.Blocks).ToList());
        return copy;
    }

    private static string FormatAllBlocks(List<ThesisContentBlock> blocks) =>
        blocks.Count == 0 ? "" : string.Join("\n", blocks.Select(FormatBlockSingleLine));

    private static List<ThesisContentBlock> ReadNodeBlocks(ThesisContent content, string nodeId)
    {
        if (nodeId == "abstract.zh") return string.IsNullOrWhiteSpace(content.AbstractZh) ? [] : [new() { Text = content.AbstractZh }];
        if (nodeId == "abstract.en") return string.IsNullOrWhiteSpace(content.AbstractEn) ? [] : [new() { Text = content.AbstractEn }];
        if (nodeId == "acknowledgements") return string.IsNullOrWhiteSpace(content.Acknowledgements) ? [] : [new() { Text = content.Acknowledgements }];
        if (nodeId == "references") return content.References.Select(r => new ThesisContentBlock { Text = r }).ToList();

        foreach (var ch in content.Chapters)
        {
            if (ch.Id == nodeId) return ContentEditing.Read(ch.Paragraphs, ch.Blocks, ch.Tables);
            foreach (var sec in ch.Sections)
                if (sec.Id == nodeId) return ContentEditing.Read(sec.Paragraphs, sec.Blocks, sec.Tables);
        }
        return [];
    }

    private static void AppendLcsDiff(ReadOnlySpan<string> a, ReadOnlySpan<string> b, List<AgentDiffLine> output)
    {
        var m = a.Length;
        var n = b.Length;
        var dp = new int[m + 1, n + 1];
        for (var i = m - 1; i >= 0; i--)
        {
            for (var j = n - 1; j >= 0; j--)
            {
                dp[i, j] = string.Equals(a[i], b[j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        int x = 0, y = 0;
        while (x < m && y < n)
        {
            if (string.Equals(a[x], b[y], StringComparison.Ordinal))
            {
                output.Add(new AgentDiffLine("unchanged", a[x]));
                x++; y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                output.Add(new AgentDiffLine("removed", a[x]));
                x++;
            }
            else
            {
                output.Add(new AgentDiffLine("added", b[y]));
                y++;
            }
        }
        while (x < m) output.Add(new AgentDiffLine("removed", a[x++]));
        while (y < n) output.Add(new AgentDiffLine("added", b[y++]));
    }

    private static string[] SplitLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim() == "（空）") return [];
        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
    }
}
