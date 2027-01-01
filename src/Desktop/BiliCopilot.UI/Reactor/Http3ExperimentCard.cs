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
/// 通过 <c>UseUiFonts()</c> 复用外层 <see cref="ReactorFontContext.UiFonts"/> 上下文，
/// 并用 <c>UseColorScheme()</c> 适配亮/暗主题徽标.
/// </summary>
internal sealed class Http3ExperimentCard : ReactiveComponentBase
{
    private readonly SettingsPageViewModel _vm;

    private sealed record Http3CardState(
        bool Probing,
        string Summary,
        string? Error,
        IReadOnlyList<Http3HostProbeResult> Hosts);

    private abstract record Http3CardAction;
    private sealed record ProbeStarted : Http3CardAction;
    private sealed record ProbeSucceeded(Http3ProbeResult Result) : Http3CardAction;
    private sealed record ProbeFailed(string Message) : Http3CardAction;
    private sealed record SummaryRefreshed(string Summary) : Http3CardAction;

    private static Http3CardState Reduce(Http3CardState state, Http3CardAction action)
        => action switch
        {
            ProbeStarted => state with { Probing = true, Error = null },
            ProbeSucceeded s => state with
            {
                Probing = false,
                Summary = s.Result.MetricsSummary,
                Error = null,
                Hosts = s.Result.Hosts,
            },
            ProbeFailed f => state with { Probing = false, Error = f.Message },
            SummaryRefreshed r => state with { Summary = r.Summary },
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
        UsePropertySubscription(_vm, nameof(SettingsPageViewModel.IsExperimentalHttp3Enabled));

        var (state, dispatch) = UseReducer<Http3CardState, Http3CardAction>(
            Reduce,
            new Http3CardState(false, Http3Metrics.GetSummary(), null, []));

        var supported = Http3Experiment.IsSupported;
        var enabled = _vm.IsExperimentalHttp3Enabled;

        var badgeBg = supported
            ? new SolidColorBrush(isDark ? Color.FromArgb(0x38, 0x10, 0xB9, 0x81) : Color.FromArgb(0x22, 0x05, 0x96, 0x69))
            : new SolidColorBrush(isDark ? Color.FromArgb(0x38, 0xF5, 0x9E, 0x0B) : Color.FromArgb(0x24, 0xD9, 0x77, 0x06));
        var badgeFg = supported
            ? new SolidColorBrush(isDark ? Color.FromArgb(0xFF, 0x6E, 0xE7, 0xB7) : Color.FromArgb(0xFF, 0x04, 0x78, 0x57))
            : new SolidColorBrush(isDark ? Color.FromArgb(0xFF, 0xFC, 0xD3, 0x4D) : Color.FromArgb(0xFF, 0xB4, 0x53, 0x09));

        void StartProbe()
        {
            if (state.Probing)
            {
                return;
            }

            dispatch(new ProbeStarted());
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await Http3Experiment.ProbeAsync().ConfigureAwait(false);
                    if (dispatcher is not null)
                    {
                        dispatcher.TryEnqueue(() => dispatch(new ProbeSucceeded(result)));
                    }
                    else
                    {
                        dispatch(new ProbeSucceeded(result));
                    }
                }
                catch (Exception ex)
                {
                    var msg = ex.Message.TrimToMax(120);
                    if (dispatcher is not null)
                    {
                        dispatcher.TryEnqueue(() => dispatch(new ProbeFailed(msg)));
                    }
                    else
                    {
                        dispatch(new ProbeFailed(msg));
                    }
                }
            });
        }

        void ResetMetrics()
        {
            Http3Metrics.Reset();
            dispatch(new SummaryRefreshed(Http3Metrics.GetSummary()));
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
                        Border(
                                TextBlock(supported ? "QUIC 可用" : "QUIC 不可用")
                                    .FontFamily(smallFamily)
                                    .FontSize(11)
                                    .Foreground(badgeFg))
                            .Background(badgeBg)
                            .CornerRadius(4)
                            .Padding(6, 2, 6, 2)),
                    TextBlock("开启后支持 QUIC 且站点宣称 Alt-Svc h3 时优先 HTTP/3，其余自动回落 HTTP/2/1.1；运行期切换立即同步全部客户端")
                        .FontFamily(smallFamily)
                        .FontSize(12)
                        .Opacity(0.7)
                        .TextWrapping(TextWrapping.Wrap))
                .Grid(row: 0, column: 1)
                .Margin(0, 0, 16, 0),
            ToggleSwitch(enabled, v =>
                {
                    _vm.IsExperimentalHttp3Enabled = v;
                    dispatch(new SummaryRefreshed(Http3Metrics.GetSummary()));
                })
                .AutomationName("实验性 HTTP/3（QUIC）")
                .Grid(row: 0, column: 2)
                .VAlign(VerticalAlignment.Center));

        var actions = HStack(
            8,
            Button(state.Probing ? "探测中…" : "探测 HTTP/3", StartProbe)
                .IsEnabled(!state.Probing)
                .AutomationName("探测 HTTP/3"),
            Button("重置统计", ResetMetrics)
                .AutomationName("重置 HTTP 版本统计"),
            Button("刷新统计", () => dispatch(new SummaryRefreshed(Http3Metrics.GetSummary())))
                .AutomationName("刷新 HTTP 版本统计"));

        var statsText = TextBlock(state.Summary)
            .FontFamily(smallFamily)
            .FontSize(11)
            .Opacity(0.75)
            .TextWrapping(TextWrapping.Wrap);

        var children = new List<Element> { header, actions, statsText };

        if (!state.Error.IsBlank)
        {
            children.Add(TextBlock($"探测异常：{state.Error}")
                .FontFamily(smallFamily)
                .FontSize(11)
                .Foreground(new SolidColorBrush(Color.FromArgb(0xFF, 0xD1, 0x34, 0x38)))
                .TextWrapping(TextWrapping.Wrap));
        }

        if (state.Hosts.Count > 0)
        {
            var rows = state.Hosts.Select(h =>
            {
                var statusLabel = h.Error is not null
                    ? $"失败：{h.Error.TrimToMax(60)}"
                    : $"HTTP/{h.NegotiatedVersion} · Alt-Svc h3: {(h.AltSvcAdvertisesH3 ? "是" : "否")} · {h.StatusCode} · {h.ElapsedMs}ms";
                var hitColor = h.NegotiatedVersion.StartsWith('3')
                    ? (isDark ? Color.FromArgb(0xFF, 0x6E, 0xE7, 0xB7) : Color.FromArgb(0xFF, 0x04, 0x78, 0x57))
                    : (isDark ? Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xCC, 0x18, 0x18, 0x20));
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
                        .Foreground(new SolidColorBrush(hitColor))
                        .TextWrapping(TextWrapping.Wrap)
                        .Grid(row: 0, column: 1));
            }).ToArray();

            children.Add(Border(VStack(4, rows))
                .Padding(10, 8, 10, 8)
                .CornerRadius(6)
                .Background(new SolidColorBrush(isDark
                    ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0x0D, 0x00, 0x00, 0x00))));
        }

        return Border(VStack(10, children.ToArray()))
            .Padding(16, 14, 16, 14)
            .CornerRadius(6)
            .AutomationName("实验性 HTTP/3 设置与诊断");
    }
}
