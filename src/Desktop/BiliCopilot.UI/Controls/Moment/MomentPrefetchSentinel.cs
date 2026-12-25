// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.Services.Media;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Richasy.BiliKernel.Models.Media;
using Windows.Foundation;

namespace BiliCopilot.UI.Controls.Moment;

/// <summary>
/// 动态/空间页共用的「视口哨兵」：把当前可见卡片算成预取候选交给
/// <see cref="MediaPrefetchScheduler"/>，悬停/焦点提升优先级。
/// <para>
/// 抽成独立类是因为它一开始只挂在用户空间页（<c>UserSpacePageBody</c>）的
/// <c>VideoMomentSpaceControl</c> 上，而用户真正浏览的是「动态 → 视频」页
/// （<c>VideoMomentSectionDetailControl</c>）。结果是：两个开关都打开、统计仍然显示未启用 ——
/// 因为哨兵压根没在那张页面上跑，预取服务从未被创建过。
/// 现在两边都挂同一个实现，避免再各写一份。
/// </para>
/// </summary>
internal sealed class MomentPrefetchSentinel : IDisposable
{
    /// <summary>
    /// 认为是「在窗口里」的最小可见比例（低于它又没悬停/焦点就不预取）.
    /// </summary>
    private const double MinVisibleRatio = 0.02d;

    /// <summary>
    /// 角标要等卡片在窗口里停这么久才允许出现（毫秒）：滚动过程中不闪.
    /// </summary>
    private const int BadgeSettleDelayMs = 400;

    private readonly string _ownerKey;
    private readonly FrameworkElement _root;
    private readonly FrameworkElement _cardRoot;
    private readonly Func<ScrollView?> _scrollHostProvider;
    private readonly MediaPrefetchScheduler? _scheduler;
    private readonly ILogger? _logger;
    private readonly Dictionary<MomentCardControl, CardInteraction> _interactions = new();
    private readonly Dictionary<string, long> _visibleSince = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<MomentCardControl>> _cardsByVideo = new(StringComparer.Ordinal);

    private bool _queued;
    private bool _skippedLogged;
    private string _lastVisibilitySignature = string.Empty;
    private readonly Dictionary<string, MediaPrefetchScheduler.MediaPrefetchBadge> _pendingBadges = new(StringComparer.Ordinal);

    /// <summary>每张卡上一次记过日志的角标档位（进度变化不记，避免刷屏）.</summary>
    private readonly Dictionary<string, MediaPrefetchScheduler.MediaPrefetchBadgeState> _loggedBadgeStates = new(StringComparer.Ordinal);
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _badgeTimer;
    private bool _disposed;

    private MomentPrefetchSentinel(
        string ownerKey,
        FrameworkElement root,
        FrameworkElement cardRoot,
        Func<ScrollView?> scrollHostProvider,
        MediaPrefetchScheduler? scheduler,
        ILogger? logger)
    {
        _ownerKey = ownerKey;
        _root = root;
        _cardRoot = cardRoot;
        _scrollHostProvider = scrollHostProvider;
        _scheduler = scheduler;
        _logger = logger;
    }

    /// <summary>
    /// 挂上一个页面的视口哨兵.
    /// </summary>
    /// <param name="ownerKey">页面级归属键（每张页面一个，别共用）.</param>
    /// <param name="root">页面锚点（取 DispatcherQueue、判断 IsLoaded 用）.</param>
    /// <param name="cardRoot">卡片所在的容器——只在这个子树里找 <c>MomentCardControl</c>；
    /// 传页面主列表而不是整页，就能把「已看过」这类侧栏排除在预取之外.</param>
    /// <param name="scrollHostProvider">滚动宿主；渲染时取，避免构造早于 XAML 初始化.</param>
    /// <param name="scheduler">预取调度器（DI 拿不到时传 null，哨兵空转）.</param>
    /// <param name="logger">日志.</param>
    /// <returns>哨兵实例；调用方在卸载时 Dispose.</returns>
    public static MomentPrefetchSentinel Attach(
        string ownerKey,
        FrameworkElement root,
        FrameworkElement cardRoot,
        Func<ScrollView?> scrollHostProvider,
        MediaPrefetchScheduler? scheduler,
        ILogger? logger)
    {
        var sentinel = new MomentPrefetchSentinel(ownerKey, root, cardRoot, scrollHostProvider, scheduler, logger);
        if (scrollHostProvider() is { } host)
        {
            host.ViewChanged += sentinel.OnViewportChanged;
            host.SizeChanged += sentinel.OnViewportSizeChanged;
        }

        if (scheduler is not null)
        {
            scheduler.BadgeChanged += sentinel.OnBadgeChanged;
        }

        sentinel.QueueEvaluation();
        return sentinel;
    }

    /// <summary>
    /// 列表内容变化后重新算一遍（滚到底补数据、切筛选都会走这里）.
    /// </summary>
    public void QueueEvaluation() => QueuePrefetchEvaluation();

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopBadgeTimer();
        _badgeTimer = null;
        _scheduler?.BadgeChanged -= OnBadgeChanged;
        if (_scrollHostProvider() is { } host)
        {
            host.ViewChanged -= OnViewportChanged;
            host.SizeChanged -= OnViewportSizeChanged;
        }

        foreach (var card in _interactions.Keys.ToArray())
        {
            DetachInteraction(card);
        }

        _interactions.Clear();
        _visibleSince.Clear();
        _scheduler?.DetachViewport(_ownerKey);
    }

    private void OnViewportChanged(ScrollView sender, object e) => QueuePrefetchEvaluation();

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e) => QueuePrefetchEvaluation();

    /// <summary>
    /// 一次滚动会来很多次 ViewChanged，只需要在布局稳定后扫一遍；
    /// 真正的 500ms 防抖在调度器的 Gate 里.
    /// </summary>
    private void QueuePrefetchEvaluation()
    {
        if (_queued || _disposed || _scheduler is null)
        {
            return;
        }

        _queued = true;
        _root.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _queued = false;
            SubmitCandidates();
        });
    }

    private void SubmitCandidates()
    {
        var scheduler = _scheduler;
        if (scheduler is null || _disposed || _scrollHostProvider() is not { } host || !_root.IsLoaded)
        {
            return;
        }

        try
        {
            if (!scheduler.IsEnabled)
            {
                if (!_skippedLogged)
                {
                    _skippedLogged = true;
                    _logger?.LogInformation(
                        "预取：未启用，视口哨兵空转（主动预取={Prefetch}，媒体字节缓存代理={Proxy}）",
                        BiliCopilot.UI.Toolkits.SettingsToolkit.ReadLocalSetting(BiliCopilot.UI.Models.Constants.SettingNames.PrefetchEnabled, false),
                        MediaBufferProxyBridge.IsEnabled);
                }

                return;
            }

            var cards = new List<MomentCardControl>();
            CollectCards(_cardRoot, cards);
            var viewportWidth = host.ViewportWidth;
            var viewportHeight = host.ViewportHeight;
            if (viewportHeight <= 0 || viewportWidth <= 0)
            {
                return;
            }

            var now = Environment.TickCount64;
            var seen = new HashSet<MomentCardControl>();
            var candidates = new List<MediaPrefetchCandidate>(cards.Count);
            var order = 0;
            foreach (var card in cards)
            {
                var viewModel = card.ViewModel;
                if (viewModel is null || !TryGetMedia(viewModel, out var videoId, out var title, out var isPgc))
                {
                    continue;
                }

                seen.Add(card);
                var interaction = EnsureInteraction(card);
                var bounds = GetBoundsInHost(host, card);
                var ratio = GetVisibleRatio(bounds, viewportWidth, viewportHeight);
                var isNextScreen = false;
                if (ratio <= 0 && bounds is { } rect && rect.Top >= viewportHeight)
                {
                    isNextScreen = rect.Top <= viewportHeight * 2;
                }

                if (ratio > 0)
                {
                    if (!_visibleSince.ContainsKey(videoId))
                    {
                        _visibleSince[videoId] = now;
                    }
                }
                else
                {
                    _visibleSince.Remove(videoId);
                }

                // 只预取「当前窗口里真能看见」的卡片：下一屏和滚出去的都不主动拉。
                // 悬停/键盘焦点算例外——用户明显在盯它，即使露得很少也预取。
                if (ratio < MinVisibleRatio && !interaction.IsHovered && !interaction.IsFocused)
                {
                    continue;
                }

                var dwell = ratio > 0 && _visibleSince.TryGetValue(videoId, out var since)
                    ? TimeSpan.FromMilliseconds(now - since)
                    : TimeSpan.Zero;

                candidates.Add(new MediaPrefetchCandidate
                {
                    VideoId = videoId,
                    Title = title,
                    IsPgc = isPgc,
                    VisibleRatio = ratio,
                    IsHovered = interaction.IsHovered,
                    IsFocused = interaction.IsFocused,
                    Index = order++,
                    Dwell = dwell,
                    IsNextScreen = isNextScreen,
                });
            }

            var stale = _interactions.Keys.Where(p => !seen.Contains(p)).ToList();
            foreach (var card in stale)
            {
                DetachInteraction(card);
                _interactions.Remove(card);
            }

            // 上一轮在预取、这一轮已经不在窗口里的卡片：只收起未完成的瞬态角标，保留「已预取」状态.
            var currentIds = new HashSet<string>(candidates.Select(p => p.VideoId), StringComparer.Ordinal);
            foreach (var staleId in _cardsByVideo.Keys.Where(id => !currentIds.Contains(id)).ToList())
            {
                var existing = _scheduler.GetBadge(staleId);
                if (existing is { State: MediaPrefetchScheduler.MediaPrefetchBadgeState.Done })
                {
                    continue;
                }

                foreach (var card in _cardsByVideo[staleId])
                {
                    ApplyBadge(card, null);
                }
            }

            // 候选里已经没有的卡片：待放队列也清掉，否则下次进来会先闪一下旧状态.
            foreach (var staleId in _pendingBadges.Keys.Where(id => !currentIds.Contains(id)).ToList())
            {
                _pendingBadges.Remove(staleId);
            }

            RebuildCardIndex(cards);
            scheduler.UpdateCandidates(_ownerKey, candidates);

            // 只在「可见候选集合发生变化」时记一行，避免滚动时刷屏；
            // 这样日志里能直接看出「当前窗口里到底有几张卡在预取」.
            var visibilitySignature = string.Join(
                ',',
                candidates.Select(p => p.VideoId).OrderBy(p => p, StringComparer.Ordinal));
            if (!string.Equals(visibilitySignature, _lastVisibilitySignature, StringComparison.Ordinal))
            {
                _lastVisibilitySignature = visibilitySignature;
                _logger?.LogInformation(
                    "预取：窗口内候选 {Count} 张（可见 {Visible}，窗口外不预取）",
                    candidates.Count,
                    candidates.Count(p => p.VisibleRatio > 0));
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "预取：视口哨兵计算候选失败");
        }
    }

    /// <summary>
    /// 重建「视频 id → 卡片」索引，并把调度器里现有的角标状态推给卡片.
    /// </summary>
    private void RebuildCardIndex(List<MomentCardControl> cards)
    {
        _cardsByVideo.Clear();
        foreach (var card in cards)
        {
            if (card.ViewModel is not { } viewModel || !TryGetMedia(viewModel, out var videoId, out _, out _))
            {
                ApplyBadge(card, null);
                continue;
            }

            if (!_cardsByVideo.TryGetValue(videoId, out var list))
            {
                list = [];
                _cardsByVideo[videoId] = list;
            }

            list.Add(card);
            ApplyBadge(card, _scheduler?.GetBadge(videoId));
        }
    }

    /// <summary>
    /// 调度器的角标事件（后台线程）→ UI 线程刷卡片.
    /// </summary>
    private void OnBadgeChanged(MediaPrefetchScheduler.MediaPrefetchBadge badge)
    {
        if (_disposed)
        {
            return;
        }

        _root.DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed || !_cardsByVideo.ContainsKey(badge.VideoId))
            {
                return;
            }

            // 角标状态的取证日志：同一张卡只在「档位」变化时记一行
            // （预取 12% → 13% 这种进度变化不记，否则一屏几十张卡会把日志刷满）.
            var previousState = _loggedBadgeStates.TryGetValue(badge.VideoId, out var knownState)
                ? knownState
                : MediaPrefetchScheduler.MediaPrefetchBadgeState.None;
            if (previousState != badge.State)
            {
                _loggedBadgeStates[badge.VideoId] = badge.State;
                _logger?.LogInformation(
                    "预取角标：{VideoId} {From} → {To}（进度 {Percent}%）",
                    badge.VideoId,
                    previousState,
                    badge.State,
                    badge.Percent);
            }

            // 收起的信号立刻生效（不能留半截状态）；已经完成的角标滚回来时立刻显示，不再等 400ms.
            if (badge.State == MediaPrefetchScheduler.MediaPrefetchBadgeState.None)
            {
                _pendingBadges.Remove(badge.VideoId);
                ApplyToCards(badge.VideoId, null);
                return;
            }

            if (badge.State == MediaPrefetchScheduler.MediaPrefetchBadgeState.Done)
            {
                _pendingBadges.Remove(badge.VideoId);
                ApplyToCards(badge.VideoId, badge);
                return;
            }

            _pendingBadges[badge.VideoId] = badge;
            FlushPendingBadges();
        });
    }

    private void ApplyToCards(string videoId, MediaPrefetchScheduler.MediaPrefetchBadge? badge)
    {
        if (!_cardsByVideo.TryGetValue(videoId, out var cards))
        {
            return;
        }

        foreach (var card in cards)
        {
            ApplyBadge(card, badge);
        }
    }

    /// <summary>
    /// 把「已经停稳」的角标放出来；还在滚动中的继续压着，由定时器下一拍再试.
    /// </summary>
    private void FlushPendingBadges()
    {
        if (_disposed || _pendingBadges.Count == 0)
        {
            StopBadgeTimer();
            return;
        }

        var now = Environment.TickCount64;
        foreach (var pair in _pendingBadges.ToList())
        {
            if (!_visibleSince.TryGetValue(pair.Key, out var since)
                || now - since < BadgeSettleDelayMs)
            {
                continue;
            }

            _pendingBadges.Remove(pair.Key);
            ApplyToCards(pair.Key, pair.Value);
        }

        if (_pendingBadges.Count == 0)
        {
            StopBadgeTimer();
        }
        else
        {
            EnsureBadgeTimer();
        }
    }

    private void EnsureBadgeTimer()
    {
        if (_badgeTimer is not null)
        {
            if (!_badgeTimer.IsRunning)
            {
                _badgeTimer.Start();
            }

            return;
        }

        _badgeTimer = _root.DispatcherQueue.CreateTimer();
        _badgeTimer.Interval = TimeSpan.FromMilliseconds(120);
        _badgeTimer.IsRepeating = true;
        _badgeTimer.Tick += (_, _) => FlushPendingBadges();
        _badgeTimer.Start();
    }

    private void StopBadgeTimer() => _badgeTimer?.Stop();

    private static void ApplyBadge(MomentCardControl card, MediaPrefetchScheduler.MediaPrefetchBadge? badge)
    {
        if (badge is not { } value || value.State == MediaPrefetchScheduler.MediaPrefetchBadgeState.None)
        {
            card.PrefetchBadgeVisibility = Visibility.Collapsed;
            card.PrefetchBadgeText = string.Empty;
            card.PrefetchBadgeIsBusy = false;
            card.PrefetchBadgeIcon = string.Empty;
            return;
        }

        switch (value.State)
        {
            case MediaPrefetchScheduler.MediaPrefetchBadgeState.Waiting:
                card.PrefetchBadgeText = "预取排队";
                card.PrefetchBadgeIsBusy = true;
                card.PrefetchBadgeIcon = string.Empty;
                break;
            case MediaPrefetchScheduler.MediaPrefetchBadgeState.Running:
                card.PrefetchBadgeText = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"预取 {value.Percent}%");
                card.PrefetchBadgeIsBusy = true;
                card.PrefetchBadgeIcon = string.Empty;
                break;
            case MediaPrefetchScheduler.MediaPrefetchBadgeState.Done:
                card.PrefetchBadgeText = "已预取";
                card.PrefetchBadgeIsBusy = false;
                card.PrefetchBadgeIcon = "check";
                break;
            default:
                card.PrefetchBadgeText = "预取失败";
                card.PrefetchBadgeIsBusy = false;
                card.PrefetchBadgeIcon = "cross";
                break;
        }

        card.PrefetchBadgeVisibility = Visibility.Visible;
    }

    private static void CollectCards(DependencyObject root, List<MomentCardControl> cards)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is MomentCardControl card)
            {
                cards.Add(card);
                continue;
            }

            CollectCards(child, cards);
        }
    }

    private static bool TryGetMedia(MomentItemViewModel viewModel, out string videoId, out string title, out bool isPgc)
    {
        videoId = string.Empty;
        title = string.Empty;
        isPgc = false;
        if (viewModel.FindInnerContent<VideoInformation>() is { } video)
        {
            videoId = video.Identifier.Id ?? string.Empty;
            title = video.Identifier.Title ?? string.Empty;
            return !string.IsNullOrEmpty(videoId);
        }

        if (viewModel.FindInnerContent<EpisodeInformation>() is { } episode)
        {
            videoId = episode.Identifier.Id ?? string.Empty;
            title = episode.Identifier.Title ?? string.Empty;
            isPgc = true;
            return !string.IsNullOrEmpty(videoId) && videoId != "0";
        }

        return false;
    }

    private static Rect? GetBoundsInHost(ScrollView host, FrameworkElement card)
    {
        try
        {
            var transform = card.TransformToVisual(host);
            return transform.TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static double GetVisibleRatio(Rect? bounds, double viewportWidth, double viewportHeight)
    {
        if (bounds is not { } rect || rect.Width <= 0 || rect.Height <= 0)
        {
            return 0;
        }

        var left = Math.Max(rect.Left, 0);
        var right = Math.Min(rect.Right, viewportWidth);
        var top = Math.Max(rect.Top, 0);
        var bottom = Math.Min(rect.Bottom, viewportHeight);
        if (right <= left || bottom <= top)
        {
            return 0;
        }

        var visible = (right - left) * (bottom - top);
        var total = rect.Width * rect.Height;
        return total <= 0 ? 0 : Math.Clamp(visible / total, 0, 1);
    }

    private CardInteraction EnsureInteraction(MomentCardControl card)
    {
        if (_interactions.TryGetValue(card, out var existing))
        {
            return existing;
        }

        var interaction = new CardInteraction();
        card.PointerEntered += OnCardPointerEntered;
        card.PointerExited += OnCardPointerExited;
        card.GotFocus += OnCardGotFocus;
        card.LostFocus += OnCardLostFocus;
        _interactions[card] = interaction;
        return interaction;
    }

    private void DetachInteraction(MomentCardControl card)
    {
        card.PointerEntered -= OnCardPointerEntered;
        card.PointerExited -= OnCardPointerExited;
        card.GotFocus -= OnCardGotFocus;
        card.LostFocus -= OnCardLostFocus;
    }

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is MomentCardControl card && _interactions.TryGetValue(card, out var interaction))
        {
            interaction.IsHovered = true;
        }
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is MomentCardControl card && _interactions.TryGetValue(card, out var interaction))
        {
            interaction.IsHovered = false;
        }
    }

    private void OnCardGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is MomentCardControl card && _interactions.TryGetValue(card, out var interaction))
        {
            interaction.IsFocused = true;
            QueuePrefetchEvaluation();
        }
    }

    private void OnCardLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is MomentCardControl card && _interactions.TryGetValue(card, out var interaction))
        {
            interaction.IsFocused = false;
        }
    }

    private sealed class CardInteraction
    {
        public bool IsHovered { get; set; }

        public bool IsFocused { get; set; }
    }
}
