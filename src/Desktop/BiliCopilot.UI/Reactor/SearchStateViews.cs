// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 搜索结果区的三种占位状态：加载中 / 空结果 / 加载失败.
/// 全部用 Reactor 渲染，文案一律走现有 resw 资源，不新增业务文案.
/// 三者都常驻在渲染树里，只靠 <c>IsVisible</c> 切换 —— 状态变化只改 Visibility，
/// 不会让分区内容宿主动一次.
/// </summary>
internal static class SearchStateViews
{
    /// <summary>
    /// 加载中：转圈 + 「加载中，请稍候」。
    /// <paramref name="isActive"/> 同时控制转圈是否在转，隐藏时停动画，不白烧 CPU.
    /// </summary>
    /// <param name="isActive">是否正在加载.</param>
    /// <returns>加载中占位元素.</returns>
    public static Element Loading(bool isActive)
        => VStack(
                12,
                ProgressRing().IsActive(isActive).Size(28, 28),
                TextBlock(ResourceToolkit.GetLocalizedString(StringNames.LoadingAndWait))
                    .FontSize(14)
                    .TextAlignment(TextAlignment.Center)
                    .Foreground(ViewLaterShell.ResolveBrush("TextFillColorSecondaryBrush")))
            .Center();

    /// <summary>
    /// 空结果：图标 + 说明文字.
    /// 分区内部“这个分区没搜到东西”仍由各分区 XAML 里的 EmptyHolder 负责，这里只处理页面级空态.
    /// </summary>
    /// <param name="description">说明文字，取自现有资源.</param>
    /// <returns>空态占位元素.</returns>
    public static Element Empty(string description)
        => VStack(
                12,
                TextBlock("\U0001F50D")
                    .FontSize(32)
                    .TextAlignment(TextAlignment.Center),
                TextBlock(description)
                    .FontSize(14)
                    .TextAlignment(TextAlignment.Center)
                    .Foreground(ViewLaterShell.ResolveBrush("TextFillColorSecondaryBrush")))
            .Center();

    /// <summary>
    /// 加载失败：图标 + 说明文字 + 重试按钮.
    /// 重试直接复用页面 VM 现有的搜索命令，不新造命令.
    /// </summary>
    /// <param name="description">说明文字，取自现有资源.</param>
    /// <param name="retry">重试动作.</param>
    /// <returns>错误态占位元素.</returns>
    public static Element Error(string description, Action retry)
        => VStack(
                12,
                TextBlock("\u26A0\uFE0F")
                    .FontSize(32)
                    .TextAlignment(TextAlignment.Center),
                TextBlock(description)
                    .FontSize(14)
                    .TextAlignment(TextAlignment.Center)
                    .Foreground(ViewLaterShell.ResolveBrush("TextFillColorSecondaryBrush")),
                HyperlinkButton(
                    ResourceToolkit.GetLocalizedString(StringNames.Reload),
                    onClick: retry))
            .Center();
}
