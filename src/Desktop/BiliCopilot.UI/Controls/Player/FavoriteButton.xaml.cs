// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls.AnimatedVisuals;
using Richasy.WinUIKernel.Share.Base;
using System.Windows.Input;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 收藏按钮.
/// </summary>
public sealed partial class FavoriteButton : LayoutUserControlBase
{
    /// <summary>Accept 源的「未勾选」状态名（不是 <c>Normal</c>，那个 marker 不存在）.</summary>
    private const string IconStateOff = "NormalOff";

    /// <summary>Accept 源的「已勾选」状态名.</summary>
    private const string IconStateOn = "NormalOn";

    /// <summary>
    /// 收藏动画的视觉源：Accept（勾选）是 WinUI 内置的 8 个 AnimatedVisualSource 里语义最贴的一个
    /// （收藏 = 勾选）。<b>静态只读字段</b>，全进程一份 —— AnimatedIcon.Source 是引用比较的，
    /// 每帧 / 每个实例 new 一个会在过渡中途重建合成视觉，动画看起来像被掐断。
    /// </summary>
    private static readonly AnimatedAcceptVisualSource FavoriteVisualSource = new();

    /// <summary>
    /// 勾选动画的播放时长（NormalOff→NormalOn 的 Lottie 段大约 300ms，留一点余量再收起）。
    /// </summary>
    private static readonly TimeSpan IconAnimationDuration = TimeSpan.FromMilliseconds(420);

    private DispatcherQueueTimer? _iconTimer;

    /// <summary>
    /// 「下一次 IsFavorited 变化是用户动作」的一次性标记。
    /// 打开已收藏的视频时 DP 会被 x:Bind 回填成 true，那不是用户动作，不能播动画。
    /// </summary>
    private bool _animateOnNextChange;

    /// <summary>标记的有效期：盖住一次收藏请求的网络往返，超时即作废.</summary>
    private static readonly TimeSpan AnimateIntentLifetime = TimeSpan.FromSeconds(3);

    /// <summary>标记的过期时刻（UTC）.</summary>
    private DateTimeOffset _pendingAnimateDeadline;

    /// <summary>
    /// <see cref="IsFavorited"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty IsFavoritedProperty =
        DependencyProperty.Register(nameof(IsFavorited), typeof(bool), typeof(FavoriteButton), new PropertyMetadata(default, OnIsFavoritedChanged));

    /// <summary>
    /// <see cref="Tip"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty TipProperty =
        DependencyProperty.Register(nameof(FavoriteButton), typeof(string), typeof(FavoriteButton), new PropertyMetadata(default));

    /// <summary>
    /// <see cref="Command"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty CommandProperty =
        DependencyProperty.Register(nameof(Command), typeof(ICommand), typeof(FavoriteButton), new PropertyMetadata(default));

    /// <summary>
    /// <see cref="InitializeCommand"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty InitializeCommandProperty =
        DependencyProperty.Register(nameof(FavoriteButton), typeof(ICommand), typeof(FavoriteButton), new PropertyMetadata(default));

    /// <summary>
    /// <see cref="ItemsSource"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(nameof(ItemsSource), typeof(object), typeof(FavoriteButton), new PropertyMetadata(default));

    /// <summary>
    /// Initializes a new instance of the <see cref="FavoriteButton"/> class.
    /// </summary>
    public FavoriteButton()
    {
        InitializeComponent();
        FavoriteAnimatedIcon.Source = FavoriteVisualSource;

        // 起始帧停在不勾的那一帧：这样第一次 NormalOff→NormalOn 才有起点，
        // 关掉系统动画时也只会静态显示「未勾选」这一帧，不会闪成勾。
        AnimatedIcon.SetState(FavoriteAnimatedIcon, IconStateOff);
    }

    /// <summary>
    /// 是否已收藏.
    /// </summary>
    public bool IsFavorited
    {
        get => (bool)GetValue(IsFavoritedProperty);
        set => SetValue(IsFavoritedProperty, value);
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
    /// 初始化命令.
    /// </summary>
    public ICommand InitializeCommand
    {
        get => (ICommand)GetValue(InitializeCommandProperty);
        set => SetValue(InitializeCommandProperty, value);
    }

    /// <summary>
    /// 收藏夹数据源.
    /// </summary>
    public object ItemsSource
    {
        get => (object)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    private void OnFavoriteButtonClick(object sender, RoutedEventArgs e)
    {
        // 新一轮交互开始：清掉可能残留的上一次标记（上一轮若被服务端拒绝，DP 不会变，
        // 标记会一直挂着；不清的话后面的数据回填就会误播一次动画）.
        _animateOnNextChange = false;
        InitializeCommand?.Execute(default);
        FavoriteTip.IsOpen = true;
    }

    private static void OnIsFavoritedChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not FavoriteButton button || args.NewValue is not bool isFavorited || args.OldValue is not bool wasFavorited || isFavorited == wasFavorited)
        {
            return;
        }

        // 只有「用户自己改的」才播动画。
        // IsFavorited 是 x:Bind OneWay（FavoriteButton.xaml），打开一个**已收藏**的视频时，
        // 数据到达会把 DP 从默认 false 改成 true —— 那不是用户动作，不该播勾选动画。
        // 用户路径只有两条：在收藏夹浮层里点「确定」（OnConfirmButtonClick → Command → VM 改状态），
        // 以及 ToggleButton 自身被点（Checked/Unchecked）。这里用一个一次性标记把两者与
        // 「远端/初始化数据回填」区分开；标记用完即清，所以每次用户动作最多播一次。
        if (!button._animateOnNextChange)
        {
            return;
        }

        // 标记带过期时间：确认后若用户「一个收藏夹都没选」或请求失败，VM 不会改 IsFavorited，
        // 标记就会一直挂着；之后切到一个已收藏的视频，数据回填 false→true 就会白播一次勾选动画
        // （t91 T1，S1 的症状换条路回来）。3 秒足够盖住一次网络往返，超时即作废.
        if (DateTimeOffset.UtcNow > button._pendingAnimateDeadline)
        {
            button._animateOnNextChange = false;
            return;
        }

        button._animateOnNextChange = false;
        button.PlayIconAnimation(isFavorited);
    }

    /// <summary>
    /// 播一次勾选/取消动画：把 AnimatedIcon 亮起来、写一对真实存在的 marker，播完再收起。
    /// <para>
    /// AnimatedAcceptVisualSource 支持的是 <c>NormalOff</c> / <c>NormalOn</c> 这两个状态，
    /// 以及 <c>NormalOffToNormalOn</c> / <c>NormalOnToNormalOff</c> 这些过渡 marker；
    /// 没有 <c>Normal</c>、也没有 <c>…ToNormal_End</c>。写一个不存在的状态，AnimatedIcon 什么都不做
    /// —— 原来的角标就栽在这里。
    /// </para>
    /// </summary>
    private void PlayIconAnimation(bool favorited)
    {
        // 还没上树时不播：DP 可能在模板套用前就被绑定赋值，这时候合成视觉还没建好.
        if (XamlRoot is null)
        {
            return;
        }

        StopIconAnimation();

        // 先把状态摆到「起点帧」，再写终点状态，这样 AnimatedIcon 才认得成对的
        // {from}To{to} 过渡段（关掉系统动画时它停在终点帧，也就是正确的勾/不勾静态图）.
        AnimatedIcon.SetState(FavoriteAnimatedIcon, favorited ? IconStateOff : IconStateOn);
        FavoriteAnimatedIcon.Visibility = Visibility.Visible;
        AnimatedIcon.SetState(FavoriteAnimatedIcon, favorited ? IconStateOn : IconStateOff);

        _iconTimer = DispatcherQueue.CreateTimer();
        _iconTimer.Interval = IconAnimationDuration;
        _iconTimer.IsRepeating = false;
        _iconTimer.Tick += OnIconTimerTick;
        _iconTimer.Start();
    }

    private void OnIconTimerTick(DispatcherQueueTimer sender, object args) => StopIconAnimation();

    /// <summary>
    /// 收起叠在上面的勾选图标，把星形留给静止状态.
    /// </summary>
    private void StopIconAnimation()
    {
        if (_iconTimer is not null)
        {
            _iconTimer.Stop();
            _iconTimer.Tick -= OnIconTimerTick;
            _iconTimer = null;
        }

        if (FavoriteAnimatedIcon is null)
        {
            return;
        }

        FavoriteAnimatedIcon.Visibility = Visibility.Collapsed;
        AnimatedIcon.SetState(FavoriteAnimatedIcon, IconStateOff);
    }

    private void OnChecked(object sender, RoutedEventArgs e)
    {
        if (!IsFavorited)
        {
            Btn.IsChecked = false;
        }
    }

    private void OnUnchecked(object sender, RoutedEventArgs e)
    {
        if (IsFavorited)
        {
            Btn.IsChecked = true;
        }
    }

    private void OnConfirmButtonClick(TeachingTip sender, object args)
    {
        // 这是用户确认收藏/取消收藏的唯一入口（Command → VM 改 IsFavorited），
        // 把标记立起来，让随后的 DP 变化走「播动画」那一支.
        // 同时写入过期时刻：VM 要 await 收藏请求之后才会写 IsFavorited，
        // 「不选任何收藏夹就确定」或请求失败时 DP 根本不变，靠过期把标记兜底清掉（t91 T1）.
        _animateOnNextChange = true;
        _pendingAnimateDeadline = DateTimeOffset.UtcNow + AnimateIntentLifetime;
        Command?.Execute(default);
        FavoriteTip.IsOpen = false;
    }

    internal void BeginTripleCharge() => TripleOverlay.BeginCharge(Btn);

    internal void SetTripleChargeProgress(double progress) => TripleOverlay.SetChargeProgress(progress);

    internal void MarkTripleChargeReady() => TripleOverlay.MarkChargeReady();

    internal void CancelTripleCharge() => TripleOverlay.ResetVisuals(Btn);

    internal Task PlayTripleBubbleAsync(CancellationToken ct) => TripleOverlay.PlayBubbleBurstAsync(Btn, ct);
}
