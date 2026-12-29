// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Danmaku;
using BiliCopilot.UI.Controls.Player;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using Microsoft.UI.Xaml.Controls;

namespace BiliCopilot.UI.Controls.Core;

/// <summary>播放器右键菜单：字幕、弹幕、空降行为与 AI 跳过子菜单.</summary>
public sealed partial class PlayerInteractivePanel
{
    private Flyout BuildSubtitleSettingsFlyout()
    {
        var panel = new SubtitleSettingsPanel
        {
            ViewModel = ViewModel,
        };
        return CreateContentFlyout(
            new ScrollViewer
            {
                Width = 300,
                MaxHeight = 600,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
            });
    }

    private Flyout BuildDanmakuSettingsFlyout()
    {
        var options = new DanmakuDisplayOptions
        {
            ViewModel = ViewModel?.Danmaku,
        };
        return CreateContentFlyout(
            new ScrollViewer
            {
                Width = 320,
                MaxHeight = 600,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = options,
            });
    }

    private void BuildAdSkipBehaviorMenu(StackPanel panel, Action close)
    {
        var enabled = SettingsToolkit.ReadLocalSetting(SettingNames.EnableSponsorBlock, true);
        var manual = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockManualMode, false);

        AddRadioRow(panel, "自动跳过", enabled && !manual, () =>
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.EnableSponsorBlock, true);
            SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockManualMode, false);
        }, close);
        AddRadioRow(panel, "只提示，不自动跳", enabled && manual, () =>
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.EnableSponsorBlock, true);
            SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockManualMode, true);
        }, close);
        AddRadioRow(panel, "关闭空降助手", !enabled, () =>
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.EnableSponsorBlock, false);
            SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockManualMode, false);
        }, close);
        AddSeparator(panel);
        AddInfoRow(panel, enabled
            ? (manual ? "识别到广告会提示，不自动跳" : "识别到广告自动跳过")
            : "空降助手已关闭");
    }

    private static string GetAdSkipBehaviorText()
    {
        var enabled = SettingsToolkit.ReadLocalSetting(SettingNames.EnableSponsorBlock, true);
        var manual = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockManualMode, false);
        return !enabled ? "关闭" : (manual ? "仅提示" : "自动跳过");
    }

    private void BuildAiSkipSubmenu()
    {
        var aiEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdEnabled, false);
        var audioEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AudioAdEnabled, false);
        var endpoint = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdEndpoint, string.Empty);
        var key = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdKey, string.Empty);
        var configured = !string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(key);
        var info = !configured
            ? "还没配 AI 接口，去设置里填地址和密钥"
            : aiEnabled
                ? $"模型 {SettingsToolkit.ReadLocalSetting(SettingNames.AiAdModel, "未填")} · {(audioEnabled ? "含音频" : "仅字幕")}"
                : "AI 识别已关闭";

        AddSubmenuRow(
            aiEnabled ? "AI 跳过（已开启）" : "AI 跳过（已关闭）",
            PlayerMenuIcons.Sparkle,
            (panel, closeMenu) =>
            {
                AddToggleRow(panel, "AI 识别广告", aiEnabled, () =>
                {
                    SettingsToolkit.WriteLocalSetting(SettingNames.AiAdEnabled, !aiEnabled);
                    ViewModel?.RecordSessionLog(
                        ViewModels.Core.PlayerViewModel.SessionCategoryAi,
                        !aiEnabled ? "已在右键菜单开启 AI 识别广告" : "已在右键菜单关闭 AI 识别广告");
                }, closeMenu);
                AddToggleRow(panel, "没有字幕时分析音频", audioEnabled, () =>
                {
                    SettingsToolkit.WriteLocalSetting(SettingNames.AudioAdEnabled, !audioEnabled);
                    ViewModel?.RecordSessionLog(
                        ViewModels.Core.PlayerViewModel.SessionCategoryAi,
                        !audioEnabled ? "已开启无字幕时分析音频" : "已关闭无字幕时分析音频");
                }, closeMenu, enabled: aiEnabled);
                AddSeparator(panel);
                AddInfoRow(panel, info);
            },
            () => ContextMenuFlyout.Hide(),
            active: aiEnabled,
            rightText: aiEnabled ? "已开启" : "已关闭");
    }
}
