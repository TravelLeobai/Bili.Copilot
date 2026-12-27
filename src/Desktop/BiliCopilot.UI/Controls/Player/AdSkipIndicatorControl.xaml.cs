// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using FluentIcons.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 播放界面右上角的空降助手 / AI 跳过按钮：显示开关状态，点开可以直接切换.
/// </summary>
public sealed partial class AdSkipIndicatorControl : UserControl
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AdSkipIndicatorControl"/> class.
    /// </summary>
    public AdSkipIndicatorControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => Refresh();

    private void Refresh()
    {
        var sponsorEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.EnableSponsorBlock, true);
        var manual = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockManualMode, false);

        SponsorToggleItem.IsChecked = sponsorEnabled;
        SponsorManualItem.IsChecked = manual;
        SponsorManualItem.IsEnabled = sponsorEnabled;
        SponsorIcon.Symbol = FluentIcons.Common.Symbol.FastForward;
        SponsorIcon.Opacity = sponsorEnabled ? 1 : 0.4;
        SponsorText.Text = !sponsorEnabled ? "空降关" : (manual ? "空降·提示" : "空降");
        SponsorInfoItem.Text = sponsorEnabled
            ? (manual ? "识别到广告会提示，不自动跳" : "识别到广告自动跳过")
            : "空降助手已关闭";
    }

    private void OnSponsorToggleClick(object sender, RoutedEventArgs e)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.EnableSponsorBlock, SponsorToggleItem.IsChecked);
        Refresh();
    }

    private void OnSponsorManualClick(object sender, RoutedEventArgs e)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockManualMode, SponsorManualItem.IsChecked);
        Refresh();
    }
}