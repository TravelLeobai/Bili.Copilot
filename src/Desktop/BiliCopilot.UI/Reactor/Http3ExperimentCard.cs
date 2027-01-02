// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using RichasyKernel;
using Windows.UI;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 实验性 HTTP/3（QUIC）设置与诊断卡片.
/// Reactor preview.17 试点：使用 <c>UseReducer</c> 管理探测状态机，
/// 通过 <see cref="Component.UseExternalStore{TSnapshot}"/> 实时订阅 <see cref="Http3Metrics"/> 汇总，
/// 通过 <c>UseUiFonts()</c> 复用外层 <see cref="ReactorFontContext.UiFonts"/> 上下文，
/// 并用 <c>UseColorScheme()</c> / <c>UseHighContrast()</c> 适配亮/暗与高对比度徽标.
/// </summary>
internal sealed class Http3ExperimentCard : ReactiveComponentBase
{
    private readonly SettingsPageViewModel _vm;
    private int _probing;

    private static class Http3MetricsStore
    {
        private static readonly Lock Gate = new();
        private static event Action? LocalChanged;
        private static int _subscribers;
        private static DispatcherQueueTimer? _timer;

        internal static readonly Func<Action, Action> Subscribe = static onChanged =>
        {
            using (Gate.EnterScope())
            {
                LocalChanged += onChanged;
                _subscribers++;
                if (_subscribers == 1)
                {
                    var dispatcher = DispatcherQueue.GetForCurrentThread();
                    if (dispatcher is not null)
                    {
                        var timer = dispatcher.CreateTimer();
                        timer.Interval = TimeSpan.FromSeconds(2);
                        timer.IsRepeating = true;
                        timer.Tick += OnTick;
                        timer.Start();
                        _timer = timer;
                    }
                }
            }

            return () =>
            {
                DispatcherQueueTimer? toStop = null;
                using (Gate.EnterScope())
                {
                    LocalChanged -= onChanged;
                    _subscribers = Math.Max(0, _subscribers - 1);
                    if (_subscribers == 0 && _timer is not null)
                    {
                        toStop = _timer;
                        _timer = null;
                    }
                }

                if (toStop is not null)
                {
                    toStop.Stop();
                    toStop.Tick -= OnTick;
                }
            };
        };

        internal static readonly Func<string> GetSnapshot = static () => Http3Metrics.GetSummary();

        internal static void NotifyChanged() => LocalChanged?.Invoke();

        private static void OnTick(DispatcherQueueTimer sender, object args) => LocalChanged?.Invoke();
    }

    private sealed record Http3CardState(
        bool Probing,
        string? Error,
        IReadOnlyList<Http3HostProbeResult> Hosts);

    private abstract record Http3CardAction;
    private sealed record ProbeStarted : Http3CardAction;
    private sealed record ProbeSucceeded(Http3ProbeResult Result) : Http3CardAction;
    private sealed record ProbeFailed(string Message) : Http3CardAction;

    private static Http3CardState Reduce(Http3CardState state, Http3CardAction action)
        => action switch
        {
            ProbeStarted => state with { Probing = true, Error = null },
            ProbeSucceeded s => state with
            {
                Probing = false,
                Error = null,
                Hosts = s.Result.Hosts,
            },
            ProbeFailed f => state with { Probing = false, Error = f.Message },
            _ => state,
        };

    public Http3ExperimentCard()
    {
        _vm = GlobalDependencies.Kernel.Get<SettingsPageViewModel>();
    }

    public override Element Render()
    {
        var (bodyFamily, smallFamily, _) = UseUiFonts();
        var scheme = UseColorScheme();
        var isDark = scheme == ColorScheme.Dark;
        var highContrast = UseHighContrast();
        var metricsSummary = UseExternalStore(Http3MetricsStore.Subscribe, Http3MetricsStore.GetSnapshot);
        UsePropertySubscription(_vm, nameof(SettingsPageViewModel.IsExperimentalHttp3Enabled));

        var (state, dispatch) = UseReducer<Http3CardState, Http3CardAction>(
            Reduce,
            new Http3CardState(false, null, []));

        var supported = Http3Experiment.IsSupported;
        var enabled = _vm.IsExperimentalHttp3Enabled;

        var fallbackTextBrush = new SolidColorBrush(isDark ? Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xCC, 0x18, 0x18, 0x20));
        var hcWindowBg = highContrast
            ? ResolveContrastBrush(true, "SystemColorWindowColorBrush", new SolidColorBrush(Microsoft.UI.Colors.Transparent))
            : null;
        var hcWindowFg = highContrast
            ? ResolveContrastBrush(true, "SystemColorWindowTextColorBrush", fallbackTextBrush)
            : null;
        var hcHighlightBg = highContrast
            ? ResolveContrastBrush(true, "SystemColorHighlightColorBrush", fallbackTextBrush)
            : null;
        var hcHighlightFg = highContrast
            ? ResolveContrastBrush(true, "SystemColorHighlightTextColorBrush", fallbackTextBrush)
            : null;

        var badgeBg = highContrast
            ? (supported ? hcHighlightBg! : hcWindowBg!)
            : supported
                ? new SolidColorBrush(isDark ? Color.FromArgb(0x38, 0x10, 0xB9, 0x81) : Color.FromArgb(0x22, 0x05, 0x96, 0x69))
                : new SolidColorBrush(isDark ? Color.FromArgb(0x38, 0xF5, 0x9E, 0x0B) : Color.FromArgb(0x24, 0xD9, 0x77, 0x06));
        var badgeFg = highContrast
            ? (supported ? hcHighlightFg! : hcWindowFg!)
            : supported
                ? new SolidColorBrush(isDark ? Color.FromArgb(0xFF, 0x6E, 0xE7, 0xB7) : Color.FromArgb(0xFF, 0x04, 0x78, 0x57))
                : new SolidColorBrush(isDark ? Color.FromArgb(0xFF, 0xFC, 0xD3, 0x4D) : Color.FromArgb(0xFF, 0xB4, 0x53, 0x09));

        async Task ProbeWithProgressAsync(Action<bool> setBusy)
        {
            if (Interlocked.CompareExchange(ref _probing, 1, 0) != 0)
            {
                return;
            }

            setBusy(true);
            dispatch(new ProbeStarted());
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            var enqueuedFinish = false;
            try
            {
                var result = await Task.Run(() => Http3Experiment.ProbeAsync());
                if (dispatcher is not null && !dispatcher.HasThreadAccess)
                {
                    enqueuedFinish = dispatcher.TryEnqueue(() =>
                    {
                        try
                        {
                            Http3MetricsStore.NotifyChanged();
                            dispatch(new ProbeSucceeded(result));
                        }
                        finally
                        {
                            setBusy(false);
                            Volatile.Write(ref _probing, 0);
                        }
                    });
                    return;
                }

                Http3MetricsStore.NotifyChanged();
                dispatch(new ProbeSucceeded(result));
            }
            catch (Exception ex)
            {
                var msg = ex.Message.TrimToMax(120);
                if (dispatcher is not null && !dispatcher.HasThreadAccess)
                {
                    enqueuedFinish = dispatcher.TryEnqueue(() =>
                    {
                        try
                        {
                            dispatch(new ProbeFailed(msg));
                        }
                        finally
                        {
                            setBusy(false);
                            Volatile.Write(ref _probing, 0);
                        }
                    });
                    return;
                }

                dispatch(new ProbeFailed(msg));
            }
            finally
            {
                if (!enqueuedFinish)
                {
                    setBusy(false);
                    Volatile.Write(ref _probing, 0);
                }
            }
        }

        void ResetMetrics()
        {
            Http3Metrics.Reset();
            Http3MetricsStore.NotifyChanged();
        }

        var badge = Border(
                TextBlock(supported ? "QUIC 可用" : "QUIC 不可用")
                    .FontFamily(smallFamily)
                    .FontSize(11)
                    .Foreground(badgeFg))
            .Background(badgeBg)
            .CornerRadius(4)
            .Padding(6, 2, 6, 2);

        if (highContrast)
        {
            badge = badge.WithBorder(hcWindowFg!, 1);
        }

        var header = Grid(
            columns: [GridSize.Auto, GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            new XamlHostElement(
                    () => new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Globe },
                    _ => { })
                .Grid(row: 0, column: 0)
                .VAlign(VerticalAlignment.Center)
                .Margin(0, 0, 16, 0),
            VStack(
                    3,
                    HStack(
                        8,
                        TextBlock("实验性 HTTP/3（QUIC）")
                            .FontFamily(bodyFamily)
                            .FontSize(14)
                            .SemiBold(),
                        badge),
                    TextBlock("开启后支持 QUIC 且站点宣称 Alt-Svc h3 时优先 HTTP/3，其余自动回落 HTTP/2/1.1；运行期切换立即同步全部客户端")
                        .FontFamily(smallFamily)
                        .FontSize(12)
                        .Opacity(highContrast ? 1.0 : 0.7)
                        .TextWrapping(TextWrapping.Wrap))
                .Grid(row: 0, column: 1)
                .Margin(0, 0, 16, 0),
            ToggleSwitch(enabled, v =>
                {
                    _vm.IsExperimentalHttp3Enabled = v;
                    Http3MetricsStore.NotifyChanged();
                })
                .AutomationName("实验性 HTTP/3（QUIC）")
                .Grid(row: 0, column: 2)
                .VAlign(VerticalAlignment.Center));

        var actions = HStack(
            8,
            DevWinUIProgressButton.CreateControlled(
                "btn-probe-http3",
                "探测 HTTP/3",
                "探测中…",
                ProbeWithProgressAsync,
                automationName: "探测 HTTP/3"),
            Button("重置统计", ResetMetrics)
                .AutomationName("重置 HTTP 版本统计"),
            Button("刷新统计", Http3MetricsStore.NotifyChanged)
                .AutomationName("刷新 HTTP 版本统计"));

        var statsText = TextBlock(metricsSummary)
            .FontFamily(smallFamily)
            .FontSize(11)
            .Opacity(highContrast ? 1.0 : 0.75)
            .TextWrapping(TextWrapping.Wrap);

        var children = new List<Element> { header, actions, statsText };

        if (!state.Error.IsBlank)
        {
            children.Add(TextBlock($"探测异常：{state.Error}")
                .FontFamily(smallFamily)
                .FontSize(11)
                .Foreground(ResolveContrastBrush(
                    highContrast,
                    "SystemColorWindowTextColorBrush",
                    new SolidColorBrush(Color.FromArgb(0xFF, 0xD1, 0x34, 0x38))))
                .TextWrapping(TextWrapping.Wrap));
        }

        if (state.Hosts.Count > 0)
        {
            var rows = state.Hosts.Select(h =>
            {
                var statusLabel = h.Error is not null
                    ? $"失败：{h.Error.TrimToMax(60)}"
                    : $"HTTP/{h.NegotiatedVersion} · Alt-Svc h3: {(h.AltSvcAdvertisesH3 ? "是" : "否")} · {h.StatusCode} · {h.ElapsedMs}ms";
                var statusBrush = highContrast
                    ? (h.NegotiatedVersion.StartsWith('3') ? hcHighlightBg! : hcWindowFg!)
                    : new SolidColorBrush(h.NegotiatedVersion.StartsWith('3')
                        ? (isDark ? Color.FromArgb(0xFF, 0x6E, 0xE7, 0xB7) : Color.FromArgb(0xFF, 0x04, 0x78, 0x57))
                        : (isDark ? Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xCC, 0x18, 0x18, 0x20)));
                return Grid(
                    columns: [GridSize.Px(190), GridSize.Star()],
                    rows: [GridSize.Auto],
                    TextBlock(h.Host)
                        .FontFamily(smallFamily)
                        .FontSize(12)
                        .SemiBold()
                        .Grid(row: 0, column: 0),
                    TextBlock(statusLabel)
                        .FontFamily(smallFamily)
                        .FontSize(12)
                        .Foreground(statusBrush)
                        .TextWrapping(TextWrapping.Wrap)
                        .Grid(row: 0, column: 1));
            }).ToArray();

            var hostPanel = Border(VStack(4, rows))
                .Padding(10, 8, 10, 8)
                .CornerRadius(6)
                .Background(highContrast
                    ? hcWindowBg!
                    : new SolidColorBrush(isDark
                        ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)
                        : Color.FromArgb(0x0D, 0x00, 0x00, 0x00)));

            children.Add(highContrast ? hostPanel.WithBorder(hcWindowFg!, 1) : hostPanel);
        }

        var card = Border(VStack(10, children.ToArray()))
            .Padding(16, 14, 16, 14)
            .CornerRadius(6)
            .AutomationName("实验性 HTTP/3 设置与诊断");

        return highContrast ? card.WithBorder(hcWindowFg!, 1) : card;
    }
}
