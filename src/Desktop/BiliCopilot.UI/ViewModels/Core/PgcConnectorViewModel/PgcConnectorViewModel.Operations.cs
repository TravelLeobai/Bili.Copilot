// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Media;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models.Media;
using Richasy.WinUIKernel.Share.Base;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Windows.System;
using WinUIEx;

namespace BiliCopilot.UI.ViewModels.Core;

public sealed partial class PgcConnectorViewModel
{
    [RelayCommand]
    private async Task ToggleLikeAsync()
    {
        try
        {
            var state = !IsLiked;
            var aid = _episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Aid).ToString();
            await this.Get<IPlayerService>().ToggleVideoLikeAsync(aid, state);
            IsLiked = state;
            ReloadEpisodeOperationCommand.Execute(default);
        }
        catch (Exception ex)
        {
            this.Get<ILogger<PgcConnectorViewModel>>().LogError(ex, "尝试点赞/取消点赞视频时失败.");
        }
    }

    [RelayCommand]
    private async Task CoinAsync(int count = 1)
    {
        try
        {
            var aid = _episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Aid).ToString();
            await this.Get<IPlayerService>().CoinVideoAsync(aid, count, IsCoinAlsoLike);
            IsCoined = true;
            if (IsCoinAlsoLike && !IsLiked)
            {
                IsLiked = true;
            }

            ReloadEpisodeOperationCommand.Execute(default);
        }
        catch (Exception ex)
        {
            this.Get<ILogger<PgcConnectorViewModel>>().LogError(ex, "尝试投币/取消投币视频时失败.");
        }
    }

    [RelayCommand]
    private async Task TripleAsync()
    {
        try
        {
            var service = this.Get<IPlayerService>();
            var aid = _episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Aid).ToString();
            if (!IsLiked)
            {
                try
                {
                    await service.ToggleVideoLikeAsync(aid, true);
                    IsLiked = true;
                }
                catch (Exception ex) when (ex.Message.Contains("65006", StringComparison.Ordinal) || ex.Message.Contains("已赞", StringComparison.Ordinal))
                {
                    // TeachingTip 点三连前可能刚发过点赞请求，避免已赞状态中断后续投币.
                    IsLiked = true;
                }
            }

            if (!IsCoined)
            {
                await service.CoinVideoAsync(aid, 2, true);
                IsCoined = true;
                IsLiked = true;
            }

            // 新版 bili-kernel 不再在三连中执行收藏，此处补一次默认收藏夹收藏，
            // 随后由 ReloadEpisodeOperationCommand 回读服务端真实状态.
            if (!IsFavorited)
            {
                try
                {
                    var (folders, ids) = await this.Get<IFavoriteService>().GetPlayingVideoFavoriteFoldersAsync(aid);
                    if (ids.Count > 0)
                    {
                        IsFavorited = true;
                    }
                    else if ((folders.FirstOrDefault(f => string.Equals(f.Title, "默认收藏夹", StringComparison.Ordinal))
                        ?? folders.FirstOrDefault()) is { } defaultFolder)
                    {
                        await service.FavoriteVideoAsync(aid, [defaultFolder.Id], []);
                        IsFavorited = true;
                        FavoriteFolders = default;
                    }
                }
                catch (Exception favEx)
                {
                    this.Get<ILogger<PgcConnectorViewModel>>().LogWarning(favEx, "三连时自动收藏到默认收藏夹失败.");
                }
            }

            ReloadEpisodeOperationCommand.Execute(default);
        }
        catch (Exception ex)
        {
            this.Get<ILogger<PgcConnectorViewModel>>().LogError(ex, "尝试一键三连视频时失败.");
            this.Get<AppViewModel>().ShowTipCommand.Execute(("三连失败，请检查硬币余额或登录状态", InfoType.Warning));
        }
    }

    [RelayCommand]
    private async Task InitializeFavoritesAsync()
    {
        if (FavoriteFolders is not null)
        {
            return;
        }

        try
        {
            var aid = _episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Aid).ToString();
            var (folders, ids) = await this.Get<IFavoriteService>().GetPlayingVideoFavoriteFoldersAsync(aid);
            FavoriteFolders = folders.Select(p => new PlayerFavoriteFolderViewModel(p, ids.Contains(p.Id))).ToList();
        }
        catch (Exception ex)
        {
            this.Get<ILogger<PgcConnectorViewModel>>().LogError(ex, "尝试获取收藏夹列表时失败.");
        }
    }

    [RelayCommand]
    private async Task FavoriteAsync()
    {
        if (FavoriteFolders is null)
        {
            return;
        }

        var selectedFolders = FavoriteFolders?.Where(p => p.IsSelected).Select(p => p.Data.Id).ToList();
        var unselectedFolders = FavoriteFolders?.Where(p => !p.IsSelected).Select(p => p.Data.Id).ToList();
        try
        {
            var aid = _episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Aid).ToString();
            await this.Get<IPlayerService>().FavoriteVideoAsync(aid, selectedFolders, unselectedFolders);
            IsFavorited = selectedFolders.Count != 0;
            FavoriteFolders = default;
            ReloadEpisodeOperationCommand.Execute(default);
        }
        catch (Exception ex)
        {
            this.Get<ILogger<PgcConnectorViewModel>>().LogError(ex, "尝试收藏视频时失败.");
        }
    }

    [RelayCommand]
    private void CopyEpisodeUrl()
    {
        var url = GetEpisodeUrl();
        var dp = new DataPackage();
        dp.SetText(url);
        dp.SetWebLink(new Uri(url));
        Clipboard.SetContent(dp);
        this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.Copied), InfoType.Success));
    }

    [RelayCommand]
    private void CopySeasonUrl()
    {
        var url = GetSeasonUrl();
        var dp = new DataPackage();
        dp.SetText(url);
        dp.SetWebLink(new Uri(url));
        Clipboard.SetContent(dp);
        this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.Copied), InfoType.Success));
    }

    [RelayCommand]
    private void ShareEpisodeUrl()
    {
        var handle = this.Get<AppViewModel>().ActivatedWindow.GetWindowHandle();
        var transferManager = DataTransferManagerInterop.GetForWindow(handle);
        transferManager.DataRequested += OnTransferDataRequested;
        DataTransferManagerInterop.ShowShareUIForWindow(handle);

        void OnTransferDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
        {
            var url = GetEpisodeUrl();
            var dp = new DataPackage();
            dp.SetText(url);
            dp.SetWebLink(new Uri(url));
            dp.Properties.Title = EpisodeTitle;
            dp.Properties.Description = Description;
            dp.Properties.Thumbnail = RandomAccessStreamReference.CreateFromUri(_view.Information.Identifier.Cover.Uri);
            args.Request.Data = dp;
            sender.DataRequested -= OnTransferDataRequested;
        }
    }

    [RelayCommand]
    private async Task OpenInBrowserAsync()
    {
        var url = GetEpisodeUrl();
        await Launcher.LaunchUriAsync(new Uri(url)).AsTask();
    }

    [RelayCommand]
    private async Task ReloadEpisodeOperationAsync()
    {
        if (_episode is null)
        {
            return;
        }

        try
        {
            var operation = await this.Get<IPlayerService>().GetEpisodeOperationInformationAsync(_episode.Identifier.Id);
            IsLiked = operation.IsLiked;
            IsCoined = operation.IsCoined;
            IsFavorited = operation.IsFavorited;
        }
        catch (Exception ex)
        {
            this.Get<ILogger<PgcConnectorViewModel>>().LogError(ex, "尝试获取剧集操作信息时失败.");
        }
    }

    [RelayCommand]
    private async Task ToggleFollowAsync()
    {
        try
        {
            var state = !IsFollow;
            var service = this.Get<IEntertainmentDiscoveryService>();
            if (state)
            {
                await service.FollowAsync(_view.Information.Identifier.Id);
            }
            else
            {
                await service.UnfollowAsync(_view.Information.Identifier.Id);
            }

            IsFollow = state;
        }
        catch (Exception ex)
        {
            this.Get<ILogger<PgcConnectorViewModel>>().LogError(ex, $"尝试追番/追剧失败 ({!IsFollow})");
        }
    }

    [RelayCommand]
    private void Pin()
    {
        var pinItem = new PinItem($"ss_{_view.Information.Identifier.Id}", _view.Information.Identifier.Title, _view.Information.Identifier.Cover.Uri.ToString(), PinContentType.Pgc);
        this.Get<PinnerViewModel>().AddItemCommand.Execute(pinItem);
    }

    private string GetSeasonUrl()
        => $"https://www.bilibili.com/bangumi/play/ss{_view.Information.Identifier.Id}";

    private string GetEpisodeUrl()
        => $"https://www.bilibili.com/bangumi/play/ep{_episode.Identifier.Id}";
}
