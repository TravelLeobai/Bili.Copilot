// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Reactor.Hooks;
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
    private ScrollView? _scroll;

    /// <summary>
    /// 重渲染版本号。
    /// <para>
    /// 必须放在字段里：原来写的是 <c>setVersion(version + 1)</c>，而 <c>version</c> 是首次渲染时捕获的 0，
    /// <c>UseEffect</c> 的空依赖数组又不会重建这个闭包 —— 于是每次都是 <c>set(1)</c>；
    /// Reactor 的 setter 对等值写入会短路（EqualityComparer 比较后不请求重渲染），
    /// 结果就是「第一次之后互动列表再也不刷新」，用户看到的是停在旧内容。
    /// </para>
    /// </summary>
    private int _version;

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

        UseEffect(
            () =>
            {
                void OnCollection(object? sender, NotifyCollectionChangedEventArgs e)
                {
                    // ++_version：字段累加，保证每次都是新值（详见字段注释里的「永远 set(1)」问题）.
                    setVersion(++_version);
                    ScrollToLatest();
                }

                void OnProperty(object? sender, PropertyChangedEventArgs e)
                {
                    if (e.PropertyName is nameof(PlayerViewModel.LivePanelTab))
                    {
                        setVersion(++_version);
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

        // 按条目实例做稳定 Key 缓存单元：LiveInteractionViewModel 构造后只读，
        // 追加新弹幕时只有新条目走 builder，旧行的元素引用直接复用（reconciler 靠 ReferenceEquals 跳过 diff）.
        // 依赖带上主题：换主题时整批重建，画刷不会停在旧主题色.
        // builder 用静态方法组传入：不闭包捕获 Render 的局部量，也不会触发 REACTOR_HOOKS_007.
        var colorScheme = UseColorScheme();
        var cells = this.UseMemoCellsByKey(
            vm.LiveInteractions,
            static item => item,
            BuildInteractionCell,
            colorScheme);

        Element[] rows = cells.Length > 0
            ? cells
            : [TextBlock("等一条弹幕…")
                .FontSize(12)
                .Opacity(0.6)
                .HAlign(Microsoft.UI.Xaml.HorizontalAlignment.Center)
                .Margin(0, 24, 0, 0)];

        return ScrollView(VStack(0, rows).Padding(12, 0, 12, 8))
            .Padding(0)
            .VerticalScrollMode(ScrollingScrollMode.Enabled)
            .OnMountAdd(element =>
            {
                if (element is ScrollView scroll)
                {
                    _scroll = scroll;
                    ScrollToLatest();
                }
            })
            .OnUnmountAdd(element =>
            {
                if (ReferenceEquals(_scroll, element))
                {
                    _scroll = null;
                }
            });
    }

    private static Element BuildInteractionCell(LiveInteractionViewModel item, int _)
        => LiveSidePanel.BuildInteractionRow(item);

    private void ScrollToLatest()
    {
        var scroll = _scroll;
        if (scroll is null)
        {
            return;
        }

        _ = scroll.DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => scroll.ScrollTo(0, scroll.ScrollableHeight));
    }
}
