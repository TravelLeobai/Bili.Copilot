// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.ObjectModel;
using System.Text.Json;
using BiliCopilot.UI.Services.Events;
using BiliCopilot.UI.Services.Live;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Bili.Media;
using Richasy.MpvKernel.Core;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Media;
using Richasy.BiliKernel.Models.User;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型 - 直播.
/// 弹幕与互动消息直连广播服务器解析，画质线路、榜单、大航海、礼物背包走直播接口.
/// </summary>
public sealed partial class PlayerViewModel
{
    private LiveDanmakuClient? _liveClient;

    /// <summary>
    /// 直播互动消息的有界队列：WS 接收线程只做非阻塞 <c>TryWrite</c>，UI 线程按批消费。
    /// <para>容量 512、满时丢最旧：**只装普通互动消息**（弹幕/礼物等可合并的事件）；
    /// 关键事件（LIVE / PREPARING / ROOM_CHANGE / 人气 / 连接状态 / 错误）不走这条队列，
    /// 它们直接 <c>queue.TryEnqueue</c>，既不合并也不丢.</para>
    /// </summary>
    private readonly LossyEventChannel<LiveInteractionItem> _liveDanmakuChannel = EventChannelPolicies.CreateLossy<LiveInteractionItem>(
        capacity: 512,
        singleReader: true,
        singleWriter: true);

    private CancellationTokenSource? _liveDanmakuPumpCts;
    private LiveRoomDetail? _liveDetail;
    private CancellationTokenSource? _liveCancellationTokenSource;
    private DispatcherQueueTimer? _liveUptimeTimer;
    private DateTimeOffset _liveUptimeBase = DateTimeOffset.MinValue;
    private readonly HashSet<string> _loggedRaw = new();
    private static readonly Lock LiveTitleLock = new();
    private static Dictionary<string, string>? _liveTitleMap;
    private static Task? _liveTitleLoadTask;

    /// <summary>
    /// 互动消息（弹幕 / 礼物 / 醒目留言 / 上舰 / 进场）.
    /// </summary>
    public ObservableCollection<LiveInteractionViewModel> LiveInteractions { get; } = new();

    /// <summary>
    /// 礼物榜.
    /// </summary>
    public ObservableCollection<LiveRankItemViewModel> LiveRanks { get; } = new();

    /// <summary>
    /// 大航海列表.
    /// </summary>
    public ObservableCollection<LiveGuardItemViewModel> LiveGuards { get; } = new();

    /// <summary>
    /// 可选画质与线路.
    /// </summary>
    public ObservableCollection<LiveStreamOptionViewModel> LiveStreamOptions { get; } = new();

    /// <summary>
    /// 礼物背包（免费礼物）.
    /// </summary>
    public ObservableCollection<LiveGiftBagItem> LiveGiftBag { get; } = new();

    /// <summary>
    /// 直播间可用表情.
    /// </summary>
    public ObservableCollection<LiveEmoteItem> LiveEmotes { get; } = new();

    /// <summary>
    /// 表情面板是否展开.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLiveEmotePanelVisible { get; set; }

    /// <summary>
    /// 当前是否在播放直播.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLive { get; set; }

    /// <summary>
    /// 直播标题.
    /// </summary>
    [ObservableProperty]
    public partial string LiveTitle { get; set; } = string.Empty;

    /// <summary>
    /// 直播 UP 主.
    /// </summary>
    [ObservableProperty]
    public partial UserProfile? LiveUser { get; set; }

    /// <summary>
    /// 在线人气.
    /// </summary>
    [ObservableProperty]
    public partial string LiveOnlineText { get; set; } = "0";

    /// <summary>
    /// 粉丝数.
    /// </summary>
    [ObservableProperty]
    public partial string LiveFansText { get; set; } = "0";

    /// <summary>
    /// 直播已播时长.
    /// </summary>
    [ObservableProperty]
    public partial string LiveUptimeText { get; set; } = "00:00:00";

    /// <summary>
    /// 直播弹幕输入内容.
    /// </summary>
    [ObservableProperty]
    public partial string LiveDanmakuInput { get; set; } = string.Empty;

    /// <summary>
    /// 是否已关注主播.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLiveUserFollowed { get; set; }

    /// <summary>
    /// 直播状态提示.
    /// </summary>
    [ObservableProperty]
    public partial string LiveStatusText { get; set; } = string.Empty;

    /// <summary>
    /// 是否显示直播弹幕浮层.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLiveDanmakuVisible { get; set; } = true;

    /// <summary>
    /// 当前画质文本.
    /// </summary>
    [ObservableProperty]
    public partial string LiveQualityText { get; set; } = "原画";

    /// <summary>
    /// 当前线路文本.
    /// </summary>
    [ObservableProperty]
    public partial string LiveLineText { get; set; } = "线路1";

    /// <summary>
    /// 当前选中的直播流.
    /// </summary>
    [ObservableProperty]
    public partial LiveStreamOptionViewModel? SelectedLiveStream { get; set; }

    /// <summary>
    /// 金瓜子余额.
    /// </summary>
    [ObservableProperty]
    public partial string LiveGoldText { get; set; } = "0";

    /// <summary>
    /// 银瓜子余额.
    /// </summary>
    [ObservableProperty]
    public partial string LiveSilverText { get; set; } = "0";

    private string LiveRoomId => _snapshot?.Live?.Identifier.Id ?? string.Empty;

    /// <summary>当前直播间 ID（供直播弹幕浮层加载专属表情包）.</summary>
    internal string CurrentLiveRoomId => LiveRoomId;

    /// <summary>
    /// 直播面板当前分区（0 互动 / 1 榜单 / 2 大航海）.
    /// </summary>
    [ObservableProperty]
    public partial int LivePanelTab { get; set; }

    /// <summary>
    /// 过滤 B 站等级小于 3 的弹幕.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLiveDanmakuLevelFilterEnabled { get; set; }
        = Toolkits.SettingsToolkit.ReadLocalSetting(
            Models.Constants.SettingNames.LiveDanmakuLevelFilter,
            false);

    /// <summary>
    /// 过滤没有粉丝牌的弹幕.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLiveDanmakuMedalFilterEnabled { get; set; }
        = Toolkits.SettingsToolkit.ReadLocalSetting(
            Models.Constants.SettingNames.LiveDanmakuMedalFilter,
            false);

    partial void OnIsLiveDanmakuLevelFilterEnabledChanged(bool value)
    {
        Toolkits.SettingsToolkit.WriteLocalSetting(
            Models.Constants.SettingNames.LiveDanmakuLevelFilter,
            value);
        Toolkits.SettingsToolkit.WriteLocalSetting(
            Models.Constants.SettingNames.BlockLowLevelUsers,
            value);
        OnPropertyChanged(nameof(IsLiveDanmakuFilterActive));
    }

    partial void OnIsLiveDanmakuMedalFilterEnabledChanged(bool value)
    {
        Toolkits.SettingsToolkit.WriteLocalSetting(
            Models.Constants.SettingNames.LiveDanmakuMedalFilter,
            value);
        OnPropertyChanged(nameof(IsLiveDanmakuFilterActive));
    }

    /// <summary>
    /// 是否至少开了其中一个弹幕过滤：底栏那颗过滤按钮靠它决定要不要高亮.
    /// </summary>
    public bool IsLiveDanmakuFilterActive
        => IsLiveDanmakuLevelFilterEnabled || IsLiveDanmakuMedalFilterEnabled;

    /// <summary>
    /// 主播头像地址（统一成绝对地址，取不到为空串）.
    /// </summary>
    public string LiveUserAvatarUrl
    {
        get
        {
            var url = _liveDetail?.AnchorAvatar;
            if (string.IsNullOrWhiteSpace(url))
            {
                return string.Empty;
            }

            var value = url.Trim();
            if (value.StartsWith("//", StringComparison.Ordinal))
            {
                value = "https:" + value;
            }

            return Uri.TryCreate(value, UriKind.Absolute, out _) ? value : string.Empty;
        }
    }

    /// <summary>
    /// 主播头像.
    /// </summary>
    public Microsoft.UI.Xaml.Media.ImageSource? LiveUserAvatar
        => string.IsNullOrEmpty(LiveUserAvatarUrl)
            ? null
            : new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(LiveUserAvatarUrl));

    /// <summary>
    /// 主播头像地址（给 BasicCoverImage 用，走它自带的 Shimmer 加载态）.
    /// </summary>
    public Uri? LiveUserAvatarUri
        => Uri.TryCreate(LiveUserAvatarUrl, UriKind.Absolute, out var uri) ? uri : null;

    /// <summary>
    /// 当前直播间 id（给表情面板用）.
    /// </summary>
    public string LiveRoomIdText => LiveRoomId;

    /// <summary>
    /// 当前登录态 cookie（给表情面板用）.
    /// </summary>
    public string LiveCookieText => GetCookieString();

    /// <summary>
    /// 关注按钮文本.
    /// </summary>
    public string FollowButtonText => IsLiveUserFollowed ? "已关注" : "关注";

    /// <summary>
    /// 画质与线路文本.
    /// </summary>
    public string LiveQualityAndLineText => $"{LiveQualityText} · {LiveLineText}";

    /// <summary>
    /// 钱包余额文本.
    /// </summary>
    public string LiveWalletText => $"金瓜子 {LiveGoldText} · 银瓜子 {LiveSilverText}";

    [RelayCommand]
    private void SwitchLiveTab(int index)
    {
        if (index is >= 0 and <= 2)
        {
            LivePanelTab = index;
        }
    }

    partial void OnIsLiveUserFollowedChanged(bool value) => OnPropertyChanged(nameof(FollowButtonText));

    partial void OnLiveQualityTextChanged(string value) => OnPropertyChanged(nameof(LiveQualityAndLineText));

    partial void OnLiveLineTextChanged(string value) => OnPropertyChanged(nameof(LiveQualityAndLineText));

    partial void OnLiveGoldTextChanged(string value) => OnPropertyChanged(nameof(LiveWalletText));

    partial void OnLiveSilverTextChanged(string value) => OnPropertyChanged(nameof(LiveWalletText));

    private async Task ConnectLiveAsync(CancellationToken cancellationToken)
    {
        if (_snapshot?.Live is not null)
        {
            LiveTitle = _snapshot.Live.Identifier.Title;
            LiveUser = _snapshot.Live.User;

            // 快照里的 Relation 不一定带得回来（常常是 Unknown），
            // 面板上的关注按钮要靠它决定实心/空心，所以主动查一次.
            IsLiveUserFollowed = _snapshot.Live.Relation is UserRelationStatus.Following or UserRelationStatus.Friends or UserRelationStatus.SpeciallyFollowed;
            _ = RefreshLiveFollowStateAsync();
        }

        if (string.IsNullOrEmpty(LiveRoomId))
        {
            return;
        }

        _liveCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _liveCancellationTokenSource.Token;

        await LoadLiveRoomInfoAsync(token);
        await LoadLiveListsAsync(token);
        await LoadLiveEmotesAsync(token);
        _ = EnsureLiveTitlesLoadedAsync();
        // 与 WebSocket 建连并发跑，避免历史补屏慢 1~2 秒拖慢实时弹幕首屏；回来后插入顶部并去重.
        _ = LoadRecentLiveDanmakuAsync(token);
        await ConnectLiveDanmakuAsync(token);
        StartUptimeTimer();
    }

    private async Task LoadLiveRoomInfoAsync(CancellationToken token)
    {
        var cookie = GetCookieString();
        var detail = await LiveRoomApi.GetRoomDetailAsync(LiveRoomId, cookie, logger);
        if (detail is null)
        {
            LiveStatusText = "直播间信息获取失败";
            return;
        }

        _liveDetail = detail;
        OnPropertyChanged(nameof(LiveUserAvatarUrl));
        OnPropertyChanged(nameof(LiveUserAvatar));
        OnPropertyChanged(nameof(LiveUserAvatarUri));
        if (!string.IsNullOrEmpty(detail.Title))
        {
            LiveTitle = detail.Title;
        }

        // 从开播通知点进来的快照只带房间号，主播信息是空的，面板会显示"未开播"；
        // 用刚拿到的房间详情补全，省得再发一次请求.
        if ((LiveUser is null || string.IsNullOrEmpty(LiveUser.Name)) && !string.IsNullOrEmpty(detail.AnchorName))
        {
            var avatar = Uri.TryCreate(detail.AnchorAvatar, UriKind.Absolute, out var avatarUri)
                ? new Richasy.BiliKernel.Models.Appearance.BiliImage(avatarUri)
                : default!;
            LiveUser = new UserProfile(detail.AnchorUid.ToString(), detail.AnchorName, avatar);
            logger.LogInformation("直播：用房间详情补全主播信息 {Name}", detail.AnchorName);
        }

        LiveOnlineText = FormatCount(detail.Online);
        if (detail.FansCount > 0)
        {
            LiveFansText = detail.FansCount.ToString("N0");
        }
        else
        {
            // 直播间详情偶尔不带粉丝数（接口失败时就是 0），单独问一次关注关系.
            _ = FillFansCountAsync(detail.AnchorUid.ToString(), logger);
        }
        if (detail.StartTime > 0)
        {
            _liveUptimeBase = DateTimeOffset.FromUnixTimeSeconds(detail.StartTime);
        }

        UpdateUptime();

        // 画质与线路.
        var options = await LiveRoomApi.GetStreamOptionsAsync(LiveRoomId, cookie, logger);
        LiveStreamOptions.Clear();
        foreach (var option in options)
        {
            LiveStreamOptions.Add(new LiveStreamOptionViewModel(option));
        }

        logger.LogInformation("直播间 {Room} 在线 {Online}，可选流 {Count} 条", LiveRoomId, LiveOnlineText, LiveStreamOptions.Count);

        var current = LiveStreamOptions.FirstOrDefault();
        if (current is not null)
        {
            SelectedLiveStream = current;
            LiveQualityText = current.QualityText;
            LiveLineText = current.LineText;
            UpdateLiveStreamSelection(current);
        }
    }

    private async Task LoadLiveListsAsync(CancellationToken token)
    {
        var cookie = GetCookieString();
        var anchorUid = _liveDetail?.AnchorUid ?? 0;
        if (anchorUid == 0)
        {
            anchorUid = await LiveRoomApi.GetAnchorUidAsync(LiveRoomId, cookie, logger);
        }
        try
        {
            var ranks = await LiveRoomApi.GetGoldRankAsync(LiveRoomId, anchorUid, cookie, logger);
            LiveRanks.Clear();
            foreach (var item in ranks)
            {
                LiveRanks.Add(new LiveRankItemViewModel(item));
            }

            var guards = await LiveRoomApi.GetGuardListAsync(LiveRoomId, anchorUid, cookie, logger);
            LiveGuards.Clear();
            foreach (var item in guards)
            {
                LiveGuards.Add(new LiveGuardItemViewModel(item));
            }

            var giftBag = await LiveRoomApi.GetGiftBagAsync(LiveRoomId, cookie, logger);
            LiveGiftBag.Clear();
            foreach (var item in giftBag)
            {
                LiveGiftBag.Add(item);
            }

            var (gold, silver) = await LiveRoomApi.GetWalletAsync(cookie, logger);
            LiveGoldText = gold.ToString("N0");
            LiveSilverText = silver.ToString("N0");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "加载直播榜单失败");
        }

        await Task.CompletedTask;
    }

    private async Task ConnectLiveDanmakuAsync(CancellationToken token)
    {
        try
        {
            StartLiveDanmakuPump();
            _liveClient = new LiveDanmakuClient();
            _liveClient.MessageReceived += OnLiveMessageReceived;
            _liveClient.StateChanged += OnLiveStateChanged;
            _liveClient.PopularityChanged += OnLivePopularityChanged;
            await _liveClient.ConnectAsync(LiveRoomId, GetCookieString(), GetMyUid(), logger);
        }
        catch (Exception ex)
        {
            LiveStatusText = "弹幕连接失败";
            logger.LogWarning(ex, "直播弹幕连接失败.");
        }
    }

    private void OnLiveMessageReceived(object? sender, (string Command, JsonElement Data) e)
    {
        // 命令 = 冒号前那段。原来 `Split(':')[0]` 会把整条命令按冒号切完再只留第一个：
        // 一条 `DANMU_MSG:4:0:2:2:2:0` 要白扔 7 个子串 + 1 个 string[]（每条消息都发生），
        // 这里只定位冒号再切一刀，每条消息只剩 1 个子串.
        var command = e.Command;
        var separator = command.IndexOf(':', StringComparison.Ordinal);
        var cmd = separator < 0 ? command : command[..separator];

        // 表情弹幕样本：原来在这里对每条 DANMU_MSG 跑 `GetRawText()`（整棵 JSON 子树物化成
        // 1–2KB 的 UTF-16）再做两次 Contains 找表情——密集房 50–100 条/秒就是 60–120KB/s 纯垃圾。
        // 判定挪到 default 分支里解析器算出的 EmoteUrl 上（LiveMessageParser 已经读过
        // emoticon_unique/url），只有真的带表情的那几条才物化一次给日志用.

        if (_loggedRaw.Add(cmd))
        {
            var raw = e.Data.GetRawText();
            logger.LogInformation("弹幕原始样本 {Cmd}：{Raw}", cmd, raw.Length > 700 ? raw[..700] : raw);
        }

        switch (cmd)
        {
            case "WATCHED_CHANGE":
                // 「x 人看过」这种累计观看数，跟直播间人气不是一个口径，留着不用.
                break;
            case "ONLINE_RANK_COUNT":
                // 这是榜单里的人数（高能榜/在线榜），不是直播间人气，不去覆盖 LiveOnlineText，否则数字来回跳.
                break;
            case "ROOM_REAL_TIME_MESSAGE_UPDATE":
                var fans = ReadProp(e.Data, "data", "fans");
                if (!string.IsNullOrEmpty(fans))
                {
                    queue.TryEnqueue(() => LiveFansText = long.TryParse(fans, out var value) ? $"{value:N0}" : fans);
                }

                break;
            case "LIVE":
                queue.TryEnqueue(() => LiveStatusText = "直播中");
                break;
            case "PREPARING":
                queue.TryEnqueue(() => LiveStatusText = "未开播");
                break;
            case "ROOM_CHANGE":
                var title = ReadProp(e.Data, "data", "title");
                if (!string.IsNullOrEmpty(title))
                {
                    queue.TryEnqueue(() => LiveTitle = title);
                }

                break;
            default:
                var item = LiveMessageParser.Parse(e.Command, e.Data);
                if (item is not null)
                {
                    // 表情弹幕样本：判定用解析器已经算好的 EmoteUrl（LiveMessageParser 读过
                    // emoticon_unique 与 url），不再为每条 DANMU_MSG 物化整棵 JSON 子树.
                    // 只有真带表情的少数几条才 GetRawText 一次，日志格式与原实现保持一致.
                    // 与原 Contains 版的一处差别：这里还要求 url 非空（解析器只在这种情况下
                    // 才置 EmoteUrl），也就是「有表情但没 url」的畸形节点不再进样本——那种节点
                    // 本来也画不出表情图.
                    if (item.EmoteUrl is { Length: > 0 })
                    {
                        var emoteRaw = e.Data.GetRawText();
                        logger.LogInformation("表情弹幕样本：{Raw}", emoteRaw.Length > 1200 ? emoteRaw[..1200] : emoteRaw);
                    }

                    // 高密度事件：只做非阻塞入队，由 pump 合并成批再上 UI 线程。
                    // WS 接收回调里绝不 await/阻塞；队列满时丢最旧的普通消息（关键事件不在此列）.
                    _liveDanmakuChannel.TryWrite(item);
                }

                break;
        }
    }

    private void StartLiveDanmakuPump()
    {
        StopLiveDanmakuPump();
        var cts = new CancellationTokenSource();
        _liveDanmakuPumpCts = cts;
        _ = PumpLiveDanmakuAsync(cts.Token);
    }

    private void StopLiveDanmakuPump()
    {
        try
        {
            _liveDanmakuPumpCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经停过：忽略.
        }
        finally
        {
            _liveDanmakuPumpCts?.Dispose();
            _liveDanmakuPumpCts = null;
        }

        // 上一场的积压别带进下一场.
        while (_liveDanmakuChannel.Reader.TryRead(out _))
        {
        }

        var metrics = _liveDanmakuChannel.Snapshot();
        if (metrics.Dropped > 0)
        {
            logger.LogDebug("直播互动队列统计：累计入队 {Enqueued}，满丢弃 {Dropped}", metrics.Enqueued, metrics.Dropped);
        }
    }

    /// <summary>
    /// 直播消息批处理泵：等第一条 → 开 30ms 合并窗 → 一次取最多 128 条 → 一次上 UI 线程.
    /// <para>普通弹幕从「每条一次 Dispatcher enqueue + 一次集合变更」变成「每批一次」，
    /// 密集房 50~100 条/秒时 UI 线程的调度次数降一个数量级.</para>
    /// </summary>
    private async Task PumpLiveDanmakuAsync(CancellationToken token)
    {
        var reader = _liveDanmakuChannel.Reader;
        var batch = new List<LiveInteractionItem>(128);
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!await reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    break;
                }

                // 合并窗：短到肉眼无感（30ms），长到能把同一波消息收进一批.
                await Task.Delay(30, token).ConfigureAwait(false);
                batch.Clear();
                while (batch.Count < 128 && reader.TryRead(out var item))
                {
                    batch.Add(item);
                }

                if (batch.Count == 0)
                {
                    continue;
                }

                var snapshot = batch.ToArray();
                queue.TryEnqueue(() => AppendLiveInteractionBatch(snapshot));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "直播互动消息批处理泵结束");
        }
    }

    private void AppendLiveInteractionBatch(IReadOnlyList<LiveInteractionItem> items)
    {
        var added = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (ShouldFilterLiveDanmaku(item))
            {
                continue;
            }

            if (string.IsNullOrEmpty(item.TitleIconUrl) && !string.IsNullOrEmpty(item.UserTitleId))
            {
                item.TitleIconUrl = ResolveLiveTitleUrl(item.UserTitleId);
            }

            LiveInteractions.Add(new LiveInteractionViewModel(item));
            added++;
        }

        if (added > 0)
        {
            var overflow = LiveInteractions.Count - 200;
            for (var i = 0; i < overflow; i++)
            {
                LiveInteractions.RemoveAt(0);
            }
        }
    }

    private void OnLiveStateChanged(object? sender, string state)
        => queue.TryEnqueue(() => LiveStatusText = state);

    private void OnLivePopularityChanged(object? sender, int popularity)
        => queue.TryEnqueue(() => LiveOnlineText = FormatCount(popularity));

    private void AppendLiveInteraction(LiveInteractionItem item)
    {
        if (ShouldFilterLiveDanmaku(item))
        {
            return;
        }

        LiveInteractions.Add(new LiveInteractionViewModel(item));
        while (LiveInteractions.Count > 200)
        {
            LiveInteractions.RemoveAt(0);
        }
    }

    /// <summary>
    /// 按用户设置过滤弹幕。只对普通弹幕生效：礼物、醒目留言、上舰、进场这些
    /// 没有粉丝牌也不代表等级低，过滤掉反而丢信息.
    /// </summary>
    private bool ShouldFilterLiveDanmaku(LiveInteractionItem item)
    {
        if (item.Kind != LiveInteractionKind.Danmaku)
        {
            return false;
        }

        // 播放器里的临时开关，或设置页的全局「屏蔽低等级用户」任一开启都生效.
        // 等级判据放前面：`UserLevelFilter.IsEnabled` 每次都是一次服务定位器 + WinRT 本地设置读取
        // （Services/UserLevelFilter.cs:21 → Toolkits/SettingsToolkit.cs:22，无缓存层），
        // 而这条消息路径是「每条弹幕一次」。三个操作数都没有副作用，换顺序不影响结果，
        // 但等级 3 及以上（以及接口没给等级的 0）就不用再去碰设置了.
        if (item.UserLevel > 0 && item.UserLevel < 3
            && (IsLiveDanmakuLevelFilterEnabled || Services.UserLevelFilter.IsEnabled))
        {
            return true;
        }

        if (IsLiveDanmakuMedalFilterEnabled && string.IsNullOrEmpty(item.MedalName))
        {
            return true;
        }

        return false;
    }

    private void StartUptimeTimer()
    {
        _liveUptimeTimer ??= queue.CreateTimer();
        _liveUptimeTimer.Interval = TimeSpan.FromSeconds(1);
        _liveUptimeTimer.Tick -= OnLiveUptimeTick;
        _liveUptimeTimer.Tick += OnLiveUptimeTick;
        _liveUptimeTimer.Start();
    }

    private void OnLiveUptimeTick(DispatcherQueueTimer sender, object args) => UpdateUptime();

    private void UpdateUptime()
    {
        UpdateLiveLatency();
        if (_liveUptimeBase == DateTimeOffset.MinValue)
        {
            LiveUptimeText = "00:00:00";
            return;
        }

        var span = DateTimeOffset.Now - _liveUptimeBase;
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        LiveUptimeText = $"{(int)span.TotalHours:D2}:{span.Minutes:D2}:{span.Seconds:D2}";
    }

    private string GetCookieString()
        => this.Get<IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;

    private long GetMyUid()
        => this.Get<AccountViewModel>().MyProfile?.User?.Id is var id && long.TryParse(id, out var value) ? value : 0;

    private static string FormatCount(int value)
    {
        if (value < 10000)
        {
            return value.ToString();
        }

        // 55.0 万这种多余的小数点去掉，55 万 / 4.3 万.
        var wan = value / 10000d;
        return wan % 1 == 0 ? $"{(int)wan} 万" : $"{wan:0.#} 万";
    }

    private static string ReadProp(JsonElement root, string parent, string name)
    {
        if (!root.TryGetProperty(parent, out var node) || node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty,
        };
    }

    /// <summary>
    /// 在播放窗口弹一条提示（直播面板的交互反馈用，比如表情发不出去）.
    /// </summary>
    /// <param name="message">提示文本.</param>
    /// <param name="isError">是否错误提示.</param>
    internal void ShowPlayerTip(string message, bool isError = false)
        => Window?.ShowTip(message, isError ? InfoType.Error : InfoType.Warning);

    [RelayCommand]
    private async Task SendLiveDanmakuAsync()
    {
        var text = LiveDanmakuInput?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            var cookie = GetCookieString();
            var uid = GetMyUid();

            // 顺序照 biliuwp-lite：先走 App 接口 /api/sendmsg（对表情和特殊字符更宽容），
            // 失败再退网页端 /msg/send，最后才用弹幕连接发（没有回执，只当兜底）.
            var result = await LiveRoomSendApi.SendTextAsync(LiveRoomId, text, uid, cookie, logger);
            var sent = result.Ok;
            if (!sent)
            {
                logger.LogInformation("App 接口发送失败（code={Code} {Message}），改用网页端接口", result.Code, result.Message);
                var csrf = ExtractCookie(cookie, "bili_jct");
                sent = await LiveRoomApi.SendDanmakuAsync(LiveRoomId, text, cookie, csrf, logger);
            }

            if (!sent && _liveClient is not null)
            {
                logger.LogInformation("REST 发送失败，改用弹幕连接发送");
                sent = await _liveClient.SendDanmakuAsync(LiveRoomId, text);
            }

            LiveDanmakuInput = sent ? string.Empty : LiveDanmakuInput;
            LiveStatusText = sent ? "弹幕已发送" : "弹幕发送失败";
            logger.LogInformation("直播弹幕发送：{Text} 结果={Sent}", text, sent);
        }
        catch (Exception ex)
        {
            LiveStatusText = "弹幕发送失败";
            logger.LogWarning(ex, "发送直播弹幕失败.");
        }
    }

    private async Task LoadLiveEmotesAsync(CancellationToken token)
    {
        try
        {
            var cookie = GetCookieString();
            _ = Services.BiliEmoteService.EnsureLoadedAsync(cookie);
            var emotes = await LiveRoomSendApi.GetEmoticonsAsync(LiveRoomId, cookie, logger);
            if ((emotes is null || emotes.Count == 0) && !token.IsCancellationRequested)
            {
                // 回退使用新版 bili-kernel 的表情包接口.
                var kernelEmotes = await this.Get<IPlayerService>().GetLiveEmoticonsAsync(LiveRoomId, token);
                if (kernelEmotes.Count > 0)
                {
                    emotes = kernelEmotes.Select(e => new LiveEmoteItem
                    {
                        Unique = e.Unique,
                        Text = e.Text,
                        Url = e.Url,
                        IsLocked = false,
                    }).ToList();
                }
            }

            if (token.IsCancellationRequested || emotes is null)
            {
                return;
            }

            queue.TryEnqueue(() =>
            {
                LiveEmotes.Clear();
                foreach (var emote in emotes)
                {
                    LiveEmotes.Add(emote);
                    if (!string.IsNullOrWhiteSpace(emote.Text) && !string.IsNullOrWhiteSpace(emote.Url))
                    {
                        Services.Danmaku.DanmakuEmoteCatalog.Register(emote.Text, emote.Url, 1);
                    }
                }
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "加载直播间表情失败");
        }
    }

    private Task EnsureLiveTitlesLoadedAsync()
    {
        lock (LiveTitleLock)
        {
            if (_liveTitleMap is not null)
            {
                return Task.CompletedTask;
            }

            if (_liveTitleLoadTask is { IsCompleted: false } existing)
            {
                return existing;
            }

            // 进程级静态缓存使用独立的 10 秒超时令牌，不绑单房间 token，
            // 防止快速切房时前一个房间取消任务连带拖垮后一个房间.
            _liveTitleLoadTask = LoadLiveTitlesCoreAsync();
            return _liveTitleLoadTask;
        }
    }

    private async Task LoadLiveTitlesCoreAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var titles = await this.Get<IPlayerService>().GetLiveTitlesAsync(cts.Token).ConfigureAwait(false);
            if (titles.Count == 0)
            {
                return;
            }

            var map = new Dictionary<string, string>(titles.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var item in titles)
            {
                if (!string.IsNullOrWhiteSpace(item.Id) && !string.IsNullOrWhiteSpace(item.Url))
                {
                    map[item.Id] = item.Url;
                }
            }

            lock (LiveTitleLock)
            {
                _liveTitleMap = map;
            }

            logger.LogInformation("直播头衔图标表已加载：{Count} 项", map.Count);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            logger.LogDebug("加载直播头衔列表超时（10s）");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "加载直播头衔列表失败");
        }
        finally
        {
            lock (LiveTitleLock)
            {
                if (_liveTitleMap is null)
                {
                    _liveTitleLoadTask = null;
                }
            }
        }
    }

    private static string ResolveLiveTitleUrl(string? titleId)
    {
        if (string.IsNullOrWhiteSpace(titleId))
        {
            return string.Empty;
        }

        lock (LiveTitleLock)
        {
            return _liveTitleMap is not null && _liveTitleMap.TryGetValue(titleId, out var url)
                ? url
                : string.Empty;
        }
    }

    private async Task LoadRecentLiveDanmakuAsync(CancellationToken token)
    {
        if (_snapshot?.Live is null)
        {
            return;
        }

        try
        {
            var history = await this.Get<IPlayerService>().GetRecentLiveDanmakuAsync(_snapshot.Live.Identifier, token);
            if (token.IsCancellationRequested || history.Count == 0)
            {
                return;
            }

            var items = new List<LiveInteractionItem>(history.Count);
            foreach (var d in history)
            {
                var level = d.UserLevelNumber > 0
                    ? d.UserLevelNumber
                    : (int.TryParse(d.UserLevel, out var parsedLevel) ? parsedLevel : 0);
                var medalLevel = int.TryParse(d.MedalLevel, out var parsedMedalLevel) ? parsedMedalLevel : 0;

                if (d.Emotes is { Count: > 0 })
                {
                    foreach (var pair in d.Emotes)
                    {
                        if (!string.IsNullOrWhiteSpace(pair.Value.Url))
                        {
                            Services.Danmaku.DanmakuEmoteCatalog.Register(pair.Key, pair.Value.Url, 2);
                        }
                    }
                }

                items.Add(new LiveInteractionItem
                {
                    Kind = LiveInteractionKind.Danmaku,
                    Command = "DANMU_MSG_HISTORY",
                    UserName = d.UserName,
                    Avatar = d.UserFace ?? string.Empty,
                    Text = d.Text,
                    UserLevel = level,
                    MedalName = d.MedalName ?? string.Empty,
                    MedalLevel = medalLevel,
                    MedalGuardIcon = d.MedalGuardIcon ?? string.Empty,
                    MedalColorStart = d.MedalColorStart ?? string.Empty,
                    MedalColorEnd = d.MedalColorEnd ?? string.Empty,
                    MedalTextColor = d.MedalTextColor ?? string.Empty,
                    NameColor = d.NameColor ?? string.Empty,
                    UserTitleId = d.UserTitleId ?? string.Empty,
                    TitleIconUrl = ResolveLiveTitleUrl(d.UserTitleId),
                    GuardLevel = d.GuardLevel,
                    IsAdmin = d.IsAdmin,
                    IsHistory = true,
                    Time = DateTimeOffset.Now,
                });
            }

            queue.TryEnqueue(() => PrependHistoryLiveInteractions(items));
            logger.LogInformation("直播进房补屏完成：{Room} 加载历史弹幕 {Count} 条", LiveRoomId, items.Count);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "直播进房补屏失败：{Room}", LiveRoomId);
        }
    }

    private void PrependHistoryLiveInteractions(IReadOnlyList<LiveInteractionItem> items)
    {
        // 并发回填：对已在 WS 里先到达的同用户同文本消息去重，并把历史消息插在实时消息之前.
        var existingKeys = new HashSet<(string User, string Text)>();
        for (var i = 0; i < LiveInteractions.Count; i++)
        {
            var existing = LiveInteractions[i];
            if (existing.Kind == LiveInteractionKind.Danmaku)
            {
                existingKeys.Add((existing.UserName, existing.Text));
            }
        }

        var insertIndex = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (ShouldFilterLiveDanmaku(item))
            {
                continue;
            }

            var userName = string.IsNullOrEmpty(item.UserName) ? "匿名" : item.UserName;
            if (!existingKeys.Add((userName, item.Text)))
            {
                continue;
            }

            if (string.IsNullOrEmpty(item.TitleIconUrl) && !string.IsNullOrEmpty(item.UserTitleId))
            {
                item.TitleIconUrl = ResolveLiveTitleUrl(item.UserTitleId);
            }

            LiveInteractions.Insert(insertIndex++, new LiveInteractionViewModel(item));
        }

        var overflow = LiveInteractions.Count - 200;
        for (var i = 0; i < overflow; i++)
        {
            LiveInteractions.RemoveAt(0);
        }
    }

    /// <summary>
    /// 发送表情弹幕.
    /// </summary>
    /// <param name="emote">表情.</param>
    [RelayCommand]
    private async Task SendLiveEmoteAsync(LiveEmoteItem? emote)
    {
        if (emote is null)
        {
            return;
        }

        if (emote.IsLocked)
        {
            LiveStatusText = "这个表情还没解锁";
            logger.LogInformation("表情未解锁，跳过发送：{Unique}", emote.Unique);
            return;
        }

        try
        {
            var result = await LiveRoomSendApi.SendEmoteAsync(LiveRoomId, emote, GetMyUid(), GetCookieString(), logger);
            LiveStatusText = result.Ok ? "表情已发送" : $"表情发送失败（{result.Code}）";
            logger.LogInformation("直播表情发送：{Unique} 结果={Ok} code={Code}", emote.Unique, result.Ok, result.Code);
            if (result.Ok)
            {
                queue.TryEnqueue(() => IsLiveEmotePanelVisible = false);
            }
        }
        catch (Exception ex)
        {
            LiveStatusText = "表情发送失败";
            logger.LogWarning(ex, "发送直播表情失败.");
        }
    }

    /// <summary>
    /// 展开/收起表情面板.
    /// </summary>
    [RelayCommand]
    private void ToggleLiveEmotePanel() => IsLiveEmotePanelVisible = !IsLiveEmotePanelVisible;

    [RelayCommand]
    private void SwitchLiveDanmaku() => IsLiveDanmakuVisible = !IsLiveDanmakuVisible;

    [RelayCommand]
    private async Task RefreshLiveInfoAsync()
    {
        var token = _liveCancellationTokenSource?.Token ?? CancellationToken.None;
        await LoadLiveRoomInfoAsync(token);
        await LoadLiveListsAsync(token);
    }

    [RelayCommand]
    private async Task SwitchLiveStreamAsync(LiveStreamOptionViewModel? option)
    {
        if (option is null)
        {
            return;
        }

        SelectedLiveStream = option;
        LiveQualityText = option.QualityText;
        LiveLineText = option.LineText;
        UpdateLiveStreamSelection(option);
        if (_sourceResolver is Resolvers.LiveMediaSourceResolver liveResolver)
        {
            liveResolver.UseUrl(option.Url);
            // 走守卫：Player.ReplayAsync 内部是 Client.PlayAsync（线程池闭包），
            // 关窗/换源时句柄被销毁会让闭包撞悬空句柄（t94）。
            await ReplayClientAsync("直播换源重放");
        }
    }

    private void UpdateLiveStreamSelection(LiveStreamOptionViewModel? selected)
    {
        foreach (var item in LiveStreamOptions)
        {
            item.IsSelected = selected is not null
                && item.Quality == selected.Quality
                && item.LineIndex == selected.LineIndex;
        }
    }

    /// <summary>
    /// 主动查一次关注关系：直播快照里的 Relation 常常是 Unknown，
    /// 只靠它会让已关注的 UP 也显示成没关注.
    /// </summary>
    private async Task RefreshLiveFollowStateAsync()
    {
        if (LiveUser is null)
        {
            return;
        }

        try
        {
            var state = await this.Get<IRelationshipService>().GetRelationshipAsync(LiveUser.Id);
            var followed = state is UserRelationStatus.Following or UserRelationStatus.Friends or UserRelationStatus.SpeciallyFollowed;
            if (followed != IsLiveUserFollowed)
            {
                IsLiveUserFollowed = followed;
            }

            logger.LogInformation("直播关注状态查询：{User} → {State}", LiveUser.Name, state);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "查询直播关注状态失败，沿用快照里的值");
        }
    }

    [RelayCommand]
    private async Task ToggleLiveFollowAsync()
    {
        if (LiveUser is null)
        {
            return;
        }

        try
        {
            var service = this.Get<IRelationshipService>();
            if (IsLiveUserFollowed)
            {
                await service.UnfollowUserAsync(LiveUser.Id, default);
            }
            else
            {
                await service.FollowUserAsync(LiveUser.Id, default);
            }

            IsLiveUserFollowed = !IsLiveUserFollowed;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "切换直播关注状态失败.");
        }
    }

    private static string ExtractCookie(string cookie, string name)
    {
        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var index = part.IndexOf('=');
            if (index > 0 && part[..index].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return part[(index + 1)..];
            }
        }

        return string.Empty;
    }

    private void StopLive()
    {
        try
        {
            _liveCancellationTokenSource?.Cancel();
            if (_liveClient is not null)
            {
                _liveClient.MessageReceived -= OnLiveMessageReceived;
                _liveClient.StateChanged -= OnLiveStateChanged;
                _liveClient.PopularityChanged -= OnLivePopularityChanged;
                _ = _liveClient.DisposeAsync();
            }

            _liveUptimeTimer?.Stop();
            StopLiveDanmakuPump();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "关闭直播连接时出错.");
        }
        finally
        {
            _liveCancellationTokenSource?.Dispose();
            _liveClient = null;
            _liveCancellationTokenSource = null;
            LiveInteractions.Clear();
            LiveRanks.Clear();
            LiveGuards.Clear();
            LiveStreamOptions.Clear();
            LiveGiftBag.Clear();
        }
    }
    /// <summary>
    /// 直播开播前清掉着色器与超分：这些滤镜压在直播流上会让视频轨起不来，只剩声音.
    /// </summary>
    /// <returns>任务.</returns>
    private async Task ClearEnhancementsForLiveAsync()
    {
        if (Client is null)
        {
            return;
        }

        try
        {
            await TryInvokeClientAsync(c => c.SetShadersAsync(Array.Empty<string>()), nameof(MpvClient.SetShadersAsync));
            Anime4KMode = Models.Constants.Anime4KMode.None;
            ArtCNNMode = Models.Constants.ArtCNNMode.None;
            Nnedi3Mode = Models.Constants.Nnedi3Mode.None;
            RavuMode = Models.Constants.RavuMode.None;
            VsrScale = Models.Constants.VsrScale.None;
            logger.LogInformation("直播已清空着色器与超分，避免视频轨被滤镜挡掉");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "清空直播着色器失败");
        }
    }
    /// <summary>
    /// 详情里没带粉丝数时，用关注关系接口补一次.
    /// </summary>
    /// <param name="uid">主播 uid.</param>
    /// <param name="logger">日志.</param>
    /// <returns>任务.</returns>
    private async Task FillFansCountAsync(string? uid, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(uid))
        {
            return;
        }

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.bilibili.com/x/relation/stat?vmid={uid}");
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            request.Headers.TryAddWithoutValidation("Referer", "https://live.bilibili.com");
            var cookie = GetCookieString();
            if (!string.IsNullOrWhiteSpace(cookie))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            using var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            using var document = await System.Text.Json.JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            if (document.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("follower", out var follower)
                && follower.TryGetInt64(out var value)
                && value > 0)
            {
                LiveFansText = value.ToString("N0");
                logger.LogInformation("直播粉丝数已补充：{Fans}", LiveFansText);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "补充直播粉丝数失败");
        }
    }
}





