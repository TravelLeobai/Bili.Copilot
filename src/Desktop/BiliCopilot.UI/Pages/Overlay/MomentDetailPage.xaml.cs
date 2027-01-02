// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using DevWinUI;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.BiliKernel.Models.User;
using Richasy.WinUIKernel.Share.Base;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using WinRT.Interop;
using WinUIEx;

namespace BiliCopilot.UI.Pages.Overlay;

/// <summary>
/// 动态图片详情页导航参数.
/// </summary>
public sealed record MomentDetailNavigationArgs(MomentItemViewModel Moment, int InitialIndex = 0);

/// <summary>
/// 动态图片详情浮窗页（居中浮窗 + 压暗背景 + 外侧关闭按钮 + StoriesViewer 图片舞台 + 顶部/底部可显隐渐变阴影 + 左上作者/左下全文/右下自适应按钮 + 右侧评论/点赞/转发）.
/// </summary>
public sealed partial class MomentDetailPage : Page, IParameterPage
{
    private const double SwipeDistanceThreshold = 48.0;
    private const double TapMoveThreshold = 8.0;
    // 与 DevWinUI.ColorArchiveScroll.SetColorTargets 的感知亮度阈值保持一致.
    private const double LightSurfaceLuminanceThreshold = 0.58;
    private const double BackdropTransitionDelayMs = 90.0;
    private const double BackdropTransitionDurationMs = 300.0;
    private const double FloatingCornerRadius = 16.0;

    private readonly ObservableCollection<MomentReactionUser> _likes = [];
    private readonly ObservableCollection<MomentReactionUser> _forwards = [];
    private readonly List<(Uri Display, Uri Original)> _images = [];
    private readonly Dictionary<int, ImageColorAnalysis> _imageAnalyses = [];

    private MomentItemViewModel? _moment;
    private CommentMainViewModel? _commentModule;
    private CancellationTokenSource? _analysisCts;
    private string? _loadedMomentId;
    private string? _reactionOffset;
    private string? _forwardOffset;
    private bool _reactionHasMore;
    private bool _forwardHasMore;
    private readonly List<ScaleTransform> _segmentFills = [];
    private double _currentProgress;
    private bool _isLoadingReactions;
    private bool _isForwardsFullySettled;
    private int _currentIndex;
    private Color _currentBackdropColor = Color.FromArgb(255, 240, 240, 243);
    private Storyboard? _backdropStoryboard;
    private bool _isChromeVisible = true;
    private bool _autoLoopSettingEnabled;
    private bool _autoLoopEnabled;
    private bool _isAutoPlayPaused;
    private bool _isLightActionSurface;
    private bool _isStageHovered;
    private bool _isDraggingImage;
    private uint _dragPointerId;
    private Point _dragStartPoint;
    private DateTimeOffset _lastWheelStepTime = DateTimeOffset.MinValue;

    /// <summary>
    /// Initializes a new instance of the <see cref="MomentDetailPage"/> class.
    /// </summary>
    public MomentDetailPage()
    {
        InitializeComponent();
        _commentModule = this.Get<CommentMainViewModel>();
        CommentPanel.ViewModel = _commentModule;
        CommentSortComboBox.ItemsSource = _commentModule.Sorts;
        _commentModule.Initialized += OnCommentModuleInitialized;
        _commentModule.PropertyChanged += OnCommentModulePropertyChanged;
        SyncCommentSortControl();
        LikesListView.ItemsSource = _likes;
        ForwardsListView.ItemsSource = _forwards;
        ActualThemeChanged += OnActualThemeChanged;
        Unloaded += OnUnloaded;
        ImageStoriesViewer.StoryChanged += OnStoriesStoryChanged;
        ImageStoriesViewer.ProgressChanged += OnStoriesProgressChanged;
        LikeButtonWeightAnimator.Attach(LikeButton, LikeCountText);

        // 透明手势拦截层置于 StoriesViewer 之上：屏蔽组件内置的点击左右切图，仅响应单击显隐阴影与滑动切图.
        ImageGestureOverlay.PointerPressed += OnGesturePointerPressed;
        ImageGestureOverlay.PointerReleased += OnGesturePointerReleased;
        ImageGestureOverlay.PointerCanceled += OnGesturePointerCanceled;
        ImageGestureOverlay.PointerCaptureLost += OnGesturePointerCanceled;
    }

    /// <inheritdoc/>
    public void SetParameter(object? parameter)
    {
        MomentItemViewModel? moment = null;
        var initialIndex = 0;

        if (parameter is MomentDetailNavigationArgs args)
        {
            moment = args.Moment;
            initialIndex = args.InitialIndex;
        }
        else if (parameter is MomentItemViewModel direct)
        {
            moment = direct;
        }

        if (moment is null)
        {
            return;
        }

        _analysisCts?.Cancel();
        _analysisCts?.Dispose();
        _analysisCts = new CancellationTokenSource();

        _moment = moment;
        _loadedMomentId = moment.Data.Id;
        _reactionOffset = null;
        _forwardOffset = null;
        _reactionHasMore = false;
        _forwardHasMore = false;
        _isForwardsFullySettled = false;
        _currentProgress = 0;
        _isChromeVisible = true;
        _isAutoPlayPaused = false;
        _autoLoopSettingEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.MomentDetailAutoLoop, false);
        _autoLoopEnabled = false;
        ImageStoriesViewer.Loop = false;
        ImageStoriesViewer.AutoPlay = false;
        _likes.Clear();
        _forwards.Clear();
        _imageAnalyses.Clear();
        _images.Clear();

        SetChromeVisible(true, animate: false);
        ApplyDefaultBackdropForTheme(animate: false);
        BindMomentHeaderAndActions(moment);
        BindStoriesImages(moment, initialIndex);
        InitializeComments(moment);
        DetailTabBar.SelectedItem = CommentsTab;
        SwitchPane("comments");
        LikesTab.Text = "点赞";
        ForwardsTab.Text = "转发";
        UpdateFloatingLayout(OverlayRoot.ActualWidth, OverlayRoot.ActualHeight);
        _ = LoadReactionsAsync(moment.Data.Id, initialLoad: true, fetchReaction: true, fetchForward: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _backdropStoryboard?.Stop();
        _backdropStoryboard = null;
        _analysisCts?.Cancel();
        _analysisCts?.Dispose();
        _analysisCts = null;
        if (_commentModule is not null)
        {
            _commentModule.Initialized -= OnCommentModuleInitialized;
            _commentModule.PropertyChanged -= OnCommentModulePropertyChanged;
        }
        ImageStoriesViewer.ItemsSource = null;
    }

    private void OnOverlayRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateFloatingLayout(e.NewSize.Width, e.NewSize.Height);
    }

    /// <summary>
    /// 按当前窗口内容区宽度响应式调整浮窗宽高与右栏宽度，并让关闭按钮始终留在安全可见区域.
    /// </summary>
    private void UpdateFloatingLayout(double hostWidth, double hostHeight)
    {
        if (hostWidth <= 0 || hostHeight <= 0)
        {
            return;
        }

        // 外侧关闭按钮占 50px（40px 宽 + 10px 间距），窄屏时收回卡片内右上角避免裁切.
        var placeCloseInside = hostWidth < 780;
        var closeReserve = placeCloseInside ? 0 : 100;
        var horizontalMargin = hostWidth >= 1100 ? 64 : 24;
        var verticalMargin = hostHeight >= 760 ? 52 : 24;

        var cardWidth = Math.Clamp(hostWidth - (horizontalMargin * 2) - closeReserve, Math.Min(560, hostWidth - 24), 1240);
        var cardHeight = Math.Clamp(hostHeight - (verticalMargin * 2), Math.Min(420, hostHeight - 24), 840);

        FloatingCard.Width = cardWidth;
        FloatingCard.Height = cardHeight;

        var rightPaneWidth = cardWidth >= 1060 ? 380 : (cardWidth >= 820 ? 340 : Math.Clamp(cardWidth * 0.4, 240, 320));
        RightPaneColumn.Width = new GridLength(rightPaneWidth);

        if (placeCloseInside)
        {
            Grid.SetColumn(CloseButton, 0);
            CloseButton.Margin = new Thickness(0, 10, 10, 0);
        }
        else
        {
            Grid.SetColumn(CloseButton, 1);
            CloseButton.Margin = new Thickness(10, 0, 0, 0);
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_imageAnalyses.TryGetValue(_currentIndex, out var analysis))
        {
            ApplyImageVisualAdaptation(analysis, animate: true);
        }
        else
        {
            ApplyDefaultBackdropForTheme(animate: true);
        }

        ApplyStoriesChromeContrast();
    }

    private void ApplyDefaultBackdropForTheme(bool animate)
    {
        var isDark = ActualTheme == ElementTheme.Dark;
        var color = isDark ? Color.FromArgb(255, 22, 22, 26) : Color.FromArgb(255, 240, 240, 243);
        SetBackdropColor(color, animate);
        ApplyAdaptiveActionButtons(_isChromeVisible ? false : !isDark);
    }

    private void BindMomentHeaderAndActions(MomentItemViewModel moment)
    {
        AuthorAvatar.Source = moment.Avatar;
        AuthorNameText.Text = moment.Author ?? string.Empty;
        PublishTipText.Text = moment.Tip ?? string.Empty;

        if (moment.Description is not null && !string.IsNullOrWhiteSpace(moment.Description.Text))
        {
            DescriptionBlock.Text = moment.Description;
            DescriptionScroll.Visibility = Visibility.Visible;
        }
        else
        {
            DescriptionBlock.Text = null!;
            DescriptionScroll.Visibility = Visibility.Collapsed;
        }

        SyncLikeVisual(moment);
    }

    private void SyncLikeVisual(MomentItemViewModel moment)
    {
        LikeButton.IsChecked = moment.IsLiked;
        LikeIcon.IconVariant = moment.IsLiked ? FluentIcons.Common.IconVariant.Filled : FluentIcons.Common.IconVariant.Regular;
        LikeCountText.Text = moment.LikeCount is > 0 ? moment.LikeCount.Value.ToString() : "点赞";
        ApplyAdaptiveActionButtons(_isLightActionSurface);
    }

    private void BindStoriesImages(MomentItemViewModel moment, int initialIndex)
    {
        var rawImages = moment.FindInnerContent<IEnumerable<BiliImage>>()?.Where(static i => i?.Uri is not null).ToList() ?? [];
        var stories = new List<StoryItem>(rawImages.Count);
        for (var i = 0; i < rawImages.Count; i++)
        {
            var img = rawImages[i];
            var original = ImageUrlToolkit.GetOriginalUri(img.Uri);
            // 动图不能追加 @1440w.webp（B 站会转成 WebP，WinUI BitmapImage 仅原生自动播放 GIF）；
            // 保留原始 .gif 地址交给 StoriesViewer 内置 BitmapImage 自动播放.
            var display = IsAnimatedGif(original)
                ? original
                : (ImageUrlToolkit.BuildAspectPreservingSource(img.Uri, 1440) as Uri ?? img.Uri);
            _images.Add((display, original));
            stories.Add(new StoryItem
            {
                Id = $"{moment.Data.Id}-{i}",
                ImageUri = display,
                Caption = string.Empty,
            });
        }

        ImageStoriesViewer.ItemsSource = stories;

        // 单张图片自动关闭轮播，多张图片且设置项开启时自动启用轮播.
        _autoLoopEnabled = _autoLoopSettingEnabled && stories.Count > 1;
        ImageStoriesViewer.Loop = _autoLoopEnabled;
        ImageStoriesViewer.AutoPlay = _autoLoopEnabled;
        if (_autoLoopEnabled && !_isAutoPlayPaused)
        {
            ImageStoriesViewer.Resume();
        }
        else
        {
            ImageStoriesViewer.Pause();
        }

        if (stories.Count > 0)
        {
            _currentIndex = Math.Clamp(initialIndex, 0, stories.Count - 1);
            UpdateNavButtonsVisibility();
            RebuildStaticSegmentBar();
            ImageStoriesViewer.DispatcherQueue?.TryEnqueue(() =>
            {
                ImageStoriesViewer.SelectedIndex = _currentIndex;
                ClearStoriesViewerBuiltInChrome();
                ApplyStoriesChromeContrast();
            });
            _ = AnalyzeAndApplyImageAsync(_currentIndex);
            PrefetchNeighborAnalysis(_currentIndex);
        }
        else
        {
            _currentIndex = 0;
            RebuildStaticSegmentBar();
            UpdateNavButtonsVisibility();
        }
    }

    private void OnStoriesViewerLoaded(object sender, RoutedEventArgs e)
    {
        ClearStoriesViewerBuiltInChrome();
        ApplyStoriesChromeContrast();
    }

    /// <summary>
    /// 清除 DevWinUI.StoriesViewer 模板内部的纯黑底与内置顶部/底部渐变阴影，
    /// 确保外层中位色背景透出且点击隐藏阴影后画面无残留暗带；未开自动轮播时隐藏其空进度条改用静态实心条.
    /// </summary>
    private void ClearStoriesViewerBuiltInChrome()
    {
        ClearBuiltInChromeRecursive(ImageStoriesViewer, depth: 0, maxDepth: 14);
    }

    private void ClearBuiltInChromeRecursive(DependencyObject node, int depth, int maxDepth)
    {
        if (depth > maxDepth)
        {
            return;
        }

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is FrameworkElement fe
                && (fe.Name == "PART_SegmentHost" || fe.Name.Contains("SegmentHost", StringComparison.OrdinalIgnoreCase)))
            {
                // 始终隐藏 StoriesViewer 内置进度条：它位于 ZIndex=0，会被外层 TopScrimBorder 盖住发灰，
                // 统一改由置顶在阴影之上的 StaticSegmentBar（ZIndex=10）绘制静态实心与自动轮播实时进度.
                fe.Opacity = 0;
                fe.Visibility = Visibility.Collapsed;
                continue;
            }

            if (child is ButtonBase or Image or TextBlock or ProgressBar or ProgressRing or ItemsControl)
            {
                continue;
            }

            if (child is Panel panel && ShouldClearBrush(panel.Background))
            {
                panel.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
            else if (child is Border border && ShouldClearBrush(border.Background))
            {
                border.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
            else if (child is Microsoft.UI.Xaml.Shapes.Rectangle rect && ShouldClearBrush(rect.Fill))
            {
                rect.Fill = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }

            ClearBuiltInChromeRecursive(child, depth + 1, maxDepth);
        }
    }

    private static bool ShouldClearBrush(Brush? brush)
    {
        if (brush is LinearGradientBrush)
        {
            return true;
        }

        return brush is SolidColorBrush solid && solid.Color.A > 10;
    }

    private void RebuildStaticSegmentBar()
    {
        StaticSegmentBar.Children.Clear();
        StaticSegmentBar.ColumnDefinitions.Clear();
        _segmentFills.Clear();

        if (_images.Count <= 1)
        {
            StaticSegmentBar.Visibility = Visibility.Collapsed;
            return;
        }

        StaticSegmentBar.Visibility = Visibility.Visible;
        for (var i = 0; i < _images.Count; i++)
        {
            StaticSegmentBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var track = new Border
            {
                Height = 3.5,
                CornerRadius = new CornerRadius(1.75),
                Background = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
            };
            var scale = new ScaleTransform { ScaleX = 0.0 };
            var fill = new Border
            {
                Height = 3.5,
                CornerRadius = new CornerRadius(1.75),
                Background = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
                RenderTransformOrigin = new Point(0, 0.5),
                RenderTransform = scale,
            };
            track.Child = fill;
            Grid.SetColumn(track, i);
            StaticSegmentBar.Children.Add(track);
            _segmentFills.Add(scale);
        }

        UpdateStaticSegmentBarFill();
    }

    private void UpdateStaticSegmentBarFill()
    {
        if (StaticSegmentBar.Visibility != Visibility.Visible)
        {
            return;
        }

        for (var i = 0; i < _segmentFills.Count; i++)
        {
            double value;
            if (i < _currentIndex)
            {
                value = 1.0;
            }
            else if (i == _currentIndex)
            {
                value = _autoLoopEnabled ? Math.Clamp(_currentProgress, 0.0, 1.0) : 1.0;
            }
            else
            {
                value = 0.0;
            }

            _segmentFills[i].ScaleX = value;
        }
    }

    private void OnStoriesProgressChanged(object? sender, double progress)
    {
        _currentProgress = progress;
        if (_autoLoopEnabled)
        {
            UpdateStaticSegmentBarFill();
        }
    }

    /// <summary>
    /// 让顶部分段进度条在有阴影时保持高对比白色，在隐藏阴影后按条带背后图片+背景色的实际亮度自动切换亮/暗色.
    /// </summary>
    private void ApplyStoriesChromeContrast()
    {
        var isLightBehindBar = false;
        if (!_isChromeVisible)
        {
            if (_imageAnalyses.TryGetValue(_currentIndex, out var analysis))
            {
                var stageSize = new Size(ImageStageHost.ActualWidth, ImageStageHost.ActualHeight);
                isLightBehindBar = ImageColorAnalyzer.SampleTopBarLuminance(analysis, stageSize, _currentBackdropColor)
                    >= LightSurfaceLuminanceThreshold;
            }
            else
            {
                isLightBehindBar = ImageColorAnalyzer.ComputeLuminance(_currentBackdropColor)
                    >= LightSurfaceLuminanceThreshold;
            }
        }

        var trackColor = isLightBehindBar
            ? Color.FromArgb(0x3D, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF);
        var progressColor = isLightBehindBar
            ? Color.FromArgb(0xDD, 0x14, 0x14, 0x18)
            : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);

        var trackBrush = new SolidColorBrush(trackColor);
        var fillBrush = new SolidColorBrush(progressColor);
        ImageStoriesViewer.TrackBrush = trackBrush;
        ImageStoriesViewer.ProgressBrush = fillBrush;

        foreach (var child in StaticSegmentBar.Children)
        {
            if (child is Border track)
            {
                track.Background = trackBrush;
                if (track.Child is Border fill)
                {
                    fill.Background = fillBrush;
                }
            }
        }
    }

    private void OnStoriesStoryChanged(object? sender, int index)
    {
        SyncActiveImageIndex(index);
    }

    private void SyncActiveImageIndex(int index)
    {
        if (index < 0 || index >= _images.Count || index == _currentIndex)
        {
            UpdateNavButtonsVisibility();
            return;
        }

        _currentIndex = index;
        _currentProgress = 0;
        ClearStoriesViewerBuiltInChrome();
        UpdateStaticSegmentBarFill();
        UpdateNavButtonsVisibility();
        if (_imageAnalyses.TryGetValue(_currentIndex, out var cached))
        {
            ApplyImageVisualAdaptation(cached, animate: true);
        }
        else
        {
            _ = AnalyzeAndApplyImageAsync(_currentIndex);
        }

        PrefetchNeighborAnalysis(_currentIndex);
    }

    private static bool IsAnimatedGif(Uri uri)
        => uri.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

    private static Uri GetColorAnalysisUri(Uri display, Uri original)
        => IsAnimatedGif(original)
            ? (ImageUrlToolkit.BuildAspectPreservingSource(original, 480) as Uri ?? display)
            : display;

    private async Task AnalyzeAndApplyImageAsync(int index)
    {
        if (index < 0 || index >= _images.Count)
        {
            return;
        }

        var ct = _analysisCts?.Token ?? CancellationToken.None;
        var (display, original) = _images[index];
        var analysisUri = GetColorAnalysisUri(display, original);
        var analysis = await ImageColorAnalyzer.DownloadAndAnalyzeAsync(analysisUri, original, ct);
        if (ct.IsCancellationRequested || analysis is null)
        {
            return;
        }

        _imageAnalyses[index] = analysis;
        if (index == _currentIndex)
        {
            ApplyImageVisualAdaptation(analysis, animate: true);
        }
    }

    private void PrefetchNeighborAnalysis(int centerIndex)
    {
        var ct = _analysisCts?.Token ?? CancellationToken.None;
        foreach (var offset in new[] { -1, 1 })
        {
            var idx = centerIndex + offset;
            if (idx < 0 || idx >= _images.Count || _imageAnalyses.ContainsKey(idx))
            {
                continue;
            }

            var (display, original) = _images[idx];
            var analysisUri = GetColorAnalysisUri(display, original);
            _ = Task.Run(async () =>
            {
                var result = await ImageColorAnalyzer.DownloadAndAnalyzeAsync(analysisUri, original, ct).ConfigureAwait(false);
                if (result is not null && !ct.IsCancellationRequested)
                {
                    DispatcherQueue?.TryEnqueue(() =>
                    {
                        if (!ct.IsCancellationRequested)
                        {
                            _imageAnalyses[idx] = result;
                        }
                    });
                }
            }, ct);
        }
    }

    private void ApplyImageVisualAdaptation(ImageColorAnalysis analysis, bool animate)
    {
        var backdrop = ImageColorAnalyzer.AdaptBackdropColor(analysis, ActualTheme);
        SetBackdropColor(backdrop, animate, delayForImageLead: animate);
        RefreshActionButtonsForCurrentState();
        ApplyStoriesChromeContrast();
    }

    private void RefreshActionButtonsForCurrentState()
    {
        // 顶部/底部渐变阴影在显示时为深色渐变，此时使用亮色文字按钮保证可读性.
        ApplyAdaptiveActionButtons(isLightSurface: false);
    }

    private void SetBackdropColor(Color target, bool animate, bool delayForImageLead = false)
    {
        _currentBackdropColor = target;
        _backdropStoryboard?.Stop();
        _backdropStoryboard = null;

        if (!animate || !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            ImageBackdropBrush.Color = target;
            return;
        }

        // 切图时背景色延迟 ~90ms 启动过渡，让新图片先到位、背景色随后柔和跟进.
        var animation = new ColorAnimation
        {
            From = ImageBackdropBrush.Color,
            To = target,
            BeginTime = delayForImageLead ? TimeSpan.FromMilliseconds(BackdropTransitionDelayMs) : TimeSpan.Zero,
            Duration = new Duration(TimeSpan.FromMilliseconds(BackdropTransitionDurationMs)),
            EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 3.8 },
        };
        var sb = new Storyboard();
        Storyboard.SetTarget(animation, ImageBackdropBrush);
        Storyboard.SetTargetProperty(animation, nameof(SolidColorBrush.Color));
        sb.Children.Add(animation);
        _backdropStoryboard = sb;
        sb.Begin();
    }

    private void ApplyAdaptiveActionButtons(bool isLightSurface)
    {
        _isLightActionSurface = isLightSurface;
        ActionOverlayPanel.RequestedTheme = isLightSurface ? ElementTheme.Light : ElementTheme.Dark;

        var fgColor = isLightSurface
            ? Color.FromArgb(0xEB, 0x14, 0x14, 0x18)
            : Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF);
        var bgColor = isLightSurface
            ? Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x4D, 0x14, 0x14, 0x18);
        var borderColor = isLightSurface
            ? Color.FromArgb(0x2E, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF);

        var fg = new SolidColorBrush(fgColor);
        var bg = new SolidColorBrush(bgColor);
        var border = new SolidColorBrush(borderColor);

        var isLiked = _moment?.IsLiked == true;
        if (isLiked)
        {
            var accentBrush = ResolveThemeBrush("AccentFillColorDefaultBrush", Color.FromArgb(0xFF, 0x00, 0x78, 0xD4));
            var onAccentBrush = ResolveThemeBrush("TextOnAccentFillColorPrimaryBrush", Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
            LikeButton.Foreground = onAccentBrush;
            LikeButton.Background = accentBrush;
            LikeButton.BorderBrush = accentBrush;
            LikeIcon.Foreground = onAccentBrush;
            LikeCountText.Foreground = onAccentBrush;
            LikeButton.Resources["ToggleButtonBackgroundChecked"] = accentBrush;
            LikeButton.Resources["ToggleButtonBackgroundCheckedPointerOver"] = accentBrush;
            LikeButton.Resources["ToggleButtonBackgroundCheckedPressed"] = accentBrush;
            LikeButton.Resources["ToggleButtonBorderBrushChecked"] = accentBrush;
            LikeButton.Resources["ToggleButtonBorderBrushCheckedPointerOver"] = accentBrush;
            LikeButton.Resources["ToggleButtonBorderBrushCheckedPressed"] = accentBrush;
            LikeButton.Resources["ToggleButtonForegroundChecked"] = onAccentBrush;
            LikeButton.Resources["ToggleButtonForegroundCheckedPointerOver"] = onAccentBrush;
            LikeButton.Resources["ToggleButtonForegroundCheckedPressed"] = onAccentBrush;
        }
        else
        {
            LikeButton.Foreground = fg;
            LikeButton.Background = bg;
            LikeButton.BorderBrush = border;
            LikeIcon.Foreground = fg;
            LikeCountText.Foreground = fg;
        }

        ForwardButton.Foreground = fg;
        ForwardButton.Background = bg;
        ForwardButton.BorderBrush = border;
        ForwardIcon.Foreground = fg;
        ForwardText.Foreground = fg;
    }

    private static Brush ResolveThemeBrush(string key, Color fallback)
    {
        if (Application.Current.Resources.TryGetValue(key, out var val) && val is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }

    private void ToggleChrome()
    {
        SetChromeVisible(!_isChromeVisible, animate: true);
    }

    private void SetChromeVisible(bool visible, bool animate)
    {
        _isChromeVisible = visible;
        var targetOpacity = visible ? 1.0 : 0.0;

        TopAuthorHeader.IsHitTestVisible = visible;
        BottomChromeContent.IsHitTestVisible = visible;
        DescriptionScroll.IsHitTestVisible = visible;
        ActionOverlayPanel.IsHitTestVisible = visible;

        AnimateChromeElement(TopScrimBorder, TopScrimTranslate, targetOpacity, visible ? 0.0 : -44.0, animate, visible);
        AnimateChromeElement(TopAuthorHeader, TopAuthorTranslate, targetOpacity, visible ? 0.0 : -32.0, animate, visible);
        AnimateChromeElement(BottomScrimBorder, BottomScrimTranslate, targetOpacity, visible ? 0.0 : 56.0, animate, visible);
        AnimateChromeElement(BottomChromeContent, BottomChromeTranslate, targetOpacity, visible ? 0.0 : 36.0, animate, visible);

        ApplyStoriesChromeContrast();
    }

    private static void AnimateChromeElement(
        UIElement element,
        TranslateTransform transform,
        double targetOpacity,
        double targetOffsetY,
        bool animate,
        bool entering)
    {
        if (!animate)
        {
            element.Opacity = targetOpacity;
            transform.Y = targetOffsetY;
            return;
        }

        // 临界阻尼平滑曲线：进入略长并柔和收尾，撤离干净利落无回弹抖动.
        var duration = TimeSpan.FromMilliseconds(entering ? 320 : 250);
        EasingFunctionBase easing = entering
            ? new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.2 }
            : new CubicEase { EasingMode = EasingMode.EaseInOut };

        var opacityAnim = new DoubleAnimation
        {
            To = targetOpacity,
            Duration = new Duration(duration),
            EasingFunction = easing,
        };
        var moveAnim = new DoubleAnimation
        {
            To = targetOffsetY,
            Duration = new Duration(duration),
            EasingFunction = easing,
        };

        var sb = new Storyboard();
        Storyboard.SetTarget(opacityAnim, element);
        Storyboard.SetTargetProperty(opacityAnim, nameof(UIElement.Opacity));
        Storyboard.SetTarget(moveAnim, transform);
        Storyboard.SetTargetProperty(moveAnim, nameof(TranslateTransform.Y));
        sb.Children.Add(opacityAnim);
        sb.Children.Add(moveAnim);
        sb.Begin();
    }

    private static void AnimateOpacity(UIElement element, double targetOpacity, bool animate)
    {
        if (!animate)
        {
            element.Opacity = targetOpacity;
            return;
        }

        var animation = new DoubleAnimation
        {
            To = targetOpacity,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        var sb = new Storyboard();
        Storyboard.SetTarget(animation, element);
        Storyboard.SetTargetProperty(animation, nameof(UIElement.Opacity));
        sb.Children.Add(animation);
        sb.Begin();
    }

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 用 Composition RoundedRectangleGeometry 硬件裁剪，确保 StoriesViewer 图片与渐变阴影严格贴合浮窗左侧圆角.
        var visual = ElementCompositionPreview.GetElementVisual(ImageStageHost);
        var compositor = visual.Compositor;
        var geom = compositor.CreateRoundedRectangleGeometry();
        geom.Size = new System.Numerics.Vector2((float)(e.NewSize.Width + FloatingCornerRadius), (float)e.NewSize.Height);
        geom.CornerRadius = new System.Numerics.Vector2((float)FloatingCornerRadius, (float)FloatingCornerRadius);
        visual.Clip = compositor.CreateGeometricClip(geom);

        RefreshActionButtonsForCurrentState();
        ApplyStoriesChromeContrast();
    }

    private void OnStagePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isStageHovered = true;
        UpdateNavButtonsVisibility();
    }

    private void OnStagePointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isStageHovered = false;
        _isDraggingImage = false;
        UpdateNavButtonsVisibility();
    }

    private void OnStagePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isStageHovered)
        {
            _isStageHovered = true;
            UpdateNavButtonsVisibility();
        }
    }

    private void OnGesturePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(ImageGestureOverlay);
        if (point.Properties.IsLeftButtonPressed || e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            _isDraggingImage = true;
            _dragPointerId = e.Pointer.PointerId;
            _dragStartPoint = point.Position;
            ImageGestureOverlay.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnGesturePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingImage || e.Pointer.PointerId != _dragPointerId)
        {
            return;
        }

        _isDraggingImage = false;
        ImageGestureOverlay.ReleasePointerCapture(e.Pointer);

        var end = e.GetCurrentPoint(ImageGestureOverlay).Position;
        var dx = end.X - _dragStartPoint.X;
        var dy = end.Y - _dragStartPoint.Y;

        if (_images.Count > 1 && Math.Abs(dx) >= SwipeDistanceThreshold && Math.Abs(dx) > Math.Abs(dy) * 1.15)
        {
            StepImage(dx < 0 ? 1 : -1);
            e.Handled = true;
        }
        else if (Math.Abs(dx) <= TapMoveThreshold && Math.Abs(dy) <= TapMoveThreshold)
        {
            // 单击图片只显隐顶部/底部阴影与叠加文字，不再切换图片.
            ToggleChrome();
            e.Handled = true;
        }
    }

    private void OnGesturePointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId == _dragPointerId)
        {
            _isDraggingImage = false;
        }
    }

    private void OnStagePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_images.Count <= 1)
        {
            return;
        }

        var props = e.GetCurrentPoint(ImageStageHost).Properties;
        var isHorizontal = props.IsHorizontalMouseWheel;
        var shiftDown = (e.KeyModifiers & VirtualKeyModifiers.Shift) == VirtualKeyModifiers.Shift;
        if (!isHorizontal && !shiftDown)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if ((now - _lastWheelStepTime).TotalMilliseconds < 240)
        {
            return;
        }

        var delta = props.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        _lastWheelStepTime = now;
        var step = isHorizontal ? (delta > 0 ? 1 : -1) : (delta > 0 ? -1 : 1);
        StepImage(step);
        e.Handled = true;
    }

    private void UpdateNavButtonsVisibility()
    {
        var hasMultiple = _images.Count > 1;
        var canPrev = hasMultiple && (_autoLoopEnabled || _currentIndex > 0);
        var canNext = hasMultiple && (_autoLoopEnabled || _currentIndex < _images.Count - 1);

        AnimateNavButton(PrevImageButton, canPrev && _isStageHovered, canPrev);
        AnimateNavButton(NextImageButton, canNext && _isStageHovered, canNext);
    }

    private static void AnimateNavButton(Button button, bool show, bool isAvailable)
    {
        button.Visibility = isAvailable ? Visibility.Visible : Visibility.Collapsed;
        button.IsHitTestVisible = show && isAvailable;

        var targetOpacity = show && isAvailable ? 0.92 : 0.0;
        if (Math.Abs(button.Opacity - targetOpacity) < 0.01)
        {
            return;
        }

        AnimateOpacity(button, targetOpacity, animate: true);
    }

    private void StepImage(int delta)
    {
        if (_images.Count <= 1)
        {
            return;
        }

        var target = _autoLoopEnabled
            ? (_currentIndex + delta + _images.Count) % _images.Count
            : Math.Clamp(_currentIndex + delta, 0, _images.Count - 1);
        if (target == _currentIndex)
        {
            return;
        }

        _currentIndex = target;
        _currentProgress = 0;
        ImageStoriesViewer.GoTo(target);
        if (ImageStoriesViewer.SelectedIndex != target)
        {
            ImageStoriesViewer.SelectedIndex = target;
        }

        UpdateStaticSegmentBarFill();
        UpdateNavButtonsVisibility();
        if (_imageAnalyses.TryGetValue(_currentIndex, out var cached))
        {
            ApplyImageVisualAdaptation(cached, animate: true);
        }
        else
        {
            _ = AnalyzeAndApplyImageAsync(_currentIndex);
        }

        PrefetchNeighborAnalysis(_currentIndex);
    }

    private void OnPrevImageClick(object sender, RoutedEventArgs e) => StepImage(-1);

    private void OnNextImageClick(object sender, RoutedEventArgs e) => StepImage(1);

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        CloseFloatingOverlay();
    }

    private void OnBackdropTapped(object sender, TappedRoutedEventArgs e)
    {
        CloseFloatingOverlay();
    }

    private void OnPageKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            CloseFloatingOverlay();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Left)
        {
            StepImage(-1);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Right)
        {
            StepImage(1);
            e.Handled = true;
        }
    }

    private void CloseFloatingOverlay()
    {
        this.Get<NavigationViewModel>().Back();
    }

    private void OnImageContextMenuOpening(object sender, object e)
    {
        var hasMultiple = _images.Count > 1;
        ImageNavMenuSeparator.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        MenuPrevImage.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        MenuNextImage.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        MenuPrevImage.IsEnabled = _autoLoopEnabled || _currentIndex > 0;
        MenuNextImage.IsEnabled = _autoLoopEnabled || _currentIndex < _images.Count - 1;
        MenuToggleAutoPlay.Visibility = _autoLoopEnabled ? Visibility.Visible : Visibility.Collapsed;
        MenuToggleAutoPlay.Text = _isAutoPlayPaused ? "继续轮播" : "暂停轮播";
        MenuToggleAutoPlayIcon.Symbol = _isAutoPlayPaused
            ? FluentIcons.Common.Symbol.Play
            : FluentIcons.Common.Symbol.Pause;
    }

    private void OnToggleAutoPlayClick(object sender, RoutedEventArgs e)
    {
        if (!_autoLoopEnabled)
        {
            return;
        }

        _isAutoPlayPaused = !_isAutoPlayPaused;
        if (_isAutoPlayPaused)
        {
            ImageStoriesViewer.Pause();
        }
        else
        {
            ImageStoriesViewer.Resume();
        }
    }

    private async void OnSaveImageClick(object sender, RoutedEventArgs e)
    {
        if (_currentIndex < 0 || _currentIndex >= _images.Count)
        {
            return;
        }

        var (display, original) = _images[_currentIndex];
        var fileName = Path.GetFileName(original.LocalPath);
        if (string.IsNullOrEmpty(fileName))
        {
            fileName = "image.jpg";
        }

        var extension = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(extension))
        {
            extension = ".jpg";
            fileName += extension;
        }

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            SuggestedFileName = fileName,
        };
        picker.FileTypeChoices.Add($"{extension.TrimStart('.').ToUpperInvariant()} 图片", [extension]);
        InitializeWithWindow.Initialize(picker, this.Get<AppViewModel>().ActivatedWindow.GetWindowHandle());
        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        try
        {
            var analysis = await ImageColorAnalyzer.DownloadAndAnalyzeAsync(original, display);
            if (analysis is null)
            {
                this.Get<AppViewModel>().ShowTipCommand.Execute(("图片下载失败", InfoType.Error));
                return;
            }

            await using var stream = await file.OpenStreamForWriteAsync();
            await stream.WriteAsync(analysis.Bytes);
            this.Get<AppViewModel>().ShowTipCommand.Execute((
                Toolkits.ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.Saved),
                InfoType.Success));
        }
        catch (Exception ex)
        {
            this.Get<ILogger<MomentDetailPage>>().LogWarning(ex, "动态详情页保存图片失败 uri={Uri}", original);
            this.Get<AppViewModel>().ShowTipCommand.Execute(("保存图片失败", InfoType.Error));
        }
    }

    private async void OnCopyImageClick(object sender, RoutedEventArgs e)
    {
        if (_currentIndex < 0 || _currentIndex >= _images.Count)
        {
            return;
        }

        try
        {
            var (display, original) = _images[_currentIndex];
            var analysis = await ImageColorAnalyzer.DownloadAndAnalyzeAsync(original, display);
            if (analysis is null)
            {
                this.Get<AppViewModel>().ShowTipCommand.Execute(("复制图片失败", InfoType.Error));
                return;
            }

            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(analysis.Bytes.AsBuffer());
            stream.Seek(0);

            var dataPackage = new DataPackage();
            dataPackage.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(dataPackage);
            Clipboard.Flush();
            this.Get<AppViewModel>().ShowTipCommand.Execute(("图片已复制", InfoType.Success));
        }
        catch (Exception ex)
        {
            this.Get<ILogger<MomentDetailPage>>().LogWarning(ex, "动态详情页复制图片失败");
            this.Get<AppViewModel>().ShowTipCommand.Execute(("复制图片失败", InfoType.Error));
        }
    }

    private void OnCopyImageLinkClick(object sender, RoutedEventArgs e)
    {
        if (_currentIndex < 0 || _currentIndex >= _images.Count)
        {
            return;
        }

        var dataPackage = new DataPackage();
        dataPackage.SetText(_images[_currentIndex].Original.OriginalString);
        Clipboard.SetContent(dataPackage);
        Clipboard.Flush();
        this.Get<AppViewModel>().ShowTipCommand.Execute(("图片链接已复制", InfoType.Success));
    }

    private async void OnOpenOriginalInBrowserClick(object sender, RoutedEventArgs e)
    {
        if (_currentIndex < 0 || _currentIndex >= _images.Count)
        {
            return;
        }

        await Launcher.LaunchUriAsync(_images[_currentIndex].Original);
    }

    private void InitializeComments(MomentItemViewModel moment)
    {
        if (_commentModule is null || string.IsNullOrWhiteSpace(moment.Data.CommentId) || moment.Data.CommentType is null)
        {
            return;
        }

        _commentModule.Initialize(
            moment.Data.CommentId,
            moment.Data.CommentType.Value,
            CommentSortType.Hot,
            AiBlockedLogService.BuildMomentUrl(moment.Data.Id));
        _ = _commentModule.LoadItemsCommand.ExecuteAsync(default);
    }

    private async Task LoadReactionsAsync(string? momentId, bool initialLoad, bool fetchReaction, bool fetchForward)
    {
        if (string.IsNullOrWhiteSpace(momentId) || _isLoadingReactions)
        {
            return;
        }

        _isLoadingReactions = true;
        if (initialLoad)
        {
            ReactionsLoadingRing.IsActive = true;
            ReactionsLoadingRing.Visibility = Visibility.Visible;
        }

        try
        {
            var logger = this.Get<ILogger<MomentDetailPage>>();
            var result = await MomentReactionService.GetReactionsAsync(
                momentId,
                _reactionOffset,
                _forwardOffset,
                fetchReaction,
                fetchForward,
                logger);

            if (!string.Equals(_loadedMomentId, momentId, StringComparison.Ordinal))
            {
                return;
            }

            if (fetchReaction)
            {
                _reactionOffset = result.ReactionOffset;
                _reactionHasMore = result.ReactionHasMore;
                var seenLikes = _likes.Select(static u => u.Mid).ToHashSet(StringComparer.Ordinal);
                foreach (var user in result.Likes)
                {
                    if (string.IsNullOrEmpty(user.Mid) || seenLikes.Add(user.Mid))
                    {
                        _likes.Add(user);
                    }
                }
            }

            if (fetchForward)
            {
                _forwardOffset = result.ForwardOffset;
                _forwardHasMore = result.ForwardHasMore;
            }

            var seenForwards = _forwards.Select(static u => $"{u.Mid}|{u.ActionText}").ToHashSet(StringComparer.Ordinal);
            foreach (var user in result.Forwards)
            {
                var key = $"{user.Mid}|{user.ActionText}";
                if (seenForwards.Add(key))
                {
                    _forwards.Add(user);
                }
            }

            // 首次加载时尽量把转发页一口气拉全（安全上限 20 页 / 500 条），拉完再显示转发数量.
            if (initialLoad && fetchForward)
            {
                var pages = 1;
                const int maxPages = 20;
                const int maxItems = 500;
                while (_forwardHasMore
                    && !string.IsNullOrWhiteSpace(_forwardOffset)
                    && pages < maxPages
                    && _forwards.Count < maxItems)
                {
                    await Task.Delay(120);
                    if (!string.Equals(_loadedMomentId, momentId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    var next = await MomentReactionService.GetReactionsAsync(
                        momentId,
                        reactionOffset: null,
                        forwardOffset: _forwardOffset,
                        fetchReaction: false,
                        fetchForward: true,
                        logger: logger);
                    if (!string.Equals(_loadedMomentId, momentId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    var addedAny = false;
                    foreach (var user in next.Forwards)
                    {
                        var key = $"{user.Mid}|{user.ActionText}";
                        if (seenForwards.Add(key))
                        {
                            _forwards.Add(user);
                            addedAny = true;
                        }
                    }

                    var progressed = !string.Equals(next.ForwardOffset, _forwardOffset, StringComparison.Ordinal);
                    _forwardOffset = next.ForwardOffset;
                    _forwardHasMore = next.ForwardHasMore && progressed && addedAny;
                    pages++;
                }

                _isForwardsFullySettled = true;
            }
            else if (fetchForward && !_forwardHasMore)
            {
                _isForwardsFullySettled = true;
            }

            UpdateReactionsUi();
        }
        finally
        {
            _isLoadingReactions = false;
            if (string.Equals(_loadedMomentId, momentId, StringComparison.Ordinal))
            {
                ReactionsLoadingRing.IsActive = false;
                ReactionsLoadingRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void UpdateReactionsUi()
    {
        LikesEmptyHolder.Visibility = _likes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ForwardsEmptyHolder.Visibility = _forwards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LikesLoadMoreButton.Visibility = _reactionHasMore ? Visibility.Visible : Visibility.Collapsed;
        ForwardsLoadMoreButton.Visibility = _forwardHasMore ? Visibility.Visible : Visibility.Collapsed;
        LikesTab.Text = "点赞";
        ForwardsTab.Text = _isForwardsFullySettled && _forwards.Count > 0
            ? $"转发 ({_forwards.Count}{(_forwardHasMore ? "+" : string.Empty)})"
            : "转发";
    }

    private void OnLoadMoreLikesClick(object sender, RoutedEventArgs e)
        => _ = LoadReactionsAsync(_loadedMomentId, initialLoad: false, fetchReaction: true, fetchForward: false);

    private void OnLoadMoreForwardsClick(object sender, RoutedEventArgs e)
        => _ = LoadReactionsAsync(_loadedMomentId, initialLoad: false, fetchReaction: false, fetchForward: true);

    private void OnReactionUserClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is MomentReactionUser user && !string.IsNullOrWhiteSpace(user.Mid))
        {
            var profile = new UserProfile(user.Mid, user.Name, user.Avatar is not null ? new BiliImage(user.Avatar) : null);
            this.Get<NavigationViewModel>().NavigateToOver(typeof(UserSpacePage), profile);
        }
    }

    private void OnDetailTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = (sender.SelectedItem as SelectorBarItem)?.Tag as string ?? "comments";
        SwitchPane(tag);
    }

    private void OnCommentModuleInitialized(object? sender, EventArgs e)
        => SyncCommentSortControl();

    private void OnCommentModulePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(CommentMainViewModel.SortType)
                or nameof(CommentMainViewModel.IsLoading)
                or nameof(CommentMainViewModel.SelectedItem))
        {
            SyncCommentSortControl();
        }
    }

    private void SyncCommentSortControl()
    {
        if (_commentModule is null || CommentSortComboBox is null)
        {
            return;
        }

        var tag = (DetailTabBar.SelectedItem as SelectorBarItem)?.Tag as string ?? "comments";
        CommentSortComboBox.Visibility = tag == "comments" && _commentModule.SelectedItem is null
            ? Visibility.Visible
            : Visibility.Collapsed;
        CommentSortComboBox.IsEnabled = !_commentModule.IsLoading;
        var selectedIndex = (int)_commentModule.SortType;
        if (selectedIndex >= 0 && selectedIndex < _commentModule.Sorts.Count
            && CommentSortComboBox.SelectedIndex != selectedIndex)
        {
            CommentSortComboBox.SelectedIndex = selectedIndex;
        }
    }

    private void OnCommentSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _commentModule is null || CommentSortComboBox.SelectedIndex < 0)
        {
            return;
        }

        if (CommentSortComboBox.SelectedItem is CommentSortType sortType && sortType != _commentModule.SortType)
        {
            _commentModule.ChangeSortTypeCommand.Execute(sortType);
        }
    }

    private void SwitchPane(string tag)
    {
        CommentsPane.Visibility = tag == "comments" ? Visibility.Visible : Visibility.Collapsed;
        LikesPane.Visibility = tag == "likes" ? Visibility.Visible : Visibility.Collapsed;
        ForwardsPane.Visibility = tag == "forwards" ? Visibility.Visible : Visibility.Collapsed;
        SyncCommentSortControl();
    }

    private async void OnLikeClick(object sender, RoutedEventArgs e)
    {
        if (_moment is null)
        {
            return;
        }

        await _moment.ToggleLikeCommand.ExecuteAsync(null);
        SyncLikeVisual(_moment);
    }

    private void OnForwardClick(object sender, RoutedEventArgs e)
    {
        _moment?.ForwardCommand.Execute(XamlRoot);
    }

    private void OnAuthorClick(object sender, RoutedEventArgs e)
    {
        _moment?.ShowUserSpaceCommand.Execute(null);
    }
}
