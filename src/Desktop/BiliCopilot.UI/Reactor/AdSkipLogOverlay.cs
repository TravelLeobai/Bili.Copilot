// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Specialized;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 播放器左下角的「跳过广告片段日志」浮层（原 PlayerOverlay.xaml 的 AdSkipLogList ItemsControl）.
/// <para>
/// 只画 ViewModel.AdSkipLogs：与原来 XAML 版逐项一致（12px 白字 / #8C000000 圆角 14 胶囊 / 每条上边距 4），
/// 不碰 mpv / VideoPlayerPanel / VideoDanmakuPanel 任何一路. 集合变了才重渲染（订阅 CollectionChanged），
/// 宿主是常驻的（PlayerOverlay 一次性 Mount，不跟着播放重渲染）.
/// </para>
/// </summary>
internal sealed class AdSkipLogOverlay : Component
{
    private readonly PlayerViewModel _viewModel;
    private int _version;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdSkipLogOverlay"/> class.
    /// </summary>
    /// <param name="viewModel">播放器视图模型.</param>
    public AdSkipLogOverlay(PlayerViewModel viewModel)
        => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        var (version, setVersion) = UseState(0);
        _ = version;

        UseEffect(
            () =>
            {
                void OnChanged(object? sender, NotifyCollectionChangedEventArgs e)
                    => setVersion(++_version);

                _viewModel.AdSkipLogs.CollectionChanged += OnChanged;
                return () => _viewModel.AdSkipLogs.CollectionChanged -= OnChanged;
            },
            Array.Empty<object>());

        // UseMemoCellsByKey：日志条目按实例身份做 key，一条新的进来只建这一行，
        // 其余行复用上次的 Element（reconciler 见引用相等直接短路）；旧的到期删除也不会牵动别人.
        var rows = this.UseMemoCellsByKey(
            _viewModel.AdSkipLogs,
            static item => item,
            BuildRow);

        return VStack(0, rows);
    }

    private static Element BuildRow(AdSkipLogItem item, int index)
        => Border(TextBlock(item.Text).FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()).FontSize(12).Foreground(new SolidColorBrush(Colors.White)))
            .Padding(12, 6)
            .Margin(0, 4, 0, 0)
            .CornerRadius(14)
            .Background(new SolidColorBrush(Color.FromArgb(0x8C, 0, 0, 0)));
}
