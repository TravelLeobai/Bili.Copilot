// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Reactor;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 视频动态卡片控件.
/// 版式交给 <see cref="MomentVideoCard"/> 用 Reactor 渲染.
/// </summary>
public sealed partial class VideoMomentPresenter : MomentCardPresenter
{
    /// <summary>
    /// 是否按标准视频比例显示封面.
    /// </summary>
    public static readonly DependencyProperty PreserveCoverAspectRatioProperty = DependencyProperty.Register(
        nameof(PreserveCoverAspectRatio), typeof(bool), typeof(VideoMomentPresenter),
        new PropertyMetadata(false, OnCoverAspectRatioChanged));

    /// <summary>
    /// 预取角标文字.
    /// </summary>
    public static readonly DependencyProperty PrefetchBadgeTextProperty = DependencyProperty.Register(
        nameof(PrefetchBadgeText), typeof(string), typeof(VideoMomentPresenter),
        new PropertyMetadata(string.Empty, OnPrefetchBadgeChanged));

    /// <summary>
    /// 预取角标可见性.
    /// </summary>
    public static readonly DependencyProperty PrefetchBadgeVisibilityProperty = DependencyProperty.Register(
        nameof(PrefetchBadgeVisibility), typeof(Visibility), typeof(VideoMomentPresenter),
        new PropertyMetadata(Visibility.Collapsed, OnPrefetchBadgeChanged));

    /// <summary>
    /// 预取是否进行中.
    /// </summary>
    public static readonly DependencyProperty PrefetchBadgeIsBusyProperty = DependencyProperty.Register(
        nameof(PrefetchBadgeIsBusy), typeof(bool), typeof(VideoMomentPresenter),
        new PropertyMetadata(false, OnPrefetchBadgeChanged));

    /// <summary>
    /// 预取角标末尾的图标：check / cross / 空.
    /// </summary>
    public static readonly DependencyProperty PrefetchBadgeIconProperty = DependencyProperty.Register(
        nameof(PrefetchBadgeIcon), typeof(string), typeof(VideoMomentPresenter),
        new PropertyMetadata(string.Empty, OnPrefetchBadgeChanged));

    private readonly MomentPrefetchBadgeHandle _prefetchBadge = new();

    private ReactorHostControl? _host;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoMomentPresenter"/> class.
    /// </summary>
    public VideoMomentPresenter()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 是否保持 16:9 封面比例.
    /// </summary>
    public bool PreserveCoverAspectRatio
    {
        get => (bool)GetValue(PreserveCoverAspectRatioProperty);
        set => SetValue(PreserveCoverAspectRatioProperty, value);
    }

    /// <summary>
    /// 预取角标文字.
    /// </summary>
    public string PrefetchBadgeText
    {
        get => (string)GetValue(PrefetchBadgeTextProperty);
        set => SetValue(PrefetchBadgeTextProperty, value);
    }

    /// <summary>
    /// 预取角标可见性.
    /// </summary>
    public Visibility PrefetchBadgeVisibility
    {
        get => (Visibility)GetValue(PrefetchBadgeVisibilityProperty);
        set => SetValue(PrefetchBadgeVisibilityProperty, value);
    }

    /// <summary>
    /// 预取角标末尾的图标（check / cross / 空）.
    /// </summary>
    public string PrefetchBadgeIcon
    {
        get => (string)GetValue(PrefetchBadgeIconProperty);
        set => SetValue(PrefetchBadgeIconProperty, value);
    }

    /// <summary>
    /// 预取是否进行中.
    /// </summary>
    public bool PrefetchBadgeIsBusy
    {
        get => (bool)GetValue(PrefetchBadgeIsBusyProperty);
        set => SetValue(PrefetchBadgeIsBusyProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(MomentItemViewModel? oldValue, MomentItemViewModel? newValue)
        => Mount();

    private static void OnCoverAspectRatioChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((VideoMomentPresenter)sender).Mount();

    // OnLoaded → Mount 这条已经删掉：卡片每次进出可视树（虚拟化回收、滚动重挂）都会触发 Loaded，
    // 每次都整卡重建（封面/头像重新解码），这是滚动掉帧的一个来源。首次挂载由
    // OnViewModelChanged 覆盖（DP 赋值必然先于 Loaded），这里只留守卫。
    private static void OnPrefetchBadgeChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((VideoMomentPresenter)sender).ApplyPrefetchBadge();

    private void ApplyPrefetchBadge()
        => _prefetchBadge.Apply(
            PrefetchBadgeText,
            PrefetchBadgeIsBusy,
            PrefetchBadgeVisibility == Visibility.Visible,
            PrefetchBadgeIcon);

    /// <summary>上一次真正 Mount 出去的条目（挡住重复 Mount）。</summary>
    private MomentItemViewModel? _mountedVm;

    /// <summary>上一次真正 Mount 出去的比例。</summary>
    private bool _mountedPreserveAspectRatio;

    private void Mount()
    {
        if (ViewModel is null)
        {
            // 卡片被回收时 ViewModel 先被清空（虚拟化复用同一个控件实例），如果这里直接 return，
            // 上一张动态的 Reactor 树会原样留在 RootGrid 里，_mountedVm 也还是旧条目 ——
            // 等这张卡被复用给下一条动态、VM 又恰好与 _mountedVm 同值时，守卫会把 Mount 挡掉，
            // 用户看到的就是「串图」：新动态的位置上挂着上一条的封面和头像。
            // 只 Remove 不 Dispose 也不行：那棵 Reactor 树还会继续跑 Render，是实打实的泄漏。
            if (_host is not null)
            {
                RootGrid.Children.Remove(_host);
                _host.Dispose();
                _host = null;
            }

            _mountedVm = null;
            return;
        }

        // ViewModel 与 PreserveCoverAspectRatio 各会触发一次本方法；没有守卫时同一张卡会被
        // 整树重建两次（封面头像重复解码）。两个输入都没变就直接返回.
        if (ReferenceEquals(_mountedVm, ViewModel) && _mountedPreserveAspectRatio == PreserveCoverAspectRatio)
        {
            return;
        }

        if (_host is null)
        {
            _host = new ReactorHostControl();
            RootGrid.Children.Add(_host);
        }

        // 卡片被回收后换绑新条目时，MomentVideoCard 里的头像/封面会按新条目重建元素：
        // 那里给每个 XamlHostElement 带了按条目身份变化的 TypeKey，
        // Reactor 认到 TypeKey 变了就会卸载旧元素、重新调工厂，
        // 不会把上一条的头像和封面留在回收来的卡片上（刷新后串图就是这个原因）.
        _host.Mount(new MomentVideoCard(ViewModel, PreserveCoverAspectRatio, _prefetchBadge));
        _mountedVm = ViewModel;
        _mountedPreserveAspectRatio = PreserveCoverAspectRatio;
        ApplyPrefetchBadge();
    }
}
