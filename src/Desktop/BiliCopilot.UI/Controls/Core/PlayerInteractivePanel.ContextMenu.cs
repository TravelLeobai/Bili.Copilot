// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Danmaku;
using BiliCopilot.UI.Controls.Player;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using DevWinUI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace BiliCopilot.UI.Controls.Core;

/// <summary>
/// 与视频播放页交互面板相关的部分类：自定义右键菜单（不用 MenuFlyout，才能放
/// DevWinUI 的 ThemedIcon 和左侧 ElasticPill 状态条）.
/// </summary>
public sealed partial class PlayerInteractivePanel
{
    private void OnFlyoutOpened(object sender, object e)
    {
        if (ViewModel is null)
        {
            return;
        }

        ViewModel.IsPopupVisible = true;
        BuildContextMenu();
    }

    private void OnFlyoutClosed(object sender, object e)
    {
        if (ViewModel is not null)
        {
            ViewModel.IsPopupVisible = false;
        }
    }

    private void OnMenuButtonClick(object sender, RoutedEventArgs e)
    {
        var btn = sender as FrameworkElement;
        if (btn is null)
        {
            return;
        }

        var point = btn.TransformToVisual(this).TransformPoint(new Point(0, 0));
        try
        {
            FlyoutBase.GetAttachedFlyout(this)?.ShowAt(this, new FlyoutShowOptions
            {
                Position = point,
                Placement = FlyoutPlacementMode.Right,
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "播放器「更多」菜单弹出失败（已忽略）");
        }
    }

    /// <summary>从顶栏设置按钮弹出与右键同一份播放器菜单（复用同一份 client-disposed 守卫）.</summary>
    /// <param name="anchor">锚点元素（设置按钮）.</param>
    internal void ShowContextMenuAt(FrameworkElement anchor)
    {
        if (!CanShowContextMenu())
        {
            Serilog.Log.Information(
                "播放器设置菜单跳过：连接中={Connecting} 已初始化={Initialized} client已释放={Disposed}",
                ViewModel?.IsConnecting,
                ViewModel?.Player?.IsPlaybackInitialized,
                ViewModel?.Client?.IsDisposed);
            return;
        }

        try
        {
            FlyoutBase.GetAttachedFlyout(this)?.ShowAt(anchor);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "播放器设置菜单弹出失败（已忽略）");
        }
    }

    private async void ReloadFromMenu()
    {
        if (ViewModel is not null)
        {
            await ViewModel.ReloadAsync();
        }
    }

    private void BuildContextMenu()
    {
        var vm = ViewModel;
        if (vm is null)
        {
            return;
        }

        ContextMenuPanel.Children.Clear();
        Action close = () => ContextMenuFlyout.Hide();

        // 顶部单列一栏：只放一次点击就能完成的常用动作，参照 Windows 11 右键菜单顶部工具栏.
        AddQuickActionBar(vm, close);

        AddSubmenuRow("字幕设置", PlayerMenuIcons.Subtitles, BuildSubtitleSettingsFlyout, close);
        AddSubmenuRow("弹幕设置", PlayerMenuIcons.Chat, BuildDanmakuSettingsFlyout, close);
        AddSubmenuRow(
            "空降行为",
            PlayerMenuIcons.FastForward,
            (panel, closeMenu) => BuildAdSkipBehaviorMenu(panel, closeMenu),
            close,
            active: SettingsToolkit.ReadLocalSetting(SettingNames.EnableSponsorBlock, true),
            rightText: GetAdSkipBehaviorText());

        AddSeparator();

        var cdnEnabled = CdnAccelerator.IsEnabled && CdnAccelerator.Mode != CdnReplaceMode.None;
        AddSubmenuRow(
            "CDN 优选",
            PlayerMenuIcons.Globe,
            (panel, closeMenu) => BuildCdnMenu(panel, closeMenu),
            close,
            active: cdnEnabled,
            rightText: cdnEnabled ? "已开启" : "已关闭");

        AddSeparator();

        BuildAiSkipSubmenu();

        AddSeparator();

        AddActionRow(GetPanscanText(vm.UsingPanscan), PlayerMenuIcons.Crop, () => vm.TogglePanscanCommand.Execute(default), close);

        AddSeparator();

        BuildFrameInterpolationSubmenu();
        BuildShadersSubmenu();
        BuildNvidiaSubmenu();
    }

    private void AddQuickActionBar(BiliCopilot.UI.ViewModels.Core.PlayerViewModel vm, Action close)
    {
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            Margin = new Thickness(0, 2, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        AddQuickAction(
            bar,
            text: "重载",
            iconData: PlayerMenuIcons.Reload,
            action: ReloadFromMenu,
            close);
        AddQuickAction(
            bar,
            text: ResourceToolkit.GetLocalizedString(StringNames.Screenshot),
            iconData: PlayerMenuIcons.Screenshot,
            action: () => vm.TakeScreenshotCommand.Execute(default),
            close);
        AddQuickAction(
            bar,
            text: ResourceToolkit.GetLocalizedString(StringNames.SendDanmaku),
            iconData: PlayerMenuIcons.Send,
            action: () => vm.SendDanmakuCommand.Execute(default),
            close);
        AddQuickAction(
            bar,
            text: "属性",
            iconData: PlayerMenuIcons.Info,
            action: () => vm.ToggleStatisticsCommand.Execute(default),
            close);

        ContextMenuPanel.Children.Add(bar);
        AddSeparator();
    }

    private void AddQuickAction(
        Panel host,
        string text,
        PlayerMenuIcon iconData,
        Action action,
        Action close,
        bool enabled = true)
    {
        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        stack.Children.Add(CreateThemedIcon(iconData, active: false, size: 18));
        stack.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 66,
        });

        var button = new Button
        {
            Content = stack,
            Style = (Style)Resources["PlayerContextMenuQuickActionStyle"],
            IsEnabled = enabled,
            Width = 66,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        button.Click += (_, _) =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "播放器右键菜单顶部动作失败：{Text}", text);
            }

            close();
        };
        host.Children.Add(button);
    }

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

    private void BuildCdnMenu(StackPanel panel, Action close)
    {
        var vm = ViewModel;
        if (vm is null)
        {
            return;
        }

        var cdnEnabled = CdnAccelerator.IsEnabled && CdnAccelerator.Mode != CdnReplaceMode.None;
        AddToggleRow(panel, "CDN 优选", cdnEnabled, ToggleCdn, close);
        AddActionRow(panel, "换一个 CDN 节点", PlayerMenuIcons.Swap, SwitchCdn, close, enabled: vm.CanSwitchCdn);
        AddSeparator(panel);
        AddInfoRow(panel, vm.CurrentVideoCdnSummary, PlayerMenuIcons.Video);
        AddInfoRow(panel, vm.CurrentAudioCdnSummary, PlayerMenuIcons.Music);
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

    private void BuildFrameInterpolationSubmenu()
    {
        var vm = ViewModel;
        if (vm is null)
        {
            return;
        }

        var fps = VideoFrameRateProbe.ReadSourceFps();
        if (FrameInterpolationLimits.ShouldHideMenu(fps))
        {
            return;
        }

        var allowed = FrameInterpolationLimits.GetAllowedFactors(fps);
        AddSubmenuRow(
            "帧插值",
            PlayerMenuIcons.Interpolate,
            (panel, close) =>
            {
                AddRadioRow(panel, "关闭", vm.FrameInterpolation == FrameInterpolationMode.Off, () => vm.ChangeFrameInterpolationModeCommand.Execute(FrameInterpolationMode.Off), close);
                AddSeparator(panel);
                AddRadioRow(panel, "mpv 内置补帧（零依赖）", vm.FrameInterpolation == FrameInterpolationMode.Mpv, () => vm.ChangeFrameInterpolationModeCommand.Execute(FrameInterpolationMode.Mpv), close);
                AddRadioRow(panel, "RIFE 神经网络补帧（原生 DirectML）", vm.FrameInterpolation == FrameInterpolationMode.Rife, () => vm.ChangeFrameInterpolationModeCommand.Execute(FrameInterpolationMode.Rife), close);
                AddSeparator(panel);

                AddSubmenuRow(
                    panel,
                    "补帧预处理（省 GPU）",
                    PlayerMenuIcons.Interpolate,
                    (prePanel, preClose) =>
                    {
                        AddRadioRow(prePanel, "原始分辨率（最清晰，最吃显卡）", vm.FrameInterpolationPreScale == 0, () => vm.ChangeFrameInterpolationPreScaleCommand.Execute(0), preClose);
                        AddRadioRow(prePanel, "先缩到 720p 再补帧（约 45% 工作量）", vm.FrameInterpolationPreScale == 720, () => vm.ChangeFrameInterpolationPreScaleCommand.Execute(720), preClose);
                        AddRadioRow(prePanel, "先缩到 540p 再补帧（省算力最多，画质损失在插值帧上）", vm.FrameInterpolationPreScale == 540, () => vm.ChangeFrameInterpolationPreScaleCommand.Execute(540), preClose);
                    },
                    close,
                    active: vm.FrameInterpolationPreScale != 0);

                AddSubmenuRow(
                    panel,
                    "补帧 GPU（RIFE）",
                    PlayerMenuIcons.Video,
                    (gpuPanel, gpuClose) =>
                    {
                        var gpus = AppToolkit.GetGpuNames();
                        var gpuCount = Math.Max(3, gpus?.Count ?? 0);
                        for (var index = 0; index < gpuCount; index++)
                        {
                            var label = gpus is not null && index < gpus.Count
                                ? $"设备 {index}：{gpus[index]}"
                                : $"设备 {index}";
                            if (index == 0)
                            {
                                label += "（默认，通常第一块）";
                            }
                            else if (index == 1)
                            {
                                label += "（混合显卡机型通常是独显）";
                            }

                            var gpu = index;
                            AddRadioRow(gpuPanel, label, vm.FrameInterpolationGpu == gpu, () => vm.ChangeFrameInterpolationGpuCommand.Execute(gpu), gpuClose);
                        }
                    },
                    close,
                    active: vm.FrameInterpolationGpu != 0);

                AddSubmenuRow(
                    panel,
                    "补帧模型（RIFE）",
                    PlayerMenuIcons.Interpolate,
                    (modelPanel, modelClose) =>
                    {
                        AddRadioRow(modelPanel, "轻量 FP16（rife_lite_fp16.onnx，默认推荐）", vm.FrameInterpolationModel == FrameInterpolationModel.LiteFp16, () => vm.ChangeFrameInterpolationModelCommand.Execute(FrameInterpolationModel.LiteFp16), modelClose);
                        AddRadioRow(modelPanel, "轻量 FP16 Flow（rife_lite_fp16_flow.onnx，较慢）", vm.FrameInterpolationModel == FrameInterpolationModel.LiteFp16Flow, () => vm.ChangeFrameInterpolationModelCommand.Execute(FrameInterpolationModel.LiteFp16Flow), modelClose);
                        AddRadioRow(modelPanel, "轻量 FP32（rife_lite.onnx）", vm.FrameInterpolationModel == FrameInterpolationModel.LiteFp32, () => vm.ChangeFrameInterpolationModelCommand.Execute(FrameInterpolationModel.LiteFp32), modelClose);
                        AddRadioRow(modelPanel, "标准 FP16（rife_fp16.onnx，画质优先）", vm.FrameInterpolationModel == FrameInterpolationModel.QualityFp16, () => vm.ChangeFrameInterpolationModelCommand.Execute(FrameInterpolationModel.QualityFp16), modelClose);
                        AddRadioRow(modelPanel, "标准 FP32（rife.onnx，最慢）", vm.FrameInterpolationModel == FrameInterpolationModel.QualityFp32, () => vm.ChangeFrameInterpolationModelCommand.Execute(FrameInterpolationModel.QualityFp32), modelClose);
                    },
                    close,
                    active: vm.FrameInterpolationModel != FrameInterpolationModel.LiteFp16);

                AddSubmenuRow(
                    panel,
                    "补帧倍数（RIFE）",
                    PlayerMenuIcons.Swap,
                    (factorPanel, factorClose) =>
                    {
                        if (allowed.Contains(FrameInterpolationFactor.X2))
                        {
                            AddRadioRow(factorPanel, fps > 0 ? $"插一倍（×2，{fps:0.##}→{fps * 2:0.#}）" : "插一倍（×2，30→60）", vm.FrameInterpolationFactor == FrameInterpolationFactor.X2, () => vm.ChangeFrameInterpolationFactorCommand.Execute(FrameInterpolationFactor.X2), factorClose);
                        }

                        if (allowed.Contains(FrameInterpolationFactor.X3))
                        {
                            AddRadioRow(factorPanel, fps > 0 ? $"插两倍（×3，{fps:0.##}→{fps * 3:0.#}）" : "插两倍（×3，24/25 帧源可用）", vm.FrameInterpolationFactor == FrameInterpolationFactor.X3, () => vm.ChangeFrameInterpolationFactorCommand.Execute(FrameInterpolationFactor.X3), factorClose);
                        }
                    },
                    close,
                    active: vm.FrameInterpolationFactor != FrameInterpolationFactor.X2);
            },
            () => ContextMenuFlyout.Hide(),
            active: vm.FrameInterpolation != FrameInterpolationMode.Off,
            rightText: vm.FrameInterpolation == FrameInterpolationMode.Rife ? "RIFE" : vm.FrameInterpolation == FrameInterpolationMode.Mpv ? "mpv" : "关闭");
    }

    private void BuildShadersSubmenu()
    {
        var vm = ViewModel;
        if (vm is null)
        {
            return;
        }

        var shaderActive = vm.Anime4KMode != Anime4KMode.None
            || vm.ArtCNNMode != ArtCNNMode.None
            || vm.Nnedi3Mode != Nnedi3Mode.None
            || vm.RavuMode != RavuMode.None;

        AddSubmenuRow(
            ResourceToolkit.GetLocalizedString(StringNames.Shaders),
            PlayerMenuIcons.Wand,
            (panel, close) =>
            {
                AddActionRow(panel, ResourceToolkit.GetLocalizedString(StringNames.ClearShaders), null, () => vm.ClearShadersCommand.Execute(default), close, enabled: vm.IsClearShaderEnabled);
                AddSeparator(panel);

                AddSubmenuRow(
                    panel,
                    "Anime4K",
                    null,
                    (sub, subClose) =>
                    {
                        AddRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Unset), vm.Anime4KMode == Anime4KMode.None, () => vm.ChangeAnime4KModeCommand.Execute(Anime4KMode.None), subClose);
                        AddSeparator(sub);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KAHigh), Anime4KMode.HighA, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KBHigh), Anime4KMode.HighB, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KCHigh), Anime4KMode.HighC, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KAAHigh), Anime4KMode.HighAA, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KBBHigh), Anime4KMode.HighBB, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KCAHigh), Anime4KMode.HighCA, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                        AddSeparator(sub);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KALow), Anime4KMode.LowA, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KBLow), Anime4KMode.LowB, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KCLow), Anime4KMode.LowC, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KAALow), Anime4KMode.LowAA, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KBBLow), Anime4KMode.LowBB, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Anime4KCALow), Anime4KMode.LowCA, vm.Anime4KMode, mode => vm.ChangeAnime4KModeCommand.Execute(mode), subClose);
                    },
                    close,
                    active: vm.Anime4KMode != Anime4KMode.None,
                    rightText: vm.Anime4KMode == Anime4KMode.None ? null : vm.Anime4KMode.ToString());

                AddSubmenuRow(
                    panel,
                    "ArtCNN",
                    null,
                    (sub, subClose) =>
                    {
                        AddRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Unset), vm.ArtCNNMode == ArtCNNMode.None, () => vm.ChangeArtCNNModeCommand.Execute(ArtCNNMode.None), subClose);
                        AddSeparator(sub);
                        AddEnumRadioRow(sub, "C4F32", ArtCNNMode.C4F32, vm.ArtCNNMode, mode => vm.ChangeArtCNNModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "C4F32 DN", ArtCNNMode.C4F32DN, vm.ArtCNNMode, mode => vm.ChangeArtCNNModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "C4F32 DS", ArtCNNMode.C4F32DS, vm.ArtCNNMode, mode => vm.ChangeArtCNNModeCommand.Execute(mode), subClose);
                        AddSeparator(sub);
                        AddEnumRadioRow(sub, "C4F16", ArtCNNMode.C4F16, vm.ArtCNNMode, mode => vm.ChangeArtCNNModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "C4F16 DN", ArtCNNMode.C4F16DN, vm.ArtCNNMode, mode => vm.ChangeArtCNNModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "C4F16 DS", ArtCNNMode.C4F16DS, vm.ArtCNNMode, mode => vm.ChangeArtCNNModeCommand.Execute(mode), subClose);
                        AddSeparator(sub);
                        AddEnumRadioRow(sub, "Ani4K C4F32 i2", ArtCNNMode.C4F32Ani4KI2, vm.ArtCNNMode, mode => vm.ChangeArtCNNModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "AniSD C4F32 i4", ArtCNNMode.C4F32AniSDI4, vm.ArtCNNMode, mode => vm.ChangeArtCNNModeCommand.Execute(mode), subClose);
                    },
                    close,
                    active: vm.ArtCNNMode != ArtCNNMode.None,
                    rightText: vm.ArtCNNMode == ArtCNNMode.None ? null : vm.ArtCNNMode.ToString());

                AddSubmenuRow(
                    panel,
                    "nnedi3",
                    null,
                    (sub, subClose) =>
                    {
                        AddRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Unset), vm.Nnedi3Mode == Nnedi3Mode.None, () => vm.ChangeNnedi3ModeCommand.Execute(Nnedi3Mode.None), subClose);
                        AddSeparator(sub);
                        AddEnumRadioRow(sub, "NNS 32", Nnedi3Mode.Basic, vm.Nnedi3Mode, mode => vm.ChangeNnedi3ModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "NNS 64", Nnedi3Mode.Plus, vm.Nnedi3Mode, mode => vm.ChangeNnedi3ModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "NNS128", Nnedi3Mode.Pro, vm.Nnedi3Mode, mode => vm.ChangeNnedi3ModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "NNS 256", Nnedi3Mode.ProMax, vm.Nnedi3Mode, mode => vm.ChangeNnedi3ModeCommand.Execute(mode), subClose);
                    },
                    close,
                    active: vm.Nnedi3Mode != Nnedi3Mode.None,
                    rightText: vm.Nnedi3Mode == Nnedi3Mode.None ? null : vm.Nnedi3Mode.ToString());

                AddSubmenuRow(
                    panel,
                    "ravu",
                    null,
                    (sub, subClose) =>
                    {
                        AddRadioRow(sub, ResourceToolkit.GetLocalizedString(StringNames.Unset), vm.RavuMode == RavuMode.None, () => vm.ChangeRavuModeCommand.Execute(RavuMode.None), subClose);
                        AddSeparator(sub);
                        AddEnumRadioRow(sub, "Lite AR R2", RavuMode.LiteArR2, vm.RavuMode, mode => vm.ChangeRavuModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "Lite AR R3", RavuMode.LiteArR3, vm.RavuMode, mode => vm.ChangeRavuModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "Lite AR R4", RavuMode.LiteArR4, vm.RavuMode, mode => vm.ChangeRavuModeCommand.Execute(mode), subClose);
                        AddSeparator(sub);
                        AddEnumRadioRow(sub, "Lite R2", RavuMode.LiteR2, vm.RavuMode, mode => vm.ChangeRavuModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "Lite R3", RavuMode.LiteR3, vm.RavuMode, mode => vm.ChangeRavuModeCommand.Execute(mode), subClose);
                        AddEnumRadioRow(sub, "Lite R4", RavuMode.LiteR4, vm.RavuMode, mode => vm.ChangeRavuModeCommand.Execute(mode), subClose);
                    },
                    close,
                    active: vm.RavuMode != RavuMode.None,
                    rightText: vm.RavuMode == RavuMode.None ? null : vm.RavuMode.ToString());

                // 清空按钮点完会关闭菜单；其余单选在各自子菜单点击时也会收起根菜单.
                _ = close;
            },
            () => ContextMenuFlyout.Hide(),
            active: shaderActive);
    }

    private void BuildNvidiaSubmenu()
    {
        var vm = ViewModel;
        if (vm is null || !vm.HasNvidiaGpu)
        {
            return;
        }

        var hdrEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.NvidiaRtxHdrEnabled, false);
        var vsrActive = vm.VsrScale != VsrScale.None;
        var vsrLabel = vm.VsrScale switch
        {
            VsrScale.x1_5 => "1.5x",
            VsrScale.x2_0 => "2.0x",
            VsrScale.x3_0 => "3.0x",
            VsrScale.x4_0 => "4.0x",
            _ => "关",
        };
        var rightText = $"VSR {vsrLabel} · HDR {(hdrEnabled ? "开" : "关")}";
        AddSubmenuRow(
            "NVIDIA 画质增强",
            PlayerMenuIcons.Video,
            (panel, close) =>
            {
                AddSubmenuRow(
                    panel,
                    ResourceToolkit.GetLocalizedString(StringNames.NvidiaVsr),
                    PlayerMenuIcons.Video,
                    (vsrPanel, vsrClose) =>
                    {
                        AddRadioRow(vsrPanel, ResourceToolkit.GetLocalizedString(StringNames.Unset), vm.VsrScale == VsrScale.None, () => vm.ChangeNvidiaVsrModeCommand.Execute(VsrScale.None), vsrClose);
                        AddSeparator(vsrPanel);
                        AddEnumRadioRow(vsrPanel, "1.5x", VsrScale.x1_5, vm.VsrScale, mode => vm.ChangeNvidiaVsrModeCommand.Execute(mode), vsrClose);
                        AddEnumRadioRow(vsrPanel, "2.0x", VsrScale.x2_0, vm.VsrScale, mode => vm.ChangeNvidiaVsrModeCommand.Execute(mode), vsrClose);
                        AddEnumRadioRow(vsrPanel, "3.0x", VsrScale.x3_0, vm.VsrScale, mode => vm.ChangeNvidiaVsrModeCommand.Execute(mode), vsrClose);
                        AddEnumRadioRow(vsrPanel, "4.0x", VsrScale.x4_0, vm.VsrScale, mode => vm.ChangeNvidiaVsrModeCommand.Execute(mode), vsrClose);
                    },
                    close,
                    active: vsrActive,
                    rightText: vsrActive ? vm.VsrScale.ToString() : null);

                AddActionRow(
                    panel,
                    "NVIDIA RTX Video HDR",
                    PlayerMenuIcons.Video,
                    async () =>
                    {
                        try
                        {
                            await vm.ApplyRtxHdrAsync(!hdrEnabled);
                        }
                        catch (Exception ex)
                        {
                            Serilog.Log.Warning(ex, "切换 RTX Video HDR 失败");
                        }
                    },
                    close,
                    active: hdrEnabled,
                    rightText: hdrEnabled ? "已开启" : "已关闭");
            },
            () => ContextMenuFlyout.Hide(),
            active: vsrActive || hdrEnabled,
            rightText: rightText);
    }

    // ---- 菜单行构建 ---------------------------------------------------------

    private void AddEnumRadioRow<T>(StackPanel panel, string text, T value, T current, Action<T> apply, Action close)
        where T : struct, Enum
        => AddRadioRow(panel, text, EqualityComparer<T>.Default.Equals(current, value), () => apply(value), close);

    private void AddRadioRow(StackPanel panel, string text, bool active, Action apply, Action close)
        => AddActionRow(panel, text, null, () =>
        {
            apply();
        }, close, active: active, closeAfter: true);

    private void AddToggleRow(StackPanel panel, string text, bool active, Action apply, Action close, bool enabled = true)
        => AddActionRow(panel, text, null, apply, close, active: active, enabled: enabled, closeAfter: true);

    private void AddActionRow(
        string text,
        PlayerMenuIcon? iconData,
        Action? action,
        Action close,
        bool active = false,
        bool enabled = true,
        bool closeAfter = true,
        string? rightText = null)
        => AddActionRow(ContextMenuPanel, text, iconData, action, close, active, enabled, closeAfter, rightText);

    private void AddActionRow(
        StackPanel panel,
        string text,
        PlayerMenuIcon? iconData,
        Action? action,
        Action close,
        bool active = false,
        bool enabled = true,
        bool closeAfter = true,
        string? rightText = null)
    {
        var button = CreateRow(text, iconData, active, enabled, hasChevron: false, rightText, showPill: !ReferenceEquals(panel, ContextMenuPanel));
        if (action is not null)
        {
            button.Click += (_, _) =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "播放器右键菜单动作失败：{Text}", text);
                }

                if (closeAfter)
                {
                    close();
                }
            };
        }

        panel.Children.Add(button);
    }

    private void AddSubmenuRow(
        string text,
        PlayerMenuIcon? iconData,
        Action<StackPanel, Action> build,
        Action closeParent,
        bool active = false,
        string? rightText = null)
        => AddSubmenuRow(ContextMenuPanel, text, iconData, build, closeParent, active, rightText);

    private void AddSubmenuRow(
        StackPanel panel,
        string text,
        PlayerMenuIcon? iconData,
        Action<StackPanel, Action> build,
        Action closeParent,
        bool active = false,
        string? rightText = null)
    {
        var button = CreateRow(text, iconData, active, enabled: true, hasChevron: true, rightText, showPill: !ReferenceEquals(panel, ContextMenuPanel));
        Flyout? flyout = null;
        var subPanel = new StackPanel { MinWidth = 240, Spacing = 0 };
        void CloseAll()
        {
            flyout?.Hide();
            closeParent();
        }

        build(subPanel, CloseAll);
        flyout = CreateContentFlyout(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = subPanel,
        });
        button.Flyout = flyout;
        panel.Children.Add(button);
    }

    private void AddSubmenuRow(
        string text,
        PlayerMenuIcon? iconData,
        Func<Flyout> createFlyout,
        Action closeParent,
        bool active = false,
        string? rightText = null)
        => AddSubmenuRow(ContextMenuPanel, text, iconData, createFlyout, closeParent, active, rightText);

    private void AddSubmenuRow(
        StackPanel panel,
        string text,
        PlayerMenuIcon? iconData,
        Func<Flyout> createFlyout,
        Action closeParent,
        bool active = false,
        string? rightText = null)
    {
        // 字幕/弹幕设置等交互式控件面板需要保持父菜单开启，方便连续调节滑块与开关.
        var button = CreateRow(text, iconData, active, enabled: true, hasChevron: true, rightText, showPill: !ReferenceEquals(panel, ContextMenuPanel));
        button.Flyout = createFlyout();
        panel.Children.Add(button);
        _ = closeParent;
    }

    private void AddInfoRow(string text, PlayerMenuIcon? iconData = null)
    {
        var row = CreateInfoRow(text, iconData);
        ContextMenuPanel.Children.Add(row);
    }

    private static void AddInfoRow(StackPanel panel, string text, PlayerMenuIcon? iconData = null)
        => panel.Children.Add(CreateInfoRow(text, iconData));

    private static void AddSeparator(StackPanel panel)
    {
        panel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 4, 0, 4),
            Background = ResolveBrush("DividerStrokeColorDefaultBrush"),
        });
    }

    private void AddSeparator() => AddSeparator(ContextMenuPanel);

    private Button CreateRow(string text, PlayerMenuIcon? iconData, bool active, bool enabled, bool hasChevron, string? rightText, bool showPill)
    {
        var hasIcon = iconData is not null;
        var grid = new Grid
        {
            ColumnSpacing = hasIcon ? 8 : (showPill ? 6 : 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(showPill ? 4 : 0) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(hasIcon ? 20 : 0) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (showPill)
        {
            var pill = new ElasticPill { IsActive = active };
            Grid.SetColumn(pill, 0);
            grid.Children.Add(pill);
        }

        if (iconData is not null)
        {
            var icon = CreateThemedIcon(iconData, active);
            Grid.SetColumn(icon, 1);
            grid.Children.Add(icon);
        }

        var label = new TextBlock
        {
            Text = text,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
        };
        Grid.SetColumn(label, 2);
        grid.Children.Add(label);

        if (!string.IsNullOrEmpty(rightText))
        {
            var right = new TextBlock
            {
                Text = rightText,
                FontSize = 12,
                Foreground = ResolveBrush("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            Grid.SetColumn(right, 3);
            grid.Children.Add(right);
        }
        else if (hasChevron)
        {
            var chevron = CreateThemedIcon(PlayerMenuIcons.Chevron, active: false, size: 12);
            chevron.Opacity = 0.6;
            Grid.SetColumn(chevron, 3);
            grid.Children.Add(chevron);
        }

        var button = new Button
        {
            Content = grid,
            Style = (Style)Resources["PlayerContextMenuRowStyle"],
            IsEnabled = enabled,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        return button;
    }

    private static Grid CreateInfoRow(string text, PlayerMenuIcon? iconData)
    {
        var hasIcon = iconData is not null;
        var grid = new Grid
        {
            MinHeight = 26,
            Padding = new Thickness(6, 2, 10, 2),
            ColumnSpacing = hasIcon ? 8 : 0,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(hasIcon ? 18 : 0) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (iconData is not null)
        {
            var icon = CreateThemedIcon(iconData, active: false, size: 14);
            icon.Opacity = 0.75;
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);
        }

        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = ResolveBrush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        return grid;
    }

    private static FrameworkElement CreateThemedIcon(PlayerMenuIcon spec, bool active, double size = 16)
    {
        ThemedIcon icon;
        if (!string.IsNullOrEmpty(spec.StyleKey)
            && Application.Current?.Resources is { } resources
            && resources.TryGetValue(spec.StyleKey, out var value)
            && value is Style style)
        {
            icon = new ThemedIcon
            {
                Style = style,
                IconType = ThemedIconTypes.Layered,
                IconColorType = ThemedIconColorType.Normal,
                IsToggled = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
        }
        else
        {
            // 按语义分层（Alt 底色 / Base 主轮廓 / Accent 强调 / AccentContrast 反色高光），不再统一叠小圆点.
            var layers = new ThemedIconLayers();
            if (!string.IsNullOrEmpty(spec.Alt))
            {
                layers.Add(new ThemedIconLayer
                {
                    LayerSize = spec.Size,
                    LayerType = ThemedIconLayerType.Alt,
                    PathData = spec.Alt,
                });
            }

            if (!string.IsNullOrEmpty(spec.AccentContrast))
            {
                layers.Add(new ThemedIconLayer
                {
                    LayerSize = spec.Size,
                    LayerType = ThemedIconLayerType.AccentContrast,
                    PathData = spec.AccentContrast,
                });
            }

            if (!string.IsNullOrEmpty(spec.Base))
            {
                layers.Add(new ThemedIconLayer
                {
                    LayerSize = spec.Size,
                    LayerType = ThemedIconLayerType.Base,
                    PathData = spec.Base,
                });
            }

            if (!string.IsNullOrEmpty(spec.Accent))
            {
                layers.Add(new ThemedIconLayer
                {
                    LayerSize = spec.Size,
                    LayerType = ThemedIconLayerType.Accent,
                    PathData = spec.Accent,
                });
            }

            var outlineData = spec.Base ?? spec.Accent ?? string.Empty;
            icon = new ThemedIcon
            {
                OutlineIconData = outlineData,
                FilledIconData = outlineData,
                IconType = ThemedIconTypes.Layered,
                IconColorType = ThemedIconColorType.Normal,
                IsToggled = true,
                IconSize = spec.Size,
                Layers = layers,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
        }

        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = icon,
        };
    }

    private Flyout CreateContentFlyout(UIElement content)
    {
        var flyout = new Flyout
        {
            Content = content,
            Placement = FlyoutPlacementMode.Right,
            FlyoutPresenterStyle = (Style)Resources["PlayerContextMenuFlyoutStyle"],
            ShouldConstrainToRootBounds = false,
        };
        return flyout;
    }

    private void ToggleCdn()
        => CdnAccelerator.SetEnabled(!CdnAccelerator.IsEnabled || CdnAccelerator.Mode == CdnReplaceMode.None);

    private async void SwitchCdn()
    {
        if (ViewModel is not null)
        {
            await ViewModel.SwitchCdnAsync(automatic: false);
        }
    }

    private static Brush ResolveBrush(string name)
    {
        if (Application.Current?.Resources is { } resources
            && resources.TryGetValue(name, out var value)
            && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }
}
