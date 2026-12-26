// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Moment;
using Richasy.BiliKernel.Models.User;
using System.Collections.ObjectModel;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 用户动态详情视图模型.
/// </summary>
public sealed partial class UserMomentDetailViewModel
{
    private readonly IMomentDiscoveryService _service;
    private readonly ILogger<UserMomentDetailViewModel> _logger;
    private bool _isVideo;
    private bool _isSeason;
    private bool _preventLoadMore;
    private string? _offset;
    private int _hotPage;
    private UserVideoSortMode _videoSortMode = UserVideoSortMode.Time;
    private UserProfile _user;
    private Action<MomentItemViewModel> _showCommentAction;
    private CancellationTokenSource? _filterCts;
    private int _filterGeneration;

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<MomentItemViewModel> Items { get; set; } = new();

    /// <summary>
    /// 订阅合集分区（用户空间里展示该 UP 创建的合集时使用）.
    /// </summary>
    [ObservableProperty]
    public partial SubscribedSeasonSectionDetailViewModel? SeasonSection { get; set; }

    /// <summary>
    /// 列表已完成更新.
    /// </summary>
    public event EventHandler ListUpdated;
}
