// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using CommunityToolkit.Mvvm.ComponentModel;
using Richasy.BiliKernel.Models.Danmaku;
using Richasy.WinUIKernel.Share.Toolkits;
using System.Collections.ObjectModel;

namespace BiliCopilot.UI.ViewModels.Core;

public sealed partial class DanmakuRenderViewModel
{
    private double _position;
    private IList<DanmakuInformation>? _cachedDanmakus;

    [ObservableProperty]
    public partial bool IsShowDanmaku { get; set; }

    [ObservableProperty]
    public partial double DanmakuOpacity { get; set; }

    [ObservableProperty]
    public partial double DanmakuFontSize { get; set; }

    [ObservableProperty]
    public partial string DanmakuFontFamily { get; set; }

    [ObservableProperty]
    public partial double DanmakuArea { get; set; }

    [ObservableProperty]
    public partial double DanmakuSpeed { get; set; }

    [ObservableProperty]
    public partial bool IsDanmakuLimit { get; set; }

    [ObservableProperty]
    public partial bool IsDanmakuBold { get; set; }

    [ObservableProperty]
    public partial double OutlineSize { get; set; }

    [ObservableProperty]
    public partial bool IsPaused { get; set; }

    [ObservableProperty]
    public partial double ExtraSpeed { get; set; } = 1;

    [ObservableProperty]
    public partial bool IsRollingEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsTopEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsBottomEnabled { get; set; }

    [ObservableProperty]
    public partial bool DanmakuMergeSimilar { get; set; }

    [ObservableProperty]
    public partial double DanmakuSimilarThreshold { get; set; }

    [ObservableProperty]
    public partial bool DanmakuMergeBadge { get; set; }

    [ObservableProperty]
    public partial double DanmakuMaxVisibleDensity { get; set; }

    [ObservableProperty]
    public partial bool DanmakuSimilarSameType { get; set; }

    /// <summary>顶部固定弹幕顶部区放不下时转为底部中心固定弹幕（默认开启）.</summary>
    [ObservableProperty]
    public partial bool DanmakuTopToBottom { get; set; } = true;

    /// <summary>顶部固定弹幕顶部区放不下时转为顶部滚动弹幕（默认开启）.</summary>
    [ObservableProperty]
    public partial bool DanmakuTopToRolling { get; set; } = true;

    /// <summary>弹幕可变字重（wght 轴值，0=自动）.</summary>
    [ObservableProperty]
    public partial double DanmakuVariationWeight { get; set; }

    /// <summary>弹幕可变字宽（wdth 轴值，0=不使用）.</summary>
    [ObservableProperty]
    public partial double DanmakuVariationWidth { get; set; }

    /// <summary>当前弹幕字体是否带可变 wght 轴.</summary>
    [ObservableProperty]
    public partial bool DanmakuHasWeightAxis { get; set; }

    /// <summary>当前弹幕字体是否带可变 wdth 轴.</summary>
    [ObservableProperty]
    public partial bool DanmakuHasWidthAxis { get; set; }

    [ObservableProperty]
    public partial double DanmakuWeightAxisMin { get; set; }

    [ObservableProperty]
    public partial double DanmakuWeightAxisMax { get; set; }

    [ObservableProperty]
    public partial double DanmakuWidthAxisMin { get; set; }

    [ObservableProperty]
    public partial double DanmakuWidthAxisMax { get; set; }

    /// <summary>当前弹幕字体是静态字体且有多档字重（决定是否显示静态字重下拉）.</summary>
    [ObservableProperty]
    public partial bool DanmakuHasStaticWeightVariants { get; set; }

    /// <summary>静态字重下拉项文本（如 "400 · Regular"）.</summary>
    [ObservableProperty]
    public partial List<string> DanmakuStaticWeightOptions { get; set; } = [];

    /// <summary>静态字重下拉当前选中项下标.</summary>
    [ObservableProperty]
    public partial int DanmakuStaticWeightIndex { get; set; }

    /// <summary>弹幕静态字体选中的字重值（0=自动）.</summary>
    [ObservableProperty]
    public partial int DanmakuStaticWeight { get; set; }

    [ObservableProperty]
    public partial string? DanmakuPoolName { get; set; }

    [ObservableProperty]
    public partial string? DanmakuCountText { get; set; }

    /// <summary>已加载的原始弹幕总数.</summary>
    [ObservableProperty]
    public partial int DanmakuTotalCount { get; set; }

    /// <summary>发生重复合并的弹幕组数（每组至少 2 条）.</summary>
    [ObservableProperty]
    public partial int DanmakuMergedGroupCount { get; set; }

    /// <summary>被合并掉的重复弹幕条数（原始总数 - 合并后保留数）.</summary>
    [ObservableProperty]
    public partial int DanmakuMergedItemCount { get; set; }

    [ObservableProperty]
    public partial string? Title { get; set; }

    [ObservableProperty]
    public partial DanmakuRendererType Renderer { get; set; }

    public ObservableCollection<SystemFont> Fonts { get; } = [];

    /// <summary>
    /// 速度加成改变时触发的事件.
    /// </summary>
    public event EventHandler ExtraSpeedChanged;

    /// <summary>
    /// 当请求重绘弹幕时触发的事件.
    /// </summary>
    public event EventHandler RequestRedrawDanmaku;

    /// <summary>
    /// 当请求清除弹幕时触发的事件.
    /// </summary>
    public event EventHandler RequestClearDanmaku;

    /// <summary>
    /// 当进度更新时触发的事件.
    /// </summary>
    public event EventHandler<double> ProgressChanged;

    /// <summary>
    /// 暂停弹幕.
    /// </summary>
    public event EventHandler PauseDanmaku;

    /// <summary>
    /// 恢复弹幕.
    /// </summary>
    public event EventHandler ResumeDanmaku;

    /// <summary>
    /// 请求重置样式.
    /// </summary>
    public event EventHandler RequestResetStyle;

    /// <summary>
    /// 请求添加单条弹幕.
    /// </summary>
    public event EventHandler<string> RequestAddSingleDanmaku;
}
