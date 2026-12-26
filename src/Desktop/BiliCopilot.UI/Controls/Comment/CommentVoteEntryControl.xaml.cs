// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliCopilot.UI.Controls.Comment;

/// <summary>
/// 评论正文下面的投票入口：一个按钮 + 弹出面板.
/// <para>
/// 详情只在弹出打开时拉一次（<c>Flyout.Opening</c>），列表滚动不会发请求.
/// </para>
/// </summary>
public sealed partial class CommentVoteEntryControl : UserControl
{
    /// <summary>
    /// <see cref="ViewModel"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(nameof(ViewModel), typeof(CommentVoteViewModel), typeof(CommentVoteEntryControl), new PropertyMetadata(default(CommentVoteViewModel)));

    /// <summary>
    /// 投票弹出面板已打开.
    /// </summary>
    public event EventHandler? FlyoutOpened;

    /// <summary>
    /// 投票弹出面板已关闭.
    /// </summary>
    public event EventHandler? FlyoutClosed;

    /// <summary>
    /// Initializes a new instance of the <see cref="CommentVoteEntryControl"/> class.
    /// </summary>
    public CommentVoteEntryControl() => InitializeComponent();

    /// <summary>
    /// Gets a value indicating whether 投票弹出面板当前是否打开.
    /// </summary>
    public bool IsFlyoutOpen => VoteFlyout?.IsOpen == true;

    /// <summary>
    /// Gets or sets 要展示的投票.
    /// </summary>
    public CommentVoteViewModel? ViewModel
    {
        get => (CommentVoteViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    /// <summary>
    /// 设置弹出投票面板的主题（例如播放器互动弹幕卡片固定深色主题）.
    /// </summary>
    /// <param name="theme">目标主题.</param>
    public void SetPopupTheme(ElementTheme theme)
    {
        VotePanel.RequestedTheme = theme;
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, theme));
        VoteFlyout.FlyoutPresenterStyle = style;
    }

    // 每次打开都重新拉一次：票数和「我投了什么」都可能是别处改过的.
    // 第一次打开时面板还没挂载（Phase 是 Idle），加载由面板自己的 Loaded 负责，
    // 这里不重复发一遍；之后再打开就是纯刷新.
    private void OnFlyoutOpening(object sender, object e)
    {
        if (ViewModel is { Phase: not CommentVotePhase.Idle } viewModel)
        {
            viewModel.LoadCommand.Execute(default);
        }
    }

    private void OnFlyoutOpened(object sender, object e) => FlyoutOpened?.Invoke(this, EventArgs.Empty);

    private void OnFlyoutClosed(object sender, object e) => FlyoutClosed?.Invoke(this, EventArgs.Empty);
}
