using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Thesis.Application;
using Thesis.Schema;
using Windows.System;
using Windows.UI.Core;

namespace Thesis.Gui;

public sealed partial class MainWindow
{
    private bool updatingAgentSessionSelector;

    private void InitializeAgent()
    {
        viewModel.AgentStateChanged += (_, _) => DispatcherQueue.TryEnqueue(RefreshAgentUi);
        viewModel.AgentStreamUpdated += (_, _) => DispatcherQueue.TryEnqueue(RefreshAgentLiveStream);
        UpdateRightPaneModeVisuals();
        RefreshAgentUi();
    }

    private void ShowRightPane(string mode, bool ensureVisible = true)
    {
        if (ensureVisible)
        {
            if (LivePreviewToggle.IsChecked == true) LivePreviewToggle.IsChecked = false;
            viewModel.Preferences.ShowInspector = true;
        }
        viewModel.Preferences.RightPaneMode = mode;
        viewModel.Preferences.Save();
        UpdateWritingPanes();
        if (string.Equals(mode, "agent", StringComparison.OrdinalIgnoreCase))
        {
            RefreshAgentUi();
            UpdateAgentContextPill();
        }
    }

    private void UpdateRightPaneModeVisuals()
    {
        if (InspectorPane is null || AgentPane is null) return;
        var isAgent = string.Equals(viewModel.Preferences.RightPaneMode, "agent", StringComparison.OrdinalIgnoreCase);
        InspectorPane.Visibility = isAgent ? Visibility.Collapsed : Visibility.Visible;
        AgentPane.Visibility = isAgent ? Visibility.Visible : Visibility.Collapsed;
        var accent = Brush("ThesisAccentBrush");
        var accentText = Brush("ThesisAccentTextBrush");
        var paper = Brush("ThesisPaperBrush");
        var ink = Brush("ThesisInkBrush");
        InspectorTabButton.Background = isAgent ? paper : accent;
        InspectorTabButton.Foreground = isAgent ? ink : accentText;
        AgentTabButton.Background = isAgent ? accent : paper;
        AgentTabButton.Foreground = isAgent ? accentText : ink;
        if (AiDrawerToggle is not null)
        {
            AiDrawerToggle.IsChecked = isAgent && viewModel.Preferences.ShowInspector && LivePreviewToggle?.IsChecked != true;
        }
    }

    private void SwitchToInspectorPane_Click(object sender, RoutedEventArgs e) => ShowRightPane("inspector");
    private void SwitchToAgentPane_Click(object sender, RoutedEventArgs e) => ShowRightPane("agent");

    private void ToggleAgentDrawer_Click(object sender, RoutedEventArgs e)
    {
        if (!viewModel.HasProject) return;
        if (currentPage != "write") ShowPage("write");
        var isAgentOpen = viewModel.Preferences.ShowInspector
            && string.Equals(viewModel.Preferences.RightPaneMode, "agent", StringComparison.OrdinalIgnoreCase)
            && LivePreviewToggle.IsChecked != true;
        if (isAgentOpen)
        {
            viewModel.Preferences.ShowInspector = false;
            viewModel.Preferences.Save();
            UpdateWritingPanes();
        }
        else
        {
            ShowRightPane("agent", ensureVisible: true);
        }
    }

    private void UpdateAgentContextPill()
    {
        if (AgentContextPill is null) return;
        if (!viewModel.HasProject)
        {
            AgentContextPill.Text = "未打开论文项目";
            return;
        }
        var section = viewModel.Selected?.Label.Trim() ?? "整篇论文";
        var selectedChars = NativeContentEditor.CountReadableCharacters(GetActiveSelectionText());
        AgentContextPill.Text = selectedChars > 0
            ? $"上下文：{section}（已选中 {selectedChars:N0} 字）"
            : $"上下文：{section}";
    }

    private void RefreshAgentUi()
    {
        if (AgentMessagesPanel is null) return;
        updatingAgentSessionSelector = true;
        try
        {
            AgentSessionSelector.ItemsSource = viewModel.AgentSessions.ToList();
            AgentSessionSelector.DisplayMemberPath = nameof(AgentSessionSummary.Title);
            var currentId = viewModel.CurrentAgentSession?.Id;
            AgentSessionSelector.SelectedItem = viewModel.AgentSessions.FirstOrDefault(s => s.Id == currentId);
        }
        finally
        {
            updatingAgentSessionSelector = false;
        }

        AgentStatusLine.Text = viewModel.AgentStatusText;
        AgentUsageLine.Text = viewModel.AgentUsageSummary;
        AgentSendButton.IsEnabled = viewModel.CanSendAgentPrompt;
        AgentCancelButton.Visibility = viewModel.IsAgentRunning ? Visibility.Visible : Visibility.Collapsed;
        AgentLiveCard.Visibility = viewModel.IsAgentRunning ? Visibility.Visible : Visibility.Collapsed;

        RenderTaskPlan();
        RenderConversationMessages();
        RefreshAgentLiveStream();
        UpdateAgentContextPill();
    }

    private void RenderTaskPlan()
    {
        AgentTaskPlanList.Children.Clear();
        if (viewModel.AgentTaskPlan.Count == 0)
        {
            AgentTaskPlanBorder.Visibility = Visibility.Collapsed;
            return;
        }
        AgentTaskPlanBorder.Visibility = Visibility.Visible;
        foreach (var step in viewModel.AgentTaskPlan)
        {
            var icon = step.Status switch
            {
                "done" => "✓",
                "in_progress" => "●",
                "failed" => "✕",
                _ => "○"
            };
            var text = new TextBlock
            {
                Text = $"{icon} {step.Title}" + (string.IsNullOrWhiteSpace(step.Note) ? "" : $" — {step.Note}"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = step.Status == "in_progress" ? Brush("ThesisAccentBrush") : Brush("ThesisInkBrush")
            };
            AgentTaskPlanList.Children.Add(text);
        }
    }

    private void RenderConversationMessages()
    {
        AgentMessagesPanel.Children.Clear();
        var messages = viewModel.CurrentAgentSession?.Messages;
        if (messages is null || messages.Count == 0)
        {
            AgentEmptyHint.Visibility = Visibility.Visible;
            return;
        }

        AgentEmptyHint.Visibility = Visibility.Collapsed;
        foreach (var message in messages)
        {
            if (message.Role == "user")
            {
                AgentMessagesPanel.Children.Add(BuildUserBubble(message));
            }
            else if (message.Role == "assistant")
            {
                AgentMessagesPanel.Children.Add(BuildAssistantCard(message));
            }
        }
        AgentMessagesScroll.UpdateLayout();
        AgentMessagesScroll.ChangeView(null, AgentMessagesScroll.ScrollableHeight, null, true);
    }

    private static Border BuildUserBubble(AgentMessage message) => new()
    {
        Padding = new Thickness(12, 10, 12, 10),
        CornerRadius = new CornerRadius(8),
        Background = Brush("ThesisAccentSoftBrush"),
        BorderBrush = Brush("ThesisRuleBrush"),
        BorderThickness = new Thickness(1),
        Child = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = "我", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brush("ThesisAccentBrush") },
                new TextBlock { Text = message.Content, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
            }
        }
    };

    private Border BuildAssistantCard(AgentMessage message)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock
        {
            Text = "Thesis AI",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("ThesisAccentBrush")
        });

        if (!string.IsNullOrWhiteSpace(message.ReasoningContent))
        {
            var expander = new Expander
            {
                Header = $"深度思考过程（{message.ReasoningContent.Length:N0} 字）",
                IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new TextBlock
                {
                    Text = message.ReasoningContent,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Brush("ThesisMutedBrush"),
                    IsTextSelectionEnabled = true
                }
            };
            stack.Children.Add(expander);
        }

        if (message.ToolTraces.Count > 0)
        {
            var tracesPanel = new StackPanel { Spacing = 3 };
            foreach (var trace in message.ToolTraces)
            {
                var statusMark = trace.Succeeded ? "✓" : "✕";
                var elapsed = trace.ElapsedMs > 0 ? $" · {trace.ElapsedMs}ms" : "";
                tracesPanel.Children.Add(new TextBlock
                {
                    Text = $"{statusMark} {trace.Summary}{elapsed}",
                    FontSize = 11,
                    Foreground = Brush("ThesisMutedBrush"),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            stack.Children.Add(tracesPanel);
        }

        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            stack.Children.Add(new TextBlock
            {
                Text = message.Content,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        }

        if (message.Proposals.Count > 0)
        {
            var pendingCount = message.Proposals.Count(p => p.Status == "pending");
            if (pendingCount > 1)
            {
                var batchBtn = new Button
                {
                    Content = $"全部应用（{pendingCount} 项待审阅提案）",
                    Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["ThesisPrimaryButtonStyle"],
                    Padding = new Thickness(12, 6, 12, 6),
                    FontSize = 12
                };
                batchBtn.Click += async (_, _) => await RunAsync(async () =>
                {
                    await viewModel.ApplyAllPendingProposalsAsync(message.Proposals);
                    RefreshAgentUi();
                });
                stack.Children.Add(batchBtn);
            }

            foreach (var proposal in message.Proposals)
            {
                stack.Children.Add(BuildProposalCard(proposal));
            }
        }

        return new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(8),
            Background = Brush("ThesisPaperBrush"),
            BorderBrush = Brush("ThesisRuleBrush"),
            BorderThickness = new Thickness(1),
            Child = stack
        };
    }

    private Border BuildProposalCard(AgentEditProposal proposal)
    {
        var stack = new StackPanel { Spacing = 8 };
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var statusLabel = proposal.Status switch
        {
            "applied" => "已应用",
            "rejected" => "已忽略",
            "stale" => "需确认冲突",
            _ => "待审阅提案"
        };
        header.Children.Add(new TextBlock
        {
            Text = proposal.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        var badge = new Border
        {
            Padding = new Thickness(6, 2, 6, 2),
            CornerRadius = new CornerRadius(4),
            Background = proposal.Status == "applied" ? Brush("ThesisAccentSoftBrush") : Brush("ThesisPaneBrush"),
            Child = new TextBlock
            {
                Text = statusLabel,
                FontSize = 11,
                Foreground = proposal.Status == "applied" ? Brush("ThesisAccentBrush") : Brush("ThesisMutedBrush")
            }
        };
        Grid.SetColumn(badge, 1);
        header.Children.Add(badge);
        stack.Children.Add(header);

        if (!string.IsNullOrWhiteSpace(proposal.Rationale))
        {
            stack.Children.Add(new TextBlock
            {
                Text = proposal.Rationale,
                FontSize = 12,
                Foreground = Brush("ThesisMutedBrush"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (!string.IsNullOrWhiteSpace(proposal.BeforePreview))
        {
            stack.Children.Add(BuildDiffPreviewBox("变更前", proposal.BeforePreview));
        }
        if (!string.IsNullOrWhiteSpace(proposal.AfterPreview))
        {
            stack.Children.Add(BuildDiffPreviewBox("变更后（待确认）", proposal.AfterPreview));
        }

        if (!string.IsNullOrWhiteSpace(proposal.StatusMessage))
        {
            stack.Children.Add(new TextBlock
            {
                Text = proposal.StatusMessage,
                FontSize = 11,
                Foreground = Brush("ThesisActionBrush"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (proposal.Status is "pending" or "stale")
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var applyBtn = new Button
            {
                Content = proposal.Status == "stale" ? "强制应用（自动备份）" : "应用更改",
                Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["ThesisPrimaryButtonStyle"],
                Padding = new Thickness(12, 5, 12, 5),
                FontSize = 12
            };
            applyBtn.Click += async (_, _) => await RunAsync(async () =>
            {
                await viewModel.ApplyAgentProposalAsync(proposal, ignoreStaleCheck: proposal.Status == "stale");
                RefreshAgentUi();
            });
            var rejectBtn = new Button
            {
                Content = "忽略",
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 12
            };
            rejectBtn.Click += (_, _) =>
            {
                viewModel.RejectAgentProposal(proposal);
                RefreshAgentUi();
            };
            actions.Children.Add(applyBtn);
            actions.Children.Add(rejectBtn);
            stack.Children.Add(actions);
        }

        return new Border
        {
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(6),
            Background = Brush("ThesisCanvasBrush"),
            BorderBrush = proposal.Status == "pending" ? Brush("ThesisAccentBrush") : Brush("ThesisRuleBrush"),
            BorderThickness = new Thickness(1),
            Child = stack
        };
    }

    private static Expander BuildDiffPreviewBox(string header, string previewText) => new()
    {
        Header = header,
        IsExpanded = header.Contains("变更后", StringComparison.Ordinal),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Content = new ScrollViewer
        {
            MaxHeight = 180,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock
            {
                Text = previewText,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            }
        }
    };

    private void RefreshAgentLiveStream()
    {
        if (!viewModel.IsAgentRunning || AgentLiveCard is null) return;
        AgentLiveCard.Visibility = Visibility.Visible;
        AgentEmptyHint.Visibility = Visibility.Collapsed;
        AgentStatusLine.Text = viewModel.AgentStatusText;
        AgentUsageLine.Text = viewModel.AgentUsageSummary;

        if (!string.IsNullOrEmpty(viewModel.AgentStreamingReasoning))
        {
            AgentLiveReasoningExpander.Visibility = Visibility.Visible;
            AgentLiveReasoningText.Text = viewModel.AgentStreamingReasoning;
        }
        else
        {
            AgentLiveReasoningExpander.Visibility = Visibility.Collapsed;
        }

        AgentLiveToolsPanel.Children.Clear();
        foreach (var trace in viewModel.LiveToolTraces)
        {
            var mark = trace.Succeeded ? "✓" : "✕";
            AgentLiveToolsPanel.Children.Add(new TextBlock
            {
                Text = $"{mark} {trace.Summary}",
                FontSize = 11,
                Foreground = Brush("ThesisMutedBrush"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        AgentLiveContentText.Text = viewModel.AgentStreamingContent;
        AgentLiveProposalsPanel.Children.Clear();
        foreach (var proposal in viewModel.LiveProposals)
        {
            AgentLiveProposalsPanel.Children.Add(new TextBlock
            {
                Text = $"＋ 已起草提案：{proposal.Title}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush("ThesisAccentBrush")
            });
        }

        RenderTaskPlan();
        AgentMessagesScroll.UpdateLayout();
        AgentMessagesScroll.ChangeView(null, AgentMessagesScroll.ScrollableHeight, null, true);
    }

    private async Task EnsureApiKeyReadyOrOpenSettingsAsync()
    {
        if (viewModel.HasEffectiveApiKey) return;
        var result = await DialogAsync(
            "尚未配置 DeepSeek API Key",
            "请先在「设置」页面填入您的 DeepSeek API Key（或配置系统环境变量 DEEPSEEK_API_KEY），即可使用题目生大纲、逐章起草与审稿润色功能。",
            "前往设置");
        if (result == ContentDialogResult.Primary) ShowPage("settings");
    }

    private async Task SendAgentActionAsync(Func<Task> action)
    {
        if (!viewModel.HasProject) return;
        FlushEditor();
        if (!viewModel.HasEffectiveApiKey)
        {
            await EnsureApiKeyReadyOrOpenSettingsAsync();
            return;
        }
        if (currentPage != "write") ShowPage("write");
        ShowRightPane("agent", ensureVisible: true);
        await action();
    }

    private async void AgentSend_Click(object sender, RoutedEventArgs e)
    {
        var prompt = AgentPromptInput.Text.Trim();
        if (string.IsNullOrEmpty(prompt)) return;
        await SendAgentActionAsync(async () =>
        {
            var selection = viewModel.Preferences.Ai.AutoAttachProjectContext ? GetActiveSelectionText() : null;
            AgentPromptInput.Text = "";
            await viewModel.SendAgentPromptAsync(prompt, string.IsNullOrWhiteSpace(selection) ? null : selection);
        });
    }

    private void AgentCancel_Click(object sender, RoutedEventArgs e) => viewModel.CancelAgent();

    private void AgentPromptInput_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (!ctrl) return;
        e.Handled = true;
        AgentSend_Click(this, new RoutedEventArgs());
    }

    private void AgentSession_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingAgentSessionSelector || AgentSessionSelector.SelectedItem is not AgentSessionSummary summary) return;
        viewModel.SwitchAgentSession(summary.Id);
    }

    private void AgentNewSession_Click(object sender, RoutedEventArgs e) => viewModel.NewAgentSession();

    private void AgentDeleteSession_Click(object sender, RoutedEventArgs e)
    {
        if (viewModel.CurrentAgentSession is { } session) viewModel.DeleteAgentSession(session.Id);
    }

    private async void AgentMemory_Click(object sender, RoutedEventArgs e)
    {
        var mem = viewModel.AgentMemory;
        var panel = new StackPanel { Spacing = 10, MinWidth = 420 };
        panel.Children.Add(new TextBlock { Text = "项目级长期记忆会自动跨对话注入，用于保持全篇术语一致与导师风格一致。", FontSize = 12, Foreground = Brush("ThesisMutedBrush"), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "研究目标：" + (string.IsNullOrWhiteSpace(mem.ResearchGoal) ? "（暂无）" : mem.ResearchGoal), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "写作风格：" + (string.IsNullOrWhiteSpace(mem.WritingStyle) ? "（暂无）" : mem.WritingStyle), TextWrapping = TextWrapping.Wrap });
        var glossary = mem.Glossary.Count == 0 ? "（暂无）" : string.Join("\n", mem.Glossary.Select(kv => $"• {kv.Key}：{kv.Value}"));
        panel.Children.Add(new TextBlock { Text = "术语表：\n" + glossary, TextWrapping = TextWrapping.Wrap });
        var prefs = mem.ReviewerPreferences.Count == 0 ? "（暂无）" : string.Join("\n", mem.ReviewerPreferences.Select(p => "• " + p));
        panel.Children.Add(new TextBlock { Text = "导师与审稿偏好：\n" + prefs, TextWrapping = TextWrapping.Wrap });

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.RequestedTheme,
            Title = "项目长期记忆",
            Content = new ScrollViewer { Content = panel, MaxHeight = 460 },
            PrimaryButtonText = "清空记忆",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            viewModel.ClearAgentMemory();
        }
    }

    private async void AgentOutlineFromTitle_Click(object sender, RoutedEventArgs e)
    {
        await SendAgentActionAsync(async () =>
        {
            var titleBox = new TextBox { Header = "论文题目", Text = viewModel.Title, TextWrapping = TextWrapping.Wrap };
            var guidanceBox = new TextBox
            {
                Header = "补充要求（可选：学位层次、学科方向、章数、研究方法等）",
                PlaceholderText = "例如：计算机科学本科毕业论文，5 章结构，包含文献综述、系统设计、对比实验与结论",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 84
            };
            var panel = new StackPanel { Spacing = 12, MinWidth = 440 };
            panel.Children.Add(titleBox);
            panel.Children.Add(guidanceBox);
            var dialog = ObjectDialog("由论文题目生成完整大纲", panel);
            dialog.PrimaryButtonText = "生成大纲提案";
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (!string.IsNullOrWhiteSpace(titleBox.Text) && titleBox.Text != viewModel.Title)
            {
                viewModel.Title = titleBox.Text.Trim();
            }
            await viewModel.GenerateOutlineFromTitleAsync(guidanceBox.Text);
        });
    }

    private async void AgentDraftSection_Click(object sender, RoutedEventArgs e)
    {
        await SendAgentActionAsync(async () =>
        {
            if (viewModel.Selected is null) return;
            await viewModel.DraftCurrentSectionAsync();
        });
    }

    private async void AgentDraftOutline_Click(object sender, RoutedEventArgs e)
    {
        await SendAgentActionAsync(async () =>
        {
            var guidanceBox = new TextBox
            {
                Header = "起草说明（可选：重点方法、每节目标字数、已有实验或数据说明）",
                PlaceholderText = "例如：每节 600–900 字，重点突出本文算法架构与公式推导；实验数据留 [待补充实验数据] 占位",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 90
            };
            var panel = new StackPanel { Spacing = 10, MinWidth = 440 };
            panel.Children.Add(new TextBlock { Text = "Agent 将读取完整大纲，先制定分步计划，再按章节生成结构化初稿提案供你逐章确认微调。", FontSize = 12, Foreground = Brush("ThesisMutedBrush"), TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(guidanceBox);
            var dialog = ObjectDialog("按大纲起草章节初稿", panel);
            dialog.PrimaryButtonText = "开始起草";
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            await viewModel.DraftPaperFromOutlineAsync(guidanceBox.Text);
        });
    }

    private async void AgentAdvisorComments_Click(object sender, RoutedEventArgs e)
    {
        await SendAgentActionAsync(async () =>
        {
            var box = new TextBox
            {
                Header = "粘贴导师批注或审稿意见",
                PlaceholderText = "例如：\n1. 第1章研究意义偏空泛，建议补充行业痛点对比；\n2. 摘要缺少量化指标结论；\n3. 统一全文术语为“大语言模型”。",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 140
            };
            var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
            panel.Children.Add(box);
            var dialog = ObjectDialog("按导师批注批量生成修订提案", panel);
            dialog.PrimaryButtonText = "分析并生成修订提案";
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(box.Text)) return;
            await viewModel.ReviewAdvisorCommentsWithAiAsync(box.Text);
        });
    }

    private async Task RunEditorAiActionAsync(string action)
    {
        await SendAgentActionAsync(async () =>
        {
            var selection = GetActiveSelectionText();
            await viewModel.RunInlineAiActionAsync(action, string.IsNullOrWhiteSpace(selection) ? null : selection);
        });
    }

    private async Task RunObjectAiOptimizeAsync(ThesisContentBlock block)
    {
        await SendAgentActionAsync(async () =>
        {
            if (viewModel.Selected is null) return;
            var target = block.Type == "table"
                ? $"请优化当前章节（{viewModel.Selected.Id}）中的表格（表题：{block.Table?.Caption ?? "未命名"}），使其符合学术三线表规范、表头简洁清晰并补充合理表题，通过 propose_section_blocks 提交更新提案。"
                : $"请校验并优化当前章节（{viewModel.Selected.Id}）中的公式 `{block.Latex}`，先用 validate_latex 验证语法，再通过 propose_section_blocks 提交改进后的公式与符号说明。";
            await viewModel.SendAgentPromptAsync(target);
        });
    }

    private async void EditorAiPolish_Click(object sender, RoutedEventArgs e) => await RunEditorAiActionAsync("polish");
    private async void EditorAiExpand_Click(object sender, RoutedEventArgs e) => await RunEditorAiActionAsync("expand");
    private async void EditorAiCondense_Click(object sender, RoutedEventArgs e) => await RunEditorAiActionAsync("condense");
    private async void EditorAiProofread_Click(object sender, RoutedEventArgs e) => await RunEditorAiActionAsync("proofread");
    private async void EditorAiEquation_Click(object sender, RoutedEventArgs e) => await RunEditorAiActionAsync("equation");
    private async void EditorAiTable_Click(object sender, RoutedEventArgs e) => await RunEditorAiActionAsync("table");

    private async void FixIssueWithAi_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ProjectIssue issue }) return;
        await SendAgentActionAsync(() => viewModel.FixIssueWithAiAsync(issue));
    }

    private async void AiExtractRequirements_Click(object sender, RoutedEventArgs e)
    {
        await SendAgentActionAsync(() => viewModel.ExtractTemplateRequirementsWithAiAsync());
    }
}
