// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Danmaku;
using BiliCopilot.UI.Controls.Player;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using Microsoft.UI.Xaml.Controls;

namespace BiliCopilot.UI.Controls.Core;

/// <summary>播放器右键菜单：画质增强、帧插值、着色器与 CDN 子菜单.</summary>
public sealed partial class PlayerInteractivePanel
{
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

    private void ToggleCdn()
        => CdnAccelerator.SetEnabled(!CdnAccelerator.IsEnabled || CdnAccelerator.Mode == CdnReplaceMode.None);

    private async void SwitchCdn()
    {
        if (ViewModel is null)
        {
            return;
        }

        try
        {
            await ViewModel.SwitchCdnAsync(automatic: false);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "播放器右键菜单切换 CDN 失败（已忽略）");
        }
    }
}
