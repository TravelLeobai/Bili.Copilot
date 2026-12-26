// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Search;
using Richasy.BiliKernel.Bili.Authorization;
using BiliCopilot.UI.Services.Kernel;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 搜索视图模型.
/// </summary>
public sealed partial class SearchBoxViewModel : ViewModelBase
{
    private readonly IBiliCookiesResolver _cookiesResolver;
    /// <summary>
    /// Initializes a new instance of the <see cref="SearchBoxViewModel"/> class.
    /// </summary>
    public SearchBoxViewModel(
        ISearchService searchService,
        IBiliCookiesResolver cookiesResolver,
        ILogger<SearchBoxViewModel> logger)
    {
        _searchService = searchService;
        _cookiesResolver = cookiesResolver;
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
    private async Task ReloadSuggestionsAsync(object? owner)
    {
        // 新请求取代旧请求：这一步跟 owner 无关，最后一次输入永远赢。
        // 旧请求的响应会被 IsSuggestRequestStale 判定为过期并丢弃，不会按到达顺序回灌.
        CancelInFlightSuggest();

        if (string.IsNullOrEmpty(Keyword.Trim()))
        {
            if (string.IsNullOrEmpty(_extraRegionId))
            {
                var isRecommendEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.ShowSearchRecommend, false);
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
                // 本次请求的令牌 + 发起者：await 回来之后要确认"我还是最新的那个请求"，
                // 否则连打几个字就会有几个响应回来按到达顺序回灌，建议列表先被旧的覆盖再被新的覆盖，
                // 看起来就是候选词乱跳.
                // 记下 owner 是为了让"取消"能分清是谁发的：本视图模型是单例，首页搜索框和结果页顶栏
                // 共用一个实例，顶栏卸载时不许把首页那个框正在等的响应掐掉（而且掐掉后不会自动重发）.
                var cts = new CancellationTokenSource();
                _cancellationTokenSource = cts;
                _suggestRequestOwner = owner;
                var token = cts.Token;
                try
                {
                    Suggestion.Clear();
                    // 路由边界（2026-12-23 A/B）：联想词 C# p50 291.5ms / Rust 314.4ms，留在 C#；
            // Rust 只作失败兜底.
            Richasy.BiliKernel.Models.Search.SearchSuggestItem[] suggests;
            var legacyHandled = false;
            try
            {
                var legacySuggest = await _searchService.GetSearchSuggestsAsync(Keyword, token);
                if (legacySuggest is not null)
                {
                    suggests = [.. legacySuggest];
                    legacyHandled = true;
                    _logger.LogInformation("Kernel 路由：search_suggest → legacy（{Count} 条）", suggests.Length);
                }
                else
                {
                    suggests = [];
                    _logger.LogInformation("Kernel 路由：search_suggest → legacy 返回空，尝试 rust");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Kernel 路由：search_suggest → legacy 失败，回退 rust");
                suggests = [];
            }

            if (!legacyHandled)
            {
                var suggestCookie = _cookiesResolver?.GetCookieString() ?? string.Empty;
                var suggestKeyword = Keyword;
                var rustSuggest = await Task.Run(() =>
                {
                    var ok = RustKernelBridge.TryGetSearchSuggest(suggestCookie, suggestKeyword, out var items, out var err, token);
                    return (ok, items, err);
                }, token);
                if (rustSuggest.ok)
                {
                    suggests = [.. rustSuggest.items];
                    _logger.LogInformation("Kernel 路由：search_suggest → rust（{Count} 条）", suggests.Length);
                }
                else if (!string.Equals(rustSuggest.err, "cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("Kernel 路由：search_suggest → rust 兜底也失败（{Reason}）", rustSuggest.err);
                }
            }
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
                finally
                {
                    // 请求结束就把"在飞"标记收掉：否则后来者会拿着 owner 去取消一个早就完成的请求.
                    if (ReferenceEquals(_cancellationTokenSource, cts))
                    {
                        _cancellationTokenSource = null;
                        _suggestRequestOwner = null;
                    }

                    cts.Dispose();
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
            // 路由边界（2026-12-23 A/B）：热搜 C# p50 264.8ms / Rust 261.1ms，无显著优势；
            // 留在 C#，Rust 仅作失败兜底.
            var legacyHandled = false;
            try
            {
                var hotSearches = await _searchService.GetTotalHotSearchAsync(30);
                if (hotSearches is not null && hotSearches.Count > 0)
                {
                    foreach (var item in hotSearches)
                    {
                        HotSearchItems.Add(item);
                    }

                    legacyHandled = true;
                    _logger.LogInformation("Kernel 路由：hot_search → legacy（{Count} 条）", hotSearches.Count);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Kernel 路由：hot_search → legacy 失败，回退 rust");
            }

            if (!legacyHandled)
            {
                var cookie = _cookiesResolver?.GetCookieString() ?? string.Empty;
                var rustResult = await Task.Run(() =>
                {
                    var ok = RustKernelBridge.TryGetHotSearch(cookie, 30, out var rustItems, out var rustError);
                    return (ok, rustItems, rustError);
                });
                if (rustResult.ok && rustResult.rustItems.Count > 0)
                {
                    foreach (var item in rustResult.rustItems)
                    {
                        HotSearchItems.Add(item);
                    }

                    _logger.LogInformation("Kernel 路由：hot_search → rust（{Count} 条）", rustResult.rustItems.Count);
                }
                else
                {
                    _logger.LogWarning("Kernel 路由：hot_search → rust 兜底也失败（{Reason}）", rustResult.rustError);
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

    /// <summary>
    /// 取消还没回来的建议请求.
    /// <para>
    /// <paramref name="owner"/> 是发起者标记（搜索框控件传自己的实例）。
    /// 本视图模型是单例，首页搜索框和结果页顶栏搜索框共用同一份状态：
    /// 只有"当前在飞的这个请求确实是 <paramref name="owner"/> 发起的"才取消，
    /// 别人发的请求由它自己收尾 —— 在这里取消等于把对方的响应掐掉，而对方不会自动重发.
    /// </para>
    /// </summary>
    /// <param name="owner">发起者标记；传 null 表示无条件取消（内部兜底用法）.</param>
    [RelayCommand]
    private void TryCancelSuggest(object? owner)
    {
        if (owner is not null && !IsSuggestRequestOwnedBy(owner))
        {
            return;
        }

        CancelInFlightSuggest();
    }

    /// <summary>
    /// 当前在飞的建议请求是不是 <paramref name="owner"/> 发起的.
    /// </summary>
    /// <param name="owner">发起者标记.</param>
    /// <returns>确实是它发起的（且请求还没结束）时为 true.</returns>
    private bool IsSuggestRequestOwnedBy(object owner)
        => _cancellationTokenSource is not null && ReferenceEquals(_suggestRequestOwner, owner);

    /// <summary>
    /// 无条件掐掉在飞的建议请求. 只给"新请求取代旧请求"和 owner 校验通过之后的取消用.
    /// </summary>
    private void CancelInFlightSuggest()
    {
        var cts = _cancellationTokenSource;
        if (cts is null)
        {
            return;
        }

        // 先把字段清掉再 cancel：cancel 会同步跑进 await 之后的分支，
        // 那一刻它读到的 _cancellationTokenSource 必须已经不是自己了.
        _cancellationTokenSource = null;
        _suggestRequestOwner = null;
        cts.Cancel();
        cts.Dispose();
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
