// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Media;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Moment;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models.Moment;
using Richasy.BiliKernel.Models.User;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 用户动态详情视图模型.
/// </summary>
public sealed partial class UserMomentDetailViewModel : ViewModelBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UserMomentDetailViewModel"/> class.
    /// </summary>
    public UserMomentDetailViewModel(
        IMomentDiscoveryService service,
        ILogger<UserMomentDetailViewModel> logger)
    {
        _service = service;
        _logger = logger;
    }

    /// <summary>
    /// 设置是否为视频动态.
    /// </summary>
    public void SetIsVideo(bool isVideo)
    {
        _isVideo = isVideo;
        _isSeason = false;
        Title = isVideo ? ResourceToolkit.GetLocalizedString(StringNames.Video) : ResourceToolkit.GetLocalizedString(StringNames.Comprehensive);
    }

    /// <summary>
    /// 设置为该 UP 主创建的订阅合集分区.
    /// </summary>
    public void SetIsSeason()
    {
        _isVideo = false;
        _isSeason = true;
        Title = "订阅合集";
    }

    /// <summary>
    /// 设置显示评论的动作.
    /// </summary>
    public void SetShowCommentAction(Action<MomentItemViewModel> action)
        => _showCommentAction = action;

    /// <summary>
    /// 是否为视频动态模块.
    /// </summary>
    /// <returns>结果.</returns>
    public bool IsVideo()
        => _isVideo;

    /// <summary>
    /// 是否为 UP 主创建的合集分区.
    /// </summary>
    /// <returns>结果.</returns>
    public bool IsSeason()
        => _isSeason;

    /// <summary>
    /// 视频页当前排序方式；默认按时间（原动态 feed 逻辑）.
    /// </summary>
    public UserVideoSortMode VideoSortMode => _videoSortMode;

    /// <summary>
    /// 切换视频排序方式并重新加载列表.
    /// </summary>
    /// <param name="mode">排序方式.</param>
    /// <returns>任务.</returns>
    public async Task ChangeVideoSortAsync(UserVideoSortMode mode)
    {
        if (!_isVideo || _videoSortMode == mode)
        {
            return;
        }

        _videoSortMode = mode;
        Clear();
        await LoadItemsAsync();
    }

    [RelayCommand]
    private void Reset(UserProfile profile)
    {
        Clear();
        _videoSortMode = UserVideoSortMode.Time;
        _user = profile;
        if (_isSeason)
        {
            var favoriteService = this.Get<IFavoriteService>();
            var subscriptionService = this.Get<SeasonSubscriptionService>();
            SeasonSection = new SubscribedSeasonSectionDetailViewModel(
                [],
                favoriteService,
                () => subscriptionService.GetUserSeasonsAsync(_user.Id));
        }
    }

    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (_isSeason)
        {
            SeasonSection?.TryFirstLoadCommand.Execute(default);
            return;
        }

        if (Items.Count > 0 || _preventLoadMore)
        {
            return;
        }

        await LoadItemsAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_isSeason)
        {
            SeasonSection?.RefreshCommand.Execute(default);
            return;
        }

        Clear();
        await LoadItemsAsync();
    }

    [RelayCommand]
    private void Clear()
    {
        CancelPendingFilters();
        _offset = default;
        _hotPage = 0;
        IsEmpty = false;
        _preventLoadMore = false;
        Items = new System.Collections.ObjectModel.ObservableCollection<MomentItemViewModel>();
    }

    [RelayCommand]
    private async Task LoadItemsAsync()
    {
        if (IsEmpty || IsLoading || _preventLoadMore)
        {
            return;
        }

        try
        {
            IsLoading = true;
            IReadOnlyList<MomentInformation>? moments;
            if (_isVideo && _videoSortMode == UserVideoSortMode.Hot)
            {
                var cookie = this.Get<Richasy.BiliKernel.Bili.Authorization.IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
                var (hotMoments, nextPage, hasMore) = await UserSpaceVideoSortService.GetHotAsync(_user.Id, _hotPage, cookie, _logger);
                _hotPage = nextPage;
                _preventLoadMore = !hasMore;
                moments = hotMoments;
            }
            else
            {
                var (rawMoments, offset, hasMore) = _isVideo
                    ? await _service.GetUserVideoMomentsAsync(_user, _offset)
                    : await _service.GetUserComprehensiveMomentsAsync(_user, _offset);
                _offset = offset;
                _preventLoadMore = !hasMore || string.IsNullOrEmpty(offset);
                moments = rawMoments;
            }

            if (moments is not null)
            {
                var added = new List<MomentInformation>();
                var filterLocal = Services.AiVideoFilterService.IsEnabled;
                foreach (var moment in moments)
                {
                    if (filterLocal && Services.AiVideoFilterService.ShouldHideMomentLocal(moment, out _))
                    {
                        continue;
                    }

                    Items.Add(new MomentItemViewModel(moment, _isVideo ? MomentCardStyle.Video : MomentCardStyle.Comprehensive, _showCommentAction));
                    added.Add(moment);
                }

                ListUpdated?.Invoke(this, EventArgs.Empty);

                if (added.Count > 0 && filterLocal && Services.AiVideoFilterService.IsAutoMonitorEnabled)
                {
                    var ct = GetOrCreateFilterToken(out var generation);
                    _ = FilterAddedMomentsAsync(added, generation, ct);
                }
            }
        }
        catch (Exception ex)
        {
            _preventLoadMore = true;
            _logger.LogError(ex, "加载动态列表失败.");
        }
        finally
        {
            IsEmpty = Items.Count == 0;
            IsLoading = false;
        }
    }

    /// <summary>
    /// 取消尚未完成的 AI 用户动态过滤任务，并使旧结果失效.
    /// </summary>
    public void CancelPendingFilters()
    {
        Interlocked.Increment(ref _filterGeneration);
        var cts = Interlocked.Exchange(ref _filterCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    private CancellationToken GetOrCreateFilterToken(out int generation)
    {
        generation = Volatile.Read(ref _filterGeneration);
        _filterCts ??= new CancellationTokenSource();
        return _filterCts.Token;
    }

    private async Task FilterAddedMomentsAsync(List<MomentInformation> batch, int generation, CancellationToken cancellationToken)
    {
        try
        {
            var kept = await Services.AiVideoFilterService.FilterMomentsAsync(batch, _logger, cancellationToken);
            if (cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _filterGeneration))
            {
                return;
            }

            var keptIds = new HashSet<string>(
                kept.Select(static m => m.Id).Where(static id => !string.IsNullOrEmpty(id))!,
                StringComparer.OrdinalIgnoreCase);
            var removedIds = new HashSet<string>(
                batch.Select(static m => m.Id).Where(id => !string.IsNullOrEmpty(id) && !keptIds.Contains(id))!,
                StringComparer.OrdinalIgnoreCase);
            if (removedIds.Count == 0)
            {
                return;
            }

            this.Get<Microsoft.UI.Dispatching.DispatcherQueue>().TryEnqueue(() =>
            {
                if (cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _filterGeneration))
                {
                    return;
                }

                for (var i = Items.Count - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrEmpty(Items[i].Data.Id) && removedIds.Contains(Items[i].Data.Id))
                    {
                        Items.RemoveAt(i);
                    }
                }

                IsEmpty = Items.Count == 0;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AI 用户动态过滤失败");
        }
    }
}
