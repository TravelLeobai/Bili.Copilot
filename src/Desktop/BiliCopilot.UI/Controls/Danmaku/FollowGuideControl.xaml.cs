// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 关注引导弹幕：复用视频信息面板的 UP 主区域（头像、昵称、粉丝数量、关注按钮）.
/// </summary>
public sealed partial class FollowGuideControl : UserControl
{
    /// <summary>
    /// <see cref="ViewModel"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(nameof(ViewModel), typeof(VideoConnectorViewModel), typeof(FollowGuideControl), new PropertyMetadata(default(VideoConnectorViewModel)));

    /// <summary>
    /// Initializes a new instance of the <see cref="FollowGuideControl"/> class.
    /// </summary>
    public FollowGuideControl() => InitializeComponent();

    /// <summary>
    /// Gets or sets 视频连接器视图模型.
    /// </summary>
    public VideoConnectorViewModel? ViewModel
    {
        get => (VideoConnectorViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }
}
