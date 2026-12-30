// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Xaml;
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
}

/// <summary>
/// 订阅合集分区控件基类.
/// </summary>
public abstract class SubscribedSeasonSectionControlBase : LayoutUserControlBase<SubscribedSeasonMomentSectionDetailViewModel>
{
}
