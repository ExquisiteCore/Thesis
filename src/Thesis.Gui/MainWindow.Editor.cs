using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Thesis.Core;
using Thesis.Gui.ViewModels;
using Thesis.Schema;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace Thesis.Gui;

public sealed partial class MainWindow
{
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? editorSyncTimer;
    private bool loadingEditor;
    private bool sourceEditorActive;
    private bool forceSourceEditor;
    private bool updatingToolbar;
    private bool userInteractedSinceLoad;
    private string? loadedBodyRawText;
    private string? loadedSourceText;
    private Dictionary<RichEditBox, string>? loadedObjectRawTexts;

    private float EditorFontSize => Math.Clamp((float)viewModel.Preferences.EditorFontSize, 12f, 26f);

    private void InitializeEditor()
    {
        BodyEditor.GotFocus += (_, _) => { focusedEditor = BodyEditor; UpdateEditorToolbar(); };
        BodyEditor.Paste += Editor_Paste;
        BodyEditor.PreviewKeyDown += Editor_PreviewKeyDown;
        editorSyncTimer = DispatcherQueue.CreateTimer();
        editorSyncTimer.Interval = TimeSpan.FromMilliseconds(300);
        editorSyncTimer.IsRepeating = false;
        editorSyncTimer.Tick += (_, _) => FlushEditor();
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is null or nameof(WorkspaceViewModel.BodyReadOnly))
            {
                BodyEditor.IsReadOnly = viewModel.BodyReadOnly;
                SourceBodyEditor.IsReadOnly = viewModel.BodyReadOnly;
                foreach (var segment in editorSegments) if (segment.Editor is { } editor) editor.IsReadOnly = viewModel.BodyReadOnly;
                UpdateEditorToolbar();
            }
        };
        viewModel.ContentReloaded += (_, _) => LoadEditorFromViewModel();
        Closed += (_, _) => editorSyncTimer?.Stop();
        UpdateEditorFontLabel();
        LoadEditorFromViewModel();
    }

    private void LoadEditorFromViewModel()
    {
        if (loadingEditor || !viewModel.HasProject) return;
        editorSyncTimer?.Stop();
        loadingEditor = true;
        userInteractedSinceLoad = false;
        loadedBodyRawText = null;
        loadedSourceText = null;
        loadedObjectRawTexts = null;
        try
        {
            var markdown = viewModel.Body;
            var usesMarkdown = viewModel.EditorUsesMarkdown;
            var blocks = viewModel.EditorBlocks;
            var reason = "";
            var supported = !usesMarkdown || ContentEditing.TryParseMarkdown(markdown, out blocks);
            if (!supported) reason = "这部分 Markdown 包含保留语法，可在交换视图中继续编辑。";
            sourceEditorActive = usesMarkdown && (forceSourceEditor || !supported);
            blockEditorActive = !sourceEditorActive && !NativeContentEditor.SupportsBlocks(blocks);
            if (!sourceEditorActive)
            {
                if (blockEditorActive) LoadObjectEditor(blocks);
                else
                {
                    editorSegments.Clear(); focusedEditor = null;
                    BodyEditor.IsReadOnly = false;
                    try { NativeContentEditor.LoadBlocks(BodyEditor, blocks, EditorFontSize); }
                    finally { BodyEditor.IsReadOnly = viewModel.BodyReadOnly; }
                }
            }
            SourceBodyEditor.FontSize = EditorFontSize;
            SourceBodyEditor.Text = markdown;
            BodyEditor.Visibility = sourceEditorActive || blockEditorActive ? Visibility.Collapsed : Visibility.Visible;
            ObjectEditorScroll.Visibility = blockEditorActive ? Visibility.Visible : Visibility.Collapsed;
            SourceBodyEditor.Visibility = sourceEditorActive ? Visibility.Visible : Visibility.Collapsed;
            SourceModeButton.Visibility = usesMarkdown ? Visibility.Visible : Visibility.Collapsed;
            SourceModeButton.Content = sourceEditorActive ? "返回正文" : "Markdown";
            SourceModeButton.IsEnabled = supported;
            ToolTipService.SetToolTip(SourceModeButton, sourceEditorActive ? "返回原生正文编辑" : "查看导入的 Markdown");
            EditorModeNote.Text = viewModel.BodyReadOnly ? viewModel.EditorHint : reason;
            EditorModeNote.Visibility = sourceEditorActive || viewModel.Selected?.ReadOnly == true ? Visibility.Visible : Visibility.Collapsed;
            EditorPlaceholder.Visibility = blocks.Count == 0 && !sourceEditorActive && !blockEditorActive && !viewModel.BodyReadOnly ? Visibility.Visible : Visibility.Collapsed;
            BodyEditor.IsReadOnly = viewModel.BodyReadOnly;
            SourceBodyEditor.IsReadOnly = viewModel.BodyReadOnly;
            if (OutlineList.SelectedItem != viewModel.Selected) OutlineList.SelectedItem = viewModel.Selected;

            if (sourceEditorActive) loadedSourceText = SourceBodyEditor.Text;
            else if (blockEditorActive)
            {
                loadedObjectRawTexts = [];
                foreach (var seg in editorSegments)
                    if (seg.Editor is { } ed) loadedObjectRawTexts[ed] = NativeContentEditor.GetRawText(ed);
            }
            else loadedBodyRawText = NativeContentEditor.GetRawText(BodyEditor);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            BodyEditor.Visibility = ObjectEditorScroll.Visibility = Visibility.Collapsed;
            SourceBodyEditor.Visibility = Visibility.Visible;
            SourceBodyEditor.IsReadOnly = true;
            SourceBodyEditor.Text = viewModel.Body;
            sourceEditorActive = true;
            loadedSourceText = SourceBodyEditor.Text;
            EditorModeNote.Text = "内容已保留，请检查对象信息。";
            viewModel.ShowError(ex);
        }
        finally
        {
            loadingEditor = false;
            UpdateEditorFontLabel();
            UpdateEditorToolbar();
            UpdateEditorStats();
        }
    }

    private void BodyEditor_TextChanged(object sender, RoutedEventArgs e)
    {
        if (loadingEditor) return;
        if (!userInteractedSinceLoad && loadedBodyRawText is not null)
        {
            if (string.Equals(NativeContentEditor.GetRawText(BodyEditor), loadedBodyRawText, StringComparison.Ordinal))
                return;
            loadedBodyRawText = null;
        }
        EditorPlaceholder.Visibility = NativeContentEditor.GetRawText(BodyEditor).Length == 0 && !viewModel.BodyReadOnly
            ? Visibility.Visible
            : Visibility.Collapsed;
        QueueEditorSync();
        UpdateEditorStats();
    }

    private void BodyEditor_SelectionChanged(object sender, RoutedEventArgs e)
    {
        UpdateEditorToolbar();
        UpdateEditorStats();
    }

    private void SourceBody_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (loadingEditor || !sourceEditorActive) return;
        if (!userInteractedSinceLoad && loadedSourceText is not null)
        {
            if (string.Equals(SourceBodyEditor.Text, loadedSourceText, StringComparison.Ordinal))
                return;
            loadedSourceText = null;
        }
        QueueEditorSync();
        var supportsRichText = ContentEditing.TryParseMarkdown(SourceBodyEditor.Text, out _);
        SourceModeButton.IsEnabled = supportsRichText;
        EditorModeNote.Text = supportsRichText ? "Markdown 交换视图" : "当前内容包含保留语法，请在交换视图中编辑。";
        ToolTipService.SetToolTip(SourceModeButton, "返回富文本编辑");
        UpdateEditorStats();
    }

    private async void Editor_Paste(object sender, TextControlPasteEventArgs e)
    {
        if (sender is not RichEditBox editor || viewModel.BodyReadOnly || sourceEditorActive) return;
        userInteractedSinceLoad = true;
        loadedBodyRawText = null;
        var package = Clipboard.GetContent();
        if (!package.Contains(StandardDataFormats.Text)) return;
        e.Handled = true;
        try
        {
            var text = await package.GetTextAsync();
            NativeContentEditor.InsertPlainTextClean(editor, text, EditorFontSize);
            QueueEditorSync();
            UpdateEditorToolbar();
            UpdateEditorStats();
        }
        catch (Exception ex) { viewModel.ShowError(ex); }
    }

    private void Editor_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not RichEditBox editor || viewModel.BodyReadOnly || sourceEditorActive) return;
        userInteractedSinceLoad = true;
        loadedBodyRawText = null;

        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

        if (e.Key == VirtualKey.Space && !ctrl && !shift)
        {
            if (NativeContentEditor.TryApplyMarkdownShortcut(editor, EditorFontSize))
            {
                e.Handled = true;
                QueueEditorSync();
                UpdateEditorToolbar();
                return;
            }
        }

        if (e.Key == VirtualKey.Tab && !ctrl)
        {
            if (NativeContentEditor.AdjustListIndent(editor.Document.Selection, shift ? -1 : 1))
            {
                e.Handled = true;
                QueueEditorSync();
                UpdateEditorToolbar();
                return;
            }
        }

        if (ctrl && !shift)
        {
            string? styleTag = e.Key switch
            {
                VirtualKey.Number0 => "normal",
                VirtualKey.Number1 => "heading1",
                VirtualKey.Number2 => "heading2",
                VirtualKey.Number3 => "heading3",
                _ => null
            };
            if (styleTag is not null)
            {
                e.Handled = true;
                NativeContentEditor.ApplyParagraphStyle(editor.Document.Selection, styleTag, EditorFontSize);
                QueueEditorSync();
                UpdateEditorToolbar();
                return;
            }
            if (e.Key == VirtualKey.E)
            {
                e.Handled = true;
                NativeContentEditor.ToggleInlineCode(editor.Document.Selection, EditorFontSize);
                QueueEditorSync();
                UpdateEditorToolbar();
                return;
            }
        }

        if (ctrl && shift)
        {
            if (e.Key == VirtualKey.X)
            {
                e.Handled = true;
                ToggleFormat(EditorFormat.Strike);
                return;
            }
            if (e.Key == VirtualKey.Space)
            {
                e.Handled = true;
                NativeContentEditor.ClearFormatting(editor.Document.Selection, EditorFontSize);
                QueueEditorSync();
                UpdateEditorToolbar();
            }
        }
    }

    private void FlushEditor()
    {
        editorSyncTimer?.Stop();
        if (loadingEditor || !viewModel.HasProject || viewModel.BodyReadOnly) return;
        if (sourceEditorActive)
        {
            var sourceValue = NormalizeSourceText(SourceBodyEditor.Text);
            if (sourceValue != viewModel.Body) viewModel.Body = sourceValue;
        }
        else if (blockEditorActive) viewModel.SetEditorBlocks(ReadObjectEditor());
        else viewModel.SetEditorBlocks(NativeContentEditor.ReadBlocks(BodyEditor));
        var value = sourceEditorActive ? SourceBodyEditor.Text : viewModel.Body;
        EditorPlaceholder.Visibility = value.Length == 0 && !sourceEditorActive && !blockEditorActive ? Visibility.Visible : Visibility.Collapsed;
        UpdateEditorStats();
    }

    private void Outline_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loadingEditor || OutlineList.SelectedItem is not OutlineItem selected) return;
        FlushEditor();
        viewModel.Selected = selected;
        LoadEditorFromViewModel();
        UpdateAgentContextPill();
    }

    private void SourceMode_Click(object sender, RoutedEventArgs e)
    {
        if (sourceEditorActive) FlushEditor();
        if (!viewModel.EditorUsesMarkdown) return;
        if (sourceEditorActive && !ContentEditing.TryParseMarkdown(viewModel.Body, out _)) return;
        forceSourceEditor = !sourceEditorActive;
        LoadEditorFromViewModel();
        if (sourceEditorActive) SourceBodyEditor.Focus(FocusState.Programmatic);
        else BodyEditor.Focus(FocusState.Programmatic);
    }

    private void EditorBlockStyle_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (loadingEditor || updatingToolbar || BodyEditor is null || sourceEditorActive || EditorBlockStyle.SelectedItem is not ComboBoxItem item) return;
        userInteractedSinceLoad = true;
        NativeContentEditor.ApplyParagraphStyle(ActiveEditor.Document.Selection, (string)item.Tag, EditorFontSize);
        QueueEditorSync();
        UpdateEditorToolbar();
    }

    private enum EditorFormat { Bold, Italic, Underline, Strike, Superscript, Subscript, Code }
    private void FormatBold_Click(object sender, RoutedEventArgs e) => ToggleFormat(EditorFormat.Bold);
    private void FormatItalic_Click(object sender, RoutedEventArgs e) => ToggleFormat(EditorFormat.Italic);
    private void FormatUnderline_Click(object sender, RoutedEventArgs e) => ToggleFormat(EditorFormat.Underline);
    private void FormatStrike_Click(object sender, RoutedEventArgs e) => ToggleFormat(EditorFormat.Strike);
    private void FormatSuperscript_Click(object sender, RoutedEventArgs e) => ToggleFormat(EditorFormat.Superscript);
    private void FormatSubscript_Click(object sender, RoutedEventArgs e) => ToggleFormat(EditorFormat.Subscript);
    private void FormatCode_Click(object sender, RoutedEventArgs e) => ToggleFormat(EditorFormat.Code);

    private void ClearFormat_Click(object sender, RoutedEventArgs e)
    {
        if (sourceEditorActive || viewModel.BodyReadOnly) return;
        userInteractedSinceLoad = true;
        NativeContentEditor.ClearFormatting(ActiveEditor.Document.Selection, EditorFontSize);
        ActiveEditor.Focus(FocusState.Programmatic);
        QueueEditorSync();
        UpdateEditorToolbar();
    }

    private void EditorZoomOut_Click(object sender, RoutedEventArgs e) => AdjustEditorFontSize(-1);
    private void EditorZoomIn_Click(object sender, RoutedEventArgs e) => AdjustEditorFontSize(1);

    private void AdjustEditorFontSize(int delta)
    {
        var next = Math.Clamp(viewModel.Preferences.EditorFontSize + delta, 12, 26);
        if (Math.Abs(next - viewModel.Preferences.EditorFontSize) < 0.01) return;
        FlushEditor();
        viewModel.Preferences.EditorFontSize = next;
        viewModel.Preferences.Save();
        UpdateEditorFontLabel();
        if (viewModel.HasProject) LoadEditorFromViewModel();
    }

    private void UpdateEditorFontLabel()
    {
        if (EditorFontSizeLabel is not null)
            EditorFontSizeLabel.Text = $"{(int)Math.Round(EditorFontSize)}pt";
    }

    private void UndoEditor_Click(object sender, RoutedEventArgs e)
    {
        if (sourceEditorActive || viewModel.BodyReadOnly || !ActiveEditor.Document.CanUndo()) return;
        userInteractedSinceLoad = true;
        ActiveEditor.Document.Undo();
        QueueEditorSync();
        UpdateEditorToolbar();
        ActiveEditor.Focus(FocusState.Programmatic);
    }

    private void RedoEditor_Click(object sender, RoutedEventArgs e)
    {
        if (sourceEditorActive || viewModel.BodyReadOnly || !ActiveEditor.Document.CanRedo()) return;
        userInteractedSinceLoad = true;
        ActiveEditor.Document.Redo();
        QueueEditorSync();
        UpdateEditorToolbar();
        ActiveEditor.Focus(FocusState.Programmatic);
    }

    private void ToggleFormat(EditorFormat kind)
    {
        if (sourceEditorActive || viewModel.BodyReadOnly) return;
        userInteractedSinceLoad = true;
        var selection = ActiveEditor.Document.Selection;
        var format = selection.CharacterFormat;
        switch (kind)
        {
            case EditorFormat.Bold: format.Bold = format.Bold == FormatEffect.On ? FormatEffect.Off : FormatEffect.On; break;
            case EditorFormat.Italic: format.Italic = format.Italic == FormatEffect.On ? FormatEffect.Off : FormatEffect.On; break;
            case EditorFormat.Underline: format.Underline = format.Underline == UnderlineType.Single ? UnderlineType.None : UnderlineType.Single; break;
            case EditorFormat.Strike: format.Strikethrough = format.Strikethrough == FormatEffect.On ? FormatEffect.Off : FormatEffect.On; break;
            case EditorFormat.Superscript:
                format.Superscript = format.Superscript == FormatEffect.On ? FormatEffect.Off : FormatEffect.On;
                if (format.Superscript == FormatEffect.On) format.Subscript = FormatEffect.Off;
                break;
            case EditorFormat.Subscript:
                format.Subscript = format.Subscript == FormatEffect.On ? FormatEffect.Off : FormatEffect.On;
                if (format.Subscript == FormatEffect.On) format.Superscript = FormatEffect.Off;
                break;
            case EditorFormat.Code:
                NativeContentEditor.ToggleInlineCode(selection, EditorFontSize);
                break;
        }
        ActiveEditor.Focus(FocusState.Programmatic);
        QueueEditorSync();
        UpdateEditorToolbar();
    }

    private void BulletList_Click(object sender, RoutedEventArgs e) => ToggleList(MarkerType.Bullet);
    private void NumberedList_Click(object sender, RoutedEventArgs e) => ToggleList(MarkerType.Arabic);

    private void ToggleList(MarkerType marker)
    {
        if (sourceEditorActive || viewModel.BodyReadOnly) return;
        userInteractedSinceLoad = true;
        var paragraph = ActiveEditor.Document.Selection.ParagraphFormat;
        if (paragraph.ListType == marker)
        {
            paragraph.ListType = MarkerType.None;
            paragraph.SetIndents(0f, 0f, 0f);
            paragraph.SpaceAfter = 8f;
        }
        else
        {
            paragraph.ListType = marker;
            paragraph.SetIndents(24f, 0f, 0f);
            paragraph.SpaceAfter = 4f;
        }
        ActiveEditor.Focus(FocusState.Programmatic);
        QueueEditorSync();
        UpdateEditorToolbar();
    }

    private string GetActiveSelectionText()
    {
        if (!viewModel.HasProject) return "";
        if (sourceEditorActive) return SourceBodyEditor.SelectedText ?? "";
        ActiveEditor.Document.Selection.GetText(TextGetOptions.UseLf, out var selected);
        return selected.TrimEnd('\0').Trim();
    }

    private void UpdateEditorStats()
    {
        if (EditorWordStats is null || !viewModel.HasProject) return;
        string currentText;
        if (sourceEditorActive) currentText = SourceBodyEditor.Text;
        else if (blockEditorActive) currentText = string.Join("\n", editorSegments.Select(s => s.Editor is { } ed ? NativeContentEditor.GetRawText(ed) : s.Object?.Text ?? ""));
        else currentText = NativeContentEditor.GetRawText(BodyEditor);

        var sectionChars = NativeContentEditor.CountReadableCharacters(currentText);
        var selectedChars = NativeContentEditor.CountReadableCharacters(GetActiveSelectionText());
        var selectedText = selectedChars > 0 ? $"已选 {selectedChars:N0} 字 · " : "";
        var totalChars = viewModel.Outline.Sum(item => item == viewModel.Selected ? sectionChars : NativeContentEditor.CountReadableCharacters(item.ReadBody()));
        EditorWordStats.Text = $"{selectedText}本节 {sectionChars:N0} 字 · 全文 {totalChars:N0} 字";
        UpdateAgentContextPill();
    }

    private void UpdateEditorToolbar()
    {
        if (loadingEditor || BodyEditor is null || EditorBlockStyle is null) return;
        updatingToolbar = true;
        try
        {
            var editable = viewModel.HasProject && !viewModel.BodyReadOnly && !sourceEditorActive;
            InsertObjectButton.IsEnabled = CanInsertObject();
            var canUndo = editable && ActiveEditor.Document.CanUndo();
            var canRedo = editable && ActiveEditor.Document.CanRedo();
            UndoEditorButton.IsEnabled = canUndo;
            RedoEditorButton.IsEnabled = canRedo;
            EditorBlockStyle.IsEnabled = editable;
            ClearFormatButton.IsEnabled = editable;
            foreach (var button in new[] { FormatBoldButton, FormatItalicButton, FormatUnderlineButton, FormatStrikeButton, FormatSuperscriptButton, FormatSubscriptButton, FormatCodeButton, BulletListButton, NumberedListButton })
                button.IsEnabled = editable;
            if (!editable) return;

            var character = ActiveEditor.Document.Selection.CharacterFormat;
            FormatBoldButton.IsChecked = FormatState(character.Bold);
            FormatItalicButton.IsChecked = FormatState(character.Italic);
            FormatUnderlineButton.IsChecked = character.Underline switch { UnderlineType.Single => true, UnderlineType.None => false, _ => null };
            FormatStrikeButton.IsChecked = FormatState(character.Strikethrough);
            FormatSuperscriptButton.IsChecked = FormatState(character.Superscript);
            FormatSubscriptButton.IsChecked = FormatState(character.Subscript);
            FormatCodeButton.IsChecked = string.Equals(character.Name, NativeContentEditor.CodeFontName, StringComparison.OrdinalIgnoreCase);

            var paragraph = ActiveEditor.Document.Selection.ParagraphFormat;
            BulletListButton.IsChecked = paragraph.ListType is MarkerType.Bullet or MarkerType.BlackCircleWingding or MarkerType.WhiteCircleWingding;
            NumberedListButton.IsChecked = paragraph.ListType is not MarkerType.None and not MarkerType.Undefined
                and not MarkerType.Bullet and not MarkerType.BlackCircleWingding and not MarkerType.WhiteCircleWingding;
            EditorBlockStyle.SelectedIndex = paragraph.Style switch
            {
                ParagraphStyle.Heading1 => 1,
                ParagraphStyle.Heading2 => 2,
                ParagraphStyle.Heading3 => 3,
                _ => 0
            };
        }
        finally { updatingToolbar = false; }
    }

    private static bool? FormatState(FormatEffect effect) => effect switch
    {
        FormatEffect.On => true,
        FormatEffect.Off => false,
        _ => null
    };

    private static string NormalizeSourceText(string value) => value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private void QueueEditorSync()
    {
        loadedBodyRawText = null;
        loadedSourceText = null;
        editorSyncTimer?.Stop();
        editorSyncTimer?.Start();
    }

    private void LivePreview_Changed(object sender, RoutedEventArgs e)
    {
        if (LivePreviewColumn is null) return;
        UpdateWritingPanes();
        if (LivePreviewToggle.IsChecked == true && LivePreviewToggle.IsEnabled) _ = RefreshQuickPreviewAsync();
    }

    private void UpdateWritingPanes()
    {
        var width = WorkspaceGrid.ActualWidth;
        if (width <= 0) return;
        LivePreviewToggle.IsEnabled = width >= 900;
        var split = LivePreviewToggle.IsChecked == true && LivePreviewToggle.IsEnabled;
        LivePreviewColumn.Width = new GridLength(split ? Math.Clamp(width * .28, 280, 420) : 0);

        var isAgentMode = string.Equals(viewModel.Preferences.RightPaneMode, "agent", StringComparison.OrdinalIgnoreCase);
        var showRightPane = !split && viewModel.Preferences.ShowInspector && width >= (isAgentMode ? 760 : 1080);
        var agentWidth = Math.Clamp(width * .33, width >= 1080 ? 360 : 320, 440);
        InspectorColumn.Width = new GridLength(showRightPane ? (isAgentMode ? agentWidth : 292) : 0);
        UpdateRightPaneModeVisuals();
    }
}
