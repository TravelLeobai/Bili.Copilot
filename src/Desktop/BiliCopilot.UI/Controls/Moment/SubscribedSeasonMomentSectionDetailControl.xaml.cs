// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls.Moment;

/// <summary>
/// 动态页「订阅合集」分区控件：左侧合集筛选栏 + 右侧视频卡片网格.
/// </summary>
public sealed partial class SubscribedSeasonMomentSectionDetailControl : SubscribedSeasonSectionControlBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SubscribedSeasonMomentSectionDetailControl"/> class.
    /// </summary>
    public SubscribedSeasonMomentSectionDetailControl() => InitializeComponent();

    private void OnCollectionCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SubscribedSeasonCollectionViewModel item })
        {
            ViewModel?.SelectCollection(item);
        }
    }

    private void OnCollectionCardRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: SubscribedSeasonCollectionViewModel item }
            || item.IsAll
            || ViewModel is null)
        {
            return;
        }

        var flyout = new MenuFlyout();
        var openItem = new MenuFlyoutItem
        {
            Text = "进入 UP 主的订阅合集",
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Person },
        };
        openItem.Click += (_, _) => ViewModel.OpenUserSpace(item);
        flyout.Items.Add(openItem);

        var unsubscribeItem = new MenuFlyoutItem
        {
            Text = "退订合集",
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.HeartBroken },
        };
        unsubscribeItem.Click += async (_, _) => await ViewModel.UnsubscribeAsync(item);
        flyout.Items.Add(unsubscribeItem);

        flyout.ShowAt(
            (FrameworkElement)sender,
            new FlyoutShowOptions { Position = e.GetPosition((UIElement)sender) });
        e.Handled = true;
    }
}

/// <summary>
/// 订阅合集分区控件基类.
/// </summary>
public abstract class SubscribedSeasonSectionControlBase : LayoutUserControlBase<SubscribedSeasonMomentSectionDetailViewModel>
{
}
