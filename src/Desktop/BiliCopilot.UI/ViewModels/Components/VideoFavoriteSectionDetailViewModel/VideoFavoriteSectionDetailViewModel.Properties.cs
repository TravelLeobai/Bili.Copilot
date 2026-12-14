// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Favorites;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.User;
using System.Collections.ObjectModel;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 视频收藏分区详情视图模型.
/// </summary>
public sealed partial class VideoFavoriteSectionDetailViewModel
{
    private readonly IFavoriteService _service;
    private readonly ILogger<VideoFavoriteSectionDetailViewModel> _logger;
    private readonly InvalidFavoriteFolderRestoreScope _restoreScope = new();

    private int _pageNumber;
    private int _loadGeneration;
    private bool _preventLoadMore;

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial int TotalCount { get; set; }

    /// <summary>
    /// 分区稳定标识：收藏夹 Id，不用集合索引.
    /// </summary>
    public string SectionKey => $"video:{Data.Id}";

    /// <summary>
    /// 分区标题.
    /// </summary>
    public string SectionTitle => Data.Title;

    /// <summary>
    /// 是否为默认收藏夹（只有这一栏挂 AI 兴趣分析条）.
    /// </summary>
    public bool IsDefault { get; init; }

    /// <summary>
    /// 列表已完成更新.
    /// </summary>
    public event EventHandler ListUpdated;

    /// <summary>
    /// 条目列表.
    /// </summary>
    public ObservableCollection<VideoItemViewModel> Items { get; } = new();
}
