// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// 让卡片外发光（<c>AiMarqueeBorder</c> / <c>AnimatedRainbowBorder</c>）不被滚动视口硬切的附加属性/工具.
/// <para>
/// WinUI 2.6.6/2.7.1 的 <see cref="ScrollView"/>、<see cref="ScrollPresenter"/> 与
/// <see cref="ScrollViewer"/> 都有 <see cref="ScrollView.CanContentRenderOutsideBounds"/>；
/// 默认 false 时内容在视口边缘被裁掉，卡片描边/阴影会在上下边缘出现一条硬切线。
/// </para>
/// <para>
/// 用法：在 <see cref="ItemsView"/> 上挂
/// <c>toolkit:ScrollViewportToolkit.CanContentRenderOutsideBounds="True"</c>；
/// 加载后既设置 <c>ItemsView.ScrollView</c>，也会扫描视觉树里的
/// ScrollView / ScrollPresenter / ScrollViewer 兜底。
/// 对普通 ScrollView 直接在 XAML 写 <c>CanContentRenderOutsideBounds="True"</c> 即可.
/// </para>
/// </summary>
public static class ScrollViewportToolkit
{
    /// <summary>
    /// 附加属性：为 true 时在元素加载后开启其滚动容器的越界渲染.
    /// </summary>
    public static readonly DependencyProperty CanContentRenderOutsideBoundsProperty =
        DependencyProperty.RegisterAttached(
            "CanContentRenderOutsideBounds",
            typeof(bool),
            typeof(ScrollViewportToolkit),
            new PropertyMetadata(false, OnCanContentRenderOutsideBoundsChanged));

    /// <summary>
    /// 读取附加属性.
    /// </summary>
    /// <param name="obj">目标元素.</param>
    /// <returns>是否开启.</returns>
    public static bool GetCanContentRenderOutsideBounds(DependencyObject obj)
        => (bool)obj.GetValue(CanContentRenderOutsideBoundsProperty);

    /// <summary>
    /// 设置附加属性.
    /// </summary>
    /// <param name="obj">目标元素.</param>
    /// <param name="value">是否开启.</param>
    public static void SetCanContentRenderOutsideBounds(DependencyObject obj, bool value)
        => obj.SetValue(CanContentRenderOutsideBoundsProperty, value);

    /// <summary>
    /// 直接在代码里对元素开启（可用于代码构造的 ItemsView）.
    /// </summary>
    /// <param name="element">元素.</param>
    public static void Enable(FrameworkElement element)
    {
        if (element.IsLoaded)
        {
            Apply(element);
        }
        else
        {
            element.Loaded -= OnElementLoaded;
            element.Loaded += OnElementLoaded;
        }
    }

    private static void OnCanContentRenderOutsideBoundsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement element && e.NewValue is true)
        {
            Enable(element);
        }
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            element.Loaded -= OnElementLoaded;
            Apply(element);
        }
    }

    private static void Apply(FrameworkElement element)
    {
        // ItemsView 的滚动器是内部构造的，只能通过 ScrollView 属性拿.
        if (element is ItemsView itemsView)
        {
            try
            {
                var scrollView = itemsView.ScrollView;
                if (scrollView is not null)
                {
                    scrollView.CanContentRenderOutsideBounds = true;
                }
            }
            catch (Exception ex)
            {
                Services.StartupTrace.Fail("scroll-viewport:itemsview", ex);
            }
        }

        // AppRepeater/ItemsRepeater 的滚动器在视觉树里，限深限节点数兜底，避免大列表全树扫描拖慢 UI 线程.
        var visited = 0;
        Walk(element, element, depth: 0, ref visited);
    }

    private const int MaxWalkDepth = 8;
    private const int MaxVisitedNodes = 256;

    private static void Walk(DependencyObject node, FrameworkElement root, int depth, ref int visited)
    {
        if (depth >= MaxWalkDepth || visited >= MaxVisitedNodes)
        {
            return;
        }

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            if (visited >= MaxVisitedNodes)
            {
                return;
            }

            visited++;
            var child = VisualTreeHelper.GetChild(node, i);
            try
            {
                switch (child)
                {
                    case ScrollView scrollView:
                        scrollView.CanContentRenderOutsideBounds = true;
                        break;
                    case ScrollPresenter scrollPresenter:
                        scrollPresenter.CanContentRenderOutsideBounds = true;
                        break;
                    case ScrollViewer scrollViewer:
                        scrollViewer.CanContentRenderOutsideBounds = true;
                        break;
                }
            }
            catch (Exception ex)
            {
                Services.StartupTrace.Fail($"scroll-viewport:{root.GetType().Name}", ex);
            }

            Walk(child, root, depth + 1, ref visited);
        }
    }
}
