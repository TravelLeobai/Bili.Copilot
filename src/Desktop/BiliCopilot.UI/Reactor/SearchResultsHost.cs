// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 搜索结果区的粗粒度稳定宿主.
/// Reactor 侧只把它当成一个长期存在的 <c>XamlHostElement</c>（固定 key，永不卸载），
/// 分区切换时由它自己换子元素。这样：
/// 1. 宿主不因分区切换而重建；
/// 2. 各分区的内容控件由 <c>SearchShell._contentCache</c> 按分区类型缓存，切回来还是同一个实例，
///    里面的 Items 集合与已经实例化的卡片都还在；
/// 3. 每次 Render 都是同一个宿主，Reactor 不会新建控件。
/// 只挂当前分区的那个控件（而不是全部常驻 + 切 Visibility），是因为分区内容控件里的
/// <c>IncrementVerticalScrollControl</c> 在「已挂载但高度为 0」时仍会收到 <c>ListUpdated</c>，
/// 隐藏状态下算出来的视口高度是 0，容易把「滚动到底」判定成永远成立而连续翻页；
/// 卸载状态下 <c>OnControlUnloaded</c> 会退订 <c>ListUpdated</c>，反而没有这个风险.
/// </summary>
public sealed class SearchResultsHost : Grid
{
    private FrameworkElement? _current;

    /// <summary>
    /// 换上指定分区的内容控件；传 <c>null</c> 表示清空。
    /// 传进来的实例和当前显示的是同一个时是空操作 —— 分区没变、只是结果集合变了的时候，
    /// 一次 Render 不会产生任何摘挂动作.
    /// </summary>
    /// <param name="content">分区内容控件，或 <c>null</c>.</param>
    public void Show(FrameworkElement? content)
    {
        if (ReferenceEquals(_current, content))
        {
            return;
        }

        Children.Clear();
        _current = content;

        if (content is not null)
        {
            Children.Add(content);
        }
    }
}
