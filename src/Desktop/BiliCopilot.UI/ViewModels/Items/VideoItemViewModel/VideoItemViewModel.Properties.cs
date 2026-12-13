// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BiliCopilot.UI.ViewModels.Items;

/// <summary>
/// 视频项视图模型.
/// </summary>
public sealed partial class VideoItemViewModel
{
    /// <summary>
    /// 样式.
    /// </summary>
    public VideoCardStyle Style { get; }

    /// <summary>
    /// 标题.
    /// </summary>
    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    /// <summary>
    /// 副标题.
    /// </summary>
    public string Subtitle { get; init; }

    /// <summary>
    /// 封面.
    /// </summary>
    [ObservableProperty]
    public partial Uri? Cover { get; set; }

    /// <summary>
    /// 作者.
    /// </summary>
    [ObservableProperty]
    public partial string? Author { get; set; }

    /// <summary>
    /// 视频时长.
    /// </summary>
    public string? Duration { get; init; }

    /// <summary>
    /// 发布时间.
    /// </summary>
    public string? PublishRelativeTime { get; init; }

    /// <summary>
    /// 作者头像.
    /// </summary>
    public Uri? Avatar { get; init; }

    /// <summary>
    /// 播放数.
    /// </summary>
    public double? PlayCount { get; init; }

    /// <summary>
    /// 弹幕数.
    /// </summary>
    public double? DanmakuCount { get; set; }

    /// <summary>
    /// 点赞数.
    /// </summary>
    public double? LikeCount { get; set; }

    /// <summary>
    /// 标签名称.
    /// </summary>
    public string? TagName { get; init; }

    /// <summary>
    /// 推荐理由.
    /// </summary>
    public string? RecommendReason { get; init; }

    /// <summary>
    /// 收集时间.
    /// </summary>
    public string? CollectTime { get; init; }

    /// <summary>
    /// 进度文本.
    /// </summary>
    public string? ProgressText { get; init; }

    /// <summary>
    /// 已看进度占比（0..1）。历史记录里没带进度、或者不知道总时长时是 0.
    /// </summary>
    public double ProgressRatio { get; init; }

    /// <summary>
    /// 是否显示已看进度条。只有在历史记录里确实有进度、且知道总时长时才为 true ——
    /// 没有记录就不显示，不拿 0 或满条冒充「看过」.
    /// </summary>
    public bool IsProgressVisible { get; init; }

    /// <summary>
    /// 用户信息是否有效.
    /// </summary>
    public bool IsUserValid { get; init; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>
    /// 是否为收藏夹中已失效的视频.
    /// </summary>
    [ObservableProperty]
    public partial bool IsInvalidFavorite { get; set; }

    /// <summary>
    /// 是否正在还原该失效视频的元数据.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRestoringInvalidFavorite { get; set; }

    /// <summary>
    /// 该失效视频是否已成功找回标题或封面.
    /// </summary>
    [ObservableProperty]
    public partial bool IsInvalidFavoriteRestored { get; set; }

    /// <summary>
    /// 是否展示已失效视觉样式（仅当失效且不在还原占位态时为 true）.
    /// </summary>
    public bool ShowInvalidFavoriteVisual => IsInvalidFavorite && !IsRestoringInvalidFavorite;

    /// <summary>
    /// 失效视频简介（用于悬浮提示补充展示）.
    /// </summary>
    [ObservableProperty]
    public partial string? InvalidFavoriteDescription { get; set; }

    /// <summary>
    /// 标题悬浮提示（普通卡片为标题，失效卡片附加 AV/BV 号与简介）.
    /// </summary>
    [ObservableProperty]
    public partial string TitleToolTip { get; set; } = string.Empty;

    /// <summary>
    /// 封面不透明度（普通或加载中卡片为 1.0，展示失效状态时为 0.60 配合阴影蒙版）.
    /// </summary>
    [ObservableProperty]
    public partial double CoverOpacity { get; set; } = 1.0;

    /// <summary>
    /// 标题不透明度（普通或加载中卡片为 1.0，展示失效状态时为 0.56）.
    /// </summary>
    [ObservableProperty]
    public partial double TitleOpacity { get; set; } = 1.0;

    /// <summary>
    /// 所在列表是否处于多选态（由宿主 VM 统一写入，行不持有真相）.
    /// 只有为 true 且宿主注入了回调时，「点行」才会变成「切换选中」.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelectionMode { get; set; }

    [ObservableProperty]
    private bool _isLastOpened;

    [ObservableProperty]
    private MomentVideoOpenedMarkStyle _openedMarkStyle;

    /// <summary>
    /// 是否显示强调色边框标记.
    /// </summary>
    public bool IsOpenedBorderVisible => IsLastOpened && OpenedMarkStyle == MomentVideoOpenedMarkStyle.AccentBorder;

    /// <summary>
    /// 是否显示上次打开角标.
    /// </summary>
    public bool IsOpenedBadgeVisible => IsLastOpened && OpenedMarkStyle == MomentVideoOpenedMarkStyle.Badge;

    /// <summary>
    /// 是否显示流动彩虹边框标记.
    /// </summary>
    public bool IsOpenedRainbowBorderVisible => IsLastOpened && OpenedMarkStyle == MomentVideoOpenedMarkStyle.RainbowBorder;

    /// <summary>
    /// 卡片不透明度.
    /// </summary>
    public double OpenedCardOpacity => IsLastOpened && OpenedMarkStyle == MomentVideoOpenedMarkStyle.Dimmed ? 0.65d : 1d;

    /// <summary>
    /// 是否为收藏夹中已失效的视频.
    /// </summary>
    [ObservableProperty]
    public partial bool IsInvalidFavorite { get; set; }

    /// <summary>
    /// 是否正在还原该失效视频的元数据.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRestoringInvalidFavorite { get; set; }

    /// <summary>
    /// 该失效视频是否已成功找回标题或封面.
    /// </summary>
    [ObservableProperty]
    public partial bool IsInvalidFavoriteRestored { get; set; }

    /// <summary>
    /// 是否展示已失效视觉样式（仅当失效且不在还原加载骨架态时为 true）.
    /// </summary>
    public bool ShowInvalidFavoriteVisual => IsInvalidFavorite && !IsRestoringInvalidFavorite;

    /// <summary>
    /// 失效视频简介（用于悬浮提示补充展示）.
    /// </summary>
    [ObservableProperty]
    public partial string? InvalidFavoriteDescription { get; set; }

    /// <summary>
    /// 标题悬浮提示（普通卡片为标题，失效卡片附加 AV/BV 号与简介）.
    /// </summary>
    [ObservableProperty]
    public partial string TitleToolTip { get; set; } = string.Empty;

    /// <summary>
    /// 封面不透明度（普通或加载中卡片为 1.0，展示失效状态时为 0.60 配合阴影蒙版）.
    /// </summary>
    [ObservableProperty]
    public partial double CoverOpacity { get; set; } = 1.0;

    /// <summary>
    /// 标题不透明度（普通或加载中卡片为 1.0，展示失效状态时为 0.56）.
    /// </summary>
    [ObservableProperty]
    public partial double TitleOpacity { get; set; } = 1.0;

    partial void OnIsLastOpenedChanged(bool value)
        => NotifyOpenedAppearanceChanged();

    partial void OnOpenedMarkStyleChanged(MomentVideoOpenedMarkStyle value)
        => NotifyOpenedAppearanceChanged();

    private void NotifyOpenedAppearanceChanged()
    {
        OnPropertyChanged(nameof(IsOpenedBorderVisible));
        OnPropertyChanged(nameof(IsOpenedBadgeVisible));
        OnPropertyChanged(nameof(IsOpenedRainbowBorderVisible));
        OnPropertyChanged(nameof(OpenedCardOpacity));
    }
}
