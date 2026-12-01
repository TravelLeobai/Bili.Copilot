// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Search;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 搜索视图模型.
/// </summary>
public sealed partial class SearchBoxViewModel : ViewModelBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SearchBoxViewModel"/> class.
    /// </summary>
    public SearchBoxViewModel(
        ISearchService searchService,
        ILogger<SearchBoxViewModel> logger)
    {
        _searchService = searchService;
        _logger = logger;
    }

    /// <summary>
    /// 设置附加搜索区域（用于在特殊页面进行局部搜索）.
    /// </summary>
    public void SetExtraRegion(string regionId, string regionName)
    {
        _extraRegionId = regionId;
        _extraRegionName = regionName;
    }

    [RelayCommand]
    private async Task ReloadSuggestionsAsync()
    {
        TryCancelSuggest();

        if (string.IsNullOrEmpty(Keyword.Trim()))
        {
            if (string.IsNullOrEmpty(_extraRegionId))
            {
                var isRecommendEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.ShowSearchRecommend, true);
                if (!isRecommendEnabled)
                {
                    _recommendItems.Clear();
                    Suggestion.Clear();
                    return;
                }

                if (_recommendItems.Count == 0)
                {
                    try
                    {
                        var recommends = await _searchService.GetSearchRecommendsAsync();
                        if (recommends is not null)
                        {
                            _recommendItems.AddRange(recommends);
                        }
                    }
                    catch (Exception ex)
                    {
                        // 推荐词拉不到就别把整个建议流程崩掉：集合留空，用户打字照样能出建议.
                        _logger.LogError(ex, "尝试加载搜索推荐词时出错.");
                    }
                }

                if (Suggestion.Count == _recommendItems.Count)
                {
                    return;
                }

                Suggestion.Clear();
                foreach (var item in _recommendItems)
                {
                    Suggestion.Add(new(new Richasy.BiliKernel.Models.Search.SearchSuggestItem(item.Text, item.Keyword)));
                }
            }
            else
            {
                Suggestion.Clear();
                Suggestion.Add(new("global", ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.WholePartitions)));
                Suggestion.Add(new(_extraRegionId, _extraRegionName));
            }
        }
        else
        {
            if (string.IsNullOrEmpty(_extraRegionId))
            {
                // 本次请求的令牌：await 回来之后要确认"我还是最新的那个请求"，
                // 否则连打几个字就会有几个响应回来按到达顺序回灌，建议列表先被旧的覆盖再被新的覆盖，
                // 看起来就是候选词乱跳.
                var cts = new CancellationTokenSource();
                _cancellationTokenSource = cts;
                var token = cts.Token;
                try
                {
                    Suggestion.Clear();
                    var suggests = await _searchService.GetSearchSuggestsAsync(Keyword, token);
                    if (IsSuggestRequestStale(cts, token))
                    {
                        return;
                    }

                    if (suggests is not null)
                    {
                        foreach (var item in suggests)
                        {
                            Suggestion.Add(new(item));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // 用户继续输入 / 页面离开时主动取消，属于正常路径，不当错误记.
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "尝试加载搜索建议时出错.");
                }
            }
            else
            {
                foreach (var item in Suggestion)
                {
                    item.SearchContent = Keyword;
                    item.Keyword = Keyword;
                }
            }
        }
    }

    [RelayCommand]
    private async Task LoadHotSearchAsync()
    {
        if (HotSearchItems.Count > 0)
        {
            return;
        }

        // 热搜浮层开了又关、关了又开时会连着进来两次：只认第一次，
        // 否则两个请求的响应都会 Add，列表里就出现重复条目（30 条变 60 条）.
        if (IsHotSearchLoading)
        {
            return;
        }

        IsHotSearchLoading = true;
        try
        {
            var hotSearches = await _searchService.GetTotalHotSearchAsync(30);
            if (hotSearches is not null)
            {
                foreach (var item in hotSearches)
                {
                    HotSearchItems.Add(item);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "尝试加载热搜榜单时出错.");
        }
        finally
        {
            IsHotSearchLoading = false;
        }
    }

    /// <summary>
    /// 判断某个建议请求是否已经被后来的请求取代：取代之后它的响应一律丢弃.
    /// </summary>
    private bool IsSuggestRequestStale(CancellationTokenSource cts, CancellationToken token)
        => token.IsCancellationRequested || !ReferenceEquals(_cancellationTokenSource, cts);

    [RelayCommand]
    private void TryCancelSuggest()
    {
        if (_cancellationTokenSource is not null)
        {
            _cancellationTokenSource.Cancel();
            _cancellationTokenSource.Dispose();
            _cancellationTokenSource = null;
        }
    }

    [RelayCommand]
    private void Search(SearchSuggestItemViewModel vm)
    {
        var keyword = vm.Keyword;
        if (string.IsNullOrEmpty(keyword))
        {
            return;
        }

        if (string.IsNullOrEmpty(vm.RegionId) || vm.RegionId == "global")
        {
            this.Get<NavigationViewModel>().Search(keyword);
        }
        else
        {
            this.Get<NavigationViewModel>().SearchInRegion(keyword);
        }
    }
}
