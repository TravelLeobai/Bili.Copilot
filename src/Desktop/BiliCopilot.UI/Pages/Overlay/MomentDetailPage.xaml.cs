// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using BiliCopilot.UI.Controls.Dialogs;
using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using DevWinUI;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
/// 动态图片详情页（左侧中位色背景 + StoriesViewer + hover 左右切换 + 右下角自适应点赞/转发；右侧正文 + SelectorBar 评论/点赞/转发）.
/// </summary>
public sealed partial class MomentDetailPage : Page, IParameterPage
{
    private const double SwipeDistanceThreshold = 48.0;
    private const double LightSurfaceLuminanceThreshold = 0.54;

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
    private bool _isLoadingReactions;
    private int _currentIndex;
    private Color _currentBackdropColor = Color.FromArgb(255, 240, 240, 243);
    private bool _isLightActionSurface = true;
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
        LikesListView.ItemsSource = _likes;
        ForwardsListView.ItemsSource = _forwards;
        ActualThemeChanged += OnActualThemeChanged;
        Unloaded += OnUnloaded;
        ImageStoriesViewer.StoryChanged += OnStoriesStoryChanged;
        ImageStageHost.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnStagePointerPressed), handledEventsToo: true);
        ImageStageHost.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnStagePointerReleased), handledEventsToo: true);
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
        _likes.Clear();
        _forwards.Clear();
        _imageAnalyses.Clear();
        _images.Clear();

        ApplyDefaultBackdropForTheme(animate: false);
        BindMomentHeaderAndActions(moment);
        BindStoriesImages(moment, initialIndex);
        InitializeComments(moment);
        DetailTabBar.SelectedItem = CommentsTab;
        SwitchPane("comments");
        _ = LoadReactionsAsync(moment.Data.Id, initialLoad: true, fetchReaction: true, fetchForward: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _analysisCts?.Cancel();
        _analysisCts?.Dispose();
        _analysisCts = null;
        ImageStoriesViewer.ItemsSource = null;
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

        ApplyStoriesCaptionContrast();
    }

    private void ApplyDefaultBackdropForTheme(bool animate)
    {
        var isDark = ActualTheme == ElementTheme.Dark;
        var color = isDark ? Color.FromArgb(255, 22, 22, 26) : Color.FromArgb(255, 240, 240, 243);
        SetBackdropColor(color, animate);
        ApplyAdaptiveActionButtons(isLightSurface: !isDark);
    }

    private void BindMomentHeaderAndActions(MomentItemViewModel moment)
    {
        AuthorAvatar.Source = moment.Avatar;
        AuthorNameText.Text = moment.Author ?? string.Empty;
        PublishTipText.Text = moment.Tip ?? string.Empty;

        if (moment.Description is not null && !string.IsNullOrWhiteSpace(moment.Description.Text))
        {
            DescriptionBlock.Text = moment.Description;
            DescriptionBlock.Visibility = Visibility.Visible;
        }
        else
        {
            DescriptionBlock.Text = null!;
            DescriptionBlock.Visibility = Visibility.Collapsed;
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
            var display = ImageUrlToolkit.BuildAspectPreservingSource(img.Uri, 1440) as Uri ?? img.Uri;
            var original = ImageLightboxDialog.GetOriginalUri(img.Uri);
            _images.Add((display, original));
            stories.Add(new StoryItem
            {
                Id = $"{moment.Data.Id}-{i}",
                ImageUri = display,
                Caption = rawImages.Count > 1 ? $"{i + 1} / {rawImages.Count}" : string.Empty,
            });
        }

        ImageStoriesViewer.ItemsSource = stories;
        if (stories.Count > 0)
        {
            _currentIndex = Math.Clamp(initialIndex, 0, stories.Count - 1);
            UpdateNavButtonsVisibility();
            ImageStoriesViewer.DispatcherQueue?.TryEnqueue(() =>
            {
                ImageStoriesViewer.SelectedIndex = _currentIndex;
                ClearStoriesViewerOpaqueBackground();
                ApplyStoriesCaptionContrast();
            });
            _ = AnalyzeAndApplyImageAsync(_currentIndex);
            PrefetchNeighborAnalysis(_currentIndex);
        }
        else
        {
            _currentIndex = 0;
            UpdateNavButtonsVisibility();
        }
    }

    private void OnStoriesViewerLoaded(object sender, RoutedEventArgs e)
    {
        ClearStoriesViewerOpaqueBackground();
        ApplyStoriesCaptionContrast();
    }

    /// <summary>
    /// 清除 DevWinUI.StoriesViewer 模板内部的纯黑/不透明背景，让外层中位色背景层透出.
    /// </summary>
    private void ClearStoriesViewerOpaqueBackground()
    {
        ClearOpaqueBackgroundRecursive(ImageStoriesViewer, depth: 0, maxDepth: 4);
    }

    private static void ClearOpaqueBackgroundRecursive(DependencyObject node, int depth, int maxDepth)
    {
        if (depth > maxDepth)
        {
            return;
        }

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is ButtonBase or Image or TextBlock or ProgressBar or ProgressRing or ItemsControl)
            {
                continue;
            }

            if (child is Panel panel && panel.Background is SolidColorBrush panelBrush && panelBrush.Color.A > 200)
            {
                panel.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
            else if (child is Border border && border.Background is SolidColorBrush borderBrush && borderBrush.Color.A > 200)
            {
                border.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }

            ClearOpaqueBackgroundRecursive(child, depth + 1, maxDepth);
        }
    }

    /// <summary>
    /// 让 StoriesViewer 内部的页码角标（如 2 / 2）在亮色中位色背景上同样清晰可读.
    /// </summary>
    private void ApplyStoriesCaptionContrast()
    {
        var lum = ImageColorAnalyzer.ComputeLuminance(_currentBackdropColor);
        var captionFg = lum >= LightSurfaceLuminanceThreshold
            ? Color.FromArgb(0xDD, 0x16, 0x16, 0x1A)
            : Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF);
        var trackColor = lum >= LightSurfaceLuminanceThreshold
            ? Color.FromArgb(0x33, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF);
        var progressColor = lum >= LightSurfaceLuminanceThreshold
            ? Color.FromArgb(0xCC, 0x16, 0x16, 0x1A)
            : Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF);

        ImageStoriesViewer.TrackBrush = new SolidColorBrush(trackColor);
        ImageStoriesViewer.ProgressBrush = new SolidColorBrush(progressColor);

        UpdateCaptionForegroundRecursive(ImageStoriesViewer, captionFg, depth: 0, maxDepth: 6);
    }

    private static void UpdateCaptionForegroundRecursive(DependencyObject node, Color foreground, int depth, int maxDepth)
    {
        if (depth > maxDepth)
        {
            return;
        }

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is TextBlock tb && (tb.Name.Contains("Caption", StringComparison.OrdinalIgnoreCase) || tb.Text.Contains(" / ", StringComparison.Ordinal)))
            {
                tb.Foreground = new SolidColorBrush(foreground);
                continue;
            }

            UpdateCaptionForegroundRecursive(child, foreground, depth + 1, maxDepth);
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

    private async Task AnalyzeAndApplyImageAsync(int index)
    {
        if (index < 0 || index >= _images.Count)
        {
            return;
        }

        var ct = _analysisCts?.Token ?? CancellationToken.None;
        var (display, original) = _images[index];
        var analysis = await ImageColorAnalyzer.DownloadAndAnalyzeAsync(display, original, ct);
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
            _ = Task.Run(async () =>
            {
                var result = await ImageColorAnalyzer.DownloadAndAnalyzeAsync(display, original, ct).ConfigureAwait(false);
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
        var backdrop = ImageColorAnalyzer.AdaptBackdropColor(analysis.MedianColor, ActualTheme);
        SetBackdropColor(backdrop, animate);

        var stageSize = new Size(ImageStageHost.ActualWidth, ImageStageHost.ActualHeight);
        var overlayLum = ImageColorAnalyzer.SampleBottomRightLuminance(analysis, stageSize, backdrop);
        ApplyAdaptiveActionButtons(overlayLum >= LightSurfaceLuminanceThreshold);
        ApplyStoriesCaptionContrast();
    }

    private void SetBackdropColor(Color target, bool animate)
    {
        _currentBackdropColor = target;
        if (!animate)
        {
            ImageBackdropBrush.Color = target;
            return;
        }

        var animation = new ColorAnimation
        {
            To = target,
            Duration = new Duration(TimeSpan.FromMilliseconds(260)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        var sb = new Storyboard();
        Storyboard.SetTarget(animation, ImageBackdropBrush);
        Storyboard.SetTargetProperty(animation, nameof(SolidColorBrush.Color));
        sb.Children.Add(animation);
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
            : Color.FromArgb(0x52, 0x14, 0x14, 0x18);
        var borderColor = isLightSurface
            ? Color.FromArgb(0x2E, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF);

        var fg = new SolidColorBrush(fgColor);
        var bg = new SolidColorBrush(bgColor);
        var border = new SolidColorBrush(borderColor);

        var isLiked = _moment?.IsLiked == true;
        var likeFg = isLiked
            ? new SolidColorBrush(isLightSurface ? Color.FromArgb(0xFF, 0xD8, 0x3F, 0x6F) : Color.FromArgb(0xFF, 0xFF, 0x85, 0xA8))
            : fg;
        var likeBorder = isLiked
            ? new SolidColorBrush(Color.FromArgb(0x88, 0xFB, 0x72, 0x99))
            : border;

        LikeButton.Foreground = likeFg;
        LikeButton.Background = bg;
        LikeButton.BorderBrush = likeBorder;
        LikeIcon.Foreground = likeFg;
        LikeCountText.Foreground = likeFg;

        ForwardButton.Foreground = fg;
        ForwardButton.Background = bg;
        ForwardButton.BorderBrush = border;
        ForwardIcon.Foreground = fg;
        ForwardText.Foreground = fg;
    }

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_imageAnalyses.TryGetValue(_currentIndex, out var analysis))
        {
            var overlayLum = ImageColorAnalyzer.SampleBottomRightLuminance(analysis, e.NewSize, _currentBackdropColor);
            ApplyAdaptiveActionButtons(overlayLum >= LightSurfaceLuminanceThreshold);
        }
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

    private void OnStagePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_images.Count <= 1 || IsInsideInteractiveOverlay(e.OriginalSource as DependencyObject))
        {
            return;
        }

        var point = e.GetCurrentPoint(ImageStageHost);
        if (point.Properties.IsLeftButtonPressed || e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            _isDraggingImage = true;
            _dragPointerId = e.Pointer.PointerId;
            _dragStartPoint = point.Position;
        }
    }

    private void OnStagePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isStageHovered)
        {
            _isStageHovered = true;
            UpdateNavButtonsVisibility();
        }
    }

    private void OnStagePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingImage || e.Pointer.PointerId != _dragPointerId)
        {
            return;
        }

        _isDraggingImage = false;
        var end = e.GetCurrentPoint(ImageStageHost).Position;
        var dx = end.X - _dragStartPoint.X;
        var dy = end.Y - _dragStartPoint.Y;
        if (Math.Abs(dx) >= SwipeDistanceThreshold && Math.Abs(dx) > Math.Abs(dy) * 1.15)
        {
            StepImage(dx < 0 ? 1 : -1);
            e.Handled = true;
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

    private bool IsInsideInteractiveOverlay(DependencyObject? source)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, ImageStageHost))
        {
            if (ReferenceEquals(current, ActionOverlayPanel)
                || ReferenceEquals(current, PrevImageButton)
                || ReferenceEquals(current, NextImageButton))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private void UpdateNavButtonsVisibility()
    {
        var hasMultiple = _images.Count > 1;
        var canPrev = hasMultiple && _currentIndex > 0;
        var canNext = hasMultiple && _currentIndex < _images.Count - 1;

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

        var animation = new DoubleAnimation
        {
            To = targetOpacity,
            Duration = new Duration(TimeSpan.FromMilliseconds(150)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        var sb = new Storyboard();
        Storyboard.SetTarget(animation, button);
        Storyboard.SetTargetProperty(animation, nameof(UIElement.Opacity));
        sb.Children.Add(animation);
        sb.Begin();
    }

    private void StepImage(int delta)
    {
        if (_images.Count <= 1)
        {
            return;
        }

        var target = Math.Clamp(_currentIndex + delta, 0, _images.Count - 1);
        if (target == _currentIndex)
        {
            return;
        }

        _currentIndex = target;
        ImageStoriesViewer.GoTo(target);
        if (ImageStoriesViewer.SelectedIndex != target)
        {
            ImageStoriesViewer.SelectedIndex = target;
        }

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

    private void OnImageContextMenuOpening(object sender, object e)
    {
        var hasMultiple = _images.Count > 1;
        ImageNavMenuSeparator.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        MenuPrevImage.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        MenuNextImage.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        MenuPrevImage.IsEnabled = _currentIndex > 0;
        MenuNextImage.IsEnabled = _currentIndex < _images.Count - 1;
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

    private async void OnOpenLightboxClick(object sender, RoutedEventArgs e)
    {
        if (_images.Count == 0 || XamlRoot is null)
        {
            return;
        }

        var uris = _images.Select(static pair => pair.Display).ToList();
        await ImageLightboxDialog.ShowAsync(XamlRoot, uris, _currentIndex, ImageStageHost);
    }

    private void InitializeComments(MomentItemViewModel moment)
    {
        if (_commentModule is null || string.IsNullOrWhiteSpace(moment.Data.CommentId) || moment.Data.CommentType is null)
        {
            return;
        }

        _commentModule.Initialize(moment.Data.CommentId, moment.Data.CommentType.Value, CommentSortType.Hot);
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
        LikesTab.Text = _likes.Count > 0 ? $"点赞 ({_likes.Count}{(_reactionHasMore ? "+" : string.Empty)})" : "点赞";
        ForwardsTab.Text = _forwards.Count > 0 ? $"转发 ({_forwards.Count}{(_forwardHasMore ? "+" : string.Empty)})" : "转发";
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

    private void SwitchPane(string tag)
    {
        CommentsPane.Visibility = tag == "comments" ? Visibility.Visible : Visibility.Collapsed;
        LikesPane.Visibility = tag == "likes" ? Visibility.Visible : Visibility.Collapsed;
        ForwardsPane.Visibility = tag == "forwards" ? Visibility.Visible : Visibility.Collapsed;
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
