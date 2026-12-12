// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Xaml;

namespace BiliCopilot.UI.Controls.History;

/// <summary>
/// 历史记录页头部：标题 + 搜索模式提示 + 刷新/清空按钮.
/// <para>
/// 分区栏（SelectorBar）已挪到 Reactor 侧（<see cref="UI.Reactor.HistoryTabs"/>），
/// 这里不再手工维护 Items，也不再自己同步选中项——原来那套 Clear/Add + <c>Tag</c> 挂 VM
/// 和视图模型的 <c>SelectedSection</c> 是两份状态，页面重挂或程序化切换时指示器会和内容错位。
/// 头部剩下的部分（标题、搜索提示与退出、刷新、清空）行为不变，仍然由 XAML 负责。
/// </para>
/// </summary>
public sealed partial class HistoryHeader : HistoryPageControlBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryHeader"/> class.
    /// </summary>
    public HistoryHeader() => InitializeComponent();

    private void OnCleanButtonClick(object sender, RoutedEventArgs e)
        => CleanTip.IsOpen = true;
}