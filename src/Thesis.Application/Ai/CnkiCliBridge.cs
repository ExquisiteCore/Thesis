using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Thesis.Application.Ai;

public sealed class CnkiSearchRequest
{
    public required string Query { get; init; }
    public string Field { get; init; } = "topic";
    public string Sort { get; init; } = "relevance";
    public int? FromYear { get; init; }
    public int? ToYear { get; init; }
    public string? DocType { get; init; }
    public string? Source { get; init; }
    public int Size { get; init; } = 10;
    public bool CitationOnly { get; init; }
}

public sealed class CnkiPaperEntry
{
    public int Seq { get; set; }
    public string Title { get; set; } = "";
    public string Authors { get; set; } = "";
    public string Source { get; set; } = "";
    public string Year { get; set; } = "";
    public string Issue { get; set; } = "";
    public string DocType { get; set; } = "";
    public string Cited { get; set; } = "";
    public string Downloads { get; set; } = "";
    public string Url { get; set; } = "";
    public string Citation { get; set; } = "";
}

public sealed record CnkiSearchOutcome(
    bool Succeeded,
    int ExitCode,
    string Message,
    IReadOnlyList<CnkiPaperEntry> Results,
    string RawCitations = "");

public sealed record CnkiDetailOutcome(
    bool Succeeded,
    int ExitCode,
    string Message,
    string RawJson = "",
    string Title = "",
    string Authors = "",
    string Year = "",
    string Venue = "",
    string Abstract = "",
    string Citation = "");

public interface ICnkiSearchBridge
{
    Task<(bool Available, string VersionOrError)> ProbeAsync(CancellationToken cancellationToken = default);
    Task<CnkiSearchOutcome> SearchAsync(CnkiSearchRequest request, CancellationToken cancellationToken = default);
    Task<CnkiDetailOutcome> GetDetailAsync(string paperUrl, CancellationToken cancellationToken = default);
}

/// <summary>
/// Safe serial wrapper around the local user-installed `cnki` CLI (ExquisiteCore/cnki-search).
/// Uses ProcessStartInfo.ArgumentList (no shell interpolation), enforces serial execution to respect rate limits,
/// and surfaces captcha/anti-bot exit code 2 transparently without bypassing or fabricating results.
/// </summary>
public sealed class ProcessCnkiSearchBridge(string executableName = "cnki") : ICnkiSearchBridge
{
    private static readonly SemaphoreSlim SerialGate = new(1, 1);
    private static readonly HashSet<string> AllowedFields = new(["topic", "keyword", "title", "author", "abstract", "fulltext", "doi"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AllowedSorts = new(["relevance", "date", "cited", "downloads"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AllowedTypes = new(["journal", "master", "phd", "conference", "newspaper", "yearbook"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AllowedSources = new(["core", "sci", "ei", "cssci", "cscd", "wjci", "ami"], StringComparer.OrdinalIgnoreCase);

    public async Task<(bool Available, string VersionOrError)> ProbeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var (exit, stdout, stderr) = await RunProcessAsync(["--version"], TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            if (exit == 0)
            {
                var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "cnki";
                return (true, line);
            }
            return (false, string.IsNullOrWhiteSpace(stderr) ? $"cnki 退出码 {exit}" : stderr.Trim());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            return (false, "未在 PATH 中检测到本地 cnki CLI（可从 https://github.com/ExquisiteCore/cnki-search 安装）。");
        }
    }

    public async Task<CnkiSearchOutcome> SearchAsync(CnkiSearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Query))
            return new(false, 4, "检索关键词不能为空。", []);

        var args = new List<string> { "search", request.Query.Trim() };
        var field = AllowedFields.Contains(request.Field) ? request.Field.ToLowerInvariant() : "topic";
        var sort = AllowedSorts.Contains(request.Sort) ? request.Sort.ToLowerInvariant() : "relevance";
        args.Add($"--field={field}");
        args.Add($"--sort={sort}");
        args.Add($"--size={Math.Clamp(request.Size, 1, 30)}");
        args.Add(request.CitationOnly ? "--format=citation" : "--format=json");

        if (request.FromYear is >= 1950 and <= 2100) args.Add($"--from={request.FromYear.Value}");
        if (request.ToYear is >= 1950 and <= 2100) args.Add($"--to={request.ToYear.Value}");
        if (!string.IsNullOrWhiteSpace(request.DocType))
        {
            foreach (var token in request.DocType.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (AllowedTypes.Contains(token)) args.Add($"--type={token.ToLowerInvariant()}");
        }
        if (!string.IsNullOrWhiteSpace(request.Source))
        {
            foreach (var token in request.Source.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (AllowedSources.Contains(token)) args.Add($"--source={token.ToLowerInvariant()}");
        }

        await SerialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (exit, stdout, stderr) = await RunProcessAsync(args, TimeSpan.FromSeconds(95), cancellationToken).ConfigureAwait(false);
            if (exit == 2)
                return new(false, 2, "知网触发安全验证或访问频率限制，已停止本次检索（不绕过验证码，也不编造文献）。请稍后重试或改用已导入的本地 PDF 文献库。", []);
            if (exit == 3)
                return new(true, 3, "知网未检索到匹配论文，请尝试放宽检索词、年份或来源筛选。", []);
            if (exit != 0)
                return new(false, exit, FormatCliError(exit, stderr), []);

            if (request.CitationOnly)
            {
                var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var entries = lines.Select((line, i) => new CnkiPaperEntry { Seq = i + 1, Citation = line, Title = line }).ToList();
                return new(true, 0, $"已导出 {entries.Count} 条 CNKI 官方 GB/T 7714-2025 引文。", entries, stdout.Trim());
            }

            var parsed = ParseSearchJson(stdout);
            return new(true, 0, $"知网检索成功，返回 {parsed.Count} 篇文献。", parsed);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            return new(false, -1, "未检测到本地 cnki CLI。可安装 ExquisiteCore/cnki-search 后重启，或在「文献库」导入本地 PDF / BibTeX 文献。", []);
        }
        finally
        {
            SerialGate.Release();
        }
    }

    public async Task<CnkiDetailOutcome> GetDetailAsync(string paperUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(paperUrl) || !Uri.TryCreate(paperUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return new(false, 4, "paperUrl 必须是 cnki_search 返回的有效 http/https 论文详情链接。");

        await SerialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (exit, stdout, stderr) = await RunProcessAsync(["detail", paperUrl.Trim(), "--format=json"], TimeSpan.FromSeconds(65), cancellationToken).ConfigureAwait(false);
            if (exit == 2)
                return new(false, 2, "知网详情页触发安全验证或反爬拦截，已保留先前检索摘要，未编造详情。");
            if (exit != 0)
                return new(false, exit, FormatCliError(exit, stderr));

            return ParseDetailJson(stdout);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            return new(false, -1, "未检测到本地 cnki CLI。");
        }
        finally
        {
            SerialGate.Release();
        }
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        IReadOnlyList<string> args,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executableName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) startInfo.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* Best effort cleanup. */ }
            if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                throw new TimeoutException($"cnki 命令超时（>{(int)timeout.TotalSeconds} 秒）。");
            throw;
        }

        return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static List<CnkiPaperEntry> ParseSearchJson(string stdout)
    {
        var list = new List<CnkiPaperEntry>();
        if (string.IsNullOrWhiteSpace(stdout)) return list;
        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        JsonElement resultsEl = root.ValueKind == JsonValueKind.Array
            ? root
            : root.TryGetProperty("results", out var r) && r.ValueKind == JsonValueKind.Array ? r : default;
        if (resultsEl.ValueKind != JsonValueKind.Array) return list;

        var seq = 1;
        foreach (var item in resultsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            list.Add(new CnkiPaperEntry
            {
                Seq = ReadInt(item, "seq", seq++),
                Title = ReadFlexibleString(item, "title"),
                Authors = ReadFlexibleString(item, "authors"),
                Source = ReadFlexibleString(item, "source"),
                Year = ReadFlexibleString(item, "year"),
                Issue = ReadFlexibleString(item, "issue"),
                DocType = ReadFlexibleString(item, "doc_type"),
                Cited = ReadFlexibleString(item, "cited"),
                Downloads = ReadFlexibleString(item, "downloads"),
                Url = ReadFlexibleString(item, "url"),
                Citation = ReadFlexibleString(item, "citation")
            });
        }
        return list;
    }

    private static CnkiDetailOutcome ParseDetailJson(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return new(false, 1, "cnki detail 返回为空。");
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            var obj = root.TryGetProperty("detail", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
            var title = ReadFlexibleString(obj, "title");
            var authors = ReadFlexibleString(obj, "authors");
            var year = ReadFlexibleString(obj, "year");
            var venue = ReadFlexibleString(obj, "source");
            if (string.IsNullOrWhiteSpace(venue)) venue = ReadFlexibleString(obj, "journal");
            var abs = ReadFlexibleString(obj, "abstract");
            var citation = ReadFlexibleString(obj, "citation");
            return new(true, 0, $"已获取《{title}》详情。", stdout.Trim(), title, authors, year, venue, abs, citation);
        }
        catch (JsonException)
        {
            return new(true, 0, "已获取论文详情。", stdout.Trim());
        }
    }

    private static string ReadFlexibleString(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el)) return "";
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString()?.Trim() ?? "",
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.Array => string.Join(", ", el.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText()).Where(s => !string.IsNullOrWhiteSpace(s))),
            _ => ""
        };
    }

    private static int ReadInt(JsonElement obj, string property, int fallback) =>
        obj.TryGetProperty(property, out var el) && el.TryGetInt32(out var value) ? value : fallback;

    private static string FormatCliError(int exitCode, string stderr)
    {
        var detail = string.IsNullOrWhiteSpace(stderr) ? "" : " " + stderr.Trim();
        return exitCode switch
        {
            4 => "知网检索参数非法。" + detail,
            _ => $"cnki 命令执行失败（退出码 {exitCode}）。" + detail
        };
    }
}
