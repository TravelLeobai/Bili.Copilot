// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Pages.Overlay;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 收藏页面视图模型.
/// </summary>
public sealed partial class FavoritesPageViewModel : LayoutPageViewModelBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="FavoritesPageViewModel"/> class.
    /// </summary>
    public FavoritesPageViewModel(
        IFavoriteService service,
        ILogger<FavoritesPageViewModel> logger)
    {
        _service = service;
        _logger = logger;
    }

    /// <inheritdoc/>
    protected override string GetPageKey() => nameof(FavoritesPage);

    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (Sections.Count > 0)
        {
            RestoreSelection();
            if (CurrentSection is VideoFavoriteSectionDetailViewModel currentVideoSection)
            {
                currentVideoSection.EnsurePendingInvalidRestores();
            }

            SectionInitialized?.Invoke(this, EventArgs.Empty);
            return;
        }

        IsLoading = true;
        Sections.Add(new PgcFavoriteSectionDetailViewModel(PgcFavoriteType.Anime, _service));
        Sections.Add(new PgcFavoriteSectionDetailViewModel(PgcFavoriteType.Cinema, _service));
        await InitializeVideoFoldersAsync();
        IsLoading = false;
        RestoreSelection();
        SectionInitialized?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Refresh()
    {
        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            // 先把「刷新前选的是哪个分区」按业务 key 记下来。
            // 不能靠 SettingsToolkit 里那条持久化的 last selected：它只在用户点选时写，
            // 而且可能是上一次会话留下的、指向已经不存在的收藏夹.
            var lastSectionKey = CurrentSection?.SectionKey;

            foreach (var videoSection in Sections.OfType<VideoFavoriteSectionDetailViewModel>())
            {
                videoSection.CancelPendingRestore();
            }

            // 重建期间先断开选中：Sections 被清空的那一帧侧栏渲染成「全不选中」的稳定状态，
            // 避免拿一个已经被清出集合的旧实例做 ReferenceEquals（那一刻高亮会闪一下又回来）.
            CurrentSection = null;
            Sections.Clear();
            await InitializeAsync();

            // InitializeAsync 里的 RestoreSelection 会按持久化设置选一次；这里再用本次刷新前的
            // 业务 key 校正，保证「刷新前停在哪，刷新后还在哪」，即使设置那条已经过期或缺失.
            if (string.IsNullOrEmpty(lastSectionKey))
            {
                return;
            }

            var restored = Sections.FirstOrDefault(p => string.Equals(p.SectionKey, lastSectionKey, StringComparison.Ordinal));
            if (restored is not null && !ReferenceEquals(CurrentSection, restored))
            {
                SelectSection(restored);
            }
            else if (restored is null && CurrentSection is null && Sections.Count > 0)
            {
                // 原来选的那个分区已经不存在了（被删/被取消收藏）：按原规则落到第一个可用分区.
                SelectSection(Sections[0]);
            }
        });
    }

    [RelayCommand]
    private void SelectSection(IFavoriteSectionDetailViewModel vm)
    {
        if (vm is null || vm == CurrentSection)
        {
            return;
        }

        if (CurrentSection is VideoFavoriteSectionDetailViewModel previousVideoSection)
        {
            previousVideoSection.CancelPendingRestore();
        }

        var sectionSettingValue = string.Empty;
        if (vm is PgcFavoriteSectionDetailViewModel pgcVM)
        {
            sectionSettingValue = $"pgc_{pgcVM.Type}";
        }
        else if (vm is VideoFavoriteSectionDetailViewModel videoVM)
        {
            sectionSettingValue = $"video_{videoVM.Data.Id}";
        }
        else if (vm is UgcSeasonFavoriteSectionDetailViewModel ugcVM)
        {
            sectionSettingValue = $"ugc_{ugcVM.Data.Id}";
        }
        else if (vm is SubscribedSeasonSectionDetailViewModel)
        {
            sectionSettingValue = "season_sub";
        }

        SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.LastSelectedFavoriteSection, sectionSettingValue);
        CurrentSection = vm;
        CurrentSection.TryFirstLoadCommand.Execute(default);
    }

    private void RestoreSelection()
    {
        var lastSelectedSection = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.LastSelectedFavoriteSection, string.Empty);
        if (string.IsNullOrEmpty(lastSelectedSection))
        {
            SelectSection(Sections.First());
            return;
        }

        var isSelected = false;
        if (lastSelectedSection.StartsWith("pgc"))
        {
            var isSuccess = Enum.TryParse<PgcFavoriteType>(lastSelectedSection.Replace("pgc_", string.Empty), out var type);
            if (isSuccess)
            {
                var section = Sections.OfType<PgcFavoriteSectionDetailViewModel>().FirstOrDefault(p => p.Type == type);
                if (section is not null)
                {
                    isSelected = true;
                    SelectSection(section);
                }
            }
        }
        else if (lastSelectedSection.StartsWith("video"))
        {
            var id = lastSelectedSection.Replace("video_", string.Empty);
            var section = Sections.OfType<VideoFavoriteSectionDetailViewModel>().FirstOrDefault(p => p.Data.Id == id);
            if (section is not null)
            {
                isSelected = true;
                SelectSection(section);
            }
        }
        else if (lastSelectedSection == "season_sub")
        {
            var section = Sections.OfType<SubscribedSeasonSectionDetailViewModel>().FirstOrDefault();
            if (section is not null)
            {
                isSelected = true;
                SelectSection(section);
            }
        }
        else if (lastSelectedSection.StartsWith("ugc"))
        {
            var id = lastSelectedSection.Replace("ugc_", string.Empty);
            var section = Sections.OfType<UgcSeasonFavoriteSectionDetailViewModel>().FirstOrDefault(p => p.Data.Id == id);
            if (section is not null)
            {
                isSelected = true;
                SelectSection(section);
            }
        }

        if (!isSelected && CurrentSection is null)
        {
            SelectSection(Sections.First());
        }
    }

    private async Task InitializeVideoFoldersAsync()
    {
        try
        {
            var (groups, defaultGroup) = await _service.GetVideoFavoriteGroupsAsync();

            // 订阅合集（IsUgcSeason）不单独占一条侧栏：全部收进一个「订阅合集」分区，
            // 点进去看到的才是合集卡片。位置放在追番、追剧后面.
            var seasonFolders = groups
                .SelectMany(p => p.Folders)
                .Where(p => p.IsUgcSeason == true)
                .ToList();
            if (seasonFolders.Count > 0)
            {
                Sections.Add(new SubscribedSeasonSectionDetailViewModel(seasonFolders, _service));
            }

            var defaultGroupVM = new VideoFavoriteSectionDetailViewModel(defaultGroup.Folder, _service) { IsDefault = true };
            defaultGroupVM.InjectFirstPageData(defaultGroup);
            Sections.Add(defaultGroupVM);

            // 「点赞过的视频」「投币过的视频」：B 站没有把它们做成收藏夹，这里合成两个分区放在默认收藏夹后面，
            // 数据走 /x/space/like/video 与 /x/space/coin/video（见 LikedCoinVideoService）。
            Sections.Add(new VideoFavoriteSectionDetailViewModel(
                Services.Media.LikedCoinVideoService.CreateFolder(Services.Media.LikedCoinVideoService.LikedFolderId), _service));
            Sections.Add(new VideoFavoriteSectionDetailViewModel(
                Services.Media.LikedCoinVideoService.CreateFolder(Services.Media.LikedCoinVideoService.CoinFolderId), _service));

            foreach (var group in groups)
            {
                foreach (var folder in group.Folders)
                {
                    if (folder.IsUgcSeason == true)
                    {
                        continue;
                    }

                    Sections.Add(new VideoFavoriteSectionDetailViewModel(folder, _service));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "初始化视频收藏夹失败");
        }
    }
}

