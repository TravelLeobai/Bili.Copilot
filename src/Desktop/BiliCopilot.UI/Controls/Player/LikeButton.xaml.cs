// Copyright (c) Bili Copilot. All rights reserved.

using DevWinUI;
using Richasy.WinUIKernel.Share.Base;
using System.Windows.Input;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 点赞按钮（普通点赞保持原生 ToggleButton；触发一键三连时播放 DevWinUI BubbleProgressButton 动效）.
/// </summary>
public sealed partial class LikeButton : LayoutUserControlBase
{
    private CancellationTokenSource? _bubbleCts;

    /// <summary>
    /// <see cref="IsLiked"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty IsLikedProperty =
        DependencyProperty.Register(nameof(IsLiked), typeof(bool), typeof(LikeButton), new PropertyMetadata(default, OnIsLikedChanged));

    /// <summary>
    /// <see cref="Tip"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty TipProperty =
        DependencyProperty.Register(nameof(LikeButton), typeof(string), typeof(LikeButton), new PropertyMetadata(default));

    /// <summary>
    /// <see cref="Command"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty CommandProperty =
        DependencyProperty.Register(nameof(Command), typeof(ICommand), typeof(LikeButton), new PropertyMetadata(default));

    /// <summary>
    /// <see cref="TripleCommand"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty TripleCommandProperty =
        DependencyProperty.Register(nameof(TripleCommand), typeof(ICommand), typeof(LikeButton), new PropertyMetadata(default));

    /// <summary>
    /// Initializes a new instance of the <see cref="LikeButton"/> class.
    /// </summary>
    public LikeButton() => InitializeComponent();

    /// <summary>
    /// 是否已点赞.
    /// </summary>
    public bool IsLiked
    {
        get => (bool)GetValue(IsLikedProperty);
        set => SetValue(IsLikedProperty, value);
    }

    /// <summary>
    /// 提示文本.
    /// </summary>
    public string Tip
    {
        get => (string)GetValue(TipProperty);
        set => SetValue(TipProperty, value);
    }

    /// <summary>
    /// 命令.
    /// </summary>
    public ICommand Command
    {
        get => (ICommand)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    /// <summary>
    /// 一键三连命令.
    /// </summary>
    public ICommand TripleCommand
    {
        get => (ICommand)GetValue(TripleCommandProperty);
        set => SetValue(TripleCommandProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        CancelBubbleEffect();
        base.OnControlUnloaded();
    }

    private static void OnIsLikedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LikeButton self && e.NewValue is false)
        {
            self.CancelBubbleEffect();
        }
    }

    private void OnLikeButtonClick(object sender, RoutedEventArgs e)
    {
        if (!IsLiked)
        {
            TripleTip.IsOpen = true;
        }
    }

    private async void OnTripleButtonClick(TeachingTip sender, object args)
    {
        TripleTip.IsOpen = false;
        await PlayTripleBubbleAsync();
    }

    private async Task PlayTripleBubbleAsync()
    {
        CancelBubbleEffect();
        var cts = new CancellationTokenSource();
        _bubbleCts = cts;

        try
        {
            Btn.Opacity = 0;
            TripleBubbleButton.Visibility = Visibility.Visible;
            TripleBubbleButton.IsBubbing = false;
            TripleBubbleButton.Value = 0;
            TripleBubbleButton.State = BubbleProgressState.InProgress;

            // 先推进进度环，再切到 Completed + IsBubbing 触发气泡爆裂反馈.
            TripleBubbleButton.Value = 0.65;
            await Task.Delay(120, cts.Token);
            TripleBubbleButton.Value = 1.0;
            TripleBubbleButton.State = BubbleProgressState.Completed;
            TripleBubbleButton.IsBubbing = true;

            await Task.Delay(1500, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // 被卸载或取消点赞时直接收起.
        }
        finally
        {
            if (ReferenceEquals(_bubbleCts, cts))
            {
                _bubbleCts = null;
                ResetBubbleVisuals();
            }

            cts.Dispose();
        }
    }

    private void CancelBubbleEffect()
    {
        var cts = _bubbleCts;
        _bubbleCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancellation race.
            }
        }

        ResetBubbleVisuals();
    }

    private void ResetBubbleVisuals()
    {
        if (TripleBubbleButton is not null)
        {
            TripleBubbleButton.IsBubbing = false;
            TripleBubbleButton.State = BubbleProgressState.Idle;
            TripleBubbleButton.Value = 0;
            TripleBubbleButton.Visibility = Visibility.Collapsed;
        }

        if (Btn is not null)
        {
            Btn.Opacity = 1;
        }
    }
}
