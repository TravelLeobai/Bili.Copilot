// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 搜索结果区的粗粒度稳定宿主.
/// Reactor 侧只把它当成一个长期存在的 <c>XamlHostElement</c>（固定 key，永不卸载），
/// 分区切换时由它自己换子元素。这样：
/// 1. 宿主不因分区切换而重建；
/// 2. 各分区的内容控件由 <c>SearchShell._contentCache</c> 按分区类型缓存，切回来还是同一个实例，
///    里面的 Items 集合与已经实例化的卡片都还在；
/// 3. 每次 Render 都是同一个宿主，Reactor 不会新建控件。
/// <para>
/// 【为什么是「全部常驻 + 切 Visibility」而不是「只挂当前分区」】
/// 分区控件派生自 <c>Richasy.WinUIKernel.Share.Base.LayoutUserControlBase</c>，它的
/// <c>OnUnloaded</c> 第一件事就是 <c>Loaded -= OnLoaded; Unloaded -= OnUnloaded;</c> 把自己退订，
/// 也就是说这类控件一生只会走一次「卸载 → 重挂」，重挂之后 <c>OnControlLoaded</c> 不会再触发。
/// 而分区里的滚动加载链路（<c>ListUpdated</c>、<c>View.ViewChanged/SizeChanged</c> → <c>LoadMoreCommand</c>）
/// 全是在 <c>OnControlLoaded</c> 里订阅的 —— 一旦把分区从 Children 里摘出去再挂回来，
/// 这些订阅就永久失效，表现为「切分区回来之后滚到底不加载下一页」，不报错、不提示。
/// 所以这里改成：分区控件第一次出现就加进 Children，之后只切 <see cref="UIElement.Visibility"/>，
/// 永不摘下，订阅也就一直活着。
/// </para>
/// <para>
/// 常驻带来的副作用是「隐藏分区的高度是 0，滚动到底判定会永远成立而连续翻页」。
/// 这里用 <see cref="IncrementVerticalScrollControl.IsLoadMorePaused"/> 把隐藏分区的自动加载按住，
/// 切回来时再放开 —— 这个开关本来就是给「调整分栏时临时停一下」用的，语义正好吻合.
/// </para>
/// </summary>
public sealed partial class SearchResultsHost : Grid
{
    private FrameworkElement? _current;

    /// <summary>
    /// 切换到指定分区的内容控件；传 <c>null</c> 表示全部隐藏（例如换关键词、清空结果）。
    /// 传进来的实例和当前显示的是同一个时是空操作 —— 分区没变、只是结果集合变了的时候，
    /// 一次 Render 不会产生任何可见性变更.
    /// </summary>
    /// <param name="content">分区内容控件，或 <c>null</c>.</param>
    public void Show(FrameworkElement? content)
    {
        if (ReferenceEquals(_current, content))
        {
            return;
        }

        // 首次出现才加进树；已经加过的不再重复 Add（重复 Add 会抛）.
        if (content is not null && !Children.Contains(content))
        {
            Children.Add(content);
        }

        foreach (var child in Children)
        {
            if (child is not FrameworkElement element)
            {
                continue;
            }

            var isActive = ReferenceEquals(element, content);
            element.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
            SetLoadMorePaused(element, !isActive);
        }

        _current = content;
    }

    /// <summary>
    /// 递归找分区控件里那个滚动加载控件并设置暂停状态.
    /// 只在切分区时走一次，成本可以忽略.
    /// </summary>
    private static void SetLoadMorePaused(DependencyObject root, bool paused)
    {
        if (root is IncrementVerticalScrollControl scroll)
        {
            scroll.IsLoadMorePaused = paused;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            SetLoadMorePaused(VisualTreeHelper.GetChild(root, i), paused);
        }
    }
}