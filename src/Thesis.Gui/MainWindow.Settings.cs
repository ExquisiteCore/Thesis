using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Thesis.Application.Ai;
using Thesis.Schema;

namespace Thesis.Gui;

public sealed partial class MainWindow
{
    private bool loadingSettingsUi;

    private void InitializeSettings()
    {
        LoadSettingsUi();
    }

    private void LoadSettingsUi()
    {
        if (SettingsAiProvider is null) return;
        loadingSettingsUi = true;
        try
        {
            var ai = viewModel.Preferences.Ai;
            SelectTag(SettingsAiProvider, DeepSeekPresets.IsDeepSeekProvider(ai) ? "deepseek" : "custom");
            var presetMatch = DeepSeekPresets.Models.Any(m => string.Equals(m.Id, ai.Model, StringComparison.OrdinalIgnoreCase))
                ? ai.Model
                : "custom";
            SelectTag(SettingsAiModelPreset, presetMatch);
            SettingsAiModelId.Text = ai.Model;
            SettingsAiBaseUrl.Text = ai.BaseUrl;
            SettingsAiApiKey.Password = "";
            SettingsApiKeyStatus.Text = "密钥状态：" + viewModel.ApiKeySourceLabel;
            SettingsAiThinking.IsOn = ai.EnableThinking;
            SelectTag(SettingsAiEffort, ai.ReasoningEffort);
            SettingsAiMaxSteps.Value = Math.Clamp(ai.MaxToolSteps, 1, 24);
            SettingsAiTimeout.Value = Math.Clamp(ai.TimeoutSeconds, 15, 600);
            SettingsAiAutoContext.IsChecked = ai.AutoAttachProjectContext;
            SettingsAiReadTools.IsChecked = ai.AllowReadOnlyToolsAutomatically;

            SettingsEditorFontSlider.Value = Math.Clamp(viewModel.Preferences.EditorFontSize, 12, 26);
            SettingsEditorFontValue.Text = $"正文编辑字号：{(int)Math.Round(SettingsEditorFontSlider.Value)}pt";
            SelectTag(SettingsThemeCombo, viewModel.Preferences.Theme);
        }
        finally
        {
            loadingSettingsUi = false;
        }
    }

    private AiProviderSettings ReadSettingsDraftFromUi()
    {
        var provider = GetSelectedTag(SettingsAiProvider) ?? "deepseek";
        var model = string.IsNullOrWhiteSpace(SettingsAiModelId.Text) ? DeepSeekPresets.DefaultModel : SettingsAiModelId.Text.Trim();
        var baseUrl = string.IsNullOrWhiteSpace(SettingsAiBaseUrl.Text) ? DeepSeekPresets.DefaultBaseUrl : SettingsAiBaseUrl.Text.Trim();
        return new AiProviderSettings
        {
            Provider = provider,
            BaseUrl = baseUrl,
            Model = model,
            EnableThinking = SettingsAiThinking.IsOn,
            ReasoningEffort = GetSelectedTag(SettingsAiEffort) ?? "high",
            MaxToolSteps = double.IsFinite(SettingsAiMaxSteps.Value) ? Math.Clamp((int)Math.Round(SettingsAiMaxSteps.Value), 1, 24) : 12,
            TimeoutSeconds = double.IsFinite(SettingsAiTimeout.Value) ? Math.Clamp((int)Math.Round(SettingsAiTimeout.Value), 15, 600) : 180,
            AutoAttachProjectContext = SettingsAiAutoContext.IsChecked != false,
            AllowReadOnlyToolsAutomatically = SettingsAiReadTools.IsChecked != false
        };
    }

    private void SettingsAiProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loadingSettingsUi || SettingsAiBaseUrl is null) return;
        var provider = GetSelectedTag(SettingsAiProvider);
        if (string.Equals(provider, "deepseek", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(SettingsAiBaseUrl.Text) || !SettingsAiBaseUrl.Text.Contains("deepseek", StringComparison.OrdinalIgnoreCase))
                SettingsAiBaseUrl.Text = DeepSeekPresets.DefaultBaseUrl;
            if (string.IsNullOrWhiteSpace(SettingsAiModelId.Text))
            {
                SettingsAiModelId.Text = DeepSeekPresets.DefaultModel;
                SelectTag(SettingsAiModelPreset, DeepSeekPresets.DefaultModel);
            }
        }
    }

    private void SettingsAiModelPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loadingSettingsUi || SettingsAiModelId is null) return;
        var tag = GetSelectedTag(SettingsAiModelPreset);
        if (!string.IsNullOrWhiteSpace(tag) && !string.Equals(tag, "custom", StringComparison.OrdinalIgnoreCase))
        {
            SettingsAiModelId.Text = tag;
            var preset = DeepSeekPresets.Models.FirstOrDefault(m => string.Equals(m.Id, tag, StringComparison.OrdinalIgnoreCase));
            if (preset is not null && DeepSeekPresets.IsDeepSeekProvider(ReadSettingsDraftFromUi()))
            {
                SettingsAiThinking.IsOn = preset.SupportsThinking;
            }
        }
    }

    private void SettingsSaveAi_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var draft = ReadSettingsDraftFromUi();
            var newKey = SettingsAiApiKey.Password;
            viewModel.SaveAiSettings(draft, string.IsNullOrWhiteSpace(newKey) ? null : newKey);
            SettingsAiApiKey.Password = "";
            SettingsApiKeyStatus.Text = "密钥状态：" + viewModel.ApiKeySourceLabel;
            SettingsAiFeedback.Severity = InfoBarSeverity.Success;
            SettingsAiFeedback.Title = "已保存 AI 设置";
            SettingsAiFeedback.Message = $"当前模型：{draft.Model} · {(draft.EnableThinking ? "深度思考已开启" : "极速模式")} · {viewModel.ApiKeySourceLabel}";
            SettingsAiFeedback.IsOpen = true;
            RefreshAgentUi();
        }
        catch (Exception ex)
        {
            SettingsAiFeedback.Severity = InfoBarSeverity.Error;
            SettingsAiFeedback.Title = "保存失败";
            SettingsAiFeedback.Message = ex.Message;
            SettingsAiFeedback.IsOpen = true;
        }
    }

    private void SettingsClearApiKey_Click(object sender, RoutedEventArgs e)
    {
        var draft = ReadSettingsDraftFromUi();
        viewModel.SaveAiSettings(draft, clearStoredKey: true);
        SettingsAiApiKey.Password = "";
        SettingsApiKeyStatus.Text = "密钥状态：" + viewModel.ApiKeySourceLabel;
        SettingsAiFeedback.Severity = InfoBarSeverity.Informational;
        SettingsAiFeedback.Title = "已清除本机保存的 API Key";
        SettingsAiFeedback.Message = viewModel.ApiKeySourceLabel;
        SettingsAiFeedback.IsOpen = true;
    }

    private async void SettingsTestAi_Click(object sender, RoutedEventArgs e)
    {
        SettingsTestAiButton.IsEnabled = false;
        SettingsTestProgress.Visibility = Visibility.Visible;
        SettingsTestProgress.IsActive = true;
        SettingsAiFeedback.IsOpen = false;
        try
        {
            var draft = ReadSettingsDraftFromUi();
            var overrideKey = string.IsNullOrWhiteSpace(SettingsAiApiKey.Password) ? null : SettingsAiApiKey.Password;
            var result = await viewModel.TestAiConnectionAsync(draft, overrideKey);
            SettingsAiFeedback.Severity = result.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
            SettingsAiFeedback.Title = result.Success ? "连接成功" : "连接失败";
            SettingsAiFeedback.Message = result.Success
                ? $"{result.Message}（耗时 {result.LatencyMs} ms）"
                : result.Message;
            SettingsAiFeedback.IsOpen = true;
        }
        catch (Exception ex)
        {
            SettingsAiFeedback.Severity = InfoBarSeverity.Error;
            SettingsAiFeedback.Title = "连接测试异常";
            SettingsAiFeedback.Message = ex.GetBaseException().Message;
            SettingsAiFeedback.IsOpen = true;
        }
        finally
        {
            SettingsTestProgress.IsActive = false;
            SettingsTestProgress.Visibility = Visibility.Collapsed;
            SettingsTestAiButton.IsEnabled = true;
        }
    }

    private void SettingsEditorFontSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (loadingSettingsUi || SettingsEditorFontValue is null) return;
        var next = Math.Clamp(Math.Round(e.NewValue), 12, 26);
        SettingsEditorFontValue.Text = $"正文编辑字号：{(int)next}pt";
        if (Math.Abs(viewModel.Preferences.EditorFontSize - next) < 0.01) return;
        FlushEditor();
        viewModel.Preferences.EditorFontSize = next;
        viewModel.Preferences.Save();
        UpdateEditorFontLabel();
        if (viewModel.HasProject) LoadEditorFromViewModel();
    }

    private void SettingsThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loadingSettingsUi) return;
        var tag = GetSelectedTag(SettingsThemeCombo);
        if (string.IsNullOrWhiteSpace(tag) || !Enum.TryParse<ElementTheme>(tag, out var theme)) return;
        Root.RequestedTheme = theme;
        viewModel.Preferences.Theme = tag;
        viewModel.Preferences.Save();
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => ShowPage("settings");

    private static void SelectTag(ComboBox combo, string? tag)
    {
        var match = combo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase));
        combo.SelectedItem = match ?? combo.Items.FirstOrDefault();
    }

    private static string? GetSelectedTag(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string;
}
