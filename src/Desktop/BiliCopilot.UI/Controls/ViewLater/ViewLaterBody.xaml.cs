// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace BiliCopilot.UI.Controls.ViewLater;

/// <summary>
/// 稍后再看主体.
/// </summary>
public sealed partial class ViewLaterBody : ViewLaterPageControlBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ViewLaterBody"/> class.
    /// </summary>
    public ViewLaterBody() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        ViewModel.ListUpdated += OnVideoListUpdatedAsync;
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        ViewModel.ListUpdated -= OnVideoListUpdatedAsync;
    }

    private async void OnVideoListUpdatedAsync(object? sender, EventArgs e)
    {
        await View.DelayCheckItemsAsync();
    }

    /// <summary>
    /// 行级键盘：Space = 切换选中（只在多选态下有意义），Enter = 播放（跳过点行的选中拦截）.
    /// </summary>
    private void OnViewLaterRowKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not VideoItemViewModel item)
        {
            return;
        }

        if (e.Key == VirtualKey.Space)
        {
            ViewModel.ToggleSelection(item);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter)
        {
            item.PlayFromKeyboard();
            e.Handled = true;
        }
    }
}
