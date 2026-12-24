using BiliCopilot.UI.Controls.Danmaku;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.Input;
using Richasy.BiliKernel.Models.Danmaku;
using Richasy.WinUIKernel.Share.Toolkits;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Core;

public sealed partial class DanmakuRenderViewModel : ViewModelBase
{
    public DanmakuRenderViewModel()
    {
        Renderer = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuRenderer, DanmakuRendererType.Win2D);

        // 字体列表是异步加载的；ReloadFontsAsync 回填 DanmakuFontFamily 时会触发
        // RefreshVariationAxes。若此时 wght/wdth 还是初始 0，就会被改成字体默认值并写回设置，
        // 所以必须在加载字体前先把已保存的轴值读进来.
        LoadVariationSettings();
        ReloadFontsCommand.Execute(default);
    }

    public void Initialize(IList<DanmakuInformation> danmakus)
    {
        _cachedDanmakus = danmakus;
        UpdateDanmakuCounts(danmakus);
        ResetData();
        Redraw("items");
    }

    private void UpdateDanmakuCounts(IList<DanmakuInformation> danmakus)
    {
        DanmakuTotalCount = danmakus.Count;
        try
        {
            var items = BilibiliDanmakuParser.GetDanmakuList(danmakus, true);
            var groups = 0;
            var merged = 0;
            foreach (var item in items)
            {
                var count = BilibiliDanmakuParser.GetDuplicateCount(item);
                if (count > 1)
                {
                    groups++;
                    merged += (int)count - 1;
                }
            }

            DanmakuMergedGroupCount = groups;
            DanmakuMergedItemCount = merged;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "统计弹幕合并数量失败");
            DanmakuMergedGroupCount = 0;
            DanmakuMergedItemCount = 0;
        }
    }

    public IList<DanmakuInformation> GetCachedDanmakus()
        => _cachedDanmakus is null ? [] : _cachedDanmakus;

    /// <summary>
    /// 重置数据.
    /// </summary>
    public void ResetData()
    {
        ResetOptions();
    }

    /// <summary>
    /// 更新进度.
    /// </summary>
    public void UpdatePosition(double position)
    {
        _position = position;
        ProgressChanged?.Invoke(this, position);
    }

    /// <summary>
    /// 暂停.
    /// </summary>
    public void Pause()
    {
        IsPaused = true;
        PauseDanmaku?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 恢复.
    /// </summary>
    public void Resume()
    {
        IsPaused = false;
        ResumeDanmaku?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 重新绘制.
    /// </summary>
    public void Redraw()
        => Redraw("explicit");

    /// <summary>
    /// 带触发原因的重新绘制. 原因会写进重建耗时日志，必须来自真实调用路径.
    /// </summary>
    /// <param name="reason">触发原因：items / visibility / renderer / explicit.</param>
    public void Redraw(string reason)
    {
        LastRebuildReason = reason;
        RequestRedrawDanmaku?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Gets 最近一次重建的触发原因（由面板读走写进日志）.
    /// </summary>
    public string LastRebuildReason { get; private set; } = "unknown";

    /// <summary>
    /// Gets or sets 当前播放会话 id（由 PlayerViewModel 写入），用来把弹幕重建日志和播放停滞对上.
    /// </summary>
    public string? DiagnosticsSessionId { get; set; }

    /// <summary>
    /// 清除数据.
    /// </summary>
    public void ClearAll()
    {
        ClearDanmaku();
    }

    /// <summary>
    /// 清理弹幕.
    /// </summary>
    public void ClearDanmaku()
    {
        _cachedDanmakus = default;
        RequestClearDanmaku?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 重置样式.
    /// </summary>
    public void ResetStyle()
        => RequestResetStyle?.Invoke(this, EventArgs.Empty);

    public void AddDanmaku(string text)
        => RequestAddSingleDanmaku?.Invoke(this, text);

    private void ResetOptions()
    {
        IsShowDanmaku = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsShowDanmaku, true);

        // 验收开关：BILICOPILOT_HIDE_DANMAKU=1 时强制关闭弹幕，用于对比「画布暂停」的收益。
        // 本机合成点击切不了开关，只能靠环境变量；未设置时零行为差异。
        if (Environment.GetEnvironmentVariable("BILICOPILOT_HIDE_DANMAKU") == "1")
        {
            IsShowDanmaku = false;
        }

        // 读取顺序同构造函数：先轴值、再字体，避免赋值字体时 RefreshVariationAxes
        // 用初始 0 覆盖掉已保存的 wght/wdth.
        LoadVariationSettings();
        DanmakuOpacity = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuOpacity, 0.8);
        DanmakuFontSize = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuFontSize, 1.2d);
        DanmakuArea = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuArea, 1d);
        DanmakuSpeed = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuSpeed, 1.2d);
        DanmakuFontFamily = SettingsToolkit.ReadLocalSetting(
            Models.Constants.SettingNames.DanmakuFontFamily,
            BiliCopilot.UI.Services.UiFontService.LatinFamily);
        // 弹幕加粗开关已移除：字重统一由可变 wght 轴 / 静态字重下拉决定，旧保存值不再生效.
        IsDanmakuBold = false;
        OutlineSize = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuOutlineSize, 1d);
        IsRollingEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsRollingDanmakuEnabled, true);
        IsTopEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsTopDanmakuEnabled, true);
        IsBottomEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsBottomDanmakuEnabled, true);
        DanmakuMergeSimilar = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuMergeSimilar, false);
        DanmakuSimilarThreshold = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuSimilarThreshold, 0.85d);
        DanmakuMergeBadge = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuMergeBadge, true);
        DanmakuMaxVisibleDensity = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuMaxVisibleDensity, 0d);
        DanmakuSimilarSameType = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuSimilarSameType, true);
        DanmakuTopToBottom = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuTopToBottom, true);
        DanmakuTopToRolling = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuTopToRolling, true);
        RefreshVariationAxes();
        Serilog.Log.Information(
            "弹幕字重字宽：font={Font} wght={Weight}（{WMin}-{WMax}）wdth={Width}（{WdMin}-{WdMax}）static={StaticWeight}",
            DanmakuFontFamily,
            DanmakuVariationWeight,
            DanmakuWeightAxisMin,
            DanmakuWeightAxisMax,
            DanmakuVariationWidth,
            DanmakuWidthAxisMin,
            DanmakuWidthAxisMax,
            DanmakuStaticWeight);
        IsDanmakuLimit = true;
        ResetStyle();
    }

    [RelayCommand]
    private async Task ReloadFontsAsync()
    {
        if (Fonts.Count > 0)
        {
            return;
        }

        var fonts = await this.Get<IFontToolkit>().GetFontsAsync();
        foreach (var item in fonts)
        {
            Fonts.Add(item);
        }

        var defaultFont = BiliCopilot.UI.Services.UiFontService.LatinFamily;
        var localFont = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuFontFamily, defaultFont);
        if (!Fonts.Select(p => p.LocalName).Contains(localFont))
        {
            localFont = Fonts.Select(p => p.LocalName)
                .FirstOrDefault(name => name.Equals(defaultFont, StringComparison.OrdinalIgnoreCase))
                ?? Fonts.FirstOrDefault()?.LocalName
                ?? defaultFont;
        }

        // 这里可能早于 ResetOptions 执行；先载入保存的轴值，避免字体回填触发的
        // RefreshVariationAxes 用初始 0 覆盖设置.
        LoadVariationSettings();
        DanmakuFontFamily = localFont;
    }

    partial void OnIsShowDanmakuChanged(bool value)
    {
        if (value)
        {
            Redraw("visibility");
        }

        SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.IsShowDanmaku, value);
    }

    partial void OnDanmakuOpacityChanged(double value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuOpacity, value);

    partial void OnDanmakuFontSizeChanged(double value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuFontSize, value);

    partial void OnIsDanmakuBoldChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.IsDanmakuBold, value);

    partial void OnDanmakuAreaChanged(double value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuArea, value);

    partial void OnDanmakuSpeedChanged(double value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuSpeed, value);

    partial void OnDanmakuFontFamilyChanged(string value)
    {
        SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuFontFamily, value);
        RefreshVariationAxes();
    }

    partial void OnIsTopEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.IsTopDanmakuEnabled, value);

    partial void OnIsBottomEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.IsBottomDanmakuEnabled, value);

    partial void OnIsRollingEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.IsRollingDanmakuEnabled, value);

    partial void OnExtraSpeedChanged(double value)
        => ExtraSpeedChanged?.Invoke(this, EventArgs.Empty);

    partial void OnDanmakuMergeSimilarChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuMergeSimilar, value);

    partial void OnDanmakuSimilarThresholdChanged(double value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuSimilarThreshold, value);

    partial void OnDanmakuMergeBadgeChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuMergeBadge, value);

    partial void OnDanmakuMaxVisibleDensityChanged(double value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuMaxVisibleDensity, value);

    partial void OnDanmakuTopToBottomChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuTopToBottom, value);

    partial void OnDanmakuTopToRollingChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuTopToRolling, value);

    private int[] _staticWeights = [];

    private void LoadVariationSettings()
    {
        DanmakuVariationWeight = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuVariationWeight, 0d);
        DanmakuVariationWidth = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuVariationWidth, 0d);
        DanmakuStaticWeight = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuStaticWeight, 0);
    }

    private void RefreshVariationAxes()
    {
        var weightRange = BiliCopilot.UI.Toolkits.DirectWriteOpsz.GetWeightAxisRange(DanmakuFontFamily);
        DanmakuHasWeightAxis = weightRange.HasValue;
        DanmakuWeightAxisMin = weightRange?.Min ?? 100d;
        DanmakuWeightAxisMax = weightRange?.Max ?? 900d;
        if (weightRange.HasValue && (DanmakuVariationWeight <= 0d || DanmakuVariationWeight < weightRange.Value.Min || DanmakuVariationWeight > weightRange.Value.Max))
        {
            DanmakuVariationWeight = Math.Clamp(weightRange.Value.Default, weightRange.Value.Min, weightRange.Value.Max);
        }

        var widthRange = BiliCopilot.UI.Toolkits.DirectWriteOpsz.GetWidthAxisRange(DanmakuFontFamily);
        DanmakuHasWidthAxis = widthRange.HasValue;
        DanmakuWidthAxisMin = widthRange?.Min ?? 50d;
        DanmakuWidthAxisMax = widthRange?.Max ?? 200d;
        if (widthRange.HasValue && (DanmakuVariationWidth <= 0d || DanmakuVariationWidth < widthRange.Value.Min || DanmakuVariationWidth > widthRange.Value.Max))
        {
            DanmakuVariationWidth = Math.Clamp(widthRange.Value.Default, widthRange.Value.Min, widthRange.Value.Max);
        }
        else if (!widthRange.HasValue)
        {
            DanmakuVariationWidth = 0d;
        }

        // 静态字体（没有 wght 轴）且内含多档字重：允许用户在可选字重里挑一个.
        var weights = BiliCopilot.UI.Toolkits.DirectWriteOpsz.GetAvailableWeights(DanmakuFontFamily);
        _staticWeights = weights;
        DanmakuHasStaticWeightVariants = !weightRange.HasValue && weights.Length > 1;
        DanmakuStaticWeightOptions = [.. weights.Select(WeightLabel)];
        if (DanmakuHasStaticWeightVariants)
        {
            var index = Array.IndexOf(weights, DanmakuStaticWeight);
            if (index < 0)
            {
                index = Array.IndexOf(weights, 400);
            }

            if (index < 0)
            {
                index = 0;
            }

            DanmakuStaticWeightIndex = index;
            DanmakuStaticWeight = weights[index];
            SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuStaticWeight, DanmakuStaticWeight);
        }
        else
        {
            DanmakuStaticWeightIndex = -1;
            DanmakuStaticWeight = 0;
            SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuStaticWeight, 0);
        }
    }

    private static string WeightLabel(int weight)
    {
        var name = weight switch
        {
            100 => "Thin",
            200 => "ExtraLight",
            300 => "Light",
            350 => "SemiLight",
            400 => "Regular",
            500 => "Medium",
            600 => "SemiBold",
            700 => "Bold",
            800 => "ExtraBold",
            900 => "Black",
            _ => "Weight",
        };
        return $"{weight} · {name}";
    }

    partial void OnDanmakuVariationWeightChanged(double value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuVariationWeight, value);

    partial void OnDanmakuStaticWeightIndexChanged(int value)
    {
        if (value >= 0 && value < _staticWeights.Length)
        {
            DanmakuStaticWeight = _staticWeights[value];
            SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuStaticWeight, DanmakuStaticWeight);
        }
    }

    partial void OnDanmakuVariationWidthChanged(double value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuVariationWidth, value);

    partial void OnDanmakuSimilarSameTypeChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuSimilarSameType, value);

    partial void OnOutlineSizeChanged(double value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuOutlineSize, value);

    partial void OnRendererChanged(DanmakuRendererType value)
        => SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.DanmakuRenderer, value);
}
