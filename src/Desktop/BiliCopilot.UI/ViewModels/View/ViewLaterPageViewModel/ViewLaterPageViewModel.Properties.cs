// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.User;
using System.Collections.ObjectModel;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 稍后再看视图模型.
/// </summary>
public sealed partial class ViewLaterPageViewModel
{
    private readonly IViewLaterService _service;
    private readonly ILogger<ViewLaterPageViewModel> _logger;

    private int _pageNumber;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial int TotalCount { get; set; }

    /// <summary>
    /// 是否处于多选态.
    /// <para>
    /// 选择态的**唯一来源**在这里：行只读 <see cref="VideoItemViewModel.IsSelectionMode"/> 来决定
    /// 「点了是选中还是播放」，自身不持有真相；页面退出多选时统一把行复位.
    /// </para>
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelectionMode { get; set; }

    /// <summary>已选中的条数（与 <see cref="SelectedItems"/> 同步维护，供按钮可用性绑定）.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanBatchOperate))]
    public partial int SelectedCount { get; set; }

    /// <summary>批量操作（播放选中 / 移除选中）是否可用：0 选时禁用.</summary>
    public bool CanBatchOperate => SelectedCount > 0;

    /// <summary>
    /// 已经选中的视频（按选中顺序，不代表列表顺序）.
    /// </summary>
    public HashSet<VideoItemViewModel> SelectedItems { get; } = [];

    /// <summary>
    /// 视频列表已完成更新.
    /// </summary>
    public event EventHandler ListUpdated;

    /// <summary>
    /// 视频列表.
    /// </summary>
    public ObservableCollection<VideoItemViewModel> Videos { get; } = new();
}
