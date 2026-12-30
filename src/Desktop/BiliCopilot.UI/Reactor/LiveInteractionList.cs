// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Reactor.Input;
using Microsoft.UI.Xaml.Controls;
using System.Collections.Specialized;
using System.ComponentModel;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 直播互动列表。
/// 单独拆成一个组件：弹幕每秒几十条，如果跟着父面板整页重渲染，
/// 底部的输入框会被反复重建，输入的字就被吞掉了。
/// </summary>
public sealed class LiveInteractionList : Microsoft.UI.Reactor.Core.Component
{
    private readonly PlayerViewModel _viewModel;

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveInteractionList"/> class.
    /// </summary>
    /// <param name="viewModel">播放器视图模型.</param>
    public LiveInteractionList(PlayerViewModel viewModel)
        => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        var vm = _viewModel;
        var (version, setVersion) = UseState(0);
        _ = version;

        // 渲染间稳定引用（UseRef）：版本号每次自增都是新值（等值写入会被 Reactor 短路，见 t119 注释）.
        var versionCounter = UseRef(0);
        // 元素句柄（UseElementRef）：滚动容器由 reconciler 维护 Current，卸载自动清空，不再手工字段置空.
        var scrollRef = this.UseElementRef<ScrollView>();
        var colorScheme = UseColorScheme();

        UseEffect(
            () =>
            {
                void OnCollection(object? sender, NotifyCollectionChangedEventArgs e)
                {
                    setVersion(++versionCounter.Current);
                    ScrollToLatest(scrollRef.Current);
                }

                void OnProperty(object? sender, PropertyChangedEventArgs e)
                {
                    if (e.PropertyName is nameof(PlayerViewModel.LivePanelTab))
                    {
                        setVersion(++versionCounter.Current);
                    }
                }

                vm.LiveInteractions.CollectionChanged += OnCollection;
                vm.PropertyChanged += OnProperty;
                return () =>
                {
                    vm.LiveInteractions.CollectionChanged -= OnCollection;
                    vm.PropertyChanged -= OnProperty;
                };
            },
            Array.Empty<object>());

        var isDark = colorScheme == ColorScheme.Dark;
        var items = vm.LiveInteractions;
        Element content = items.Count > 0
            ? Border(Microsoft.UI.Reactor.Factories.ItemsRepeater(
                    items,
                    static item => "live-msg-" + item.Id,
                    (item, index) => Memo((item, colorScheme), () => LiveSidePanel.BuildInteractionRow(item, isDark))))
                .Padding(12, 0, 12, 8)
            : VStack(0,
                [
                    TextBlock("等一条弹幕…")
                        .FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString())
                        .FontSize(12)
                        .Opacity(0.6)
                        .HAlign(Microsoft.UI.Xaml.HorizontalAlignment.Center)
                        .Margin(0, 24, 0, 0),
                ]).Padding(12, 0, 12, 8);

        return ScrollView(content)
            .Padding(0)
            .VerticalScrollMode(ScrollingScrollMode.Enabled)
            .Ref(scrollRef)
            .OnMountAdd(element =>
            {
                if (element is ScrollView scroll)
                {
                    ScrollToLatest(scroll);
                }
            });
    }

    private static void ScrollToLatest(ScrollView? scroll)
    {
        if (scroll is null)
        {
            return;
        }

        _ = scroll.DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => scroll.ScrollTo(0, scroll.ScrollableHeight));
    }
}
