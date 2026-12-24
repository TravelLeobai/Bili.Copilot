// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 三连引导弹幕：直接复用视频信息面板的点赞 / 投币 / 收藏按钮.
/// </summary>
public sealed partial class TripleGuideControl : UserControl
{
    /// <summary>
    /// <see cref="ViewModel"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(nameof(ViewModel), typeof(VideoConnectorViewModel), typeof(TripleGuideControl), new PropertyMetadata(default(VideoConnectorViewModel)));

    /// <summary>
    /// Initializes a new instance of the <see cref="TripleGuideControl"/> class.
    /// </summary>
    public TripleGuideControl() => InitializeComponent();

    /// <summary>
    /// Gets or sets 视频连接器视图模型.
    /// </summary>
    public VideoConnectorViewModel? ViewModel
    {
        get => (VideoConnectorViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }
}
