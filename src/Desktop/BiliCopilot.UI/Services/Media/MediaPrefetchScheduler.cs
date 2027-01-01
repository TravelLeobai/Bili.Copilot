// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services.Events;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using Microsoft.Extensions.Logging;
using Windows.Networking.Connectivity;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 预取调度器：把「页面看到的卡片」翻译成「现在该给谁预取多少字节」。
/// <para>
/// 它负责策略，真正搬字节的是 <see cref="MediaPrefetchService"/>：
/// <list type="bullet">
/// <item>视口哨兵每次滚动都调 <see cref="UpdateCandidates"/>；</item>
/// <item>内部 500ms 防抖（<see cref="MediaPrefetchPriorityGate"/>），快速滚动期间不发请求；</item>
/// <item>排序：悬停 / 焦点 / 刚点开 &gt; 可见面积 &gt; 停留时间 &gt; 下一屏 &gt; 刚滚出（保留 30s）；</item>
/// <item>页面关闭调 <see cref="DetachViewport"/>：取消该页全部预取并释放登记；</item>
/// <item>设置项（秒数 / 并发 / 预算 / 保留期 / 计量网络 / 播放中暂停）每次调度现读，改完下一次滚动就生效。</item>
/// </list>
/// </para>
/// </summary>
internal sealed partial class MediaPrefetchScheduler : IDisposable
{
    /// <summary>
    /// 一次最多排几张卡进预取计划.
    /// <para>
    /// 原来取 6：一屏 16 张卡只有 6 张能拿到角标，剩下 10 张要再滚一下才会被评估，
    /// 用户看到的是「一屏里一半卡片没有角标」。6 是当年按「并发也别太多」拍的，
    /// 但这里限的是<b>本轮排进计划的总数</b>，不是并发 —— 并发由
    /// <c>MediaPrefetchOptions.MaxConcurrent</c> 按批控制（默认每批 2 张）。
    /// 取 24 覆盖一屏（16~20 张）再多一点余量，滚动时才不会有角标突然补齐的跳变.
    /// </para>
    /// </summary>
    public const int MaxCandidatesPerRun = 24;

    private readonly ILogger<MediaPrefetchScheduler> _logger;
    private readonly MediaPreResolver _resolver;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, OwnerState> _owners = new(StringComparer.Ordinal);

    /// <summary>
    /// 进程级已完成预取台账（跨视口清理、跨页面切换保留）。
    /// 滚动离开超过保留期后释放 proxy 目标注册，但保留这里记录的已完成秒数与字节身份，
    /// 滚回来时先核对缓存仍存活，直接标「已预取」且不再重复解析地址或重拉字节。
    /// </summary>
    private readonly Dictionary<string, CompletedRecord> _completedLedger = new(StringComparer.Ordinal);

    /// <summary>解析失败或 0 字节的短期冷却表（避免反复滚过同一张失败卡时不停打接口）.</summary>
    private readonly Dictionary<string, long> _failedLedger = new(StringComparer.Ordinal);

    private const int MaxCompletedLedgerEntries = 512;
    private static readonly long FailureCooldownMs = (long)TimeSpan.FromMinutes(2).TotalMilliseconds;

    private MediaPrefetchService? _service;
    private bool _proxyDisabledLogged;
    private bool _evaluatedLogged;
    private bool _unlockSkipLogged;
    private bool _meteredSkipLogged;
    private int _disposed;

    /// <summary>上一次记日志时的「本轮排入张数」，用于把取证日志压成变化时才写.</summary>
    private int _lastWantedCount = -1;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediaPrefetchScheduler"/> class.
    /// </summary>
    /// <param name="resolver">预解析链路.</param>
    /// <param name="logger">日志.</param>
    public MediaPrefetchScheduler(MediaPreResolver resolver, ILogger<MediaPrefetchScheduler> logger)
    {
        _resolver = resolver;
        _logger = logger;
    }

    /// <summary>
    /// 预取是否真的会工作：设置里的「预取」开关 + 「媒体字节缓存代理」开关都得开.
    /// </summary>
    /// <summary>
    /// 卡片角标状态（动态页视频卡片右上角那个胶囊）.
    /// </summary>
    public enum MediaPrefetchBadgeState
    {
        /// <summary>没有状态（不在预取计划里）.</summary>
        None = 0,

        /// <summary>已排进队列，还没开始拉.</summary>
        Waiting = 1,

        /// <summary>正在拉字节.</summary>
        Running = 2,

        /// <summary>计划内的阶段都拉完了.</summary>
        Done = 3,

        /// <summary>失败（解析不到、上游报错等）.</summary>
        Failed = 4,
    }

    /// <summary>
    /// 一张卡片的预取角标快照.
    /// </summary>
    /// <param name="VideoId">视频 id.</param>
    /// <param name="State">状态.</param>
    /// <param name="Percent">进度百分比（0~100；只有 Running 有意义）.</param>
    public readonly record struct MediaPrefetchBadge(string VideoId, MediaPrefetchBadgeState State, int Percent);

    /// <summary>
    /// 卡片角标发生变化（可能在后台线程触发，订阅方自己切回 UI 线程）.
    /// </summary>
    public event Action<MediaPrefetchBadge>? BadgeChanged;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, MediaPrefetchBadge> _badges = new(StringComparer.Ordinal);

    /// <summary>
    /// 取某个视频当前的预取角标状态.
    /// </summary>
    /// <param name="videoId">视频 id.</param>
    /// <returns>状态；没有记录时返回 <see langword="null"/>.</returns>
    public MediaPrefetchBadge? GetBadge(string videoId)
        => !string.IsNullOrEmpty(videoId) && _badges.TryGetValue(videoId, out var badge) ? badge : null;

    private void UpdateBadge(string videoId, MediaPrefetchBadgeState state, int percent)
    {
        if (string.IsNullOrEmpty(videoId))
        {
            return;
        }

        var clamped = Math.Clamp(percent, 0, 100);
        var badge = new MediaPrefetchBadge(videoId, state, clamped);
        if (_badges.TryGetValue(videoId, out var existing) && existing.Equals(badge))
        {
            return;
        }

        _badges[videoId] = badge;
        try
        {
            BadgeChanged?.Invoke(badge);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "预取：角标更新回调抛异常（忽略）");
        }
    }

    /// <summary>
    /// 预取是否真的会工作：设置里的「预取」开关 + 「媒体字节缓存代理」开关都得开.
    /// </summary>
    public bool IsEnabled
    {
        get
        {
            try
            {
                return SettingsToolkit.ReadLocalSetting(SettingNames.PrefetchEnabled, false) && MediaBufferProxyBridge.IsEnabled;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 正在使用的预取服务（E 做「按时间点空降」时直接拿它）.
    /// </summary>
    public MediaPrefetchService? Service => _service;

    /// <summary>
    /// 视口更新：把当前可见 / 悬停 / 下一屏的卡片交给调度器（每次滚动都调，内部防抖）.
    /// </summary>
    /// <param name="ownerKey">页面级归属键.</param>
    /// <param name="candidates">候选卡片.</param>
    public void UpdateCandidates(string ownerKey, IReadOnlyList<MediaPrefetchCandidate> candidates)
    {
        ArgumentException.ThrowIfNullOrEmpty(ownerKey);
        ArgumentNullException.ThrowIfNull(candidates);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        OwnerState owner;
        lock (_gate)
        {
            if (!_owners.TryGetValue(ownerKey, out owner!))
            {
                owner = new OwnerState();
                owner.Gate.Stabilized += list => OnStabilized(ownerKey, list);
                _owners[ownerKey] = owner;
            }
        }

        owner.Gate.Submit(candidates);
    }

    /// <summary>
    /// 页面关闭 / 切走：取消该页所有预取任务并释放登记.
    /// </summary>
    /// <param name="ownerKey">页面级归属键.</param>
    public void DetachViewport(string ownerKey)
    {
        if (string.IsNullOrEmpty(ownerKey))
        {
            return;
        }

        OwnerState? owner;
        lock (_gate)
        {
            if (!_owners.TryGetValue(ownerKey, out owner))
            {
                return;
            }

            _owners.Remove(ownerKey);
        }

        try
        {
            _ = owner.Cancellation?.CancelAsync();
            owner.Cancellation?.Dispose();
            owner.Cancellation = null;
        }
        catch (Exception ex)
        {
            // 取消/释放阶段的异常忽略：这里只做清理，不能把删除流程打断.
            _logger.LogDebug(ex, "预取：取消 owner 时抛异常，继续清理");
        }

        owner.Gate.Dispose();
        lock (_gate)
        {
            foreach (var (videoId, entry) in owner.Entries)
            {
                SaveCompletedLocked(videoId, entry);
            }
        }

        var released = _service?.ReleaseOwner(ownerKey) ?? 0;
        LogOwnerReleased(_logger, ownerKey, released);
    }

    /// <summary>
    /// 播放开始：把「点击时已有多少缓存」记进日志（这是预取到底有没有用的直接证据）.
    /// </summary>
    /// <param name="videoId">视频 id.</param>
    public void NotifyPlaybackStarting(string? videoId)
    {
        if (string.IsNullOrEmpty(videoId) || !IsEnabled)
        {
            return;
        }

        var service = _service;
        if (service is null)
        {
            return;
        }

        try
        {
            long bytes = 0;
            foreach (var target in service.Targets)
            {
                if (string.Equals(target.Bvid, videoId, StringComparison.Ordinal))
                {
                    bytes += target.GetCachedBytes();
                }
            }

            LogPlaybackStarting(_logger, videoId, bytes, Math.Round(bytes / 1024.0 / 1024.0, 2));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "预取：读取点击时缓存字节失败");
        }
    }

    /// <summary>
    /// 统计快照（F 验收 / 诊断面板用）.
    /// </summary>
    /// <returns>统计；预取没启用时返回 null.</returns>
    public MediaPrefetchStatistics? GetStatistics()
        => _service?.GetStatistics();

    /// <summary>
    /// 状态摘要（一行，诊断用）.
    /// </summary>
    /// <returns>摘要文本.</returns>
    public string GetStatusText()
    {
        var statistics = GetStatistics();
        if (statistics is { } value)
        {
            return value.ToString();
        }

        // 到这里说明预取服务还没建起来（还没被视口事件触发过一次）。
        // 别再统一回一句「未启用」——要把到底是哪个开关没开、还是只是还没触发说清楚，
        // 否则用户开了两个开关也只看到「未启用」，等于把问题藏起来.
        var prefetchOn = ReadBool(SettingNames.PrefetchEnabled, false);
        var proxyOn = MediaBufferProxyBridge.IsEnabled;
        if (!prefetchOn && !proxyOn)
        {
            return "未启用：两个开关都关着（主动预取 + 媒体字节缓存代理）";
        }

        if (!proxyOn)
        {
            return "未启用：只有「媒体字节缓存代理」没开（预取要叠在它上面）";
        }

        if (!prefetchOn)
        {
            return "未启用：「主动预取」没开";
        }

        if (QualityUnlockService.IsEnabled && !ReadBool(SettingNames.PrefetchWhenQualityUnlocked, false))
        {
            return "已启用但不会预取：画质解锁开着（档位可能与本地解析不一致，缓存对不上）；要强制请在「主动预取」里打开「画质解锁时也预取」";
        }

        return "已启用，尚未触发：打开「动态 → 视频」页并滚动一下，视口哨兵会在停稳后开始预取";
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var ownerKey in _owners.Keys.ToArray())
        {
            DetachViewport(ownerKey);
        }

        _service?.Dispose();
        _service = null;
    }

    private static IEnumerable<(MediaPrefetchStage Stage, int Seconds)> BuildStages(int maxSeconds)
    {
        var previous = 0;
        foreach (var stage in new[] { MediaPrefetchStage.Immediate, MediaPrefetchStage.Short, MediaPrefetchStage.Extended })
        {
            var seconds = Math.Min((int)stage, maxSeconds);
            if (seconds <= previous)
            {
                continue;
            }

            previous = seconds;
            yield return (stage, seconds);
        }
    }

    private static int ClampSeconds(int value) => Math.Clamp(value <= 0 ? 5 : value, 1, 60);

    private static bool ReadBool(SettingNames name, bool fallback)
    {
        try
        {
            return SettingsToolkit.ReadLocalSetting(name, fallback);
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private static int ReadInt(SettingNames name, int fallback)
    {
        try
        {
            return SettingsToolkit.ReadLocalSetting(name, fallback);
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    /// <summary>
    /// 计量网络（流量敏感）判断：移动网络 / 计费热点都算.
    /// </summary>
    private static bool IsMeteredNetwork()
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile is null)
            {
                return false;
            }

            var cost = profile.GetConnectionCost();
            return cost.NetworkCostType is NetworkCostType.Fixed or NetworkCostType.Variable;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void OnStabilized(string ownerKey, IReadOnlyList<MediaPrefetchCandidate> candidates)
    {
        _ = EvaluateAsync(ownerKey, candidates);
    }

    private async Task EvaluateAsync(string ownerKey, IReadOnlyList<MediaPrefetchCandidate> candidates)
    {
        OwnerState owner;
        CancellationToken token;
        long generation;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_owners.TryGetValue(ownerKey, out var found))
            {
                return;
            }

            owner = found;
            try
            {
                _ = owner.Cancellation?.CancelAsync();
                owner.Cancellation?.Dispose();
            }
            catch (Exception ex)
            {
                // 旧令牌源的释放失败不影响后面重建.
                _logger.LogDebug(ex, "预取：重建取消令牌时抛异常，继续");
            }

            owner.Cancellation = new CancellationTokenSource();
            token = owner.Cancellation.Token;
            generation = ++owner.Generation;
        }

        try
        {
            if (!IsEnabled)
            {
                LogProxyDisabledOnce();
                return;
            }

            // 第三方解析服务器（画质解锁 / 代理取流）返回的地址与档位和本地 playurl 对不上，
        // 预取的缓存键必然不一致，白拉带宽，这两种情况一律不预取.
        if (ProxiedPlayUrlService.IsEnabled)
        {
            _logger.LogDebug("预取：第三方代理取流已启用，跳过预取");
            return;
        }

            if (QualityUnlockService.IsEnabled && !ReadBool(SettingNames.PrefetchWhenQualityUnlocked, false))
            {
                if (!_unlockSkipLogged)
                {
                    _unlockSkipLogged = true;
                    _logger.LogInformation(
                        "预取：画质解锁开启时不做预取（两次解析可能落在不同档位，缓存对不上）；要强制预取请打开「画质解锁时也预取」");
                }

                return;
            }

            if (ReadBool(SettingNames.PrefetchPauseDuringPlayback, true) && IsPlaybackActive())
            {
                _logger.LogDebug("预取：正在播放，暂停新预取");
                return;
            }

            if (IsMeteredNetwork() && !ReadBool(SettingNames.PrefetchOnMeteredNetwork, false))
            {
                if (!_meteredSkipLogged)
                {
                    _meteredSkipLogged = true;
                    _logger.LogInformation("预取：当前是计量网络（移动网络 / 计费热点），按设置不预取");
                }

                return;
            }

            _meteredSkipLogged = false;

            if (!_evaluatedLogged)
            {
                _evaluatedLogged = true;
                _logger.LogInformation(
                    "预取：开始评估（候选 {Total} 个，可见 {Visible} 个，目标 {Seconds}s）",
                    candidates.Count,
                    candidates.Count(p => p.VisibleRatio > 0),
                    ReadInt(SettingNames.PrefetchSeconds, 5));
            }

            var service = EnsureService(out var reason);
            if (service is null)
            {
                if (!_proxyDisabledLogged)
                {
                    _proxyDisabledLogged = true;
                    _logger.LogWarning("预取：{Reason}", reason);
                }

                return;
            }

            _proxyDisabledLogged = false;
            ApplyLimits(service);

            var maxSeconds = ClampSeconds(ReadInt(SettingNames.PrefetchSeconds, 5));
            var retention = TimeSpan.FromSeconds(Math.Clamp(ReadInt(SettingNames.PrefetchRetentionSeconds, 30), 5, 600));

            // 已经完成且仍在缓存里的卡片直接标「已预取」，不再占用本轮待拉取名额，也不再重启请求.
            var pending = new List<MediaPrefetchCandidate>(candidates.Count);
            foreach (var candidate in candidates)
            {
                if (IsCompletedInCache(candidate, maxSeconds, service))
                {
                    UpdateBadge(candidate.VideoId, MediaPrefetchBadgeState.Done, 100);
                    continue;
                }

                if (IsInFailureCooldown(candidate.VideoId))
                {
                    continue;
                }

                pending.Add(candidate);
            }

            var wanted = pending.Take(MaxCandidatesPerRun).ToList();

            // 并发上限按设置来（默认 2）：分批跑，每批最多 2 张卡，跑完一批再下一批。
            // 这样既不会一大片同时开拉，也比一张一张排队快一倍.
            var parallel = Math.Clamp(service.Options.MaxConcurrent, 1, 4);

            // 角标覆盖面的取证日志：本轮排了几张 / 候选几张 / 每批并发几张。
            // 只在「本轮排进计划的张数」变化时记一行，滚动时不会刷屏.
            if (wanted.Count != _lastWantedCount)
            {
                _lastWantedCount = wanted.Count;
                LogPlanChanged(
                    _logger,
                    wanted.Count,
                    candidates.Count,
                    MaxCandidatesPerRun,
                    parallel,
                    wanted.Count == 0 ? 0 : (wanted.Count + parallel - 1) / parallel);
            }
            if (wanted.Count > 0)
            {
                // Bounded critical work queue: every planned candidate is guaranteed delivery in priority order
                // (never silently dropped), and workers pull the next item immediately instead of stalling on waves.
                var workerCount = Math.Min(parallel, wanted.Count);
                var queue = EventChannelPolicies.CreateCritical<MediaPrefetchCandidate>(
                    wanted.Count,
                    singleReader: workerCount == 1,
                    singleWriter: true);
                foreach (var candidate in wanted)
                {
                    if (!queue.TryWriteStrict(candidate))
                    {
                        break;
                    }
                }

                queue.Complete();

                var aborted = 0;
                var workers = new Task[workerCount];
                for (var w = 0; w < workerCount; w++)
                {
                    workers[w] = RunPrefetchWorkerAsync(queue.Reader, owner, ownerKey, service, maxSeconds, generation, token, () => Volatile.Read(ref aborted) != 0, () => Volatile.Write(ref aborted, 1));
                }

                await Task.WhenAll(workers).ConfigureAwait(false);
                if (Volatile.Read(ref aborted) != 0)
                {
                    return;
                }
            }

            SweepStaleEntries(owner, candidates, retention, service);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "预取：调度异常（不影响播放）");
        }
    }

    private async Task RunPrefetchWorkerAsync(
        System.Threading.Channels.ChannelReader<MediaPrefetchCandidate> reader,
        OwnerState owner,
        string ownerKey,
        MediaPrefetchService service,
        int maxSeconds,
        long generation,
        CancellationToken token,
        Func<bool> isAborted,
        Action markAborted)
    {
        await foreach (var candidate in reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            if (isAborted() || !IsCurrentGeneration(owner, generation))
            {
                markAborted();
                return;
            }

            token.ThrowIfCancellationRequested();
            var cancelled = await PrefetchCandidateAsync(candidate, owner, ownerKey, service, maxSeconds, token, generation).ConfigureAwait(false);
            if (cancelled)
            {
                markAborted();
                return;
            }
        }
    }

    private bool IsCurrentGeneration(OwnerState owner, long generation)
    {
        lock (_gate)
        {
            return generation == owner.Generation;
        }
    }

    private async Task<bool> PrefetchCandidateAsync(
        MediaPrefetchCandidate candidate,
        OwnerState owner,
        string ownerKey,
        MediaPrefetchService service,
        int maxSeconds,
        CancellationToken token,
        long generation)
    {
        var entry = GetOrCreateEntry(owner, candidate, service, maxSeconds);

        if (entry.CompletedSeconds >= maxSeconds && entry.TotalFetchedBytes > 0)
        {
            UpdateBadge(candidate.VideoId, MediaPrefetchBadgeState.Done, 100);
            return false;
        }

        if (entry.VideoTarget is null)
        {
            UpdateBadge(candidate.VideoId, MediaPrefetchBadgeState.Waiting, 0);
            await ResolveAndAttachAsync(entry, ownerKey, service, token).ConfigureAwait(false);
        }

        if (entry.VideoTarget is null)
        {
            MarkFailure(candidate.VideoId);
            UpdateBadge(candidate.VideoId, MediaPrefetchBadgeState.Failed, 0);
            _logger.LogWarning("预取：{VideoId} 解析不出播放地址，跳过（2 分钟内不再重试）", candidate.VideoId);
            return false;
        }

        long fetchedBytes = 0;
        long plannedBytes = 0;
        var stagesRun = 0;
        foreach (var (stage, seconds) in BuildStages(maxSeconds))
        {
            if (entry.CompletedSeconds >= seconds)
            {
                continue;
            }

            token.ThrowIfCancellationRequested();
            stagesRun++;

            // 角标进度：按「这一阶段已拿到的字节 / 目标字节」算，和设置里的目标秒数对齐.
            var progress = new BadgeProgress(percent => UpdateBadge(candidate.VideoId, MediaPrefetchBadgeState.Running, percent));
            var outcome = await service
                .PrefetchAsync(entry.VideoTarget, stage, maxSeconds, token, progress)
                .ConfigureAwait(false);
            if (outcome.Cancelled)
            {
                // 如果已经有阶段落盘或已达标，保留「已预取」或阶段进度，不再无脑清成 None.
                if (entry.CompletedSeconds >= maxSeconds && entry.TotalFetchedBytes > 0)
                {
                    UpdateBadge(candidate.VideoId, MediaPrefetchBadgeState.Done, 100);
                }
                else
                {
                    UpdateBadge(candidate.VideoId, MediaPrefetchBadgeState.None, 0);
                }

                lock (_gate)
                {
                    SaveCompletedLocked(candidate.VideoId, entry);
                }

                _logger.LogInformation("预取：{VideoId} 已取消（滚出视口或候选变化），已保留已完成状态 {Completed}s", candidate.VideoId, entry.CompletedSeconds);
                return true;
            }

            var stageBytes = outcome.ReceivedBytes + outcome.AlreadyCachedBytes;
            fetchedBytes += stageBytes;
            plannedBytes += outcome.TargetBytes;

            if (entry.AudioTarget is not null)
            {
                await service.PrefetchAsync(entry.AudioTarget, stage, maxSeconds, token).ConfigureAwait(false);
            }

            entry.CompletedSeconds = Math.Max(entry.CompletedSeconds, seconds);
            entry.TotalFetchedBytes += stageBytes;

            // 每完成一个阶段立刻写入跨视口台账，滚走再滚回来直接命中.
            lock (_gate)
            {
                SaveCompletedLocked(candidate.VideoId, entry);
            }
        }

        // 这一轮一个阶段都没跑 = 之前已经拉满了（卡片仍可见，评估又跑了一次）。
        // 这种情况什么都不用干、也不能判失败，保持「已预取」.
        if (stagesRun == 0)
        {
            UpdateBadge(candidate.VideoId, MediaPrefetchBadgeState.Done, 100);
            return false;
        }

        // 一个字节都没落进缓存（常见原因：上游 403 / 长度探测失败）就别报「已预取」，
        // 否则角标会骗人。判定用「跨评估累计」的字节数，避免第二轮把已成功的改成失败.
        if (fetchedBytes <= 0 && entry.TotalFetchedBytes <= 0)
        {
            MarkFailure(candidate.VideoId);
            UpdateBadge(candidate.VideoId, MediaPrefetchBadgeState.Failed, 0);
            LogStageFailed(_logger, candidate.VideoId, plannedBytes / 1024 / 1024);
        }
        else
        {
            ClearFailure(candidate.VideoId);
            UpdateBadge(candidate.VideoId, MediaPrefetchBadgeState.Done, 100);
            LogCandidateDone(
                _logger,
                candidate.VideoId,
                fetchedBytes / 1024,
                entry.TotalFetchedBytes / 1024,
                plannedBytes / 1024,
                maxSeconds);
        }

        return false;
    }

    private Entry GetOrCreateEntry(OwnerState owner, MediaPrefetchCandidate candidate, MediaPrefetchService service, int maxSeconds)
    {
        lock (_gate)
        {
            if (!owner.Entries.TryGetValue(candidate.VideoId, out var entry))
            {
                entry = new Entry();
                if (_completedLedger.TryGetValue(candidate.VideoId, out var record)
                    && string.Equals(record.PreferCid, candidate.PreferCid, StringComparison.Ordinal)
                    && record.PreferQuality == candidate.PreferQuality
                    && record.VideoIdentity is { } vidIdentity
                    && service.Proxy.Cache.GetCachedBytes(vidIdentity) > 0)
                {
                    entry.CompletedSeconds = Math.Min(record.CompletedSeconds, maxSeconds);
                    entry.TotalFetchedBytes = record.TotalFetchedBytes;
                }

                owner.Entries[candidate.VideoId] = entry;
            }

            entry.Candidate = candidate;
            entry.LastVisibleTicks = Environment.TickCount64;
            return entry;
        }
    }

    private bool IsCompletedInCache(MediaPrefetchCandidate candidate, int maxSeconds, MediaPrefetchService service)
    {
        CompletedRecord record;
        lock (_gate)
        {
            if (!_completedLedger.TryGetValue(candidate.VideoId, out record))
            {
                return false;
            }
        }

        if (record.CompletedSeconds < maxSeconds
            || record.TotalFetchedBytes <= 0
            || !string.Equals(record.PreferCid, candidate.PreferCid, StringComparison.Ordinal)
            || record.PreferQuality != candidate.PreferQuality
            || record.VideoIdentity is not { } vidIdentity)
        {
            return false;
        }

        if (service.Proxy.Cache.GetCachedBytes(vidIdentity) > 0)
        {
            return true;
        }

        // 缓存确实被淘汰/清空了：摘掉失效记录，允许下次重新预取.
        lock (_gate)
        {
            _completedLedger.Remove(candidate.VideoId);
        }

        return false;
    }

    private void SaveCompletedLocked(string videoId, Entry entry)
    {
        if (string.IsNullOrEmpty(videoId) || entry.CompletedSeconds <= 0 || entry.TotalFetchedBytes <= 0)
        {
            return;
        }

        var videoIdentity = entry.VideoTarget?.Identity;
        if (videoIdentity is null && _completedLedger.TryGetValue(videoId, out var existing))
        {
            videoIdentity = existing.VideoIdentity;
        }

        if (videoIdentity is null)
        {
            return;
        }

        if (_completedLedger.Count >= MaxCompletedLedgerEntries && !_completedLedger.ContainsKey(videoId))
        {
            var oldest = _completedLedger.OrderBy(static p => p.Value.CompletedAtTicks).FirstOrDefault().Key;
            if (!string.IsNullOrEmpty(oldest))
            {
                _completedLedger.Remove(oldest);
            }
        }

        _completedLedger[videoId] = new CompletedRecord(
            entry.CompletedSeconds,
            entry.TotalFetchedBytes,
            entry.Candidate.PreferCid,
            entry.Candidate.PreferQuality,
            videoIdentity,
            Environment.TickCount64);
    }

    private bool IsInFailureCooldown(string videoId)
    {
        lock (_gate)
        {
            if (!_failedLedger.TryGetValue(videoId, out var failedTicks))
            {
                return false;
            }

            if (Environment.TickCount64 - failedTicks < FailureCooldownMs)
            {
                return true;
            }

            _failedLedger.Remove(videoId);
            return false;
        }
    }

    private void MarkFailure(string videoId)
    {
        if (string.IsNullOrEmpty(videoId))
        {
            return;
        }

        lock (_gate)
        {
            _failedLedger[videoId] = Environment.TickCount64;
        }
    }

    private void ClearFailure(string videoId)
    {
        if (string.IsNullOrEmpty(videoId))
        {
            return;
        }

        lock (_gate)
        {
            _failedLedger.Remove(videoId);
        }
    }

    private async Task ResolveAndAttachAsync(Entry entry, string ownerKey, MediaPrefetchService service, CancellationToken token)
    {
        var candidate = entry.Candidate;
        if (candidate.IsPgc)
        {
            // 番剧走另一条解析链（PgcMediaSourceResolver），口径不同，先不预取，避免白拉.
            return;
        }

        if (entry.Resolving)
        {
            return;
        }

        entry.Resolving = true;
        try
        {
            var result = await _resolver.ResolveAsync(candidate.VideoId, candidate.Title, ownerKey, token, candidate.PreferCid, candidate.PreferQuality).ConfigureAwait(false);
            if (result?.VideoSource is null)
            {
                return;
            }

            entry.VideoTarget = service.RegisterTarget(result.VideoSource, result.VideoInfo);
            if (result.AudioSource is not null)
            {
                entry.AudioTarget = service.RegisterTarget(result.AudioSource, result.AudioInfo);
            }

            LogTargetRegistered(_logger, candidate.VideoId, result.Quality, entry.AudioTarget is not null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "预取：解析 {VideoId} 失败，跳过该卡片", candidate.VideoId);
        }
        finally
        {
            entry.Resolving = false;
        }
    }

    /// <summary>
    /// 清理「已经不在视口里、且超过保留期」的目标：取消并释放（远离的卡片不再占缓存）.
    /// </summary>
    private void SweepStaleEntries(OwnerState owner, IReadOnlyList<MediaPrefetchCandidate> wanted, TimeSpan retention, MediaPrefetchService service)
    {
        var visible = new HashSet<string>(wanted.Select(p => p.VideoId), StringComparer.Ordinal);
        List<Entry> stale;
        lock (_gate)
        {
            stale = owner.Entries
                .Where(p => !visible.Contains(p.Key) && Environment.TickCount64 - p.Value.LastVisibleTicks >= retention.TotalMilliseconds)
                .Select(p => p.Value)
                .ToList();
            foreach (var entry in stale)
            {
                SaveCompletedLocked(entry.Candidate.VideoId, entry);
                owner.Entries.Remove(entry.Candidate.VideoId);
            }
        }

        foreach (var entry in stale)
        {
            if (entry.VideoTarget is not null)
            {
                service.ReleaseTarget(entry.VideoTarget);
            }

            if (entry.AudioTarget is not null)
            {
                service.ReleaseTarget(entry.AudioTarget);
            }

            LogEvicted(_logger, retention.TotalSeconds, entry.Candidate.VideoId);
        }
    }

    private MediaPrefetchService? EnsureService(out string reason)
    {
        reason = string.Empty;
        if (!MediaBufferProxyBridge.IsEnabled)
        {
            reason = "「媒体字节缓存代理」没开，预取不会生效（两个开关都需要打开）";
            return null;
        }

        var proxy = MediaBufferProxyBridge.EnsureStarted(_logger);
        if (proxy is null)
        {
            reason = "媒体字节缓存代理启动失败，预取暂不可用";
            return null;
        }

        if (_service is null)
        {
            _service = new MediaPrefetchService(proxy, new MediaPrefetchOptions
            {
                BudgetBytes = Math.Min(256L * 1024 * 1024, MediaRangeCache.GetRecommendedCapacityBytes()),
            })
            {
                Log = LogFromPrefetch,
            };
            var status = _service.GetStatistics();
            _logger.LogInformation(
                "预取：已就绪（预算 {Budget}MiB，并发 {Concurrent}）",
                status.BudgetBytes / 1024 / 1024,
                _service.Options.MaxConcurrent);
        }

        return _service;
    }

    private void ApplyLimits(MediaPrefetchService service)
    {
        service.Options.MaxConcurrent = Math.Clamp(ReadInt(SettingNames.PrefetchMaxConcurrent, 2), 1, 8);
        var budgetMiB = Math.Clamp(ReadInt(SettingNames.PrefetchBudgetMiB, 256), 32, 4096);
        service.Options.BudgetBytes = budgetMiB * 1024L * 1024L;
    }

    private bool IsPlaybackActive()
    {
        try
        {
            return this.Get<AppViewModel>().Players.Count > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void LogProxyDisabledOnce()
    {
        if (_proxyDisabledLogged)
        {
            return;
        }

        _proxyDisabledLogged = true;
        _logger.LogInformation("预取：未启用（需要同时打开「预取」与「媒体字节缓存代理」）");
    }

    private void LogFromPrefetch(MediaProxyLogLevel level, string message)
        => _logger.Log(level switch
        {
            MediaProxyLogLevel.Warning => LogLevel.Warning,
            MediaProxyLogLevel.Error => LogLevel.Error,
            MediaProxyLogLevel.Information => LogLevel.Information,
            _ => LogLevel.Debug,
        }, message);

    // 源生成日志（LoggerMessage）：高频调用点的值类型实参不再逐次装箱/建 params 数组，
    // 级别关闭时（例如默认关闭的 Debug）IsEnabled 判断在生成代码里先返回，连对象都不分配.
    [LoggerMessage(Level = LogLevel.Information, Message = "预取：页面关闭，取消并释放 owner={Owner}（目标 {Count} 条）")]
    private static partial void LogOwnerReleased(ILogger logger, string owner, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "预取：点击 {Bvid} 时已有 {Bytes} 字节缓存（{MiB} MiB）")]
    private static partial void LogPlaybackStarting(ILogger logger, string bvid, long bytes, double mib);

    [LoggerMessage(Level = LogLevel.Information, Message = "预取：本轮排入 {Wanted} 张（候选 {Total} 张，上限 {Cap}），每批并发 {Parallel} 张，共 {Batches} 批")]
    private static partial void LogPlanChanged(ILogger logger, int wanted, int total, int cap, int parallel, int batches);

    [LoggerMessage(Level = LogLevel.Warning, Message = "预取：{VideoId} 阶段跑完但没拿到字节（目标 {Planned}MiB），角标标记为失败")]
    private static partial void LogStageFailed(ILogger logger, string videoId, long planned);

    [LoggerMessage(Level = LogLevel.Information, Message = "预取：{VideoId} 完成，本轮实得 {Fetched}KiB / 累计 {Total}KiB / 目标 {Planned}KiB（阶段上限 {Seconds}s）")]
    private static partial void LogCandidateDone(ILogger logger, string videoId, long fetched, long total, long planned, int seconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "预取：目标登记 {VideoId}（qn={Quality}，{HasAudio}）")]
    private static partial void LogTargetRegistered(ILogger logger, string videoId, int quality, bool hasAudio);

    [LoggerMessage(Level = LogLevel.Debug, Message = "预取：脱离视口超过 {Retention}s，释放 {VideoId}")]
    private static partial void LogEvicted(ILogger logger, double retention, string videoId);


    /// <summary>
    /// 一个页面的调度状态.
    /// </summary>
    private sealed class OwnerState
    {
        public MediaPrefetchPriorityGate Gate { get; } = new(TimeSpan.FromMilliseconds(500));

        public Dictionary<string, Entry> Entries { get; } = new(StringComparer.Ordinal);

        public CancellationTokenSource? Cancellation { get; set; }

        public long Generation { get; set; }
    }

    /// <summary>
    /// 一张卡的调度状态.
    /// </summary>
    private sealed class Entry
    {
        public MediaPrefetchCandidate Candidate { get; set; } = new();

        public MediaPrefetchTarget? VideoTarget { get; set; }

        public MediaPrefetchTarget? AudioTarget { get; set; }

        public long LastVisibleTicks { get; set; }

        public int CompletedSeconds { get; set; }

        /// <summary>
        /// 这条目累计真正拿到的字节（跨多次评估累加）。判「有没有白拉」要看它，
        /// 不能只看单次循环——第二轮评估时各阶段早就完成了，循环一次都不跑，
        /// 单次统计必然是 0，会把「已预取」误判成失败.
        /// </summary>
        public long TotalFetchedBytes { get; set; }

        public bool Resolving { get; set; }
    }

    private readonly record struct CompletedRecord(
        int CompletedSeconds,
        long TotalFetchedBytes,
        string? PreferCid,
        int PreferQuality,
        MediaStreamIdentity? VideoIdentity,
        long CompletedAtTicks);

    /// <summary>
    /// 把 <see cref="MediaPrefetchService"/> 的进度回调换算成角标百分比.
    /// 直接实现 <see cref="IProgress{T}"/>（不用 <c>Progress&lt;T&gt;</c>）：后者会 Post 到构造时的
    /// 同步上下文，而这里是在线程池回调里，没必要绕一圈.
    /// </summary>
    private sealed class BadgeProgress : IProgress<MediaPrefetchProgress>
    {
        private readonly Action<int> _report;

        public BadgeProgress(Action<int> report) => _report = report;

        public void Report(MediaPrefetchProgress value)
        {
            var percent = value.TargetBytes <= 0
                ? 0
                : (int)Math.Clamp(value.CompletedBytes * 100L / value.TargetBytes, 0, 100);
            _report(percent);
        }
    }
}
