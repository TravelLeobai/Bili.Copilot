// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 设置页面视图模型：AI 评论过滤与 AI 视频推荐过滤配置.
/// </summary>
public sealed partial class SettingsPageViewModel
{
    [ObservableProperty]
    public partial bool AiCommentFilterEnabled { get; set; }

    [ObservableProperty]
    public partial bool AiCommentFilterBuiltinRegex { get; set; } = true;

    [ObservableProperty]
    public partial bool AiCommentFilterRegexEnabled { get; set; } = true;

    [ObservableProperty]
    public partial string AiCommentFilterRegexRules { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool AiCommentFilterAiEnabled { get; set; } = true;

    [ObservableProperty]
    public partial string AiCommentFilterPrompt { get; set; } = AiCommentFilterService.DefaultPrompt;

    [ObservableProperty]
    public partial double AiCommentFilterThreshold { get; set; } = 0.75d;

    [ObservableProperty]
    public partial string AiCommentFilterStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool AiVideoFilterEnabled { get; set; }

    [ObservableProperty]
    public partial bool AiVideoFilterAutoMonitor { get; set; }

    [ObservableProperty]
    public partial bool AiVideoFilterApplyToPlayerRecommend { get; set; } = true;

    [ObservableProperty]
    public partial bool AiVideoFilterApplyToComprehensiveMoment { get; set; } = true;

    [ObservableProperty]
    public partial bool AiSearchFilterEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool AiSearchRecommendEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool AiScoringSubtitlesEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool AiWatchFeedbackEnabled { get; set; } = true;

    [ObservableProperty]
    public partial double AiWatchFeedbackHighRatio { get; set; } = 0.8d;

    [ObservableProperty]
    public partial double AiWatchFeedbackLowRatio { get; set; } = 0.2d;

    [ObservableProperty]
    public partial int AiWatchFeedbackMinSeconds { get; set; } = 20;

    [ObservableProperty]
    public partial bool AiDailyProfileEnabled { get; set; } = true;

    [ObservableProperty]
    public partial string AiDailyProfileTime { get; set; } = "23:00";

    [ObservableProperty]
    public partial bool AiDailyProfileNotify { get; set; } = true;

    [ObservableProperty]
    public partial string AiVideoFilterDescription { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AiVideoFilterTitleBlacklist { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AiVideoFilterTitleWhitelist { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AiVideoFilterUpBlacklist { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AiVideoFilterUpWhitelist { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double AiVideoFilterConfidenceThreshold { get; set; } = 0.8d;

    [ObservableProperty]
    public partial string AiVideoFilterStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AiBlockedLogSummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AiInterestFeedbackSummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AiUserProfileSummaryText { get; set; } = string.Empty;

    private void LoadAiFilterSettings()
    {
        AiCommentFilterEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiCommentFilterEnabled, false);
        AiCommentFilterBuiltinRegex = SettingsToolkit.ReadLocalSetting(SettingNames.AiCommentFilterBuiltinRegex, true);
        AiCommentFilterRegexEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiCommentFilterRegexEnabled, true);
        AiCommentFilterRegexRules = SettingsToolkit.ReadLocalSetting(SettingNames.AiCommentFilterRegexRules, string.Empty);
        AiCommentFilterAiEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiCommentFilterAiEnabled, true);
        var savedCommentPrompt = SettingsToolkit.ReadLocalSetting(SettingNames.AiCommentFilterPrompt, string.Empty);
        AiCommentFilterPrompt = string.IsNullOrWhiteSpace(savedCommentPrompt) ? AiCommentFilterService.DefaultPrompt : savedCommentPrompt;
        AiCommentFilterThreshold = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.AiCommentFilterThreshold, 0.75d), 0.5d, 0.99d);
        AiCommentFilterStatusText = $"当前内存缓存 {AiCommentFilterService.CachedCount} 条评论判定";

        AiVideoFilterEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiVideoFilterEnabled, false);
        AiVideoFilterAutoMonitor = SettingsToolkit.ReadLocalSetting(SettingNames.AiVideoFilterAutoMonitor, false);
        AiVideoFilterApplyToPlayerRecommend = SettingsToolkit.ReadLocalSetting(SettingNames.AiVideoFilterApplyToPlayerRecommend, true);
        AiVideoFilterApplyToComprehensiveMoment = SettingsToolkit.ReadLocalSetting(SettingNames.AiVideoFilterApplyToComprehensiveMoment, true);
        AiSearchFilterEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiSearchFilterEnabled, true);
        AiSearchRecommendEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiSearchRecommendEnabled, true);
        AiScoringSubtitlesEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiScoringSubtitlesEnabled, true);
        AiWatchFeedbackEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiWatchFeedbackEnabled, true);
        AiWatchFeedbackHighRatio = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.AiWatchFeedbackHighRatio, 0.8d), 0.5d, 1d);
        AiWatchFeedbackLowRatio = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.AiWatchFeedbackLowRatio, 0.2d), 0.05d, 0.5d);
        AiWatchFeedbackMinSeconds = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.AiWatchFeedbackMinSeconds, 20), 0, 300);
        AiDailyProfileEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiDailyProfileEnabled, true);
        var dailyTime = SettingsToolkit.ReadLocalSetting(SettingNames.AiDailyProfileTime, "23:00");
        AiDailyProfileTime = string.IsNullOrWhiteSpace(dailyTime) ? "23:00" : dailyTime.Trim();
        AiDailyProfileNotify = SettingsToolkit.ReadLocalSetting(SettingNames.AiDailyProfileNotify, true);
        AiVideoFilterDescription = SettingsToolkit.ReadLocalSetting(SettingNames.AiVideoFilterDescription, string.Empty);
        AiVideoFilterTitleBlacklist = SettingsToolkit.ReadLocalSetting(SettingNames.AiVideoFilterTitleBlacklist, string.Empty);
        AiVideoFilterTitleWhitelist = SettingsToolkit.ReadLocalSetting(SettingNames.AiVideoFilterTitleWhitelist, string.Empty);
        AiVideoFilterUpBlacklist = SettingsToolkit.ReadLocalSetting(SettingNames.AiVideoFilterUpBlacklist, string.Empty);
        AiVideoFilterUpWhitelist = SettingsToolkit.ReadLocalSetting(SettingNames.AiVideoFilterUpWhitelist, string.Empty);
        AiVideoFilterConfidenceThreshold = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.AiVideoFilterConfidenceThreshold, 0.8d), 0.5d, 0.99d);
        AiVideoFilterStatusText = $"当前本地缓存 {AiVideoFilterService.CacheCount} 条视频判定";
        AiBlockedLogSummaryText = $"已记录 {AiBlockedLogService.Count} 条 AI 屏蔽与视频推荐日志，可点击查看表格与网页链接";
        RefreshAiInterestFeedbackSummary();
        RefreshAiUserProfileSummary();
    }

    private void RefreshAiUserProfileSummary()
    {
        var snap = AiUserProfileService.GetSnapshot();
        if (snap.GeneratedAtUnix > 0)
        {
            var dt = DateTimeOffset.FromUnixTimeSeconds(snap.GeneratedAtUnix).ToLocalTime();
            AiUserProfileSummaryText = $"已生成 {snap.Traits.Count} 项画像判断 · {snap.Corrections.Count} 条修正记录（上次更新 {dt:MM-dd HH:mm}）";
        }
        else
        {
            AiUserProfileSummaryText = $"尚未生成画像 · 已有 {snap.Corrections.Count} 条偏好修正记录，点击查看并生成";
        }
    }

    private void RefreshAiInterestFeedbackSummary()
    {
        var (positive, negative) = AiInterestRecommendationService.FeedbackCounts;
        AiInterestFeedbackSummaryText = $"感兴趣 {positive} 条 · 不感兴趣 {negative} 条。右键反馈会将标题、作者、标签、简介、时长和可选字幕节选发给已配置的 AI，分析内容类型，调整推荐和自动屏蔽倾向。";
    }

    partial void OnAiCommentFilterEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiCommentFilterEnabled, value);

    partial void OnAiCommentFilterBuiltinRegexChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiCommentFilterBuiltinRegex, value);

    partial void OnAiCommentFilterRegexEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiCommentFilterRegexEnabled, value);

    partial void OnAiCommentFilterRegexRulesChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiCommentFilterRegexRules, value ?? string.Empty);

    partial void OnAiCommentFilterAiEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiCommentFilterAiEnabled, value);

    partial void OnAiCommentFilterPromptChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiCommentFilterPrompt, value ?? string.Empty);

    partial void OnAiCommentFilterThresholdChanged(double value)
    {
        var clamped = Math.Clamp(double.IsFinite(value) ? value : 0.75d, 0.5d, 0.99d);
        SettingsToolkit.WriteLocalSetting(SettingNames.AiCommentFilterThreshold, clamped);
    }

    partial void OnAiVideoFilterEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiVideoFilterEnabled, value);

    partial void OnAiVideoFilterAutoMonitorChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiVideoFilterAutoMonitor, value);

    partial void OnAiVideoFilterApplyToPlayerRecommendChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiVideoFilterApplyToPlayerRecommend, value);

    partial void OnAiVideoFilterApplyToComprehensiveMomentChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiVideoFilterApplyToComprehensiveMoment, value);

    partial void OnAiSearchFilterEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiSearchFilterEnabled, value);

    partial void OnAiSearchRecommendEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiSearchRecommendEnabled, value);

    partial void OnAiScoringSubtitlesEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiScoringSubtitlesEnabled, value);

    partial void OnAiWatchFeedbackEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiWatchFeedbackEnabled, value);

    partial void OnAiWatchFeedbackHighRatioChanged(double value)
    {
        var clamped = Math.Clamp(double.IsFinite(value) ? value : 0.8d, 0.5d, 1d);
        SettingsToolkit.WriteLocalSetting(SettingNames.AiWatchFeedbackHighRatio, clamped);
        if (AiWatchFeedbackLowRatio >= clamped - 0.05d)
        {
            AiWatchFeedbackLowRatio = Math.Max(0.05d, clamped - 0.05d);
        }
    }

    partial void OnAiWatchFeedbackLowRatioChanged(double value)
    {
        var maxAllowed = Math.Max(0.05d, Math.Min(0.5d, AiWatchFeedbackHighRatio - 0.05d));
        var clamped = Math.Clamp(double.IsFinite(value) ? value : 0.2d, 0.05d, maxAllowed);
        SettingsToolkit.WriteLocalSetting(SettingNames.AiWatchFeedbackLowRatio, clamped);
        if (Math.Abs(clamped - value) > 0.0001d)
        {
            AiWatchFeedbackLowRatio = clamped;
        }
    }

    partial void OnAiWatchFeedbackMinSecondsChanged(int value)
    {
        var clamped = Math.Clamp(value, 0, 300);
        SettingsToolkit.WriteLocalSetting(SettingNames.AiWatchFeedbackMinSeconds, clamped);
    }

    partial void OnAiDailyProfileEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiDailyProfileEnabled, value);

    partial void OnAiDailyProfileTimeChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiDailyProfileTime, (value ?? string.Empty).Trim());

    partial void OnAiDailyProfileNotifyChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiDailyProfileNotify, value);

    partial void OnAiVideoFilterDescriptionChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiVideoFilterDescription, value ?? string.Empty);

    partial void OnAiVideoFilterTitleBlacklistChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiVideoFilterTitleBlacklist, value ?? string.Empty);

    partial void OnAiVideoFilterTitleWhitelistChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiVideoFilterTitleWhitelist, value ?? string.Empty);

    partial void OnAiVideoFilterUpBlacklistChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiVideoFilterUpBlacklist, value ?? string.Empty);

    partial void OnAiVideoFilterUpWhitelistChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiVideoFilterUpWhitelist, value ?? string.Empty);

    partial void OnAiVideoFilterConfidenceThresholdChanged(double value)
    {
        var clamped = Math.Clamp(double.IsFinite(value) ? value : 0.8d, 0.5d, 0.99d);
        SettingsToolkit.WriteLocalSetting(SettingNames.AiVideoFilterConfidenceThreshold, clamped);
    }

    [RelayCommand]
    private void ResetAiCommentFilterPrompt()
    {
        AiCommentFilterPrompt = AiCommentFilterService.DefaultPrompt;
        AiCommentFilterStatusText = "已恢复默认评论过滤提示词";
    }

    [RelayCommand]
    private void ClearAiCommentFilterCache()
    {
        AiCommentFilterService.ClearCache();
        AiCommentFilterStatusText = "已清空评论过滤判定缓存";
    }

    [RelayCommand]
    private void ClearAiVideoFilterCache()
    {
        AiVideoFilterService.ClearCache();
        AiVideoFilterStatusText = "已清空视频推荐过滤缓存";
    }

    [RelayCommand]
    private void ClearAiInterestFeedback()
    {
        AiInterestRecommendationService.ClearFeedback();
        RefreshAiInterestFeedbackSummary();
    }

    [RelayCommand]
    private async Task ShowAiInterestFeedbackLogAsync()
    {
        var xamlRoot = this.Get<Richasy.WinUIKernel.Share.IXamlRootProvider>()?.XamlRoot
            ?? this.Get<Core.AppViewModel>().ActivatedWindow?.Content?.XamlRoot;
        if (xamlRoot is null)
        {
            return;
        }

        var dialog = Controls.Dialogs.AiBlockedItemsDialogFactory.CreateInterestFeedback(xamlRoot);
        await dialog.ShowAsync();
        RefreshAiInterestFeedbackSummary();
        RefreshAiUserProfileSummary();
    }

    [RelayCommand]
    private async Task ShowAiUserProfileAsync()
    {
        var xamlRoot = this.Get<Richasy.WinUIKernel.Share.IXamlRootProvider>()?.XamlRoot
            ?? this.Get<Core.AppViewModel>().ActivatedWindow?.Content?.XamlRoot;
        if (xamlRoot is null)
        {
            return;
        }

        var dialog = new Controls.Dialogs.AiUserProfileDialog(xamlRoot);
        await dialog.ShowAsync();
        RefreshAiUserProfileSummary();
    }

    [RelayCommand]
    private async Task RefreshAiBalanceAsync()
    {
        await AiBalanceService.RefreshAsync();
    }

    [RelayCommand]
    private async Task ShowAiBlockedItemsAsync()
    {
        var xamlRoot = this.Get<Richasy.WinUIKernel.Share.IXamlRootProvider>()?.XamlRoot
            ?? this.Get<Core.AppViewModel>().ActivatedWindow?.Content?.XamlRoot;
        if (xamlRoot is null)
        {
            return;
        }

        var dialog = Controls.Dialogs.AiBlockedItemsDialogFactory.Create(xamlRoot);
        await dialog.ShowAsync();
        AiBlockedLogSummaryText = $"已记录 {AiBlockedLogService.Count} 条 AI 屏蔽与视频推荐日志，可点击查看表格与网页链接";
    }
}
