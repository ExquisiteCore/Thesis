using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Thesis.Application;
using Thesis.Application.Ai;
using Thesis.Core;
using Thesis.Schema;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace Thesis.Gui;

public sealed partial class MainWindow
{
    private static readonly SolidColorBrush DiffAddedBackground = new(Color.FromArgb(40, 46, 158, 96));
    private static readonly SolidColorBrush DiffRemovedBackground = new(Color.FromArgb(40, 214, 69, 69));
    private static readonly SolidColorBrush DiffAddedForeground = new(Color.FromArgb(255, 22, 128, 72));
    private static readonly SolidColorBrush DiffRemovedForeground = new(Color.FromArgb(255, 192, 54, 54));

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
        var litSuffix = viewModel.Literature.Count > 0 ? $" · 文献 {viewModel.Literature.Count} 篇" : "";
        AgentContextPill.Text = selectedChars > 0
            ? $"上下文：{section}（已选 {selectedChars:N0} 字）{litSuffix}"
            : $"上下文：{section}{litSuffix}";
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
                "failed" or "blocked" => "✕",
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

        if (message.CriticReport is { } critic)
        {
            stack.Children.Add(BuildCriticReportCard(critic));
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

    private Border BuildCriticReportCard(AgentCriticReport critic)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock
        {
            Text = "答辩评审独立审校报告（Academic Critic）",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("ThesisActionBrush")
        });
        if (!string.IsNullOrWhiteSpace(critic.Summary))
            panel.Children.Add(new TextBlock { Text = critic.Summary, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });

        foreach (var good in critic.Strengths)
            panel.Children.Add(new TextBlock { Text = $"✓ {good}", FontSize = 12, Foreground = DiffAddedForeground, TextWrapping = TextWrapping.Wrap });
        foreach (var issue in critic.Issues)
            panel.Children.Add(new TextBlock { Text = $"⚠ {issue}", FontSize = 12, Foreground = DiffRemovedForeground, TextWrapping = TextWrapping.Wrap });

        if (!string.IsNullOrWhiteSpace(critic.SuggestedNextStep))
        {
            panel.Children.Add(new TextBlock
            {
                Text = "下一步建议：" + critic.SuggestedNextStep,
                FontSize = 12,
                Foreground = Brush("ThesisMutedBrush"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (critic.Issues.Count > 0)
        {
            var followBtn = new Button
            {
                Content = "按审校意见继续修订",
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12
            };
            followBtn.Click += async (_, _) => await SendAgentActionAsync(() =>
                viewModel.SendAgentPromptAsync("请根据上述答辩审校报告指出的问题逐条给出改进提案：\n" + string.Join("\n", critic.Issues.Select((s, i) => $"{i + 1}. {s}"))));
            panel.Children.Add(followBtn);
        }

        return new Border
        {
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(6),
            Background = Brush("ThesisActionSoftBrush"),
            BorderBrush = Brush("ThesisActionBrush"),
            BorderThickness = new Thickness(1),
            Child = panel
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

        var (_, _, diffLines) = viewModel.ComputeProposalDiff(proposal);
        if (diffLines.Count > 0)
        {
            var addedCount = diffLines.Count(l => l.Kind == "added");
            var removedCount = diffLines.Count(l => l.Kind == "removed");
            var diffExpander = new Expander
            {
                Header = $"行级差异对比（+{addedCount} / -{removedCount} 行）",
                IsExpanded = proposal.Status == "pending",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = BuildColoredDiffView(diffLines, maxDisplayLines: 24, maxHeight: 210)
            };
            stack.Children.Add(diffExpander);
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
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var applyBtn = new Button
            {
                Content = proposal.Status == "stale" ? "强制应用" : "应用全部",
                Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["ThesisPrimaryButtonStyle"],
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 12
            };
            applyBtn.Click += async (_, _) => await RunAsync(async () =>
            {
                await viewModel.ApplyAgentProposalAsync(proposal, ignoreStaleCheck: proposal.Status == "stale");
                RefreshAgentUi();
            });
            var reviewBtn = new Button
            {
                Content = proposal.Kind == "sectionBlocks" ? "对比与微调" : "完整对比",
                Padding = new Thickness(9, 5, 9, 5),
                FontSize = 12
            };
            reviewBtn.Click += async (_, _) => await OpenProposalReviewDialogAsync(proposal);
            var rejectBtn = new Button
            {
                Content = "忽略",
                Padding = new Thickness(9, 5, 9, 5),
                FontSize = 12
            };
            rejectBtn.Click += (_, _) =>
            {
                viewModel.RejectAgentProposal(proposal);
                RefreshAgentUi();
            };
            actions.Children.Add(applyBtn);
            actions.Children.Add(reviewBtn);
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

    private static ScrollViewer BuildColoredDiffView(IReadOnlyList<AgentDiffLine> diffLines, int maxDisplayLines, double maxHeight)
    {
        var list = new StackPanel { Spacing = 2 };
        var shown = 0;
        foreach (var line in diffLines)
        {
            if (shown >= maxDisplayLines)
            {
                list.Children.Add(new TextBlock
                {
                    Text = $"… 另有 {diffLines.Count - shown} 行差异，点击「对比与微调」查看完整内容",
                    FontSize = 11,
                    Foreground = Brush("ThesisMutedBrush"),
                    Margin = new Thickness(4, 4, 4, 2)
                });
                break;
            }
            var prefix = line.Kind switch { "added" => "+ ", "removed" => "- ", _ => "  " };
            var bg = line.Kind switch { "added" => DiffAddedBackground, "removed" => DiffRemovedBackground, _ => null };
            var fg = line.Kind switch { "added" => DiffAddedForeground, "removed" => DiffRemovedForeground, _ => Brush("ThesisMutedBrush") };
            var row = new Border
            {
                Padding = new Thickness(6, 2, 6, 2),
                CornerRadius = new CornerRadius(3),
                Background = bg,
                Child = new TextBlock
                {
                    Text = prefix + line.Text,
                    FontSize = 12,
                    Foreground = fg,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            };
            list.Children.Add(row);
            shown++;
        }

        return new ScrollViewer
        {
            MaxHeight = maxHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = list
        };
    }

    private async Task OpenProposalReviewDialogAsync(AgentEditProposal proposal)
    {
        var (_, _, fullDiffLines) = viewModel.ComputeProposalDiff(proposal);
        var panel = new StackPanel { Spacing = 14, MinWidth = 560 };

        if (!string.IsNullOrWhiteSpace(proposal.Rationale))
        {
            panel.Children.Add(new TextBlock { Text = proposal.Rationale, FontSize = 12, Foreground = Brush("ThesisMutedBrush"), TextWrapping = TextWrapping.Wrap });
        }

        panel.Children.Add(new TextBlock { Text = $"完整行级差异（共 {fullDiffLines.Count} 行）", FontWeight = FontWeights.SemiBold, FontSize = 13 });
        panel.Children.Add(new Border
        {
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(6),
            BorderBrush = Brush("ThesisRuleBrush"),
            BorderThickness = new Thickness(1),
            Background = Brush("ThesisPaperBrush"),
            Child = BuildColoredDiffView(fullDiffLines, maxDisplayLines: 400, maxHeight: 240)
        });

        var blockSelectors = new List<(int Index, CheckBox Check, ThesisContentBlock Block, TextBox? Editor)>();
        if (proposal.Kind == "sectionBlocks")
        {
            var allBlocks = proposal.BlockOperations.SelectMany(op => op.Blocks).ToList();
            if (allBlocks.Count > 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = $"逐块勾选与微调（共 {allBlocks.Count} 块，取消勾选的块不会写入）",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 13
                });

                var blockList = new StackPanel { Spacing = 8 };
                for (var i = 0; i < allBlocks.Count; i++)
                {
                    var block = allBlocks[i];
                    var typeTag = block.Type switch
                    {
                        "equation" => "公式 · LaTeX",
                        "table" => $"表格 {block.Table?.Rows.Count ?? 0}×{block.Table?.Headers.Count ?? 0}",
                        _ => block.ParagraphStyle is "heading1" or "heading2" or "heading3" ? $"小标题 ({block.ParagraphStyle})" : "段落"
                    };
                    var check = new CheckBox { Content = $"块 #{i + 1} · {typeTag}", IsChecked = true };
                    var cardContent = new StackPanel { Spacing = 6 };
                    cardContent.Children.Add(check);

                    TextBox? editor = null;
                    if (block.Type is "paragraph" or "equation")
                    {
                        editor = new TextBox
                        {
                            Text = block.Type == "equation" ? block.Latex ?? "" : ContentEditing.Text(block),
                            AcceptsReturn = true,
                            TextWrapping = TextWrapping.Wrap,
                            FontFamily = block.Type == "equation" ? new FontFamily("Consolas") : null,
                            FontSize = 13
                        };
                        cardContent.Children.Add(editor);
                    }
                    else
                    {
                        cardContent.Children.Add(new TextBlock
                        {
                            Text = AgentProposalDiff.FormatBlockSingleLine(block),
                            FontSize = 12,
                            Foreground = Brush("ThesisMutedBrush"),
                            TextWrapping = TextWrapping.Wrap
                        });
                    }

                    blockSelectors.Add((i, check, block, editor));
                    blockList.Children.Add(new Border
                    {
                        Padding = new Thickness(10),
                        CornerRadius = new CornerRadius(6),
                        BorderBrush = Brush("ThesisRuleBrush"),
                        BorderThickness = new Thickness(1),
                        Background = Brush("ThesisCanvasBrush"),
                        Child = cardContent
                    });
                }
                panel.Children.Add(blockList);
            }
        }

        var dialog = ObjectDialog($"审阅与微调：{proposal.Title}", new ScrollViewer { Content = panel, MaxHeight = 560 });
        dialog.PrimaryButtonText = blockSelectors.Count > 0 ? "应用勾选内容" : "应用更改";
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        await RunAsync(async () =>
        {
            if (blockSelectors.Count > 0)
            {
                var selected = new HashSet<int>();
                foreach (var (index, check, block, editor) in blockSelectors)
                {
                    if (check.IsChecked != true) continue;
                    selected.Add(index);
                    if (editor is not null)
                    {
                        if (block.Type == "equation")
                        {
                            block.Latex = editor.Text.Trim();
                        }
                        else
                        {
                            block.Text = editor.Text;
                            block.Runs = [new ThesisTextRun { Text = editor.Text }];
                        }
                    }
                }
                if (selected.Count == 0) return;
                await viewModel.ApplyAgentProposalWithSelectionAsync(proposal, selected, ignoreStaleCheck: proposal.Status == "stale");
            }
            else
            {
                await viewModel.ApplyAgentProposalAsync(proposal, ignoreStaleCheck: proposal.Status == "stale");
            }
            RefreshAgentUi();
        });
    }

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

    private async void AgentLiterature_Click(object sender, RoutedEventArgs e)
    {
        if (!viewModel.HasProject) return;
        var panel = new StackPanel { Spacing = 14, MinWidth = 560 };

        // Section 1: Local PDF / BibTeX / Saved CNKI Literature
        var localHeader = new Grid { ColumnSpacing = 8 };
        localHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        localHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        localHeader.Children.Add(new TextBlock { Text = "本地项目文献库（Agent 自动检索并引用）", FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var importBtn = new Button { Content = "＋ 导入 PDF / BibTeX / 笔记", Padding = new Thickness(10, 5, 10, 5), FontSize = 12 };
        Grid.SetColumn(importBtn, 1);
        localHeader.Children.Add(importBtn);
        panel.Children.Add(localHeader);

        var localListPanel = new StackPanel { Spacing = 6 };
        var localStatus = new TextBlock { FontSize = 12, Foreground = Brush("ThesisMutedBrush"), TextWrapping = TextWrapping.Wrap };
        void RenderLocalList()
        {
            localListPanel.Children.Clear();
            if (viewModel.Literature.Count == 0)
            {
                localListPanel.Children.Add(new TextBlock { Text = "尚未导入文献。导入 PDF/BibTeX 或从下方知网检索收藏后，Agent 写综述时会自动生成真实引文。", FontSize = 12, Foreground = Brush("ThesisMutedBrush"), TextWrapping = TextWrapping.Wrap });
                return;
            }
            foreach (var doc in viewModel.Literature.ToList())
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var meta = new StackPanel { Spacing = 2 };
                meta.Children.Add(new TextBlock { Text = $"[{doc.Format.ToUpperInvariant()}] {doc.Title}", FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                meta.Children.Add(new TextBlock { Text = doc.CitationGb7714, FontSize = 11, Foreground = Brush("ThesisMutedBrush"), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
                row.Children.Add(meta);

                var rowActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                var citeBtn = new Button { Content = "加入参考文献", Padding = new Thickness(8, 3, 8, 3), FontSize = 11 };
                citeBtn.Click += async (_, _) =>
                {
                    await viewModel.AppendCitationToReferencesAsync(doc.CitationGb7714);
                    localStatus.Text = $"已将《{doc.Title}》加入参考文献章节。";
                };
                var delBtn = new Button { Content = "移除", Padding = new Thickness(8, 3, 8, 3), FontSize = 11 };
                delBtn.Click += (_, _) => { viewModel.RemoveLiterature(doc.Id); RenderLocalList(); };
                rowActions.Children.Add(citeBtn);
                rowActions.Children.Add(delBtn);
                Grid.SetColumn(rowActions, 1);
                row.Children.Add(rowActions);

                localListPanel.Children.Add(new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(6),
                    BorderBrush = Brush("ThesisRuleBrush"),
                    BorderThickness = new Thickness(1),
                    Background = Brush("ThesisPaperBrush"),
                    Child = row
                });
            }
        }
        importBtn.Click += async (_, _) =>
        {
            var path = await OpenFileAsync("导入参考文献（PDF / BibTeX / TXT / MD）", ".pdf", ".bib", ".txt", ".md", ".markdown");
            if (path is null) return;
            try
            {
                var added = await viewModel.ImportLiteratureAsync(path);
                localStatus.Text = $"成功导入 {added.Count} 篇文献并完成索引。";
                RenderLocalList();
            }
            catch (Exception ex) { localStatus.Text = "导入失败：" + ex.Message; }
        };
        RenderLocalList();
        panel.Children.Add(localListPanel);
        panel.Children.Add(localStatus);

        // Section 2: Live CNKI Search Bridge
        panel.Children.Add(new Border { Height = 1, Background = Brush("ThesisRuleBrush") });
        var cnkiProbe = await viewModel.ProbeCnkiAsync();
        panel.Children.Add(new TextBlock
        {
            Text = cnkiProbe.Available ? $"知网（CNKI）实时检索 · 已连接 {cnkiProbe.VersionOrError}" : "知网（CNKI）实时检索 · 未检测到本地 cnki CLI",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold
        });
        if (!cnkiProbe.Available)
        {
            panel.Children.Add(new TextBlock { Text = cnkiProbe.VersionOrError, FontSize = 12, Foreground = Brush("ThesisMutedBrush"), TextWrapping = TextWrapping.Wrap });
        }
        else
        {
            var queryGrid = new Grid { ColumnSpacing = 6 };
            queryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            queryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            queryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var queryBox = new TextBox { PlaceholderText = "输入知网检索主题（如：大语言模型 交通预测）", Text = viewModel.Title };
            var sortBox = new ComboBox { SelectedIndex = 0, Width = 104 };
            sortBox.Items.Add(new ComboBoxItem { Content = "按相关度", Tag = "relevance" });
            sortBox.Items.Add(new ComboBoxItem { Content = "按被引数", Tag = "cited" });
            sortBox.Items.Add(new ComboBoxItem { Content = "按年份", Tag = "date" });
            var searchBtn = new Button { Content = "检索知网", Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["ThesisPrimaryButtonStyle"] };
            Grid.SetColumn(sortBox, 1);
            Grid.SetColumn(searchBtn, 2);
            queryGrid.Children.Add(queryBox);
            queryGrid.Children.Add(sortBox);
            queryGrid.Children.Add(searchBtn);
            panel.Children.Add(queryGrid);

            var cnkiStatus = new TextBlock { FontSize = 12, Foreground = Brush("ThesisMutedBrush"), TextWrapping = TextWrapping.Wrap };
            var cnkiResultsPanel = new StackPanel { Spacing = 6 };
            panel.Children.Add(cnkiStatus);
            panel.Children.Add(cnkiResultsPanel);

            searchBtn.Click += async (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(queryBox.Text)) return;
                searchBtn.IsEnabled = false;
                cnkiStatus.Text = "正在调用本地 cnki CLI 检索中国知网…";
                cnkiResultsPanel.Children.Clear();
                try
                {
                    var sort = (sortBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "relevance";
                    var res = await viewModel.SearchCnkiAsync(new CnkiSearchRequest { Query = queryBox.Text.Trim(), Sort = sort, Size = 10 });
                    cnkiStatus.Text = res.Message;
                    foreach (var paper in res.Results)
                    {
                        var itemGrid = new Grid { ColumnSpacing = 8 };
                        itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        var info = new StackPanel { Spacing = 2 };
                        info.Children.Add(new TextBlock { Text = $"{paper.Seq}. {paper.Title}", FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                        info.Children.Add(new TextBlock { Text = $"{paper.Authors} · {paper.Source} ({paper.Year}) · 被引 {paper.Cited}", FontSize = 11, Foreground = Brush("ThesisMutedBrush"), TextWrapping = TextWrapping.Wrap });
                        itemGrid.Children.Add(info);

                        var saveBtn = new Button { Content = "收藏并引文", Padding = new Thickness(8, 3, 8, 3), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
                        saveBtn.Click += async (_, _) =>
                        {
                            saveBtn.IsEnabled = false;
                            var citation = paper.Citation;
                            string? abs = null;
                            if (!string.IsNullOrWhiteSpace(paper.Url))
                            {
                                var detail = await viewModel.GetCnkiDetailAsync(paper.Url);
                                if (detail.Succeeded)
                                {
                                    if (!string.IsNullOrWhiteSpace(detail.Citation)) citation = detail.Citation;
                                    abs = detail.Abstract;
                                }
                            }
                            var saved = viewModel.SaveCnkiPaperToLibrary(new CnkiPaperEntry
                            {
                                Title = paper.Title,
                                Authors = paper.Authors,
                                Year = paper.Year,
                                Source = paper.Source,
                                Url = paper.Url,
                                Citation = citation
                            }, abs);
                            if (saved is not null)
                            {
                                await viewModel.AppendCitationToReferencesAsync(saved.CitationGb7714);
                                RenderLocalList();
                                cnkiStatus.Text = $"已收藏《{saved.Title}》并写入 GB/T 7714 参考文献。";
                            }
                            saveBtn.Content = "已入库";
                        };
                        Grid.SetColumn(saveBtn, 1);
                        itemGrid.Children.Add(saveBtn);

                        cnkiResultsPanel.Children.Add(new Border
                        {
                            Padding = new Thickness(10, 8, 10, 8),
                            CornerRadius = new CornerRadius(6),
                            BorderBrush = Brush("ThesisRuleBrush"),
                            BorderThickness = new Thickness(1),
                            Background = Brush("ThesisCanvasBrush"),
                            Child = itemGrid
                        });
                    }
                }
                catch (Exception ex) { cnkiStatus.Text = "检索失败：" + ex.Message; }
                finally { searchBtn.IsEnabled = true; }
            };
        }

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.RequestedTheme,
            Title = "参考文献库与知网（CNKI）检索",
            Content = new ScrollViewer { Content = panel, MaxHeight = 580 },
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowAsync();
        UpdateAgentContextPill();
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
                PlaceholderText = "例如：每节 600–900 字，优先检索文献库与知网补充真实引文；实验数据留 [待补充实验数据] 占位",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 90
            };
            var panel = new StackPanel { Spacing = 10, MinWidth = 440 };
            panel.Children.Add(new TextBlock { Text = "将启动 Planner → Writer → Academic Critic 流水线：先规划、再按章节起草（自动检索本地/知网文献），完成后由独立答辩审校视角输出质量审查报告。", FontSize = 12, Foreground = Brush("ThesisMutedBrush"), TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(guidanceBox);
            var dialog = ObjectDialog("按大纲起草章节初稿（含独立审校）", panel);
            dialog.PrimaryButtonText = "启动起草流水线";
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            await viewModel.DraftPaperFromOutlineAsync(guidanceBox.Text);
        });
    }

    private async void AgentCritiquePaper_Click(object sender, RoutedEventArgs e)
    {
        await SendAgentActionAsync(() => viewModel.CritiquePaperWithAiAsync());
    }

    private async void AgentAuditLayout_Click(object sender, RoutedEventArgs e)
    {
        await SendAgentActionAsync(() => viewModel.AuditLayoutWithAiAsync());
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
