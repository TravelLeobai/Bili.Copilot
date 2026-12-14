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
    public partial List<VideoSeason> Seasons { get; set; }

    [ObservableProperty]
    public partial List<VideoItemViewModel> Items { get; set; }

    [ObservableProperty]
    public partial VideoSeason SelectedSeason { get; set; }

    /// <summary>
    /// 当前已经铺到界面上的卡片（分批加载，避免一次性建几十张封面卡）.
    /// </summary>
    [ObservableProperty]
    public partial List<VideoItemViewModel> VisibleItems { get; set; } = [];

    /// <summary>
    /// 是否还有没铺完的卡片.
    /// </summary>
    [ObservableProperty]
    public partial bool HasMoreItems { get; set; }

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
    public partial string SeasonId { get; set; } = string.Empty;

    /// <summary>
    /// 合集标题（顶栏第一行，粗体）.
    /// </summary>
    [ObservableProperty]
    public partial string SeasonTitle { get; set; } = string.Empty;

    /// <summary>
    /// 合集副标题（顶栏第二行：总播放 · 更新时间）.
    /// </summary>
    [ObservableProperty]
    public partial string SeasonMetaText { get; set; } = string.Empty;

    /// <summary>
    /// 合集里是否有多于一个分组（有才显示分组下拉框）.
    /// </summary>
    public bool HasMultipleSections => Seasons.Count > 1;

    /// <summary>
    /// 是否已经订阅了这个合集.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSubscribed { get; set; }

    /// <summary>
    /// 能不能订阅（有合集 id 才显示按钮）.
    /// </summary>
    [ObservableProperty]
    public partial bool CanSubscribe { get; set; }

    /// <summary>
    /// 正在查/正在提交，避免连点.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSubscriptionBusy { get; set; }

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

                // 必须落盘：服务端的「我订没订这个合集」查询稳定返回 -400（x/space/fav/season/list），
                // 不写本地的话，关掉合集面板重开、或换一集回来，按钮就退回「订阅合集」，
                // 强调色按钮永远看不到。本地记录才是这个开关的唯一可靠来源.
                WriteCachedSubscribed(SeasonId, target);
                Serilog.Log.Information(
                    "订阅合集：{Action}成功 season={SeasonId}，已写本地缓存 value={Cached}（按钮={Button}）",
                    target ? "订阅" : "取消",
                    SeasonId,
                    target ? "1" : "0",
                    SubscriptionButtonText);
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

    /// <summary>
    /// 读本地记下的订阅状态；没有记录返回 null.
    /// </summary>
    private static bool? ReadCachedSubscribed(string seasonId)
    {
        var raw = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.SubscribedSeasonIds, string.Empty);
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var index = part.IndexOf(':', StringComparison.Ordinal);
            if (index <= 0 || !part[..index].Equals(seasonId, StringComparison.Ordinal))
            {
                continue;
            }

            return part[(index + 1)..] == "1";
        }

        return null;
    }

    /// <summary>
    /// 记住这个合集的订阅状态（本地）.
    /// </summary>
    private static void WriteCachedSubscribed(string seasonId, bool subscribed)
    {
        var raw = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.SubscribedSeasonIds, string.Empty);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var index = part.IndexOf(':', StringComparison.Ordinal);
            if (index > 0)
            {
                map[part[..index]] = part[(index + 1)..];
            }
        }

        map[seasonId] = subscribed ? "1" : "0";

        // 只留最近 200 条，避免无限增长.
        var trimmed = map
            .TakeLast(200)
            .Select(p => p.Key + ":" + p.Value);
        SettingsToolkit.WriteLocalSetting(
            Models.Constants.SettingNames.SubscribedSeasonIds,
            string.Join(',', trimmed));
    }

    /// <summary>
    /// 拼顶栏第二行：「40 集 · 12.3 万播放 · 2026-08-15 更新」.
    /// </summary>
    /// <param name="brief">合集摘要.</param>
    /// <returns>展示文本.</returns>
    private static string FormatSeasonMeta(Services.SeasonSubscriptionService.SeasonBrief brief)
    {
        var parts = new List<string>(3);
        if (brief.EpisodeCount > 0)
        {
            parts.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{brief.EpisodeCount} 集"));
        }

        if (brief.ViewCount > 0)
        {
            parts.Add(FormatCount(brief.ViewCount) + "播放");
        }

        if (brief.LastPublishUnix > 0)
        {
            var time = DateTimeOffset.FromUnixTimeSeconds(brief.LastPublishUnix).ToLocalTime();
            parts.Add(time.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + " 更新");
        }

        return string.Join(" · ", parts);
    }

    private static string FormatCount(long value)
        => value >= 100_000_000
            ? (value / 100_000_000d).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " 亿"
            : value >= 10_000
                ? (value / 10_000d).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " 万"
                : value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task LoadSubscriptionStateAsync()
    {
        if (_subscriptionService is null)
        {
            Serilog.Log.Information("订阅合集：服务不可用（合集面板不带订阅按钮）");
            return;
        }

        try
        {
            var brief = await _subscriptionService.GetSeasonInfoAsync(_videoId).ConfigureAwait(true);
            var seasonId = brief?.Id ?? string.Empty;
            if (brief is not null)
            {
                SeasonTitle = brief.Title;
                SeasonMetaText = FormatSeasonMeta(brief);
            }

            if (string.IsNullOrEmpty(seasonId))
            {
                CanSubscribe = false;
                Serilog.Log.Information("订阅合集：该视频不属于合集（bvid={Bvid}），不显示订阅按钮", _videoId);
                return;
            }

            SeasonId = seasonId;
            CanSubscribe = true;

            // 服务端没有可靠的「这个合集我订阅了吗」接口：x/space/fav/season/list 只给合集内容（匿名也能取），
            // 其它路径要么 404 要么 -400。所以本地记录优先；服务端查询只作补充，
            // 拿不到（null）时绝不覆盖本地结论.
            var cached = ReadCachedSubscribed(seasonId);
            if (cached is { } local)
            {
                IsSubscribed = local;
            }

            var subscribed = await _subscriptionService.IsSubscribedAsync(seasonId).ConfigureAwait(true);
            if (subscribed is { } value)
            {
                IsSubscribed = value;

                // 服务端这次给了明确结论，就和本地对齐，免得下次读到的还是旧值.
                if (cached != value)
                {
                    WriteCachedSubscribed(seasonId, value);
                    Serilog.Log.Information(
                        "订阅合集：服务端结论与本地不一致，已回写本地缓存 season={SeasonId} value={Cached}",
                        seasonId,
                        value ? "1" : "0");
                }
            }
            else
            {
                Serilog.Log.Information(
                    "订阅合集：服务端判断不了（-400 / 未登录），沿用本地结论 season={SeasonId} 本地={Local}",
                    seasonId,
                    cached switch { true => "已订阅", false => "未订阅", null => "无记录（按未订阅显示）" });
            }

            Serilog.Log.Information(
                "订阅合集：season={SeasonId} 本地={Local} 服务端={Server} 最终={Final}",
                seasonId,
                cached switch { true => "已订阅", false => "未订阅", null => "无记录" },
                subscribed switch { true => "已订阅", false => "未订阅", null => "未知" },
                IsSubscribed ? "已订阅" : "订阅合集");

            Serilog.Log.Information(
                "合集顶栏：标题={Title} 第二行={Meta} 按钮={Button} 分组下拉={Combo}",
                SeasonTitle,
                SeasonMetaText,
                SubscriptionButtonText,
                HasMultipleSections ? "显示" : "隐藏");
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
        Serilog.Log.Information(
            "合集面板：{Title} 共 {Total} 集（一次铺全），合集数 {Seasons}",
            SelectedSeason?.Title ?? "?",
            Items.Count,
            Seasons.Count);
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


