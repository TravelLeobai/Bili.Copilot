// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Controls.ViewLater;

/// <summary>
/// 稍后再看头部.
/// </summary>
public sealed partial class ViewLaterHeader : ViewLaterPageControlBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ViewLaterHeader"/> class.
    /// </summary>
    public ViewLaterHeader() => InitializeComponent();

    private void OnCleanButtonClick(object sender, RoutedEventArgs e)
        => CleanTip.IsOpen = true;

    private void OnClearWatchedButtonClick(object sender, RoutedEventArgs e)
        => ClearWatchedTip.IsOpen = true;

    /// <summary>
    /// 批量移除前的确认：与「清空 / 清除已看」同一套 TeachingTip 确认方式，
    /// 点确认才真正发请求.
    /// </summary>
    private void OnRemoveSelectedButtonClick(object sender, RoutedEventArgs e)
        => RemoveSelectedTip.IsOpen = true;
}
