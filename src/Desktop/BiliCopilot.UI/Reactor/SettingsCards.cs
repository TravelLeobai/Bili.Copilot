// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Richasy.MpvKernel;
using Richasy.MpvKernel.Core.Enums;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// Reactor 版设置卡片（一张卡只改一项设置）.
/// </summary>
internal static class SettingsCards
{
    private static string L(StringNames name) => ResourceToolkit.GetLocalizedString(name);

    private static Brush Brush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    /// <summary>设置页搜索词（非空时 Card 只显示标题或描述包含该词的卡片）.</summary>
    [ThreadStatic]
    private static string? SearchFilter;

    [ThreadStatic]
    private static bool _matched;

    internal static Element? SearchPageCards(string filter, Func<Element> build)
    {
        var previous = (SearchFilter, _matched);
        try
        {
            SearchFilter = filter;
            _matched = false;
            var page = build();
            return _matched ? page : null;
        }
        finally
        {
            (SearchFilter, _matched) = previous;
        }
    }

    [ThreadStatic]
    private static List<string>? _titleCollector;

    /// <summary>
    /// 收集一个分类页里实际出现的设置项标题（用于首页分类卡片的副标题，
    /// 直接跟随 Card 定义，避免另维护一份会过期的目录）.
    /// </summary>
    internal static string[] CollectPageTitles(Func<Element> pageBuilder)
    {
        var previous = _titleCollector;
        var titles = new List<string>();
        _titleCollector = titles;
        try
        {
            _ = pageBuilder();
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "设置：收集分类设置项标题失败");
        }
        finally
        {
            _titleCollector = previous;
        }

        return [.. titles];
    }

    // 搜索时仅让匹配的卡片承担间距，隐藏项和空分类不占用垂直空间。
    private static Element CardStack(params Element[] cards)
        => VStack(SearchFilter is null ? 8 : 0, cards);

    internal static void RecordTitle(string title)
    {
        if (_titleCollector is { } titles && !string.IsNullOrWhiteSpace(title) && !titles.Contains(title, StringComparer.Ordinal))
        {
            titles.Add(title);
        }
    }

    private static bool IsFilteredOut(string title, string description)
    {
        if (SearchFilter is not { } filter)
        {
            return false;
        }

        if (title.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || description.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            _matched = true;
            return false;
        }

        return true;
    }

    // 子组件在父级构建完成后才 Render，此时搜索上下文已恢复。挂载前先匹配。
    private static Element Section(string title, string description, Func<Element> build)
    {
        RecordTitle(title);
        return IsFilteredOut(title, description) ? TextBlock(string.Empty).IsVisible(false) : build();
    }

    private static Element Card(FluentIcons.Common.Symbol icon, string title, string description, Element control)
    {
        if (_titleCollector is { } titles && !string.IsNullOrWhiteSpace(title) && !titles.Contains(title, StringComparer.Ordinal))
        {
            titles.Add(title);
        }

        var filter = SearchFilter;
        if (IsFilteredOut(title, description))
        {
            // 外层还有条件可见性，保持双层折叠，避免重新显示空文本行。
            return VStack(0, TextBlock(string.Empty).IsVisible(false)).IsVisible(false);
        }

        var card = Grid(
                columns: [GridSize.Auto, GridSize.Star(), GridSize.Px(320)],
                rows: [GridSize.Auto],
                new XamlHostElement(
                        () => new FluentIcons.WinUI.SymbolIcon { Symbol = icon },
                        _ => { })
                    .Grid(row: 0, column: 0)
                    .VAlign(VerticalAlignment.Center)
                    .Margin(0, 0, 16, 0),
                VStack(
                        2,
                        TextBlock(title).FontFamily(BiliCopilot.UI.Services.UiFontService.CurrentFamilyString).FontSize(14).SemiBold(),
                        TextBlock(description).FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()).FontSize(12).Opacity(0.72).TextWrapping(TextWrapping.Wrap))
                    .Grid(row: 0, column: 1)
                    .VAlign(VerticalAlignment.Center)
                    .Margin(0, 0, 12, 0),
                control.Grid(row: 0, column: 2).VAlign(VerticalAlignment.Center).HAlign(HorizontalAlignment.Right))
            .Padding(16, 12, 16, 12)
            .CornerRadius(6)
            .Background(Brush("CardBackgroundFillColorDefaultBrush"));

        return filter is null ? card : card.Margin(0, 0, 0, 8);
    }

    private static Element Toggle(FluentIcons.Common.Symbol icon, string title, string description, bool isOn, Action<bool> onChanged)
        => Card(icon, title, description, ToggleSwitch(isOn, onChanged).VAlign(VerticalAlignment.Center).AutomationName(title));

    private static Element Choice(FluentIcons.Common.Symbol icon, string title, string description, string[] options, int selectedIndex, Action<int> onSelected)
        => Card(icon, title, description, ComboBox(options, selectedIndex, onSelected).MinWidth(180).AutomationName(title));

    // ---------- 外观与布局 ----------

    public static Element ThemePage(SettingsPageViewModel vm)
    {
        var themeIndex = vm.AppTheme switch
        {
            ElementTheme.Light => 0,
            ElementTheme.Dark => 1,
            _ => 2,
        };
        return CardStack(
            Card(
                FluentIcons.Common.Symbol.Color,
                L(StringNames.AppTheme),
                L(StringNames.AppThemeDescription),
                RadioButtons(
                    [L(StringNames.LightTheme), L(StringNames.DarkTheme), L(StringNames.SystemDefault)],
                    themeIndex,
                    i => vm.AppTheme = i switch
                    {
                        0 => ElementTheme.Light,
                        1 => ElementTheme.Dark,
                        _ => ElementTheme.Default,
                    })),
            Toggle(
                FluentIcons.Common.Symbol.ImageAltText,
                "亚克力背景",
                "使用系统亚克力材质作为窗口背景，可透出桌面内容",
                vm.IsAcrylicBackdropEnabled,
                v => vm.IsAcrylicBackdropEnabled = v),
            Section(SearchBackgroundSettingsSection.CardTitle, SearchBackgroundSettingsSection.CardDescription, static () => Component<SearchBackgroundSettingsSection>()));
    }

    public static Element FontPage(SettingsPageViewModel vm)
    {
        var options = vm.UiFontFamilyOptions ?? [];
        return CardStack(
            Card(
                FluentIcons.Common.Symbol.TextFont,
                "拉丁字体",
                "界面拉丁字母与数字使用的系统已安装字体（默认 Segoe UI Variable，光学尺寸随字号自动选择；该字体不可用时由系统回退）",
                ComboBox(options, vm.UiLatinFontIndex, vm.SetUiLatinFont).MinWidth(220).AutomationName("拉丁字体")),
            Card(
                FluentIcons.Common.Symbol.TextFont,
                "中文字体",
                "界面中文字符使用的系统已安装字体（默认 Microsoft YaHei UI，系统自带）",
                ComboBox(options, vm.UiChineseFontIndex, vm.SetUiChineseFont).MinWidth(220).AutomationName("中文字体")));
    }

    public static Element LayoutPage(SettingsPageViewModel vm)
    {
        var styles = vm.MomentVideoOpenedMarkStyleCollection;
        var labels = styles.Select(MarkLabel).ToArray();
        var styleIndex = Math.Max(0, styles.IndexOf(vm.MomentVideoOpenedMarkStyle));
        return CardStack(
            Choice(
                FluentIcons.Common.Symbol.Grid,
                L(StringNames.MomentVideoLayoutDensity),
                L(StringNames.MomentVideoLayoutDensityDescription),
                [
                    L(StringNames.MomentVideoLayoutDefault),
                    L(StringNames.MomentVideoLayoutRelaxed1),
                    L(StringNames.MomentVideoLayoutRelaxed2),
                    L(StringNames.MomentVideoLayoutRelaxed3),
                    L(StringNames.MomentVideoLayoutRelaxed4),
                ],
                vm.MomentVideoLayoutPreset,
                i => vm.MomentVideoLayoutPreset = i),
            Choice(
                FluentIcons.Common.Symbol.CheckmarkCircle,
                L(StringNames.MomentVideoOpenedMark),
                L(StringNames.MomentVideoOpenedMarkDescription),
                labels,
                styleIndex,
                idx =>
                {
                    if (idx >= 0 && idx < styles.Count)
                    {
                        vm.MomentVideoOpenedMarkStyle = styles[idx];
                    }
                }),
            Toggle(
                FluentIcons.Common.Symbol.ArrowRepeatAll,
                "动态详情图片自动轮播",
                "开启后在动态图片详情浮窗中自动播放并循环切换图片（同时允许首尾循环）",
                vm.MomentDetailAutoLoop,
                v => vm.MomentDetailAutoLoop = v));
    }

    public static Element ScrollPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(
                FluentIcons.Common.Symbol.ArrowSort,
                L(StringNames.ScrollAccelerate),
                L(StringNames.ScrollAccelerateDescription),
                vm.ScrollAccelerate,
                v => vm.ScrollAccelerate = v));

    private static string MarkLabel(MomentVideoOpenedMarkStyle style) => style switch
    {
        MomentVideoOpenedMarkStyle.None => L(StringNames.MomentVideoOpenedMarkNone),
        MomentVideoOpenedMarkStyle.AccentBorder => L(StringNames.MomentVideoOpenedMarkBorder),
        MomentVideoOpenedMarkStyle.Badge => L(StringNames.MomentVideoOpenedMarkBadge),
        MomentVideoOpenedMarkStyle.Dimmed => L(StringNames.MomentVideoOpenedMarkDimmed),
        MomentVideoOpenedMarkStyle.RainbowBorder => L(StringNames.MomentVideoOpenedMarkRainbow),
        _ => string.Empty,
    };

    // ---------- 导航与窗口 ----------

    public static Element NavigationPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Navigation, L(StringNames.TopNavVisibility), L(StringNames.TopNavVisibilityDescription), vm.IsTopNavShown, v => vm.IsTopNavShown = v),
            Toggle(FluentIcons.Common.Symbol.Search, L(StringNames.Search), L(StringNames.Search), vm.IsSearchHomeNavVisible, v => vm.IsSearchHomeNavVisible = v),
            Toggle(FluentIcons.Common.Symbol.Fire, L(StringNames.Popular), L(StringNames.Popular), vm.IsPopularNavVisible, v => vm.IsPopularNavVisible = v),
            Toggle(FluentIcons.Common.Symbol.Feed, L(StringNames.DynamicFeed), L(StringNames.DynamicFeed), vm.IsMomentNavVisible, v => vm.IsMomentNavVisible = v),
            Toggle(FluentIcons.Common.Symbol.Video, L(StringNames.Video), L(StringNames.Video), vm.IsVideoNavVisible, v => vm.IsVideoNavVisible = v),
            Toggle(FluentIcons.Common.Symbol.Live, L(StringNames.Live), L(StringNames.Live), vm.IsLiveNavVisible, v => vm.IsLiveNavVisible = v),
            Toggle(FluentIcons.Common.Symbol.Dust, L(StringNames.Anime), L(StringNames.Anime), vm.IsAnimeNavVisible, v => vm.IsAnimeNavVisible = v),
            Toggle(FluentIcons.Common.Symbol.MoviesAndTv, L(StringNames.Cinema), L(StringNames.Cinema), vm.IsCinemaNavVisible, v => vm.IsCinemaNavVisible = v),
            Toggle(FluentIcons.Common.Symbol.DocumentBulletList, L(StringNames.Article), L(StringNames.Article), vm.IsArticleNavVisible, v => vm.IsArticleNavVisible = v));

    public static Element CloseBehaviorPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Dismiss, L(StringNames.HideWhenClose), L(StringNames.HideWhenCloseDescription), vm.HideWhenCloseWindow, v => vm.HideWhenCloseWindow = v));

    // ---------- 播放器 ----------

    public static Element PlayerControlPage(SettingsPageViewModel vm)
        => CardStack(
            Choice(
                FluentIcons.Common.Symbol.VideoClip,
                L(StringNames.PreferCodec),
                L(StringNames.PreferCodecDescription),
                vm.PreferCodecCollection.Select(CodecLabel).ToArray(),
                Math.Max(0, vm.PreferCodecCollection.IndexOf(vm.PreferCodec)),
                i =>
                {
                    if (i >= 0 && i < vm.PreferCodecCollection.Count)
                    {
                        vm.PreferCodec = vm.PreferCodecCollection[i];
                    }
                }),
            Card(
                FluentIcons.Common.Symbol.FastForward,
                L(StringNames.StepForwardSeconds),
                L(StringNames.StepForwardSecondsDescription),
                NumberBox(vm.StepForwardSecond, v => vm.StepForwardSecond = (int)Math.Round(v)).MinWidth(120).AutomationName(L(StringNames.StepForwardSeconds))),
            Card(
                FluentIcons.Common.Symbol.Previous,
                L(StringNames.StepBackwardSeconds),
                L(StringNames.StepBackwardSecondsDescription),
                NumberBox(vm.StepBackwardSecond, v => vm.StepBackwardSecond = (int)Math.Round(v)).MinWidth(120).AutomationName(L(StringNames.StepBackwardSeconds))),
            Card(
                FluentIcons.Common.Symbol.TopSpeed,
                L(StringNames.TemporaryPlaybackRate),
                L(StringNames.TemporaryPlaybackRateDescription),
                Slider(vm.TempPlaybackRate, 1.1, 4.0, v => vm.TempPlaybackRate = Math.Round(v, 1)).MinWidth(180)),
            Toggle(FluentIcons.Common.Symbol.TopSpeed, L(StringNames.GlobalPlaybackRate), L(StringNames.GlobalPlaybackRateDescription), vm.GlobalPlayerSpeed, v => vm.GlobalPlayerSpeed = v),
            Toggle(FluentIcons.Common.Symbol.LayoutColumnTwo, L(StringNames.BottomProgressVisible), L(StringNames.BottomProgressVisibleDescription), vm.BottomProgressVisible, v => vm.BottomProgressVisible = v));

    public static Element AudioPage(SettingsPageViewModel vm)
    {
        var audioLayouts = new[] { L(StringNames.Auto), L(StringNames.Stereo), L(StringNames.Mono), L(StringNames.Custom) };
        return CardStack(
            Toggle(FluentIcons.Common.Symbol.TopSpeed, "音频独占", "--audio-exclusive", vm.AudioExclusiveEnabled, v => vm.AudioExclusiveEnabled = v),
            Choice(FluentIcons.Common.Symbol.TopSpeed, "声道布局", "--audio-channels", audioLayouts, (int)vm.PreferAudioChannelLayout, i => vm.PreferAudioChannelLayout = (AudioChannelLayoutType)i),
            Choice(FluentIcons.Common.Symbol.VideoClip, "音频格式透传", "--audio-spdif（需要支持对应格式的功放/回音壁，通常配合音频独占使用）", ["不透传（默认解码）", "AC3 / EAC3（杜比数字/全景声）", "AC3 / EAC3 / DTS", "AC3 / EAC3 / DTS / DTS-HD / TrueHD"], Math.Max(0, Array.IndexOf(["", "ac3,eac3", "ac3,eac3,dts", "ac3,eac3,dts,dts-hd,truehd"], vm.AudioPassthroughFormats ?? string.Empty)), i =>
            {
                string[] spdifValues = ["", "ac3,eac3", "ac3,eac3,dts", "ac3,eac3,dts,dts-hd,truehd"];
                if (i >= 0 && i < spdifValues.Length)
                {
                    vm.AudioPassthroughFormats = spdifValues[i];
                }
            }),
            Card(FluentIcons.Common.Symbol.TopSpeed, "最大音量", "--volume-max", NumberBox(vm.MaxVolume, v => vm.MaxVolume = (int)Math.Round(v)).MinWidth(120).AutomationName("最大音量")));
    }

    public static Element PlayerBehaviorPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.EyeOff, L(StringNames.HideMainWindowOnPlay), L(StringNames.HideMainWindowOnPlayDescription), vm.HideMainWindowOnPlay, v => vm.HideMainWindowOnPlay = v),
            Toggle(FluentIcons.Common.Symbol.DockRow, L(StringNames.UseIntegrationBehavior), L(StringNames.UseIntegrationBehaviorDescription), vm.UseIntegrationWhenSinglePlayWindow, v => vm.UseIntegrationWhenSinglePlayWindow = v)
                .IsVisible(vm.HideMainWindowOnPlay),
            Choice(
                FluentIcons.Common.Symbol.FullScreenMaximize,
                L(StringNames.DefaultPlayerDisplayMode),
                "下次新建播放窗口时生效，切换分 P 保留当前窗口模式",
                vm.PlayerDisplayModeCollection.Select(DisplayModeLabel).ToArray(),
                Math.Max(0, vm.PlayerDisplayModeCollection.IndexOf(vm.DefaultPlayerDisplayMode)),
                i =>
                {
                    if (i >= 0 && i < vm.PlayerDisplayModeCollection.Count)
                    {
                        vm.DefaultPlayerDisplayMode = vm.PlayerDisplayModeCollection[i];
                    }
                }),
            Toggle(FluentIcons.Common.Symbol.Next, L(StringNames.PlayNextWithoutTip), L(StringNames.PlayNextWithoutTipDescription), vm.PlayNextWithoutTip, v => vm.PlayNextWithoutTip = v),
            Toggle(FluentIcons.Common.Symbol.Next, L(StringNames.AutoNextRelatedVideo), L(StringNames.AutoNextRelatedVideoDescription), vm.IsAutoPlayNextRecommendVideo, v => vm.IsAutoPlayNextRecommendVideo = v),
            Toggle(FluentIcons.Common.Symbol.Stop, L(StringNames.StopWhenEndOfPlaylist), L(StringNames.StopWhenEndOfPlaylistDescription), vm.EndWithPlaylist, v => vm.EndWithPlaylist = v),
            Toggle(FluentIcons.Common.Symbol.Filter, L(StringNames.NoP2P), L(StringNames.NoP2PDescription), vm.NoP2P, v => vm.NoP2P = v),
            Toggle(FluentIcons.Common.Symbol.Globe, "使用网页播放器", "改用 WebView2 网页播放器播放（参考 BiliLite 的 Shaka/Mpegts 方案）。网页模式不支持着色器、超分辨率与 mpv 字幕", vm.PreferWebEngine, v => vm.PreferWebEngine = v),
            Toggle(FluentIcons.Common.Symbol.Add, "播放失败自动回落", "mpv 初始化或播放失败时，自动切到网页播放器（Shaka）并从当前进度继续", vm.AutoFallbackToWeb, v => vm.AutoFallbackToWeb = v));

    public static Element DecodeRenderPage(SettingsPageViewModel vm)
    {
        var gpuDevices = vm.GpuDevices.Count > 0 ? vm.GpuDevices.ToArray() : ["Auto"];
        var profiles = new[] { L(StringNames.Auto), L(StringNames.HighQuality), L(StringNames.Fast) };
        return CardStack(
            Choice(
                FluentIcons.Common.Symbol.Video,
                L(StringNames.PreferDecode),
                L(StringNames.PreferDecodeDescription),
                vm.PreferDecodeCollection.Select(DecodeLabel).ToArray(),
                Math.Max(0, vm.PreferDecodeCollection.IndexOf(vm.PreferDecode)),
                i =>
                {
                    if (i >= 0 && i < vm.PreferDecodeCollection.Count)
                    {
                        vm.PreferDecode = vm.PreferDecodeCollection[i];
                    }
                }),
            Card(
                FluentIcons.Common.Symbol.Edit,
                L(StringNames.CustomMpvConfig),
                L(StringNames.CustomMpvConfigDescription),
                Button("打开", () => vm.OpenMpvConfigInEditorCommand.Execute(null)))
                .IsVisible(vm.IsMpvCustomOptionVisible),
            Toggle(FluentIcons.Common.Symbol.TopSpeed, "记住着色器与超分设置", "关闭后每次启动播放器都从「不启用着色器 / 不启用超分」开始", vm.RememberPlaybackEnhancements, v => vm.RememberPlaybackEnhancements = v),
            Toggle(FluentIcons.Common.Symbol.Video, "NVIDIA RTX Video HDR", "通过 d3d11vpp=nvidia-true-hdr=yes 将 SDR 视频实时转换为 HDR（需 RTX 显卡与系统开启 HDR）", vm.NvidiaRtxHdrEnabled, v => vm.NvidiaRtxHdrEnabled = v),
            Toggle(FluentIcons.Common.Symbol.Sparkle, "实验性 VideoScaler（WinAppSDK 2.7.1）", "默认关闭。开启后按需探测 NPU/GPU/CPU 上的原生视频超分实验 API，不替换 libmpv/VSR 主播放链路", vm.EnableExperimentalVideoScaler, v => vm.EnableExperimentalVideoScaler = v),
            Card(
                FluentIcons.Common.Symbol.Gauge,
                "VideoScaler 探针状态",
                string.IsNullOrWhiteSpace(vm.VideoScalerStatusText) ? "点击「立即探测」检测本机 AIComputeDevice 与 CreateAsync 耗时" : vm.VideoScalerStatusText,
                DevWinUIProgressButton.Create("btn-probe-video-scaler", "立即探测", "探测中…", vm.ProbeVideoScalerCommand))
                .IsVisible(vm.EnableExperimentalVideoScaler),
            Choice(FluentIcons.Common.Symbol.Video, "适用于 D3D11 的视频输出显卡", "--d3d11-adapter", gpuDevices, Math.Max(0, Array.IndexOf(gpuDevices, vm.D3D11AdapterName)), i => vm.D3D11AdapterName = gpuDevices[i]),
            Choice(FluentIcons.Common.Symbol.Video, "适用于 Vulkan 的视频输出显卡", "--vulkan-device", gpuDevices, Math.Max(0, Array.IndexOf(gpuDevices, vm.VulkanDeviceName)), i => vm.VulkanDeviceName = gpuDevices[i]),
            Choice(FluentIcons.Common.Symbol.TopSpeed, "内置配置切换", "--profile", profiles, BiliCopilot.UI.Services.Mpv.MpvRenderProfilePolicy.ToComboBoxIndex(vm.MpvBuiltInProfile), i => vm.MpvBuiltInProfile = BiliCopilot.UI.Services.Mpv.MpvRenderProfilePolicy.FromComboBoxIndex(i)),
            Choice(FluentIcons.Common.Symbol.TopSpeed, "精确跳转选项", "--hr-seek", ["No", "Absolute", "Default", "Yes"], (int)vm.HrSeek, i => vm.HrSeek = (HrSeekType)i));
    }

    public static Element FrameInterpolationPage(SettingsPageViewModel vm)
    {
        var modes = new[] { "关闭", "mpv 内置补帧", "RIFE 神经网络补帧" };
        var factors = new[] { FrameInterpolationFactor.X2, FrameInterpolationFactor.X3 };
        var factorLabels = new[] { "2×（30→60fps）", "3×（24→72fps）" };
        var models = new[]
        {
            FrameInterpolationModel.LiteFp16,
            FrameInterpolationModel.LiteFp16Flow,
            FrameInterpolationModel.LiteFp32,
            FrameInterpolationModel.QualityFp16,
            FrameInterpolationModel.QualityFp32,
        };
        var modelLabels = new[]
        {
            "Lite FP16（默认，rife_lite_fp16.onnx）",
            "Lite FP16 Flow（5 通道混合管线实验）",
            "Lite FP32（rife_lite.onnx）",
            "Quality FP16（rife_fp16.onnx）",
            "Quality FP32（rife.onnx）",
        };
        var preScales = new[] { 0, 720, 540 };
        var preScaleLabels = new[] { "原始分辨率（不缩放）", "720p 预处理", "540p 预处理" };
        var gpuOptions = vm.FrameInterpolationGpuOptions.Count > 0 ? vm.FrameInterpolationGpuOptions.ToArray() : ["GPU 0（默认）"];

        return CardStack(
            Choice(
                FluentIcons.Common.Symbol.VideoClip,
                "帧插值模式",
                "选择关闭、mpv 内置重采样补帧，或原生 RIFE 神经网络补帧（DirectML，对下一轮应用/开关播放生效）",
                modes,
                Math.Clamp((int)vm.FrameInterpolationMode, 0, modes.Length - 1),
                i => vm.FrameInterpolationMode = (FrameInterpolationMode)Math.Clamp(i, 0, modes.Length - 1)),
            Choice(
                FluentIcons.Common.Symbol.TopSpeed,
                "补帧倍数",
                "源帧率 ≥ 60fps 时播放器会自动旁路补帧，低于 60fps 自动恢复",
                factorLabels,
                Math.Max(0, Array.IndexOf(factors, vm.FrameInterpolationFactor)),
                i =>
                {
                    if (i >= 0 && i < factors.Length)
                    {
                        vm.FrameInterpolationFactor = factors[i];
                    }
                }),
            Choice(
                FluentIcons.Common.Symbol.Video,
                "RIFE 模型档位",
                "默认 Lite FP16 兼顾速度与画质；Flow 为 5 通道混合管线实验模型",
                modelLabels,
                Math.Max(0, Array.IndexOf(models, vm.FrameInterpolationModel)),
                i =>
                {
                    if (i >= 0 && i < models.Length)
                    {
                        vm.FrameInterpolationModel = models[i];
                    }
                }),
            Choice(
                FluentIcons.Common.Symbol.Video,
                "推理预处理分辨率",
                "1080p 视频降到 720p/540p 可显著降低推理耗时",
                preScaleLabels,
                Math.Max(0, Array.IndexOf(preScales, vm.FrameInterpolationPreScale)),
                i =>
                {
                    if (i >= 0 && i < preScales.Length)
                    {
                        vm.FrameInterpolationPreScale = preScales[i];
                    }
                }),
            Choice(
                FluentIcons.Common.Symbol.Video,
                "推理 GPU 设备",
                "多显卡设备选择用于 RIFE 推理的 GPU",
                gpuOptions,
                Math.Clamp(vm.FrameInterpolationGpu, 0, gpuOptions.Length - 1),
                i => vm.FrameInterpolationGpu = Math.Clamp(i, 0, gpuOptions.Length - 1)),
            Card(
                FluentIcons.Common.Symbol.Document,
                "自定义 ONNX 模型路径",
                "留空则按上方模型档位自动选用随包模型；填写有效 .onnx 路径时优先加载",
                TextBox(vm.FrameInterpolationOnnxModel, t => vm.FrameInterpolationOnnxModel = t ?? string.Empty)
                    .MinWidth(280)
                    .AutomationName("自定义 ONNX 模型路径")));
    }

    public static Element DanmakuPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(
                FluentIcons.Common.Symbol.Chat,
                "默认显示弹幕",
                "打开视频时默认显示弹幕（可在播放器内临时切换）",
                vm.IsDanmakuEnabled,
                v => vm.IsDanmakuEnabled = v),
            Card(
                FluentIcons.Common.Symbol.Eye,
                "弹幕不透明度",
                $"当前：{vm.DanmakuOpacity:P0}",
                Slider(vm.DanmakuOpacity, 0.0, 1.0, v => vm.DanmakuOpacity = Math.Round(v, 2)).MinWidth(180).AutomationName("弹幕不透明度")),
            Card(
                FluentIcons.Common.Symbol.TextFontSize,
                "弹幕字号缩放",
                $"当前：{vm.DanmakuFontSize:0.0}×",
                Slider(vm.DanmakuFontSize, 0.5, 2.5, v => vm.DanmakuFontSize = Math.Round(v, 1)).MinWidth(180).AutomationName("弹幕字号缩放")),
            Card(
                FluentIcons.Common.Symbol.TopSpeed,
                "弹幕速度",
                $"当前：{vm.DanmakuSpeed:0.0}×",
                Slider(vm.DanmakuSpeed, 0.1, 2.0, v => vm.DanmakuSpeed = Math.Round(v, 1)).MinWidth(180).AutomationName("弹幕速度")),
            Card(
                FluentIcons.Common.Symbol.LayoutRowTwo,
                "弹幕显示区域",
                $"当前占画面高度：{vm.DanmakuArea:P0}",
                Slider(vm.DanmakuArea, 0.05, 1.0, v => vm.DanmakuArea = Math.Round(v, 2)).MinWidth(180).AutomationName("弹幕显示区域")),
            Card(
                FluentIcons.Common.Symbol.TextBold,
                "弹幕描边粗细",
                $"当前：{vm.DanmakuOutlineSize:0.0}",
                Slider(vm.DanmakuOutlineSize, 0.1, 10.0, v => vm.DanmakuOutlineSize = Math.Round(v, 1)).MinWidth(180).AutomationName("弹幕描边粗细")),
            Card(
                FluentIcons.Common.Symbol.TextFont,
                "弹幕字体",
                "选择弹幕渲染使用的系统已安装字体（点播与直播共用）",
                ComboBox(vm.UiFontFamilyOptions ?? [], vm.DanmakuFontFamilyIndex, vm.SetDanmakuFontByIndex).MinWidth(220).AutomationName("弹幕字体")),
            Card(
                FluentIcons.Common.Symbol.TextBold,
                "弹幕动态字重（wght）",
                vm.DanmakuVariationWeight <= 0 ? "当前：自动（跟随字体默认）" : $"当前：{vm.DanmakuVariationWeight:0}",
                Slider(vm.DanmakuVariationWeight, 0.0, 900.0, v => vm.DanmakuVariationWeight = v < 100 ? 0 : Math.Round(v)).MinWidth(180).AutomationName("弹幕动态字重"))
                .IsVisible(vm.DanmakuHasWeightAxis),
            Card(
                FluentIcons.Common.Symbol.TextFontSize,
                "弹幕动态字宽（wdth）",
                vm.DanmakuVariationWidth <= 0 ? "当前：自动（跟随字体默认）" : $"当前：{vm.DanmakuVariationWidth:0}",
                Slider(vm.DanmakuVariationWidth, 0.0, 200.0, v => vm.DanmakuVariationWidth = v < 50 ? 0 : Math.Round(v)).MinWidth(180).AutomationName("弹幕动态字宽"))
                .IsVisible(vm.DanmakuHasWidthAxis),
            Choice(
                FluentIcons.Common.Symbol.TextFont,
                "弹幕静态字重",
                "非可变字体时选用的静态字重档位",
                ["自动", "300 · Light", "400 · Regular", "500 · Medium", "600 · SemiBold", "700 · Bold", "800 · ExtraBold", "900 · Black"],
                Math.Max(0, Array.IndexOf([0, 300, 400, 500, 600, 700, 800, 900], vm.DanmakuStaticWeight)),
                i =>
                {
                    int[] weights = [0, 300, 400, 500, 600, 700, 800, 900];
                    if (i >= 0 && i < weights.Length)
                    {
                        vm.DanmakuStaticWeight = weights[i];
                    }
                })
                .IsVisible(vm.DanmakuHasStaticWeightVariants),
            Toggle(FluentIcons.Common.Symbol.ArrowRight, "显示滚动弹幕", "启用从右向左滚动的常规弹幕", vm.IsRollingDanmakuEnabled, v => vm.IsRollingDanmakuEnabled = v),
            Toggle(FluentIcons.Common.Symbol.AlignTop, "显示顶部弹幕", "启用固定在画面顶部的弹幕", vm.IsTopDanmakuEnabled, v => vm.IsTopDanmakuEnabled = v),
            Toggle(FluentIcons.Common.Symbol.AlignBottom, "显示底部弹幕", "启用固定在画面底部的弹幕", vm.IsBottomDanmakuEnabled, v => vm.IsBottomDanmakuEnabled = v),
            Toggle(FluentIcons.Common.Symbol.ArrowDown, "顶部固定过多转到底部", "顶部固定区排满时改放到底部中心", vm.DanmakuTopToBottom, v => vm.DanmakuTopToBottom = v),
            Toggle(FluentIcons.Common.Symbol.ArrowLeft, "顶部固定过多转为滚动", "顶部固定区排满时转为顶部滚动", vm.DanmakuTopToRolling, v => vm.DanmakuTopToRolling = v),
            Toggle(FluentIcons.Common.Symbol.Merge, "合并相似弹幕（pakku）", "合并时间窗内内容相同或相近的弹幕，保留最早一条", vm.DanmakuMergeSimilar, v => vm.DanmakuMergeSimilar = v),
            Card(
                FluentIcons.Common.Symbol.Options,
                "相似合并阈值",
                $"当前：{vm.DanmakuSimilarThreshold:0.00}（越高越严格）",
                Slider(vm.DanmakuSimilarThreshold, 0.3, 1.0, v => vm.DanmakuSimilarThreshold = Math.Round(v, 2)).MinWidth(180).AutomationName("相似合并阈值")),
            Toggle(FluentIcons.Common.Symbol.Tag, "合并角标（×N）", "合并后的弹幕显示动态递增的次数角标", vm.DanmakuMergeBadge, v => vm.DanmakuMergeBadge = v),
            Toggle(FluentIcons.Common.Symbol.TextGrammarCheckmark, "同类弹幕归并", "将 2333 / 666 / fff / hhh 等刷屏变体归并", vm.DanmakuSimilarSameType, v => vm.DanmakuSimilarSameType = v),
            Card(
                FluentIcons.Common.Symbol.Grid,
                "同屏弹幕密度上限",
                vm.DanmakuMaxVisibleDensity <= 0 ? "当前：不限（仅受轨道容量约束）" : $"当前：{vm.DanmakuMaxVisibleDensity:0} 条",
                Slider(vm.DanmakuMaxVisibleDensity, 0.0, 200.0, v => vm.DanmakuMaxVisibleDensity = Math.Round(v / 10.0) * 10.0).MinWidth(180).AutomationName("同屏弹幕密度上限")),
            Toggle(
                FluentIcons.Common.Symbol.Shield,
                "启用账号弹幕屏蔽规则",
                "使用从 B 站账号同步到本地的关键词与正则规则过滤点播弹幕",
                vm.DanmakuAccountFilterEnabled,
                v => vm.DanmakuAccountFilterEnabled = v),
            Toggle(
                FluentIcons.Common.Symbol.Person,
                "智能防挡弹幕（.webmask）",
                "存在官方人物轮廓蒙版数据时自动挖空人物区域，无蒙版视频自动降级为普通弹幕",
                vm.DanmakuSmartMaskEnabled,
                v => vm.DanmakuSmartMaskEnabled = v),
            Card(
                FluentIcons.Common.Symbol.ArrowSync,
                "同步账号屏蔽规则",
                vm.DanmakuAccountFilterStatusText ?? "尚未同步账号屏蔽规则",
                HStack(
                    8,
                    DevWinUIProgressButton.Create("btn-sync-danmaku-rules", "从账号同步", "同步中...", vm.SyncAccountDanmakuFiltersCommand),
                    Button("清空本地", () => vm.ClearAccountDanmakuFiltersCommand.Execute(null)))),
            Card(
                FluentIcons.Common.Symbol.Add,
                "添加本地屏蔽规则",
                "支持添加关键词、正则表达式或发送者用户哈希（仅保存在本地）",
                HStack(
                    6,
                    ComboBox(["关键词", "正则", "用户哈希"], vm.DanmakuFilterRuleTypeIndex, i => vm.DanmakuFilterRuleTypeIndex = i).MinWidth(92).AutomationName("屏蔽规则类型"),
                    TextBox(vm.NewDanmakuFilterText, t => vm.NewDanmakuFilterText = t ?? string.Empty).MinWidth(130).AutomationName("屏蔽规则内容"),
                    Button("添加", () => vm.AddDanmakuFilterRuleCommand.Execute(null)))),
            BuildDanmakuFilterRuleList(vm),
            Toggle(
                FluentIcons.Common.Symbol.PresenceBlocked,
                "屏蔽低等级用户（等级 < 3）",
                "统一隐藏等级低于 3 的评论（含置顶）与直播弹幕（互动栏 + 浮层）；等级未知的内容与不含发送者等级的点播弹幕不受影响",
                vm.BlockLowLevelUsers,
                v => vm.BlockLowLevelUsers = v),
            Toggle(
                FluentIcons.Common.Symbol.Ribbon,
                "直播屏蔽无粉丝牌弹幕",
                "在直播互动栏隐藏未佩戴粉丝牌的观众弹幕",
                vm.LiveDanmakuMedalFilter,
                v => vm.LiveDanmakuMedalFilter = v));

    private static Element BuildDanmakuFilterRuleList(SettingsPageViewModel vm)
    {
        var items = vm.DanmakuFilterRuleDisplayItems ?? [];
        if (items.Length == 0 || IsFilteredOut("已保存的屏蔽规则", string.Empty))
        {
            return VStack(0, TextBlock(string.Empty).IsVisible(false)).IsVisible(false);
        }

        RecordTitle("已保存的屏蔽规则");
        var rows = new Element[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var index = i;
            rows[i] = Grid(
                columns: [GridSize.Star(), GridSize.Auto],
                rows: [GridSize.Auto],
                TextBlock(items[i])
                    .FontSize(12)
                    .VAlign(VerticalAlignment.Center)
                    .TextWrapping(TextWrapping.Wrap)
                    .Grid(row: 0, column: 0),
                Button("删除", () => vm.RemoveDanmakuFilterRuleCommand.Execute(index))
                    .SubtleButton()
                    .Grid(row: 0, column: 1));
        }

        return Border(
                VStack(
                    6,
                    TextBlock($"已保存的屏蔽规则（{items.Length} 条）").FontSize(13).SemiBold(),
                    VStack(4, rows)))
            .Padding(16, 12, 16, 12)
            .CornerRadius(6)
            .Background(Brush("CardBackgroundFillColorDefaultBrush"));
    }

    public static Element SubtitlePage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(
                FluentIcons.Common.Symbol.Subtitles,
                "默认启用字幕",
                "播放带字幕的视频时自动加载并显示字幕",
                vm.IsSubtitleEnabled,
                v => vm.IsSubtitleEnabled = v),
            Toggle(
                FluentIcons.Common.Symbol.Filter,
                "过滤 AI 字幕",
                "自动隐藏平台生成的 AI 字幕轨，优先保留人工字幕",
                vm.FilterAISubtitle,
                v => vm.FilterAISubtitle = v),
            Card(
                FluentIcons.Common.Symbol.TextFontSize,
                "字幕字号",
                $"当前：{vm.SubtitleFontSize:0} px",
                NumberBox(vm.SubtitleFontSize, v => vm.SubtitleFontSize = Math.Round(v)).MinWidth(120).AutomationName("字幕字号")),
            Card(
                FluentIcons.Common.Symbol.TextFont,
                "字幕字体",
                "选择字幕渲染使用的系统已安装字体",
                ComboBox(vm.SubtitleFontFamilyOptions ?? ["跟随界面字体"], vm.SubtitleFontFamilyIndex, vm.SetSubtitleFontByIndex).MinWidth(220).AutomationName("字幕字体")));

    private static string CodecLabel(PreferCodecType codec) => codec switch
    {
        PreferCodecType.H265 => L(StringNames.H265),
        PreferCodecType.H264 => L(StringNames.H264),
        PreferCodecType.Av1 => L(StringNames.Av1),
        _ => string.Empty,
    };

    private static string DecodeLabel(PreferDecodeType decode) => decode switch
    {
        PreferDecodeType.Auto => L(StringNames.Automatic),
        PreferDecodeType.D3D11 => L(StringNames.D3D11Decode),
        PreferDecodeType.NVDEC => L(StringNames.NVDECDecode),
        PreferDecodeType.Vulkan => L(StringNames.VulkanDecode),
        PreferDecodeType.Custom => L(StringNames.Custom),
        PreferDecodeType.Software => L(StringNames.SoftwareDecode),
        PreferDecodeType.D3D12 => L(StringNames.D3D12Decode),
        _ => string.Empty,
    };

    private static string QualityLabel(PreferQualityType quality) => quality switch
    {
        PreferQualityType.HD => L(StringNames.HDFirst),
        PreferQualityType.High => L(StringNames.PreferHighQuality),
        PreferQualityType.UHD => L(StringNames.UHDFirst),
        _ => L(StringNames.Automatic),
    };

    private static string DisplayModeLabel(PlayerDisplayMode mode) => mode switch
    {
        PlayerDisplayMode.Default => L(StringNames.Default),
        PlayerDisplayMode.FullScreen => L(StringNames.FullScreenMode),
        PlayerDisplayMode.CompactOverlay => L(StringNames.CompactOverlayMode),
        _ => string.Empty,
    };

    // ---------- 截图 / 搜索 / 失效收藏 / AI / 缓存 / 下载 ----------

    public static Element ScreenshotPage(SettingsPageViewModel vm)
        => CardStack(
            Card(
                FluentIcons.Common.Symbol.FolderOpen,
                L(StringNames.ScreenshotFolder),
                vm.ScreenshotFolderPath ?? string.Empty,
                Button("选择文件夹", () => vm.PickScreenshotFolderCommand.Execute(null))),
            Choice(
                FluentIcons.Common.Symbol.Screenshot,
                L(StringNames.ScreenshotPostBehavior),
                L(StringNames.ScreenshotPostBehaviorDescription),
                [L(StringNames.Unset), L(StringNames.CopyImage), L(StringNames.OpenImage)],
                (int)vm.ScreenshotAction,
                i => vm.ScreenshotAction = (ScreenshotAction)i));

    public static Element SearchPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Search, L(StringNames.ShowSearchRecommend), L(StringNames.ShowSearchRecommendDescription), vm.ShowSearchRecommend, v => vm.ShowSearchRecommend = v));

    public static Element InvalidFavoriteRestorePage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Star, L(StringNames.RestoreInvalidFavoriteVideos), L(StringNames.RestoreInvalidFavoriteVideosDescription), vm.RestoreInvalidFavoriteVideos, v => vm.RestoreInvalidFavoriteVideos = v));

    public static Element AiResponsePage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Chat, L(StringNames.UseStreamResponse), L(StringNames.UseStreamResponseDescription), vm.IsAIStreamingResponse, v => vm.IsAIStreamingResponse = v));

    public static Element CachePage(SettingsPageViewModel vm)
        => CardStack(
            Card(
                FluentIcons.Common.Symbol.Image,
                L(StringNames.ImageCache),
                vm.TotalImageCacheSize,
                Button("清理缓存", () => vm.ClearCacheCommand.Execute(null))));

    public static Element DownloadPage(SettingsPageViewModel vm)
        => CardStack(
            Card(
                FluentIcons.Common.Symbol.Folder,
                L(StringNames.DefaultDownloadFolder),
                vm.DefaultDownloadPath ?? string.Empty,
                HStack(8,
                    Button("选择", () => vm.ChooseDownloadFolderCommand.Execute(null)),
                    Button("打开", () => vm.OpenDownloadFolderCommand.Execute(null)))),
            Toggle(FluentIcons.Common.Symbol.ArrowDownload, L(StringNames.DownloadWithDanmaku), string.Empty, vm.DownloadWithDanmaku, v => vm.DownloadWithDanmaku = v),
            Toggle(FluentIcons.Common.Symbol.Document, L(StringNames.SkipAISubtitle), string.Empty, vm.FilterAISubtitle, v => vm.FilterAISubtitle = v),
            Toggle(FluentIcons.Common.Symbol.OpenFolder, L(StringNames.OpenFolderWhenDownloaded), string.Empty, vm.OpenFolderAfterDownload, v => vm.OpenFolderAfterDownload = v),
            Toggle(FluentIcons.Common.Symbol.Link, L(StringNames.UseExternalBBDown), L(StringNames.UseExternalBBDownDescription), vm.UseExternalBBDown, v => vm.UseExternalBBDown = v),
            Toggle(FluentIcons.Common.Symbol.Copy, L(StringNames.CopyCommandWhenDownload), L(StringNames.CopyCommandWhenDownloadDescription), vm.OnlyCopyCommandWhenDownload, v => vm.OnlyCopyCommandWhenDownload = v)
                .IsVisible(vm.UseExternalBBDown),
            Toggle(FluentIcons.Common.Symbol.ContactCard, L(StringNames.GenCommandWithoutCredential), L(StringNames.GenCommandWithoutCredentialDescription), vm.WithoutCredentialWhenGenDownloadCommand, v => vm.WithoutCredentialWhenGenDownloadCommand = v)
                .IsVisible(vm.UseExternalBBDown));

    public static Element QualityUnlockPage(SettingsPageViewModel vm)
    {
        var prefs = vm.UnlockQualityPreferenceCollection;
        return CardStack(
            Section("画质解锁额度", "查询画质解锁来源的剩余额度", static () => Component<QualityUnlockQuotaCard>()),
            Toggle(FluentIcons.Common.Symbol.ArrowTrending, "启用画质解锁", "关闭后所有请求都直接走 B 站官方接口", vm.QualityUnlockEnabled, v => vm.QualityUnlockEnabled = v),
            Choice(
                FluentIcons.Common.Symbol.Hd,
                "画质偏好",
                "解锁时要哪一档：自动最高，或 1080P 60 帧（没有 60 帧时退 1080P 高码率）",
                prefs.Select(UnlockPrefLabel).ToArray(),
                Math.Max(0, prefs.IndexOf(vm.UnlockQualityPreference)),
                i =>
                {
                    if (i >= 0 && i < prefs.Count)
                    {
                        vm.UnlockQualityPreference = prefs[i];
                    }
                })
                .IsVisible(vm.QualityUnlockEnabled),
            Choice(
                FluentIcons.Common.Symbol.Hd,
                L(StringNames.PreferQuality),
                "仅在关闭画质解锁时生效；开着画质解锁时以「画质偏好」为准",
                vm.PreferQualityCollection.Select(QualityLabel).ToArray(),
                Math.Max(0, vm.PreferQualityCollection.IndexOf(vm.PreferQuality)),
                i =>
                {
                    if (i >= 0 && i < vm.PreferQualityCollection.Count)
                    {
                        vm.PreferQuality = vm.PreferQualityCollection[i];
                    }
                })
                .IsVisible(!vm.QualityUnlockEnabled),
            Choice(
                FluentIcons.Common.Symbol.Hd,
                "音质偏好",
                "解锁画质时一并请求高音质。片源不支持时使用可用音轨，下次取源生效。",
                Services.AudioTrackSelection.Options,
                vm.PlaybackAudioPreference,
                i =>
                {
                    if (i >= 0 && i < Services.AudioTrackSelection.Options.Length)
                    {
                        vm.PlaybackAudioPreference = i;
                    }
                }),
            Card(FluentIcons.Common.Symbol.Server, "解析服务器", "油猴脚本里的 box.home，可手改；每天会自动从上游同步一次", TextBox(vm.QualityUnlockServer, s => vm.QualityUnlockServer = s).MinWidth(240).AutomationName("解析服务器"))
                .IsVisible(vm.QualityUnlockEnabled),
            Card(FluentIcons.Common.Symbol.Globe, "上游主页", "上游主页，assets/home.txt 与用户脚本都从这里取", TextBox(vm.QualityUnlockHomePage, s => vm.QualityUnlockHomePage = s).MinWidth(240).AutomationName("上游主页"))
                .IsVisible(vm.QualityUnlockEnabled),
        Toggle(FluentIcons.Common.Symbol.Server, "启用 bilihelper 备用源", "默认关闭。开启前请先加入 Telegram 群组 https://t.me/alirdev 并绑定 B 站 UID；开启后仅在 MXD 无可用地址时请求 bilihelper.cv，且最多每秒 5 次", vm.QualityUnlockAllowBackupSource, v => vm.SetQualityUnlockAllowBackupSource(v))
            .IsVisible(vm.QualityUnlockEnabled),
            Card(
                FluentIcons.Common.Symbol.Chat,
                "绑定 bilihelper 的 B 站 UID",
                "bilihelper 备用源需要先进入 Telegram 群组，按群内机器人提示私聊发送「bz+你的 B 站 UID」完成绑定；未绑定可能导致备用源请求失败。",
                Button("打开 Telegram 群组", () => _ = OpenUriAsync("https://t.me/alirdev")))
                .IsVisible(vm.QualityUnlockEnabled),
            Card(
                FluentIcons.Common.Symbol.ArrowSync,
                "同步状态",
                vm.QualityUnlockStatusText,
                DevWinUIProgressButton.Create("btn-sync-quality-unlock", "同步", "同步中...", vm.SyncQualityUnlockCommand)),
            Card(
                FluentIcons.Common.Symbol.History,
                "解锁历史日志",
                string.IsNullOrWhiteSpace(vm.QualityUnlockHistorySummaryText)
                    ? "查看画质解锁记录（封面、标题、UP 主、BV 号、结果与失败原因），支持导出相关日志"
                    : vm.QualityUnlockHistorySummaryText,
                HStack(8,
                    Button("查看日志", () => vm.ShowQualityUnlockHistoryCommand.Execute(null)),
                    Button("导出日志", () => vm.ExportQualityUnlockLogsCommand.Execute(null)))));
    }

    private static string UnlockPrefLabel(UnlockQualityPreference preference)
        => preference == UnlockQualityPreference.FullHd60 ? "1080P 60 帧优先（无 60 帧时退高码率）" : "自动选择最高画质";

    public static Element NotificationPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Alert, L(StringNames.NotificationSetting), L(StringNames.NotificationSettingDescription), vm.IsNotificationEnabled, v => vm.IsNotificationEnabled = v),
            Toggle(FluentIcons.Common.Symbol.Alert, L(StringNames.VideoDynamicNotification), string.Empty, vm.IsVideoMomentNotificationEnabled, v => vm.IsVideoMomentNotificationEnabled = v)
                .IsVisible(vm.IsNotificationEnabled),
            Toggle(FluentIcons.Common.Symbol.Alert, L(StringNames.LiveStartNotification), string.Empty, vm.IsLiveStartNotificationEnabled, v => vm.IsLiveStartNotificationEnabled = v)
                .IsVisible(vm.IsNotificationEnabled),
            Toggle(FluentIcons.Common.Symbol.Alert, "订阅合集更新提醒", "订阅的合集里出现新视频时提醒", vm.IsSeasonUpdateNotificationEnabled, v => vm.IsSeasonUpdateNotificationEnabled = v)
                .IsVisible(vm.IsNotificationEnabled),
            Toggle(FluentIcons.Common.Symbol.Alert, L(StringNames.ReplyNotification), string.Empty, vm.IsReplyNotificationEnabled, v => vm.IsReplyNotificationEnabled = v)
                .IsVisible(vm.IsNotificationEnabled),
            Toggle(FluentIcons.Common.Symbol.Alert, "关闭应用后后台通知", "由 Windows 系统定时唤醒检查新视频动态，不常驻后台进程、空闲不占内存（默认关闭）", vm.IsBackgroundNotificationEnabled, v => vm.IsBackgroundNotificationEnabled = v),
            Choice(FluentIcons.Common.Symbol.Alert, "后台检查间隔", "系统会按省电与网络策略在设定间隔附近调度，并非精确到秒", ["每 30 分钟", "每 1 小时", "每 2 小时", "每 4 小时"], vm.BackgroundNotificationIntervalIndex, i => vm.BackgroundNotificationIntervalIndex = i),
            Toggle(FluentIcons.Common.Symbol.Alert, "省电模式时暂停后台检查", "配合 Windows 节能模式与系统后台高开销提示，在省电时自动跳过检查", vm.PauseBackgroundNotificationOnBatterySaver, v => vm.PauseBackgroundNotificationOnBatterySaver = v),
            Card(
                FluentIcons.Common.Symbol.Alert,
                "系统通知与后台权限",
                vm.NotificationSystemStatusText,
                HStack(
                    8,
                    Button("通知设置", () => vm.OpenSystemNotificationSettingsCommand.Execute(null)),
                    Button("后台权限", () => vm.OpenSystemBackgroundSettingsCommand.Execute(null)))));

    public static Element LoggerPage(SettingsPageViewModel vm)
    {
        var level = vm.LogLevel switch
        {
            MpvLogLevel.V => 3,
            MpvLogLevel.Info => 2,
            MpvLogLevel.Warn => 1,
            _ => 0,
        };
        var appLevel = vm.AppLogLevel switch
        {
            AppLogLevel.Verbose => 4,
            AppLogLevel.Debug => 3,
            AppLogLevel.Information => 2,
            AppLogLevel.Warning => 1,
            _ => 0,
        };
        var levelNames = new[] { L(StringNames.Error), L(StringNames.Warn), L(StringNames.Info), L(StringNames.Verb) };
        var appLevelNames = new[] { L(StringNames.Error), L(StringNames.Warn), L(StringNames.Info), L(StringNames.Debug), L(StringNames.Verb) };
        return CardStack(
            Card(
                FluentIcons.Common.Symbol.Document,
                L(StringNames.LoggerModule),
                L(StringNames.LoggerModuleDescription),
                Button(L(StringNames.OpenFolder), () => _ = OpenLoggerFolderAsync())),
            Choice(
                FluentIcons.Common.Symbol.Document,
                L(StringNames.LogLevel),
                L(StringNames.LogLevelDescription),
                levelNames,
                level,
                i => vm.LogLevel = i switch
                {
                    3 => MpvLogLevel.V,
                    2 => MpvLogLevel.Info,
                    1 => MpvLogLevel.Warn,
                    _ => MpvLogLevel.Error,
                }),
            Choice(
                FluentIcons.Common.Symbol.Document,
                L(StringNames.AppLogLevel),
                L(StringNames.AppLogLevelDescription),
                appLevelNames,
                appLevel,
                i => vm.AppLogLevel = i switch
                {
                    4 => AppLogLevel.Verbose,
                    3 => AppLogLevel.Debug,
                    2 => AppLogLevel.Information,
                    1 => AppLogLevel.Warning,
                    _ => AppLogLevel.Error,
                }));
    }

    private static async Task OpenLoggerFolderAsync()
    {
        try
        {
            var path = Path.Combine(Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalFolder.Path, "Logger");
            var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(path);
            await Windows.System.Launcher.LaunchFolderAsync(folder);
        }
        catch
        {
        }
    }

    public static Element AboutPage(SettingsPageViewModel vm)
    {
        var version = string.IsNullOrWhiteSpace(vm.PackageVersion) ? "未知" : vm.PackageVersion.Trim();
        var header = Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            HStack(
                    20,
                    Image("ms-appx:///Assets/Logo/Square150x150Logo.png")
                        .Size(88, 88)
                        .AccessibilityHidden(),
                    VStack(
                            4,
                            TextBlock("哔哩助理").FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveDisplayFamilyString()).FontSize(30).SemiBold(),
                            TextBlock("为 Windows 打造的哔哩哔哩客户端。").FontFamily(BiliCopilot.UI.Services.UiFontService.CurrentFamilyString).FontSize(14).Opacity(0.72),
                            TextBlock($"版本 {version}").FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()).FontSize(12).Opacity(0.72),
                            TextBlock("由 DSH / Codex / Antigravity 协力开发").FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()).FontSize(12).Opacity(0.72))
                        .VAlign(VerticalAlignment.Center))
                .Grid(row: 0, column: 0),
            Button(
                    TextBlock("开发者主页").FontSize(13).Foreground(new SolidColorBrush(Microsoft.UI.Colors.White)),
                    () => _ = OpenUriAsync("https://github.com/TravelLeobai"))
                .AutomationName("开发者主页")
                .Background(Brush("AccentFillColorDefaultBrush"))
                .CornerRadius(4)
                .Padding(14, 7, 14, 7)
                .Grid(row: 0, column: 1)
                .VAlign(VerticalAlignment.Top));

        var links = Grid(
            columns: [GridSize.Star(), GridSize.Star()],
            rows: [GridSize.Auto],
            BuildAboutLinkCard(
                    FluentIcons.Common.Symbol.Globe,
                    "项目主页",
                    "在 GitHub 上查看源码和发行版本。",
                    "https://github.com/TravelLeobai/Bili.Copilot")
                .Grid(row: 0, column: 0)
                .Margin(0, 0, 12, 0),
            BuildAboutLinkCard(
                    FluentIcons.Common.Symbol.Chat,
                    "反馈问题",
                    "报告问题或提出改进建议。",
                    "https://github.com/TravelLeobai/Bili.Copilot/issues/new")
                .Grid(row: 0, column: 1));

        var ackItems = new (string Name, string License, string? Url)[]
        {
            ("BiliLite（biliuwp-lite）", "未声明", "https://github.com/ywmoyue/biliuwp-lite"),
            ("BiliFluent", "GPL-3.0", "https://github.com/Better-Native-APPs/BiliFluent"),
            ("Richasy Bili.Copilot", "GPL-3.0", "https://github.com/Richasy/Bili.Copilot"),
            ("Richasy Bili.Uwp", "MIT", "https://github.com/Richasy/Bili.Uwp"),
            ("bili-kernel-rs", "GPL-3.0", "https://github.com/TravelLeobai/bili-kernel-rs"),
            ("Richasy bili-kernel", "GPL-3.0", "https://github.com/Richasy/bili-kernel"),
            ("Richasy.MpvKernel / WinUIKernel", "MIT", null),
            ("DevWinUI", "MIT", "https://github.com/ghost1372/DevWinUI"),
            ("Danmaku.Core / Legacy / Share", "MIT", null),
            ("Rodel.Mpv / Rodel.Danmaku", "MIT", null),
            ("H.NotifyIcon.WinUI", "MIT", "https://github.com/HavenDV/H.NotifyIcon"),
            ("ComputeSharp.D2D1", "MIT", "https://github.com/Sergio0694/ComputeSharp"),
            (".NET", "MIT", "https://github.com/dotnet/runtime"),
            ("Microsoft.UI.Reactor", "MIT", "https://github.com/microsoft/microsoft-ui-reactor"),
            ("Windows App SDK / WinUI", "MIT", "https://github.com/microsoft/WindowsAppSDK"),
            ("Microsoft.Graphics.Win2D", "MIT", "https://github.com/microsoft/Win2D"),
            ("Microsoft.Windows.CsWin32", "MIT", "https://github.com/microsoft/CsWin32"),
            ("CommunityToolkit.WinUI", "MIT", "https://github.com/CommunityToolkit/Windows"),
            ("mpv / libmpv", "GPL-2.0-or-later", "https://github.com/mpv-player/mpv"),
            ("FFmpeg / ffprobe", "LGPL-2.1-or-later", "https://ffmpeg.org/"),
            ("Fluent System Icons / FluentIcons", "MIT", "https://github.com/microsoft/fluentui-system-icons"),
            ("Serilog", "Apache-2.0", "https://github.com/serilog/serilog"),
            ("SQLitePCLRaw", "Apache-2.0", "https://github.com/ericsink/SQLitePCL.raw"),
            ("Markdig / HtmlAgilityPack", "BSD-2-Clause / MIT", "https://github.com/xoofx/markdig"),
            ("bilibili-ai-up-filter", "MIT", "https://github.com/Felix8686/bilibili-ai-up-filter"),
            ("BewlyCat", "自定义协议（仅参考功能思路）", "https://github.com/keleus/BewlyCat"),
        };

        const int ackColumns = 3;
        var ackRows = (ackItems.Length + ackColumns - 1) / ackColumns;
        var ackChildren = new Element[ackItems.Length];
        for (var i = 0; i < ackItems.Length; i++)
        {
            var r = i / ackColumns;
            var c = i % ackColumns;
            var entry = ackItems[i];
            ackChildren[i] = BuildAboutAckItem(entry.Name, entry.License, entry.Url)
                .Grid(row: r, column: c)
                .Margin(0, 0, c < ackColumns - 1 ? 10 : 0, r < ackRows - 1 ? 10 : 0);
        }

        var acknowledgements = Grid(
            columns: [GridSize.Star(), GridSize.Star(), GridSize.Star()],
            rows: [.. Enumerable.Repeat(GridSize.Auto, ackRows)],
            ackChildren);

        var footer = VStack(
            8,
            HStack(
                    12,
                    HyperlinkButton("许可证", onClick: () => _ = OpenUriAsync("https://github.com/TravelLeobai/Bili.Copilot/blob/master/LICENSE"))
                        .Set(btn => btn.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(BiliCopilot.UI.Services.UiFontService.CurrentFamilyString))),
            TextBlock("哔哩助理是独立的第三方客户端，与哔哩哔哩官方无隶属关系。").FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()).FontSize(12).Opacity(0.72));

        return VStack(
                24,
                header,
                links,
                VStack(
                        10,
                        TextBlock("开源致谢").FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveDisplayFamilyString()).FontSize(20).SemiBold(),
                        TextBlock("感谢为本应用提供支持的开源项目。").FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()).FontSize(12).Opacity(0.72),
                        acknowledgements),
                footer)
            .Padding(32, 28, 32, 24);
    }

    private static Element BuildAboutLinkCard(FluentIcons.Common.Symbol icon, string title, string description, string url)
        => Button(
                Grid(
                    columns: [GridSize.Auto, GridSize.Star(), GridSize.Auto],
                    rows: [GridSize.Auto],
                    new XamlHostElement(() => new FluentIcons.WinUI.SymbolIcon { Symbol = icon }, _ => { })
                        .Grid(row: 0, column: 0)
                        .VAlign(VerticalAlignment.Center)
                        .Margin(0, 0, 12, 0),
                    VStack(
                            2,
                            TextBlock(title).FontFamily(BiliCopilot.UI.Services.UiFontService.CurrentFamilyString).FontSize(14).SemiBold(),
                            TextBlock(description).FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()).FontSize(12).Opacity(0.72).TextWrapping(TextWrapping.Wrap))
                        .Grid(row: 0, column: 1)
                        .VAlign(VerticalAlignment.Center),
                    new XamlHostElement(() => new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Link }, _ => { })
                        .Grid(row: 0, column: 2)
                        .VAlign(VerticalAlignment.Center)),
                () => _ = OpenUriAsync(url))
            .AutomationName(title)
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Stretch)
            .HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .Background(Brush("CardBackgroundFillColorDefaultBrush"))
            .WithBorder(Brush("CardStrokeColorDefaultBrush"), 1)
            .CornerRadius(6)
            .Padding(16, 14, 16, 14);

    private static Element BuildAboutAckItem(string name, string license, string? url = null)
    {
        var bodyFont = BiliCopilot.UI.Services.UiFontService.CurrentFamilyString;
        var smallFont = BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString();
        var content = VStack(
            4,
            TextBlock(name)
                .FontFamily(bodyFont)
                .FontSize(13)
                .SemiBold()
                .TextTrimming(TextTrimming.CharacterEllipsis)
                .MaxLines(1),
            TextBlock(license)
                .FontFamily(smallFont)
                .FontSize(11)
                .Opacity(0.7)
                .TextTrimming(TextTrimming.CharacterEllipsis)
                .MaxLines(1));

        if (url is not null)
        {
            return Button(content, () => _ = OpenUriAsync(url))
                .AutomationName(name)
                .HAlign(HorizontalAlignment.Stretch)
                .VAlign(VerticalAlignment.Stretch)
                .HorizontalContentAlignment(HorizontalAlignment.Left)
                .VerticalContentAlignment(VerticalAlignment.Center)
                .Background(Brush("CardBackgroundFillColorDefaultBrush"))
                .WithBorder(Brush("CardStrokeColorDefaultBrush"), 1)
                .CornerRadius(6)
                .Padding(12, 10, 12, 10);
        }

        return Border(content)
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Stretch)
            .Background(Brush("CardBackgroundFillColorDefaultBrush"))
            .WithBorder(Brush("CardStrokeColorDefaultBrush"), 1)
            .CornerRadius(6)
            .Padding(12, 10, 12, 10);
    }

    private static async Task OpenUriAsync(string url)
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
        }
        catch
        {
        }
    }

    public static Element ProxyServerPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Globe, "启用播放代理", "把取播放地址的请求发到解析服务器，用于解锁港澳台等区域内容", vm.ProxyEnabled, v => vm.ProxyEnabled = v),
            Card(FluentIcons.Common.Symbol.Server, "首选代理服务器", "默认服务器不稳定，建议换成自己信任的解析服务器", TextBox(vm.ProxyServer, t => vm.ProxyServer = t ?? string.Empty).MinWidth(280).AutomationName("首选代理服务器")),
            Card(FluentIcons.Common.Symbol.Server, "自定义港澳代理服务器", "留空则使用首选代理服务器", TextBox(vm.ProxyServerHk, t => vm.ProxyServerHk = t ?? string.Empty).MinWidth(280).AutomationName("自定义港澳代理服务器")),
            Card(FluentIcons.Common.Symbol.Server, "自定义台湾代理服务器", "留空则使用首选代理服务器", TextBox(vm.ProxyServerTw, t => vm.ProxyServerTw = t ?? string.Empty).MinWidth(280).AutomationName("自定义台湾代理服务器")),
            Card(FluentIcons.Common.Symbol.Server, "自定义大陆代理服务器", "留空则使用首选代理服务器", TextBox(vm.ProxyServerCn, t => vm.ProxyServerCn = t ?? string.Empty).MinWidth(280).AutomationName("自定义大陆代理服务器")),
            Section("实验性 HTTP/3（QUIC）", "支持运行期切换、Alt-Svc h3 宣称识别与一键连通性探测", static () => Component<Http3ExperimentCard>()));

    public static Element CdnPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Globe, "替换 CDN 链接", "把播放地址的主机名换成更快的 CDN 节点", vm.ReplaceCdnEnabled, v => vm.ReplaceCdnEnabled = v),
            Choice(FluentIcons.Common.Symbol.Globe, "替换模式", "只想修复卡顿时选「仅替换 PCDN 视频」", ["不替换", "替换全部视频", "仅替换 PCDN 视频", "仅替换代理视频"], vm.CdnReplaceModeIndex, i => vm.CdnReplaceModeIndex = i),
            Choice(FluentIcons.Common.Symbol.Globe, "替换 CDN 服务器", "自动优选会分别测速视频轨和音频轨，也可手动指定节点。画质解锁地址优先。",
                [.. vm.CdnServerCollection], vm.CdnServerIndex, i =>
                {
                    if (i >= 0 && i < vm.CdnServerCollection.Count)
                    {
                        vm.CdnServerIndex = i;
                    }
                }),
            Toggle(FluentIcons.Common.Symbol.Globe, "过滤异常端口（防 PCDN）", "把非标准端口的地址判定为 PCDN 并替换掉", vm.CdnFilterPort, v => vm.CdnFilterPort = v),
            Toggle(FluentIcons.Common.Symbol.Globe, "改写 Akamai 节点", "把 Akamai 节点也纳入替换范围，国内一般建议关闭", vm.CdnRewriteAkamai, v => vm.CdnRewriteAkamai = v),
            Toggle(FluentIcons.Common.Symbol.Globe, "卡顿自动切节点", "持续缓冲时尝试备用节点，每个视频最多一次，解锁地址除外", vm.CdnStallSwitch, v => vm.CdnStallSwitch = v),
            Card(
                FluentIcons.Common.Symbol.Globe,
                "CDN 节点池",
                vm.CdnPoolStatusText ?? string.Empty,
                DevWinUIProgressButton.Create("btn-refresh-cdn-pool", "刷新节点池", "刷新中...", vm.RefreshCdnPoolCommand)),
            Card(
                FluentIcons.Common.Symbol.Globe,
                "CDN 节点延迟",
                string.IsNullOrEmpty(vm.CdnLatencyText) ? "测量 TCP 连接延迟，实际音视频测速结果见播放页状态中心" : vm.CdnLatencyText,
                DevWinUIProgressButton.Create("btn-test-cdn-latency", "测试服务器延迟", "测速中...", vm.TestCdnLatencyCommand)));

    public static Element PrefetchPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Globe, "媒体字节缓存代理", "在本机回环上开一个 Range 代理，播放器从本地字节缓存取数据", vm.PrefetchProxyEnabled, v => vm.PrefetchProxyEnabled = v),
            Toggle(FluentIcons.Common.Symbol.ArrowDownload, "启用主动预取", "默认关闭；打开后视频动态页会按可见顺序预取", vm.PrefetchEnabled, v => vm.PrefetchEnabled = v),
            Choice(FluentIcons.Common.Symbol.ArrowDownload, "预取目标秒数", "阶段一 3 秒 → 阶段二 10 秒 → 阶段三 30 秒", ["5 秒", "10 秒", "30 秒"], vm.PrefetchSecondsIndex, i => vm.PrefetchSecondsIndex = i),
            Card(FluentIcons.Common.Symbol.ArrowDownload, "预取并发上限", "同时最多几个上游区间请求在飞（默认 2）", NumberBox(vm.PrefetchMaxConcurrent, v => vm.PrefetchMaxConcurrent = (int)Math.Round(v)).MinWidth(120).AutomationName("预取并发上限")),
            Card(FluentIcons.Common.Symbol.ArrowDownload, "预取预算（MiB）", "预取账本预算，超了先淘汰最冷的卡片（默认 256 MiB）", NumberBox(vm.PrefetchBudgetMiB, v => vm.PrefetchBudgetMiB = (int)Math.Round(v)).MinWidth(120).AutomationName("预取预算")),
            Card(FluentIcons.Common.Symbol.ArrowDownload, "滚出后保留（秒）", "卡片滚出视口后还留多久再释放（默认 30 秒）", NumberBox(vm.PrefetchRetentionSeconds, v => vm.PrefetchRetentionSeconds = (int)Math.Round(v)).MinWidth(120).AutomationName("滚出后保留")),
            Toggle(FluentIcons.Common.Symbol.ArrowDownload, "计量网络下也预取", "移动网络 / 计费热点下不预取，避免偷跑流量", vm.PrefetchOnMeteredNetwork, v => vm.PrefetchOnMeteredNetwork = v),
            Toggle(FluentIcons.Common.Symbol.ArrowDownload, "播放中暂停预取", "正在播放时暂停其它卡片的后台预取，避免和播放抢带宽", vm.PrefetchPauseDuringPlayback, v => vm.PrefetchPauseDuringPlayback = v),
            Toggle(FluentIcons.Common.Symbol.ArrowDownload, "画质解锁时也预取", "画质解锁走第三方服务器，返回档位可能与本地解析不同", vm.PrefetchWhenQualityUnlocked, v => vm.PrefetchWhenQualityUnlocked = v),
            Card(FluentIcons.Common.Symbol.ArrowDownload, "预取统计", vm.PrefetchStatusText ?? string.Empty, Button("刷新统计", () => vm.RefreshPrefetchStatusCommand.Execute(null))));
    public static Element MpvCachePage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.ArrowDownload, "跟随 mpv 默认（自动）", "打开后不下发前向缓存与预读秒数，完全跟随 mpv 默认", vm.CacheAutoMode, v => vm.CacheAutoMode = v),
            Card(FluentIcons.Common.Symbol.ArrowDownload, "前向缓存大小（MB）", "--demuxer-max-bytes", NumberBox(vm.MaxCacheSize, v => vm.MaxCacheSize = v).MinWidth(120).AutomationName("前向缓存大小")),
            Card(FluentIcons.Common.Symbol.ArrowDownload, "后向缓存大小（MB）", "--demuxer-max-back-bytes（0 = 不限制）", NumberBox(vm.MaxBackCacheSize, v => vm.MaxBackCacheSize = v).MinWidth(120).AutomationName("后向缓存大小")),
            Card(FluentIcons.Common.Symbol.ArrowDownload, "预读秒数", "--demuxer-readahead-secs", NumberBox(vm.MaxCacheSeconds, v => vm.MaxCacheSeconds = v).MinWidth(120).AutomationName("预读秒数")),
            Card(FluentIcons.Common.Symbol.ArrowDownload, "缓存时长上限（秒，0 = 不限）", "--cache-secs（0 = 不限制，交给 mpv 默认）", NumberBox(vm.CacheSecsLimit, v => vm.CacheSecsLimit = v).MinWidth(120).AutomationName("缓存时长上限")),
            Toggle(FluentIcons.Common.Symbol.ArrowDownload, "前后向缓存互相借用", "--demuxer-donate-buffer", vm.DemuxerDonateBuffer, v => vm.DemuxerDonateBuffer = v),
            Toggle(FluentIcons.Common.Symbol.ArrowDownload, "缓存内快速跳转", "--demuxer-seekable-cache", vm.DemuxerSeekableCache, v => vm.DemuxerSeekableCache = v),
            Toggle(FluentIcons.Common.Symbol.ArrowDownload, "将缓存写入硬盘", "--cache-on-disk（直播始终不写磁盘缓存）", vm.CacheOnDisk, v => vm.CacheOnDisk = v),
            Card(FluentIcons.Common.Symbol.Folder, "缓存文件夹",
                (vm.HasCustomCacheDir ? vm.CacheDirDescription : "使用默认目录") + " · 开启磁盘缓存后，下次点播时生效",
                HStack(8,
                    Button("选择目录", () => vm.PickCacheFolderCommand.Execute(null)),
                    Button("恢复默认目录", () => vm.ClearCacheFolderCommand.Execute(null)).IsVisible(vm.HasCustomCacheDir))),
            Card(FluentIcons.Common.Symbol.ArrowSync, "恢复默认", "只重置这一组缓冲设置，不动其它播放器设置与 mpv.conf", Button("恢复默认", () => vm.ResetMpvCacheOptionsCommand.Execute(null))));
    public static Element SponsorBlockPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.History, "自动跳过", "自动跳过赞助、片头、片尾等片段（数据来自 SponsorBlock）", vm.IsSponsorBlockEnabled, v => vm.IsSponsorBlockEnabled = v),
            Card(FluentIcons.Common.Symbol.Server, "片段数据服务器",
                string.IsNullOrWhiteSpace(vm.SponsorServerFeedbackText)
                    ? "从上游节点清单抓取并选择服务器；未选择时自动按健康度与延迟故障切换"
                    : vm.SponsorServerFeedbackText,
                ComboBox(vm.SponsorServerOptions, vm.SponsorServerIndex, i => vm.SponsorServerIndex = i).MinWidth(210).AutomationName("片段数据服务器")),
            Toggle(FluentIcons.Common.Symbol.History, "允许只读回退官方 HTTP 镜像", "当全部官方 HTTPS 节点都不可用时，允许只读回退到官方明文镜像", vm.AllowHttpMirrorFallback, v => vm.AllowHttpMirrorFallback = v),
            Card(FluentIcons.Common.Symbol.History, "节点清单与测速", "从 BilibiliSponsorBlock/server_ 拉取节点清单并测速",
                HStack(8,
                    DevWinUIProgressButton.Create("btn-refresh-sponsor-list", "刷新清单", "刷新中...", vm.RefreshSponsorServerListCommand),
                    DevWinUIProgressButton.Create("btn-benchmark-sponsor", "测速", "测速中...", vm.BenchmarkSponsorServersCommand))),
            Toggle(FluentIcons.Common.Symbol.History, "手动模式", "开启后只提示不自动跳，由你点按钮决定", vm.SponsorManualMode, v => vm.SponsorManualMode = v),
            Card(FluentIcons.Common.Symbol.History, "最短片段时长（秒）", "短于这个秒数的片段会被忽略", NumberBox(vm.SponsorMinDuration, v => vm.SponsorMinDuration = v).MinWidth(120).AutomationName("最短片段时长")),
            Toggle(FluentIcons.Common.Symbol.History, "包含自我推广", "除赞助片段外，还识别 UP 主自我推广", vm.SponsorIncludeSelfPromo, v => vm.SponsorIncludeSelfPromo = v),
            Toggle(FluentIcons.Common.Symbol.History, "包含片头", "包含片头（Intro）片段", vm.SponsorIncludeIntro, v => vm.SponsorIncludeIntro = v),
            Toggle(FluentIcons.Common.Symbol.History, "包含片尾", "包含片尾（Outro）片段", vm.SponsorIncludeOutro, v => vm.SponsorIncludeOutro = v));

    public static Element DanmakuJumpPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Chat, "弹幕时间戳跳转", "识别弹幕里的跳转时间戳（如「跳伞 12:34」）", vm.DanmakuJumpEnabled, v => vm.DanmakuJumpEnabled = v),
            Toggle(FluentIcons.Common.Symbol.Chat, "弹幕时间戳自动跳过", "开启后遇到有效跳转弹幕时直接自动跳过去", vm.DanmakuJumpAutoSkip, v => vm.DanmakuJumpAutoSkip = v),
            Toggle(FluentIcons.Common.Symbol.Chat, "识别无前缀纯时间戳", "关闭后只识别带「跳伞 / 跳至 / 跳转 / 空降 / 跳到」前缀的", vm.DanmakuJumpAllowBareTimestamp, v => vm.DanmakuJumpAllowBareTimestamp = v),
            Card(FluentIcons.Common.Symbol.Chat, "最小跳转跨度（秒）", "目标时间必须比当前播放位置至少靠后这么多秒才触发（1~300）", NumberBox(vm.DanmakuJumpMinDeltaSeconds, v => vm.DanmakuJumpMinDeltaSeconds = (int)Math.Round(v)).MinWidth(120).AutomationName("最小跳转跨度")),
            Card(FluentIcons.Common.Symbol.Chat, "跳转提示停留时长（秒）", "手动提示模式下左下角「跳至 mm:ss」按钮的停留时长（3~30）", NumberBox(vm.DanmakuJumpPromptDurationSeconds, v => vm.DanmakuJumpPromptDurationSeconds = (int)Math.Round(v)).MinWidth(120).AutomationName("跳转提示停留时长")));

    public static Element AdCloudInterestPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Globe, "云端广告数据", "从社区云端数据库按 BV 号拉取已标注的广告片段", vm.AdCloudEnabled, v => vm.AdCloudEnabled = v),
            Card(FluentIcons.Common.Symbol.Globe, "云端接口地址", "支持 {bvid} 占位符；不写占位符时会自动拼 ?bvid=", TextBox(vm.AdCloudUrl, t => vm.AdCloudUrl = t ?? string.Empty).MinWidth(320).AutomationName("云端接口地址")));

    public static Element AiProviderPage(SettingsPageViewModel vm)
    {
        var statusText = string.IsNullOrWhiteSpace(vm.AiTestStatusText)
            ? string.IsNullOrWhiteSpace(vm.AdSkipStatusText)
                ? "暂无状态：填写接口与密钥后，点右上角刷新余额，或点下方「保存 / 测试 API / 测试模型」。"
                : vm.AdSkipStatusText
            : vm.AiTestStatusText;

        return CardStack(
            Section("AI 提供商余额", "查询 AI 接口余额和用量", static () => Component<AiBalanceCard>()),
            Card(FluentIcons.Common.Symbol.Globe, "AI 接口地址", "OpenAI 兼容接口地址（如 DeepSeek / OpenRouter / SiliconFlow / Moonshot / AiHubMix）", TextBox(vm.AiAdEndpoint, t => vm.AiAdEndpoint = t ?? string.Empty).MinWidth(320).AutomationName("AI 接口地址")),
            Card(FluentIcons.Common.Symbol.Key, "AI 密钥", "AI 接口密钥（供全部 AI 功能共用）", PasswordBox(vm.AiAdKey, t => vm.AiAdKey = t ?? string.Empty).MinWidth(280).AutomationName("AI 密钥")),
            Card(FluentIcons.Common.Symbol.Sparkle, "AI 模型",
                string.IsNullOrWhiteSpace(vm.AiModelDetectStatusText)
                    ? "模型 ID；可点「获取模型」从接口 /models 拉取可用列表"
                    : vm.AiModelDetectStatusText,
                VStack(6,
                    HStack(8,
                        TextBox(vm.AiAdModel, t => vm.AiAdModel = t ?? string.Empty).MinWidth(200).AutomationName("AI 模型"),
                        Button("获取模型", () => vm.DetectAiModelsCommand.Execute(null))),
                    ComboBox(vm.AiModelOptions.ToArray(), vm.AiModelPickedIndex, i => vm.AiModelPickedIndex = i)
                        .MinWidth(240)
                        .AutomationName("可用模型")
                        .IsVisible(vm.AiModelOptions.Count > 0))),
            Card(FluentIcons.Common.Symbol.Save, "保存与测试", "保存配置并验证接口、模型与余额查询",
                VStack(6,
                    HStack(8,
                        Button("保存", () => vm.SaveAiSettingsCommand.Execute(null)),
                        Button("刷新余额", () => vm.RefreshAiBalanceCommand.Execute(null)),
                        Button("测试 API", () => vm.TestAiApiCommand.Execute(null))),
                    HStack(8,
                        Button("测试模型", () => vm.TestAiModelCommand.Execute(null)),
                        Button("测试音频分析", () => vm.TestAudioAnalysisCommand.Execute(null))))),
            Toggle(FluentIcons.Common.Symbol.Save, "自动保存输入内容", "编辑 AI 接口、密钥或模型时自动保存", vm.AiAutoSave, v => vm.AiAutoSave = v),
            Card(FluentIcons.Common.Symbol.ShieldError, "已屏蔽内容记录",
                string.IsNullOrWhiteSpace(vm.AiBlockedLogSummaryText)
                    ? "查看被 AI 或过滤规则屏蔽的视频、文章、动态与评论，并提供网页访问链接"
                    : vm.AiBlockedLogSummaryText,
                Button("查看记录", () => vm.ShowAiBlockedItemsCommand.Execute(null))),
            Card(FluentIcons.Common.Symbol.History, "状态", statusText, TextBlock(string.Empty)));
    }

    public static Element AiAdPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.Sparkle, "AI 识别广告", "用 AI 识别视频字幕内容里的植入广告", vm.AiAdEnabled, v => vm.AiAdEnabled = v),
            Card(FluentIcons.Common.Symbol.Chat, "广告识别提示词", "识别广告用的系统提示词", TextBox(vm.AiAdPrompt, t => vm.AiAdPrompt = t ?? string.Empty).MinWidth(320).AutomationName("识别提示词")),
            Toggle(FluentIcons.Common.Symbol.Mic, "音频分析", "没有字幕时用音频转写识别口播广告", vm.AudioAdEnabled, v => vm.AudioAdEnabled = v),
            Card(FluentIcons.Common.Symbol.Key, "阿里云密钥", "DashScope API Key", PasswordBox(vm.DashScopeKey, t => vm.DashScopeKey = t ?? string.Empty).MinWidth(280).AutomationName("阿里云密钥")),
            Card(FluentIcons.Common.Symbol.Chat, "转写模型", "DashScope 转写模型名", TextBox(vm.DashScopeModel, t => vm.DashScopeModel = t ?? string.Empty).MinWidth(220).AutomationName("转写模型")),
            Toggle(FluentIcons.Common.Symbol.Heart, "分析观看兴趣", "在「已看过」、历史、稍后再看和默认推荐里按兴趣排序", vm.AiInterestEnabled, v => vm.AiInterestEnabled = v),
            Toggle(FluentIcons.Common.Symbol.Timer, "按实际观看时长调整 AI 兴趣", "统计打开视频的实际观看秒数并与总时长比较：达到高完成度阈值时把视频信息回传 AI 强化同类推荐；低于低完成度阈值时作为负反馈供 AI 过滤同类（仍受 AI 判定置信度阈值限制）；卡在两者之间时分析实际观看区间字幕（含 AI 字幕）判断点击与退出原因", vm.AiWatchFeedbackEnabled, v => vm.AiWatchFeedbackEnabled = v),
            Card(FluentIcons.Common.Symbol.Timer, "高完成度阈值", "实际观看 / 总时长达到该比例（0.50~1.00）时回传正面反馈，默认 0.80",
                NumberBox(vm.AiWatchFeedbackHighRatio, v => vm.AiWatchFeedbackHighRatio = v)
                    .Set(nb => { nb.Minimum = 0.5; nb.Maximum = 1.0; nb.SmallChange = 0.05; nb.LargeChange = 0.1; })
                    .MinWidth(120)
                    .AutomationName("观看完成度高阈值")),
            Card(FluentIcons.Common.Symbol.Timer, "低完成度阈值", "实际观看 / 总时长低于该比例（0.05~0.50）时回传负面反馈，默认 0.20",
                NumberBox(vm.AiWatchFeedbackLowRatio, v => vm.AiWatchFeedbackLowRatio = v)
                    .Set(nb => { nb.Minimum = 0.05; nb.Maximum = 0.5; nb.SmallChange = 0.05; nb.LargeChange = 0.1; })
                    .MinWidth(120)
                    .AutomationName("观看完成度低阈值")),
            Card(FluentIcons.Common.Symbol.Timer, "最少实际观看秒数", "实际观看不足该秒数时不参与完成度反馈，避免刚打开就退出被误判（0~300，默认 20）",
                NumberBox(vm.AiWatchFeedbackMinSeconds, v => vm.AiWatchFeedbackMinSeconds = (int)Math.Round(v))
                    .Set(nb => { nb.Minimum = 0; nb.Maximum = 300; nb.SmallChange = 5; nb.LargeChange = 20; })
                    .MinWidth(120)
                    .AutomationName("最少实际观看秒数")),
            Toggle(FluentIcons.Common.Symbol.Filter, "搜索结果页 AI 关键词过滤", "依据搜索关键词屏蔽匹配度低的视频；关键词相关度阈值已提高，无关/蹭词内容会更积极屏蔽，并记入 AI 功能日志（含屏蔽原因与置信度）", vm.AiSearchFilterEnabled, v => vm.AiSearchFilterEnabled = v),
            Toggle(FluentIcons.Common.Symbol.Sparkle, "搜索结果页 AI 关键词推荐", "按关键词匹配度（85%）和兴趣（15%）评分，用流光边框标记推荐。按播放量、时间或弹幕数排序时保留原顺序。", vm.AiSearchRecommendEnabled, v => vm.AiSearchRecommendEnabled = v),
            Toggle(FluentIcons.Common.Symbol.TextDescription, "AI 评分参考字幕", "向已配置的 AI 发送部分视频和近期反馈的字幕节选，优先使用投稿字幕，其次使用 B 站 AI 字幕。关闭后仍根据标题、标签和简介分析视频类型。", vm.AiScoringSubtitlesEnabled, v => vm.AiScoringSubtitlesEnabled = v),
            Card(FluentIcons.Common.Symbol.TextDescription, "兴趣分析正文长度上限", "写进提示词并按该上限硬裁（20~200 字）", NumberBox(vm.AiInterestMaxLength, v => vm.AiInterestMaxLength = (int)Math.Round(v)).MinWidth(120).AutomationName("分析正文长度上限")),
            Card(FluentIcons.Common.Symbol.ThumbLike, "兴趣反馈",
                vm.AiInterestFeedbackSummaryText,
                HStack(8,
                    Button("查看日志", () => vm.ShowAiInterestFeedbackLogCommand.Execute(null)),
                    Button("清空兴趣反馈", () => vm.ClearAiInterestFeedbackCommand.Execute(null)))),
            Card(FluentIcons.Common.Symbol.PersonNote, "AI 用户画像",
                vm.AiUserProfileSummaryText,
                Button("查看画像", () => vm.ShowAiUserProfileCommand.Execute(null))),
            Toggle(FluentIcons.Common.Symbol.Calendar, "每日自动生成 AI 用户画像", "每天到达设定时间后依据新的兴趣、反馈、UP 亲和度与中途退出分析信号生成一次画像；当天没有新信号时保留原画像", vm.AiDailyProfileEnabled, v => vm.AiDailyProfileEnabled = v),
            Card(FluentIcons.Common.Symbol.Clock, "每日画像生成时间", "24 小时制 HH:mm，例如 08:30 或 23:00；应用运行中到点自动生成，启动时补跑当天已过时间的任务",
                TextBox(vm.AiDailyProfileTime, t => vm.AiDailyProfileTime = t ?? string.Empty, placeholderText: "23:00")
                    .MinWidth(120)
                    .AutomationName("每日画像生成时间")),
            Toggle(FluentIcons.Common.Symbol.Alert, "画像生成后发送系统通知", "每日定时画像任务完成后发送一条系统通知（无新信号时提示画像保持不变）", vm.AiDailyProfileNotify, v => vm.AiDailyProfileNotify = v));

    public static Element AiCommentFilterPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.ChatDismiss, "启用低质量评论过滤", "允许使用本地正则与可选 AI 自动隐藏无意义、AI 水评与引流评论", vm.AiCommentFilterEnabled, v => vm.AiCommentFilterEnabled = v),
            Toggle(FluentIcons.Common.Symbol.Filter, "启用内置低质正则", "自动拦截纯 @他人、纯 B 站表情、纯符号及单字符刷屏（零 API 消耗）", vm.AiCommentFilterBuiltinRegex, v => vm.AiCommentFilterBuiltinRegex = v),
            Toggle(FluentIcons.Common.Symbol.Code, "启用自定义正则规则", "开启后逐行匹配下方正则表达式（单条 100ms 超时保护）", vm.AiCommentFilterRegexEnabled, v => vm.AiCommentFilterRegexEnabled = v),
            Card(FluentIcons.Common.Symbol.Code, "自定义正则规则", "每行一条，支持 /pattern/flags 或直接写正则，# 开头为注释",
                TextBox(vm.AiCommentFilterRegexRules, t => vm.AiCommentFilterRegexRules = t ?? string.Empty, placeholderText: "例如：/加微信|领福利/i")
                    .MinWidth(320)
                    .AcceptsReturn(true)
                    .TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                    .MinHeight(76)
                    .AutomationName("自定义评论过滤正则规则")),
            Toggle(FluentIcons.Common.Symbol.Sparkle, "启用 AI 语义判断", "对正则未命中的评论按批调用已配置的 AI 接口判断是否为低质/水评（需先在「接口与余额」填 Key）", vm.AiCommentFilterAiEnabled, v => vm.AiCommentFilterAiEnabled = v),
            Card(FluentIcons.Common.Symbol.Chat, "AI 评论过滤提示词", "可自定义要屏蔽的评论特征（如特定 bot、水评套话）",
                VStack(6,
                    TextBox(vm.AiCommentFilterPrompt, t => vm.AiCommentFilterPrompt = t ?? string.Empty)
                        .MinWidth(320)
                        .AcceptsReturn(true)
                        .TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                        .MinHeight(96)
                        .AutomationName("AI 评论过滤提示词"),
                    Button("恢复默认提示词", () => vm.ResetAiCommentFilterPromptCommand.Execute(null)))),
            Card(FluentIcons.Common.Symbol.Gauge, "AI 判定置信度阈值", "达到该置信度（0.50~0.99）才隐藏评论，默认 0.75",
                NumberBox(vm.AiCommentFilterThreshold, v => vm.AiCommentFilterThreshold = v)
                    .Set(nb =>
                    {
                        nb.Minimum = 0.5;
                        nb.Maximum = 0.99;
                        nb.SmallChange = 0.05;
                        nb.LargeChange = 0.1;
                    })
                    .MinWidth(120)
                    .AutomationName("评论过滤置信度阈值")),
            Card(FluentIcons.Common.Symbol.Delete, "判定缓存", string.IsNullOrWhiteSpace(vm.AiCommentFilterStatusText) ? "缓存评论判定结果以减少重复请求" : vm.AiCommentFilterStatusText,
                HStack(8,
                    Button("查看屏蔽记录", () => vm.ShowAiBlockedItemsCommand.Execute(null)),
                    Button("清空缓存", () => vm.ClearAiCommentFilterCacheCommand.Execute(null)))));

    public static Element AiVideoFilterPage(SettingsPageViewModel vm)
        => CardStack(
            Toggle(FluentIcons.Common.Symbol.VideoOff, "启用视频/动态/文章推荐过滤", "开启后在首页推荐、热门、搜索、动态流与文章分区执行本地黑白名单与缓存过滤", vm.AiVideoFilterEnabled, v => vm.AiVideoFilterEnabled = v),
            Toggle(FluentIcons.Common.Symbol.Sparkle, "自动 AI 监视（默认关闭）", "结合过滤描述、候选内容和近期手动反馈判断是否屏蔽。仅在证据充分且达到置信度阈值时屏蔽相似内容。", vm.AiVideoFilterAutoMonitor, v => vm.AiVideoFilterAutoMonitor = v),
            Toggle(FluentIcons.Common.Symbol.VideoClip, "同时过滤播放页相关推荐", "对播放器右侧「推荐」列表同步应用上述规则", vm.AiVideoFilterApplyToPlayerRecommend, v => vm.AiVideoFilterApplyToPlayerRecommend = v),
            Toggle(FluentIcons.Common.Symbol.Feed, "允许在「动态 - 综合」页 AI 屏蔽动态", "需开启推荐过滤。综合动态应用本地规则，开启 AI 自动监测后也会分析新动态。刷新后生效。", vm.AiVideoFilterApplyToComprehensiveMoment, v => vm.AiVideoFilterApplyToComprehensiveMoment = v),
            Card(FluentIcons.Common.Symbol.Chat, "过滤偏好描述", "用自然语言描述不想看到的视频类型（如：擦边、标题党、焦虑营销、AI 洗稿等）",
                TextBox(vm.AiVideoFilterDescription, t => vm.AiVideoFilterDescription = t ?? string.Empty, placeholderText: "例如：标题党、夸张震惊体、擦边低俗内容、无营养 AI 配音营销号")
                    .MinWidth(320)
                    .AcceptsReturn(true)
                    .TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                    .MinHeight(76)
                    .AutomationName("视频过滤偏好描述")),
            Card(FluentIcons.Common.Symbol.Filter, "标题黑名单", "每行一条，支持普通关键词或 /正则/flags（白名单优先于黑名单）",
                TextBox(vm.AiVideoFilterTitleBlacklist, t => vm.AiVideoFilterTitleBlacklist = t ?? string.Empty, placeholderText: "例如：震惊体\n/百万播放|全网都在/i")
                    .MinWidth(320)
                    .AcceptsReturn(true)
                    .TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                    .MinHeight(72)
                    .AutomationName("视频标题黑名单")),
            Card(FluentIcons.Common.Symbol.CheckmarkCircle, "标题白名单", "每行一条，命中则直接放行、跳过黑名单与 AI 判断",
                TextBox(vm.AiVideoFilterTitleWhitelist, t => vm.AiVideoFilterTitleWhitelist = t ?? string.Empty, placeholderText: "例如：教程\n/纪录片|公开课/i")
                    .MinWidth(320)
                    .AcceptsReturn(true)
                    .TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                    .MinHeight(64)
                    .AutomationName("视频标题白名单")),
            Card(FluentIcons.Common.Symbol.PersonDelete, "UP 主黑名单", "每行一个 UP 主昵称或 UID",
                TextBox(vm.AiVideoFilterUpBlacklist, t => vm.AiVideoFilterUpBlacklist = t ?? string.Empty)
                    .MinWidth(320)
                    .AcceptsReturn(true)
                    .TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                    .MinHeight(64)
                    .AutomationName("UP 主黑名单")),
            Card(FluentIcons.Common.Symbol.PersonAvailable, "UP 主白名单", "每行一个 UP 主昵称或 UID（直接放行）",
                TextBox(vm.AiVideoFilterUpWhitelist, t => vm.AiVideoFilterUpWhitelist = t ?? string.Empty)
                    .MinWidth(320)
                    .AcceptsReturn(true)
                    .TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                    .MinHeight(64)
                    .AutomationName("UP 主白名单")),
            Card(FluentIcons.Common.Symbol.Gauge, "AI 判定置信度阈值", "达到该置信度（0.50~0.99）才隐藏视频，默认 0.80",
                NumberBox(vm.AiVideoFilterConfidenceThreshold, v => vm.AiVideoFilterConfidenceThreshold = v)
                    .Set(nb =>
                    {
                        nb.Minimum = 0.5;
                        nb.Maximum = 0.99;
                        nb.SmallChange = 0.05;
                        nb.LargeChange = 0.1;
                    })
                    .MinWidth(120)
                    .AutomationName("视频推荐过滤置信度阈值")),
            Card(FluentIcons.Common.Symbol.Delete, "决策缓存（上限 600 条）", string.IsNullOrWhiteSpace(vm.AiVideoFilterStatusText) ? "缓存已判定视频，修改模型或描述后自动失效" : vm.AiVideoFilterStatusText,
                HStack(8,
                    Button("查看屏蔽记录", () => vm.ShowAiBlockedItemsCommand.Execute(null)),
                    Button("清空缓存", () => vm.ClearAiVideoFilterCacheCommand.Execute(null)))));
}



