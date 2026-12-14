// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Search;
using Richasy.BiliKernel.Models.Search;
using System.Collections.ObjectModel;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 文章搜索分区详情视图模型.
/// </summary>
public sealed partial class ArticleSearchSectionDetailViewModel
{
    private readonly ISearchService _service;
    private readonly ILogger<ArticleSearchSectionDetailViewModel> _logger;

    private bool _canRequest;
    private string _offset;
    private string _keyword;
    private SearchPartition _partition;

    // 刷新 / 重新初始化时如果已有请求在飞，记一笔，等它在 finally 里收尾后再拉一次.
    // 没有这个标志，刷新那次会被 IsLoading 早退挡掉，列表已经被 Clear 排队清空，就再没人去拉了.
    private bool _isReloadPending;

    // 当前这次加载的代次. Clear（刷新 / 换关键词）时自增，
    // 在飞的旧响应回来发现代次变了就整段丢弃，不往刚清空的列表里塞旧页、也不把游标写回旧值.
    private int _loadToken;

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// 列表已完成更新.
    /// </summary>
    public event EventHandler ListUpdated;

    /// <inheritdoc/>
    public SearchSectionType SectionType => SearchSectionType.Article;

    /// <summary>
    /// 条目列表.
    /// </summary>
    public ObservableCollection<ArticleItemViewModel> Items { get; } = new();
}
