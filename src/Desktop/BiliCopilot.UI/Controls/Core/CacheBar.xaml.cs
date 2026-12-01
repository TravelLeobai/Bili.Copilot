// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI.Xaml.Shapes;
using Richasy.MpvKernel.Core.Models;

namespace BiliCopilot.UI.Controls.Core;

public sealed partial class CacheBar : PlayerControlBase
{
    public CacheBar()
    {
        InitializeComponent();
    }

    protected override void OnViewModelChanged(PlayerViewModel? oldValue, PlayerViewModel? newValue)
    {
        if (oldValue != null)
        {
            oldValue.CacheStateChanged -= OnCacheStateChanged;
        }

        if (newValue != null)
        {
            newValue.CacheStateChanged += OnCacheStateChanged;
        }
    }

    protected override void OnControlUnloaded()
    {
        ViewModel?.CacheStateChanged -= OnCacheStateChanged;
    }

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        // 缓存条的事件在 OnViewModelChanged 里挂、在 Unloaded 里摘；重挂会再调一次本方法，
        // 不在这里接回来，缓冲段就再也不刷新（拖动进度条时缓存条停住不动）。
        // 先 -= 再 += 保证幂等（首次加载时是空操作，不会和 OnViewModelChanged 叠加）。
        if (ViewModel is not null)
        {
            ViewModel.CacheStateChanged -= OnCacheStateChanged;
            ViewModel.CacheStateChanged += OnCacheStateChanged;
        }
    }

    private void OnCacheStateChanged(object? sender, MpvCacheStateEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var rangeIndex = 0;
            foreach (var range in e.SeekableRanges)
            {
                if (rangeIndex >= RootGrid.Children.Count)
                {
                    var newRangeEle = CacheBarItemTemplate.LoadContent() as Rectangle;
                    RootGrid.Children.Add(newRangeEle!);
                }

                var rangeEle = RootGrid.Children[rangeIndex] as Rectangle;
                var width = RootGrid.ActualWidth * (range.End - range.Start) / ViewModel.Player.Duration;
                if (double.IsInfinity(width) || double.IsNaN(width) || width < 1)
                {
                    continue;
                }

                var leftMargin = RootGrid.ActualWidth * range.Start / ViewModel.Player.Duration;
                rangeEle!.Width = width; // Ensure minimum width
                rangeEle.Margin = new Thickness(leftMargin, 0, 0, 0);
                rangeIndex++;
            }

            if (rangeIndex < RootGrid.Children.Count - 1)
            {
                // 删除多余的范围元素.
                for (var i = RootGrid.Children.Count - 1; i > rangeIndex; i--)
                {
                    RootGrid.Children.RemoveAt(i);
                }
            }
        });
    }
}
