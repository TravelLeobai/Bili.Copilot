// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services.Favorites;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models.Media;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 视频收藏分区详情视图模型.
/// </summary>
public sealed partial class VideoFavoriteSectionDetailViewModel : ViewModelBase<VideoFavoriteFolder>, IFavoriteSectionDetailViewModel
{
    /// <summary>
    /// Initializes a new instance of the <see cref="VideoFavoriteSectionDetailViewModel"/> class.
    /// </summary>
    public VideoFavoriteSectionDetailViewModel(
        VideoFavoriteFolder data,
        IFavoriteService service)
        : base(data)
    {
        _service = service;
        _logger = this.Get<ILogger<VideoFavoriteSectionDetailViewModel>>();
    }

    internal void InjectFirstPageData(VideoFavoriteFolderDetail detail)
    {
        _pageNumber = 1;
        TotalCount = detail.TotalCount;
        var restoreEnabled = IsAutoRestoreEnabled();
        var validVideos = new List<VideoInformation>();
        var invalidTargets = new List<VideoItemViewModel>();
        if (detail.Videos is not null)
        {
            foreach (var item in detail.Videos)
            {
                var vm = CreateItem(item, 1, restoreEnabled);
                Items.Add(vm);
                if (vm.IsInvalidFavorite)
                {
                    invalidTargets.Add(vm);
                }
                else
                {
                    validVideos.Add(item);
                }
            }
        }

        IsEmpty = Items.Count == 0;
        ProcessLoadedPageMetadata(1, validVideos, invalidTargets, restoreEnabled);
    }

    internal void CancelPendingRestore()
    {
        _restoreScope.CancelInFlight();
        foreach (var item in Items)
        {
            if (item.IsRestoringInvalidFavorite)
            {
                item.SetInvalidFavoriteRestoring(false);
            }
        }
    }

    internal void EnsurePendingInvalidRestores()
    {
        if (!IsAutoRestoreEnabled() || Items.Count == 0)
        {
            return;
        }

        var pendingGroups = Items
            .Where(p => p.IsInvalidFavorite && !p.IsInvalidFavoriteRestored && !p.IsRestoringInvalidFavorite)
            .GroupBy(p => p.FavPageNumber)
            .ToList();

        foreach (var group in pendingGroups)
        {
            StartBatchRestore(group.Key, group.ToList());
        }
    }

    /// <summary>
    /// 造一张视频卡片。
    /// <para>
    /// 「点赞过的视频」「投币过的视频」是我们在本地合成的两个分区，B 站没有对应的「从列表移除」接口，
    /// 所以它们不挂 removeAction —— 否则卡片右键会出现一个点了必然失败的「取消收藏」。
    /// </para>
    /// </summary>
    private VideoItemViewModel CreateItem(VideoInformation item, int pageNumber, bool startAsRestoring)
    {
        var canRemove = !Services.Media.LikedCoinVideoService.IsSyntheticFolder(Data.Id);
        return canRemove
            ? new VideoItemViewModel(item, VideoCardStyle.Favorite, removeAction: RemoveVideo, favFolder: Data, favPageNumber: pageNumber, startAsRestoring: startAsRestoring)
            : new VideoItemViewModel(item, VideoCardStyle.Favorite, favFolder: Data, favPageNumber: pageNumber, startAsRestoring: startAsRestoring);
    }

    [RelayCommand]
    private async Task TryFirstLoadAsync()
    {
        if (Items.Count > 0)
        {
            EnsurePendingInvalidRestores();
            return;
        }

        if (_preventLoadMore)
        {
            return;
        }

        await LoadItemsAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        _loadGeneration++;
        _restoreScope.Reset();
        IsEmpty = false;
        Items.Clear();
        _preventLoadMore = false;
        _pageNumber = 0;
        await LoadItemsAsync();
    }

    [RelayCommand]
    private async Task LoadItemsAsync()
    {
        if (IsEmpty || IsLoading || _preventLoadMore)
        {
            return;
        }

        var generation = _loadGeneration;
        try
        {
            IsLoading = true;
            var requestedPage = _pageNumber + 1;
            VideoFavoriteFolderDetail detail;
            int? nextPn;
            if (Services.Media.LikedCoinVideoService.IsSyntheticFolder(Data.Id))
            {
                var cookie = this.Get<Richasy.BiliKernel.Bili.Authorization.IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
                (detail, nextPn) = await Services.Media.LikedCoinVideoService
                    .GetAsync(Data.Id, _pageNumber, cookie, _logger)
                    .ConfigureAwait(true);
            }
            else
            {
                (detail, nextPn) = await _service.GetVideoFavoriteFolderDetailAsync(Data, _pageNumber);
            }

            if (generation != _loadGeneration)
            {
                return;
            }

            _preventLoadMore = detail is null || detail.Videos is null || nextPn is null;
            _pageNumber = nextPn ?? 0;
            TotalCount = detail?.TotalCount ?? TotalCount;
            if (detail?.Videos is { Count: > 0 })
            {
                var restoreEnabled = IsAutoRestoreEnabled();
                var validVideos = new List<VideoInformation>();
                var invalidTargets = new List<VideoItemViewModel>();
                foreach (var item in detail.Videos)
                {
                    var vm = CreateItem(item, requestedPage, restoreEnabled);
                    Items.Add(vm);
                    if (vm.IsInvalidFavorite)
                    {
                        invalidTargets.Add(vm);
                    }
                    else
                    {
                        validVideos.Add(item);
                    }
                }

                ListUpdated?.Invoke(this, EventArgs.Empty);
                ProcessLoadedPageMetadata(requestedPage, validVideos, invalidTargets, restoreEnabled);
            }
        }
        catch (Exception ex)
        {
            _preventLoadMore = false;
            _logger.LogError(ex, $"获取视频收藏列表时出错.");
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsEmpty = Items.Count == 0;
                IsLoading = false;
            }
        }
    }

    [RelayCommand]
    private void PlayCurrentList()
    {
        var validItems = Items.Where(p => !p.IsInvalidFavorite).ToList();
        if (validItems.Count == 0)
        {
            if (Items.Count > 0)
            {
                this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.NoValidFavoriteVideosToPlay), InfoType.Warning));
            }

            return;
        }

        var playlist = validItems.ConvertAll(p => new MediaSnapshot(p.Data));
        var snapshot = new MediaSnapshot(validItems[0].Data);
        if (playlist.Count > 1)
        {
            snapshot.Playlist = playlist;
        }

        this.Get<AppViewModel>().OpenPlayerCommand.Execute(snapshot);
    }

    private void RemoveVideo(VideoItemViewModel vm)
    {
        Items.Remove(vm);
        IsEmpty = Items.Count == 0;
        ListUpdated?.Invoke(this, EventArgs.Empty);
    }

    private static bool IsAutoRestoreEnabled()
        => SettingsToolkit.ReadLocalSetting(SettingNames.RestoreInvalidFavoriteVideos, InvalidFavoriteRestoreService.DefaultRestoreEnabled);

    private void ProcessLoadedPageMetadata(
        int pageNumber,
        List<VideoInformation> validVideos,
        List<VideoItemViewModel> invalidTargets,
        bool restoreEnabled)
    {
        if (!restoreEnabled)
        {
            foreach (var target in invalidTargets)
            {
                target.SetInvalidFavoriteRestoring(false);
            }

            return;
        }

        var restoreService = this.Get<IInvalidFavoriteRestoreService>();
        if (validVideos.Count > 0)
        {
            restoreService.RecordValidFavorites(validVideos);
        }

        if (invalidTargets.Count > 0)
        {
            StartBatchRestore(pageNumber, invalidTargets);
        }
    }

    private void StartBatchRestore(int pageNumber, List<VideoItemViewModel> candidates)
    {
        if (candidates.Count == 0)
        {
            return;
        }

        var (acceptedAids, token) = _restoreScope.TryBeginBatch(candidates.Select(c => c.Data.Identifier.Id));
        var acceptedSet = new HashSet<string>(acceptedAids, StringComparer.Ordinal);
        var acceptedTargets = new List<VideoItemViewModel>(candidates.Count);

        foreach (var target in candidates)
        {
            if (InvalidFavoriteRestoreParser.TryNormalizePositiveAid(target.Data.Identifier.Id, out var aid)
                && acceptedSet.Contains(aid))
            {
                target.SetInvalidFavoriteRestoring(true);
                acceptedTargets.Add(target);
            }
            else if (target.IsRestoringInvalidFavorite)
            {
                target.SetInvalidFavoriteRestoring(false);
            }
        }

        if (acceptedTargets.Count == 0)
        {
            return;
        }

        var restoreService = this.Get<IInvalidFavoriteRestoreService>();
        _ = RestoreInvalidFavoritesAsync(restoreService, pageNumber, acceptedTargets, acceptedAids, token);
    }

    private async Task RestoreInvalidFavoritesAsync(
        IInvalidFavoriteRestoreService restoreService,
        int pageNumber,
        IReadOnlyList<VideoItemViewModel> targets,
        IReadOnlyList<string> acceptedAids,
        CancellationToken token)
    {
        var dispatcher = this.Get<DispatcherQueue>();
        IReadOnlyDictionary<string, InvalidFavoriteMetadata>? restoredMap = null;
        var completedWithoutCancellation = false;
        try
        {
            var videos = targets.Select(t => t.Data).ToList();
            var folder = Services.Media.LikedCoinVideoService.IsSyntheticFolder(Data.Id) ? null : Data;
            restoredMap = await restoreService
                .RestoreBatchAsync(folder, pageNumber, videos, forceRefresh: false, token)
                .ConfigureAwait(false);
            completedWithoutCancellation = !token.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            completedWithoutCancellation = !token.IsCancellationRequested;
            _logger.LogWarning(ex, "后台还原失效收藏视频信息时发生异常");
        }
        finally
        {
            _restoreScope.EndBatch(acceptedAids, completedWithoutCancellation);

            dispatcher.TryEnqueue(() =>
            {
                foreach (var target in targets)
                {
                    if (!token.IsCancellationRequested
                        && restoredMap is not null
                        && InvalidFavoriteRestoreParser.TryNormalizePositiveAid(target.Data.Identifier.Id, out var aid)
                        && restoredMap.TryGetValue(aid, out var metadata))
                    {
                        target.ApplyInvalidFavoriteMetadata(metadata);
                    }
                    else if (target.IsRestoringInvalidFavorite)
                    {
                        target.SetInvalidFavoriteRestoring(false);
                    }
                }
            });
        }
    }
}
