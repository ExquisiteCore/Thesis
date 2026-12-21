using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Thesis.Gui.ViewModels;
using Thesis.Schema;
using Thesis.Application;
using Microsoft.Windows.Storage.Pickers;
using Windows.System;

namespace Thesis.Gui;

public sealed partial class MainWindow : Window, IDisposable
{
    private static readonly string[] RenderEngineDisplayNames = ["自动选择", "WPS", "Microsoft Word"];
    private static readonly string[] RenderEngineValues = ["auto", "wps", "word"];
    private static readonly string[] DefaultCoverFieldKeys = ["{{学校}}", "{{学号}}", "{{导师}}", "{{日期}}"];
    private static readonly string[] RequirementKinds = ["sectionCharacters", "keywords", "journalReferences", "requiredText"];
    private bool disposed;
#if THESIS_UI_SMOKE
    private readonly WorkspaceViewModel viewModel = new(SmokeScenario.Directory);
#else
    private readonly WorkspaceViewModel viewModel = new();
#endif
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer saveTimer;
    private bool interactionInProgress;
    private bool allowClose;
    private bool closing;

    public MainWindow(string? projectPath = null)
    {
        InitializeComponent();
        Root.DataContext = viewModel;
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Maximize();
        if (Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported()) SystemBackdrop = new MicaBackdrop();
        saveTimer = DispatcherQueue.CreateTimer();
        saveTimer.Interval = TimeSpan.FromSeconds(1);
        saveTimer.IsRepeating = false;
        saveTimer.Tick += async (_, _) =>
        {
            try
            {
                await viewModel.SaveAsync();
                if (viewModel.IsDirty && !closing) saveTimer.Start();
            }
            catch (Exception ex) { viewModel.ShowError(ex); }
        };
        viewModel.Edited += (_, _) => { saveTimer.Stop(); saveTimer.Start(); };
        AppWindow.Closing += Window_Closing;
        Closed += (_, _) => Dispose();
        InitializeWorkbench();
        if (projectPath is not null)
        {
            async Task OpenInitialProject() => await RunAsync(async () => { await viewModel.OpenAsync(projectPath); ShowPage("write"); await OfferRecoveryAsync(); });
            if (Root.IsLoaded) DispatcherQueue.TryEnqueue(async () => await OpenInitialProject());
            else Root.Loaded += async (_, _) => await OpenInitialProject();
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (interactionInProgress || viewModel.IsBusy || closing) return;
        FlushEditor();
        interactionInProgress = true;
        viewModel.HasError = false;
        try { await action(); }
        catch (Exception ex) { viewModel.ShowError(ex); }
        finally { interactionInProgress = false; }
    }

    private async void Window_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (allowClose) return;
        args.Cancel = true;
        if (closing || interactionInProgress) return;
        FlushEditor();
        closing = true;
        saveTimer.Stop();
        try
        {
            if (viewModel.IsBusy || viewModel.IsAgentRunning)
            {
                await DialogAsync("任务仍在处理", "请等待当前任务或 AI 生成结束，或点击停止后再关闭窗口。", null);
                return;
            }
            await viewModel.SaveAsync();
            previewJob?.Cancel();
            allowClose = true;
            Close();
        }
        catch (Exception ex)
        {
            viewModel.ShowError(ex);
            await DialogAsync("当前内容尚未保存", "内容仍保留在编辑器中。请使用“另存副本”保留当前修改，再处理项目冲突。", null);
        }
        finally { closing = false; }
    }

    private async Task NewAsync()
    {
        await viewModel.SaveAsync();
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var dialog = new NewProjectDialog(Path.Combine(documents, "Thesis"),
            name => SaveFileAsync("论文项目", ".thesis.json", name),
            async details => await viewModel.CreateAsync(details.Path, details.Title, details.Author, details.TemplatePath),
            () => OpenFileAsync("选择学校模板或合格论文", ".docx")) { XamlRoot = Root.XamlRoot };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) ShowPage("write");
    }

    private async Task OpenAsync()
    {
        await viewModel.SaveAsync();
        var path = await OpenFileAsync("打开论文项目", ".json");
        if (path is not null) { await viewModel.OpenAsync(path); ShowPage("write"); await OfferRecoveryAsync(); }
    }

    private Task SaveAsync() => viewModel.SaveAsync();
    private async void New_Click(object sender, RoutedEventArgs e) => await RunAsync(NewAsync);
    private async void Open_Click(object sender, RoutedEventArgs e) => await RunAsync(OpenAsync);
    private async void Save_Click(object sender, RoutedEventArgs e) => await RunAsync(SaveAsync);
    private async void NewShortcut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await RunAsync(NewAsync);
    }
    private async void OpenShortcut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await RunAsync(OpenAsync);
    }
    private async void SaveShortcut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await RunAsync(SaveAsync);
    }
    private async void SaveCopy_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var path = await SaveFileAsync("论文项目副本", ".thesis.json");
        if (path is not null) await viewModel.SaveCopyAsync(path);
    });

    private async void Import_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var path = await OpenFileAsync("导入正文", ".docx", ".json", ".md", ".markdown");
        if (path is null) return;
        if (await DialogAsync("导入并替换正文", "将替换当前项目的正文和大纲，保留模板设置。本次导入可以通过大纲下方的撤销按钮恢复。", "导入") == ContentDialogResult.Primary)
            await viewModel.ImportAsync(path);
    });

    private void AddChapter_Click(object sender, RoutedEventArgs e) { FlushEditor(); viewModel.Add(false); LoadEditorFromViewModel(); }
    private void AddSection_Click(object sender, RoutedEventArgs e) { FlushEditor(); viewModel.Add(true); LoadEditorFromViewModel(); }
    private void MoveUp_Click(object sender, RoutedEventArgs e) { FlushEditor(); viewModel.Move(-1); LoadEditorFromViewModel(); }
    private void MoveDown_Click(object sender, RoutedEventArgs e) { FlushEditor(); viewModel.Move(1); LoadEditorFromViewModel(); }
    private async void UndoStructure_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (await DialogAsync("恢复到上次大纲操作前", "将恢复新增、移动、删除或导入操作之前的正文快照，也会还原此后对正文的编辑。", "恢复") == ContentDialogResult.Primary)
        {
            viewModel.UndoStructure();
            LoadEditorFromViewModel();
        }
    });
    private async void Delete_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (await DialogAsync("删除当前章节", "该章节及所属小节将从论文中移除。可以通过大纲下方的撤销按钮恢复。", "删除") == ContentDialogResult.Primary)
        {
            viewModel.DeleteSelected();
            LoadEditorFromViewModel();
        }
    });
    private void Heading_LostFocus(object sender, RoutedEventArgs e) => viewModel.RefreshLabels();
    private void Cancel_Click(object sender, RoutedEventArgs e) => viewModel.Cancel();

    private void Template_Click(object sender, RoutedEventArgs e) => ShowPage("template");
    private async void Plan_Click(object sender, RoutedEventArgs e) => await RunAsync(() => PickProjectFileAsync("plan", "选择已确认的套版方案", ".json"));
    private async void Render_Click(object sender, RoutedEventArgs e) => await RunAsync(() => PickProjectFileAsync("render", "选择真实分页配置", ".json"));
    private async void Rules_Click(object sender, RoutedEventArgs e) => await RunAsync(() => PickProjectFileAsync("rules", "载入学校要求", ".json"));
    private async void Compose_Click(object sender, RoutedEventArgs e) => await RunAsync(() => ComposeAsync(false));
    private async void Preview_Click(object sender, RoutedEventArgs e) => await RunAsync(() => ComposeAsync(true));

    private async Task ComposeAsync(bool render)
    {
        var path = await SaveFileAsync(render ? "导出校样 DOCX 和 PDF" : "保存未分页 DOCX", ".docx", viewModel.Title);
        if (path is null) return;
        await viewModel.ComposeAsync(path, render);
        if (render && viewModel.PdfPath is not null) await ShowPdfAsync(viewModel.PdfPath);
    }

    private async void ConfigureRender_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var engine = new ComboBox { Header = "排版软件", ItemsSource = RenderEngineDisplayNames, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var panel = new StackPanel { Spacing = 16 };
        panel.Children.Add(new TextBlock { Text = "使用本机 WPS 或 Word 更新目录、分页并导出 PDF。检查程序已经内置，无需配置 Python。日常快速预览不启动 Office。", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(engine);
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "真实分页设置", Content = panel, PrimaryButtonText = "保存设置", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await viewModel.ConfigureRenderAsync(new LayoutRenderConfig { Engine = RenderEngineValues[engine.SelectedIndex] });
    });

    private async void OpenDocument_Click(object sender, RoutedEventArgs e) => await RunAsync(() => OpenPathAsync(viewModel.DocumentPath));
    private async void OpenPdf_Click(object sender, RoutedEventArgs e) => await RunAsync(() => OpenPathAsync(viewModel.PdfPath));

    private async Task PickProjectFileAsync(string kind, string title, params string[] extensions)
    {
        var path = await OpenFileAsync(title, extensions);
        if (path is not null) viewModel.SetFile(kind, path);
    }

    private async Task<string?> OpenFileAsync(string title, params string[] extensions)
    {
        var picker = new FileOpenPicker(AppWindow.Id) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, ViewMode = PickerViewMode.List, CommitButtonText = title };
        foreach (var extension in extensions.Distinct(StringComparer.OrdinalIgnoreCase)) picker.FileTypeFilter.Add(extension);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private async Task<string?> SaveFileAsync(string title, string extension, string suggestedName = "我的论文")
    {
        var picker = ProjectFilePicker.Save(this, title, extension, suggestedName);
        return (await picker.PickSaveFileAsync())?.Path;
    }

    private async Task OpenPathAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            await DialogAsync("请先生成成品", "选择模板后生成 DOCX，或配置排版软件后生成真实分页预览。", null);
            return;
        }
        if (!await Launcher.LaunchFileAsync(await Windows.Storage.StorageFile.GetFileFromPathAsync(path)))
            throw new IOException("系统尚未设置此类文件的默认打开程序。文件已保存到输出位置。");
    }

    private async void ErrorDetails_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(viewModel.ErrorDetails)) return;
        var details = new ScrollViewer
        {
            MaxHeight = 560,
            MinWidth = 520,
            Content = new TextBlock { Text = viewModel.ErrorDetails, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
        };
        await new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "技术诊断详情",
            Content = details,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        }.ShowAsync();
    }

    private Task<ContentDialogResult> DialogAsync(string title, string message, string? primary) =>
        new ContentDialog { XamlRoot = Root.XamlRoot, Title = title, Content = message, PrimaryButtonText = primary ?? "", CloseButtonText = primary is null ? "知道了" : "取消", DefaultButton = ContentDialogButton.Close }.ShowAsync().AsTask();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        saveTimer.Stop();
        editorSyncTimer?.Stop();
        externalTimer?.Stop();
        previewTimer?.Stop();
        previewJob?.Cancel();
        previewJob?.Dispose();
        previewJob = null;
        pdfPreview = null;
        viewModel.Dispose();
    }
}
