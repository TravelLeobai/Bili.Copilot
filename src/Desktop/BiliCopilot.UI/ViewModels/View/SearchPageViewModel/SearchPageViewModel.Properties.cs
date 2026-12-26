// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Search;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 搜索页面视图模型.
/// </summary>
public sealed partial class SearchPageViewModel
{
    private readonly ISearchService _service;
    private readonly ILogger<SearchPageViewModel> _logger;
    private CancellationTokenSource? _searchCts;

    [ObservableProperty]
    public partial string Keyword { get; set; }

    [ObservableProperty]
    public partial bool IsSearching { get; set; }

    /// <summary>
    /// 首屏搜索是否失败（网络/接口异常）。
    /// 失败后结果区渲染错误态并提供重试，而不是留一片空白.
    /// </summary>
    [ObservableProperty]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    public partial ISearchSectionDetailViewModel SelectedSection { get; set; }

    /// <summary>
    /// 详情分区列表.
    /// </summary>
    [ObservableProperty]
    public partial List<ISearchSectionDetailViewModel>? Sections { get; set; }

    /// <summary>
    /// 分区初始化完成.
    /// </summary>
    public event EventHandler SectionInitialized;
}
