// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Search;
using Richasy.BiliKernel.Models;
using System.Collections.ObjectModel;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 视频搜索分区详情视图模型.
/// </summary>
public sealed partial class VideoSearchSectionDetailViewModel
{
    private readonly ISearchService _service;
    private readonly ILogger<VideoSearchSectionDetailViewModel> _logger;
    private readonly Dictionary<string, int> _sourcePageById = new(StringComparer.OrdinalIgnoreCase);

    private bool _canRequest;
    private int? _currentPage;
    private string _keyword;
    private bool _isPreventLoadMore;

    // 刷新 / 切排序时如果已有请求在飞，记一笔，等它在 finally 里收尾后再拉一次.
    // 没有这个标志，刷新那次会被 IsLoading 早退挡掉，列表已经被 Clear 排队清空，就再没人去拉了.
    private bool _isReloadPending;

    // 当前这次加载的代次. Clear（刷新 / 切排序）时自增，
    // 在飞的旧响应回来发现代次变了就整段丢弃，不往刚清空的列表里塞旧排序的页、也不把页码写回旧值.
    private int _loadToken;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _interestCts;

    // 翻页会连续触发 AI 评估：不让新一页直接取消在飞的请求（否则每页都取消、永远拿不到推荐），
    // 而是在当前评估结束后再补跑一次覆盖最新 Items.
    private bool _interestRerankPending;

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial ComprehensiveSearchSortType Sort { get; set; }

    [ObservableProperty]
    public partial List<ComprehensiveSearchSortType> Sorts { get; set; }

    /// <summary>
    /// 列表已完成更新.
    /// </summary>
    public event EventHandler ListUpdated;

    /// <inheritdoc/>
    public SearchSectionType SectionType => SearchSectionType.Video;

    /// <summary>
    /// 条目列表.
    /// </summary>
    public ObservableCollection<VideoItemViewModel> Items { get; } = new();
}
