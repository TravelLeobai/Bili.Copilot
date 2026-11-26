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
        Loaded += OnLoaded;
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

    private static void OnPrefetchBadgeChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((VideoMomentPresenter)sender).ApplyPrefetchBadge();

    private void ApplyPrefetchBadge()
        => _prefetchBadge.Apply(
            PrefetchBadgeText,
            PrefetchBadgeIsBusy,
            PrefetchBadgeVisibility == Visibility.Visible,
            PrefetchBadgeIcon);

    private void OnLoaded(object sender, RoutedEventArgs e) => Mount();

    private void Mount()
    {
        if (ViewModel is null)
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
        ApplyPrefetchBadge();
    }
}
