using System.Diagnostics;
using System.IO.Compression;
using Thesis.Application;
using Thesis.Host;
using Thesis.Schema;
using Xunit;

namespace Thesis.Tests;

public sealed class HardeningRegressionTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "thesis-hardening-" + Guid.NewGuid().ToString("N"));
    public HardeningRegressionTests() => Directory.CreateDirectory(directory);
    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    private string FilePath(string name) => Path.Combine(directory, name);

    [Fact]
    public void ProjectPackageImportAcceptsDestinationWithTrailingDirectorySeparator()
    {
        var sourceDir = FilePath("src-project");
        Directory.CreateDirectory(sourceDir);
        var projectPath = Path.Combine(sourceDir, "paper.thesis.json");
        var opened = ThesisProjectStore.Create(projectPath, new ThesisProject
        {
            Content = new ThesisContent
            {
                Title = "包导入路径测试",
                Chapters = [new ThesisChapterContent { Title = "第一章", Paragraphs = ["正文。"] }]
            }
        });
        var archive = FilePath("paper.zip");
        ProjectPackage.Export(opened, archive);

        var targetWithTrailingSeparator = FilePath("unpacked") + Path.DirectorySeparatorChar;
        var importedPath = ProjectPackage.Import(archive, targetWithTrailingSeparator);

        Assert.True(File.Exists(importedPath));
        Assert.Equal("包导入路径测试", ThesisProjectStore.Open(importedPath).Document.Content.Title);
    }

    [Fact]
    public void ProjectPackageImportEnforcesStreamingByteLimit()
    {
        var archive = FilePath("oversized.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("paper.thesis.json").Open()))
                writer.Write(ThesisJson.Serialize(new ThesisProject { Content = new() { Title = "限流测试" } }));
            using (var stream = zip.CreateEntry("assets/big.bin").Open())
                stream.Write(new byte[4096]);
        }

        var destination = FilePath("rejected-oversized");
        Assert.Throws<InvalidDataException>(() => ProjectPackage.ImportCore(archive, destination, maxUncompressedBytes: 1024));
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public void ExternalProcessRunnerCancelsRunningProcessPromptly()
    {
        var executable = OperatingSystem.IsWindows() ? "pwsh" : "sh";
        var args = OperatingSystem.IsWindows()
            ? new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30" }
            : new[] { "-c", "sleep 30" };

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var stopwatch = Stopwatch.StartNew();
        Assert.Throws<OperationCanceledException>(() => ExternalProcessRunner.Run(executable, args, directory, timeoutSeconds: 30, cts.Token));
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Expected prompt cancellation, took {stopwatch.Elapsed}");
    }

    [Fact]
    public void ProjectHistoryClearRecoveryIsSafeWhenProjectHiddenDirectoryDoesNotExist()
    {
        var projectPath = FilePath("fresh.thesis.json");
        var opened = ThesisProjectStore.Create(projectPath, new ThesisProject());
        var exception = Record.Exception(() => ProjectHistoryStore.ClearRecovery(opened));
        Assert.Null(exception);
    }

    [Fact]
    public void ProjectSourceCachePruneOldEntriesKeepsNewestAndActiveDirectories()
    {
        var cacheRoot = FilePath("sources");
        Directory.CreateDirectory(cacheRoot);
        var entries = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            var sub = Path.Combine(cacheRoot, $"entry-{i}");
            Directory.CreateDirectory(sub);
            Directory.SetLastWriteTimeUtc(sub, DateTime.UtcNow.AddMinutes(-10 + i));
            entries.Add(sub);
        }

        // Keep entry-0 explicitly even though it is oldest, plus 2 newest (entry-4, entry-5).
        ProjectSourceCache.PruneOldEntries(cacheRoot, entries[0], maxKeep: 3);

        var remaining = Directory.GetDirectories(cacheRoot).Select(path => Path.GetFileName(path)!).Order().ToArray();
        Assert.Equal(["entry-0", "entry-4", "entry-5"], remaining);
    }

    [Fact]
    public void ProjectChecksValidatesLatexSyntaxAndReportsOmmlConversionInfo()
    {
        var validPath = FilePath("math-valid.thesis.json");
        var validProject = ThesisProjectStore.Create(validPath, new ThesisProject
        {
            Content = new ThesisContent
            {
                Title = "数学论文",
                AbstractZh = "摘要",
                References = ["[1] Ref."],
                Chapters =
                [
                    new ThesisChapterContent
                    {
                        Title = "模型",
                        Markdown = @"公式 $\sum_{i=1}^n x_i$ 和 $$A = \begin{pmatrix} 1 & 2 \\ 3 & 4 \end{pmatrix}$$"
                    }
                ]
            }
        });
        var validIssues = ProjectChecks.Check(validProject);
        Assert.Contains(validIssues, issue => issue.Severity == "info" && issue.Title == "包含 LaTeX 公式");
        Assert.DoesNotContain(validIssues, issue => issue.Title == "LaTeX 公式以源码保留");
        Assert.DoesNotContain(validIssues, issue => issue.Title == "LaTeX 公式语法错误");

        var brokenPath = FilePath("math-broken.thesis.json");
        var brokenProject = ThesisProjectStore.Create(brokenPath, new ThesisProject
        {
            Content = new ThesisContent
            {
                Title = "错误公式",
                Chapters =
                [
                    new ThesisChapterContent
                    {
                        Title = "错误章",
                        Blocks = [new ThesisContentBlock { Type = "equation", Latex = @"\frac{1}", DisplayEquation = true }]
                    }
                ]
            }
        });
        var brokenIssues = ProjectChecks.Check(brokenProject);
        Assert.Contains(brokenIssues, issue => issue.Severity == "error" && issue.Title == "LaTeX 公式语法错误");
    }

    [Fact]
    public void WpsComAutomationHostCandidateProgIdsAreDeduplicatedAndComplete()
    {
        var wps = WpsComAutomationHost.GetCandidateProgIds("wps");
        Assert.Contains("KWps.Application", wps);
        Assert.Contains("KWPS.Application.9", wps);
        Assert.DoesNotContain("Word.Application", wps);

        var word = WpsComAutomationHost.GetCandidateProgIds("word");
        Assert.Equal(["Word.Application"], word);

        var auto = WpsComAutomationHost.GetCandidateProgIds("auto");
        Assert.Contains("KWps.Application", auto);
        Assert.Contains("Word.Application", auto);
        Assert.Equal(auto.Count, auto.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var explicitId = WpsComAutomationHost.GetCandidateProgIds("wps", "Custom.Word.ProgId");
        Assert.Equal(["Custom.Word.ProgId"], explicitId);
    }
}
