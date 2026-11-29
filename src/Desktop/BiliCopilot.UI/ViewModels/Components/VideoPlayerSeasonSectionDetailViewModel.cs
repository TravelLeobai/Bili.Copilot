// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Richasy.BiliKernel.Models.Media;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 视频播放器合集视图模型.
/// </summary>
public sealed partial class VideoPlayerSeasonSectionDetailViewModel : ViewModelBase, IPlayerSectionDetailViewModel
{
    /// <summary>
    /// 当前播放页面正在播放的视频Id.
    /// </summary>
    private readonly string _videoId;
    private readonly Services.SeasonSubscriptionService? _subscriptionService;

    /// <summary>每次往界面补多少张卡片.</summary>
    private const int BatchSize = 6;

    [ObservableProperty]
    private List<VideoSeason> _seasons;

    [ObservableProperty]
    private List<VideoItemViewModel> _items;

    [ObservableProperty]
    private VideoSeason _selectedSeason;

    /// <summary>
    /// 当前已经铺到界面上的卡片（分批加载，避免一次性建几十张封面卡）.
    /// </summary>
    [ObservableProperty]
    private List<VideoItemViewModel> _visibleItems = [];

    /// <summary>
    /// 是否还有没铺完的卡片.
    /// </summary>
    [ObservableProperty]
    private bool _hasMoreItems;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoPlayerSeasonSectionDetailViewModel"/> class.
    /// </summary>
    public VideoPlayerSeasonSectionDetailViewModel(
        VideoConnectorViewModel page,
        IList<VideoSeason> seasons,
        string videoId,
        Services.SeasonSubscriptionService? subscriptionService = null)
    {
        Page = page;
        Seasons = [.. seasons];
        _videoId = videoId;
        _subscriptionService = subscriptionService;
        var selectedSeason = Seasons.Find(p => p.Videos.Any(q => q.Identifier.Id == _videoId));
        ChangeSeason(selectedSeason);
        _ = LoadSubscriptionStateAsync();
    }

    /// <summary>
    /// 合集 id（订阅用）；空表示当前视频不属于可订阅的合集.
    /// </summary>
    [ObservableProperty]
    private string _seasonId = string.Empty;

    /// <summary>
    /// 是否已经订阅了这个合集.
    /// </summary>
    [ObservableProperty]
    private bool _isSubscribed;

    /// <summary>
    /// 能不能订阅（有合集 id 才显示按钮）.
    /// </summary>
    [ObservableProperty]
    private bool _canSubscribe;

    /// <summary>
    /// 正在查/正在提交，避免连点.
    /// </summary>
    [ObservableProperty]
    private bool _isSubscriptionBusy;

    /// <summary>
    /// 订阅按钮上的文字.
    /// </summary>
    public string SubscriptionButtonText => IsSubscribed
        ? ResourceToolkit.GetLocalizedString(StringNames.UgcSeasonSubscribed)
        : ResourceToolkit.GetLocalizedString(StringNames.UgcSeasonSubscribe);

    partial void OnIsSubscribedChanged(bool value) => OnPropertyChanged(nameof(SubscriptionButtonText));

    /// <summary>
    /// 点一下：订阅 / 取消订阅.
    /// </summary>
    [RelayCommand]
    private async Task ToggleSubscriptionAsync()
    {
        if (_subscriptionService is null || string.IsNullOrEmpty(SeasonId) || IsSubscriptionBusy)
        {
            return;
        }

        IsSubscriptionBusy = true;
        try
        {
            var target = !IsSubscribed;
            var ok = await _subscriptionService.SetSubscribedAsync(SeasonId, target).ConfigureAwait(true);
            if (ok)
            {
                IsSubscribed = target;
                Serilog.Log.Information("订阅合集：{Action}成功 season={SeasonId}", target ? "订阅" : "取消", SeasonId);
            }
            else
            {
                Serilog.Log.Warning("订阅合集：{Action}失败 season={SeasonId}", target ? "订阅" : "取消", SeasonId);
            }
        }
        finally
        {
            IsSubscriptionBusy = false;
        }
    }

    private async Task LoadSubscriptionStateAsync()
    {
        if (_subscriptionService is null)
        {
            return;
        }

        try
        {
            var seasonId = await _subscriptionService.GetSeasonIdAsync(_videoId).ConfigureAwait(true);
            if (string.IsNullOrEmpty(seasonId))
            {
                CanSubscribe = false;
                return;
            }

            SeasonId = seasonId;
            CanSubscribe = true;
            var subscribed = await _subscriptionService.IsSubscribedAsync(seasonId).ConfigureAwait(true);
            if (subscribed is { } value)
            {
                IsSubscribed = value;
            }

            Serilog.Log.Information(
                "订阅合集：season={SeasonId} 状态={State}",
                seasonId,
                subscribed switch { true => "已订阅", false => "未订阅", null => "未知" });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "订阅合集：初始化状态失败");
        }
    }

    /// <inheritdoc/>
    public string Title => ResourceToolkit.GetLocalizedString(StringNames.UgcSeason);

    /// <summary>
    /// 页面视图模型.
    /// </summary>
    public VideoConnectorViewModel Page { get; }

    [RelayCommand]
    private static Task TryFirstLoadAsync()
        => Task.CompletedTask;

    [RelayCommand]
    private void ChangeSeason(VideoSeason season)
    {
        if (season is null || season == SelectedSeason)
        {
            return;
        }

        SelectedSeason = season;
        Items = [.. season.Videos.Select(p => new VideoItemViewModel(p, Models.Constants.VideoCardStyle.PlayerSeason, playAction: Play))];
        foreach (var item in Items)
        {
            item.IsSelected = item.Data.Identifier.Id == _videoId;
        }

        // 先只铺第一批，剩下的等用户滚到底部再补.
        // 合集一次给全：原来只铺 6 张、剩下的靠滚到底补，但侧栏里的 ScrollView
        // 常被外层滚动抢走事件，结果 40 集的合集会永远卡在 6 张。
        // 卡片本身是轻量 VM，一次铺完没有性能问题.
        VisibleItems = [.. Items];
        HasMoreItems = false;
    }

    /// <summary>
    /// 往上再铺 6 张（由界面滚动到底部时调用；已经铺完就什么也不做）.
    /// </summary>
    public void LoadNextBatch()
    {
        var total = Items?.Count ?? 0;
        var shown = VisibleItems?.Count ?? 0;
        if (shown >= total)
        {
            HasMoreItems = false;
            return;
        }

        shown = Math.Min(total, shown + BatchSize);
        VisibleItems = [.. Items.Take(shown)];
        HasMoreItems = shown < total;
        Serilog.Log.Information("合集滚动加载：{Shown}/{Total}", shown, total);
    }

    private void Play(VideoItemViewModel vm)
    {
        if (vm.Data.Identifier.Id == _videoId)
        {
            return;
        }

        var snapshot = new MediaSnapshot(vm.Data, Page.IsPrivatePlay);
        Page.Parent.InitializeCommand.Execute(snapshot);
    }
}


