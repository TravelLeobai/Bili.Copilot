// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.Forms;
using BiliCopilot.UI.Pages.Overlay;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls.Moment;

/// <summary>
/// 动态图片画廊（按真实纵横比自适应排版，点击进入 StoriesViewer 动态详情页）.
/// </summary>
public sealed partial class MomentImageGallery : LayoutUserControlBase
{
    private const double TileSpacing = 4d;
    private const double MinAspectSingle = 0.45d;
    private const double MaxAspectSingle = 2.2d;
    private const double MinAspectMulti = 0.55d;
    private const double MaxAspectMulti = 1.65d;
    private const double SinglePortraitWidthRatio = 0.62d;
    private const double AspectFallback = 1d;
    private const int MaxAspectCacheEntries = 512;

    private static readonly Lock AspectCacheLock = new();
    private static readonly Dictionary<string, double> AspectCache = new(StringComparer.Ordinal);

    private readonly List<BasicCoverImage> _imageControls = [];
    private readonly List<double> _loadedAspects = [];
    private IReadOnlyList<BiliImage>? _renderedImages;
    private double _appliedAspect = AspectFallback;
    private double _lastWidth = -1d;

    /// <summary>
    /// <see cref="ItemsSource"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(
            nameof(ItemsSource),
            typeof(object),
            typeof(MomentImageGallery),
            new PropertyMetadata(default, OnItemsSourceChanged));

    /// <summary>
    /// Initializes a new instance of the <see cref="MomentImageGallery"/> class.
    /// </summary>
    public MomentImageGallery()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateLayoutSizes();
        Loaded += (_, _) =>
        {
            EnsureImagesBuilt();
            UpdateLayoutSizes();
        };
    }

    /// <summary>
    /// 图片源.
    /// </summary>
    public object ItemsSource
    {
        get => (object)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MomentImageGallery gallery)
        {
            gallery.EnsureImagesBuilt();
            gallery.DispatcherQueue?.TryEnqueue(gallery.UpdateLayoutSizes);
        }
    }

    private void EnsureImagesBuilt()
    {
        var images = (ItemsSource as IEnumerable<BiliImage>)?.Where(static i => i?.Uri is not null).ToList();
        if (images is null || images.Count == 0)
        {
            _renderedImages = null;
            _imageControls.Clear();
            _loadedAspects.Clear();
            GalleryGrid.Children.Clear();
            GalleryGrid.RowDefinitions.Clear();
            GalleryGrid.ColumnDefinitions.Clear();
            return;
        }

        if (_renderedImages is not null && IsSameImageList(_renderedImages, images))
        {
            return;
        }

        _renderedImages = images;
        _imageControls.Clear();
        _loadedAspects.Clear();
        _lastWidth = -1d;
        _appliedAspect = TryGetCachedAspect(images) is var cached and > 0d
            ? cached
            : GetModelAspect(images);

        GalleryGrid.Children.Clear();
        GalleryGrid.RowDefinitions.Clear();
        GalleryGrid.ColumnDefinitions.Clear();

        var count = images.Count;
        var columns = GetColumnCount(count, ActualWidth);
        var rows = (count + columns - 1) / columns;

        for (var c = 0; c < columns; c++)
        {
            GalleryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        for (var r = 0; r < rows; r++)
        {
            GalleryGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        GalleryGrid.ColumnSpacing = TileSpacing;
        GalleryGrid.RowSpacing = TileSpacing;

        var decodeTarget = count == 1 ? 960d : 600d;
        for (var i = 0; i < count; i++)
        {
            var rawImage = images[i];
            // 关键：在赋值 Source 之前就剥离 B 站 @240w_240h_1c 方形裁剪参数，并先置 PreserveSourceAspect=true，
            // 防止 BasicCoverImage 在初始属性赋值阶段就去下载 240x240 的预裁方图。
            var aspectSource = ImageUrlToolkit.BuildAspectPreservingSource(rawImage.Uri, decodeTarget) ?? rawImage.Uri;
            var imgControl = new BasicCoverImage
            {
                PreserveSourceAspect = true,
                DecodeWidth = (int)decodeTarget,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                CornerRadius = new CornerRadius(4),
                Tag = rawImage,
            };
            imgControl.ImageLoaded += OnItemImageLoaded;
            imgControl.Tapped += OnImageTapped;
            imgControl.Source = aspectSource as Uri ?? rawImage.Uri;

            Grid.SetRow(imgControl, i / columns);
            Grid.SetColumn(imgControl, i % columns);
            GalleryGrid.Children.Add(imgControl);
            _imageControls.Add(imgControl);
        }

        UpdateLayoutSizes();
    }

    private void OnItemImageLoaded(object? sender, EventArgs e)
    {
        if (_renderedImages is null || _renderedImages.Count == 0)
        {
            return;
        }

        if (sender is not ImageExBase { DecodeWidth: > 0, DecodeHeight: > 0 } image)
        {
            return;
        }

        var aspect = image.DecodeWidth / image.DecodeHeight;
        if (!double.IsFinite(aspect) || aspect <= 0.05d || aspect >= 20d)
        {
            return;
        }

        _loadedAspects.Add(aspect);
        var median = Median(_loadedAspects);
        SaveCachedAspect(_renderedImages, median);

        if (Math.Abs(median - _appliedAspect) >= 0.04d || _lastWidth <= 0d)
        {
            _appliedAspect = median;
            DispatcherQueue?.TryEnqueue(UpdateLayoutSizes);
        }
    }

    private void UpdateLayoutSizes()
    {
        var images = _renderedImages;
        var count = images?.Count ?? 0;
        var width = ActualWidth > 0 ? ActualWidth : GalleryGrid.ActualWidth;
        if (images is null || count == 0 || width <= 1d || _imageControls.Count == 0)
        {
            return;
        }

        var columns = GetColumnCount(count, width);
        var rows = (count + columns - 1) / columns;

        if (GalleryGrid.ColumnDefinitions.Count != columns)
        {
            GalleryGrid.ColumnDefinitions.Clear();
            for (var c = 0; c < columns; c++)
            {
                GalleryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            GalleryGrid.RowDefinitions.Clear();
            for (var r = 0; r < rows; r++)
            {
                GalleryGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            for (var i = 0; i < _imageControls.Count; i++)
            {
                Grid.SetRow(_imageControls[i], i / columns);
                Grid.SetColumn(_imageControls[i], i % columns);
            }
        }

        _lastWidth = width;
        var isSingle = count == 1;
        var rawAspect = _appliedAspect > 0d ? _appliedAspect : AspectFallback;
        var aspect = isSingle
            ? Math.Clamp(rawAspect, MinAspectSingle, MaxAspectSingle)
            : Math.Clamp(rawAspect, MinAspectMulti, MaxAspectMulti);

        if (isSingle)
        {
            var img = _imageControls[0];
            var displayWidth = aspect >= 1d ? width : Math.Max(140d, width * SinglePortraitWidthRatio);
            var displayHeight = displayWidth / aspect;
            img.Width = displayWidth;
            img.Height = displayHeight;
            img.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            var tileWidth = Math.Max(60d, (width - (TileSpacing * (columns - 1))) / columns);
            var tileHeight = tileWidth / aspect;
            foreach (var img in _imageControls)
            {
                img.Width = double.NaN;
                img.Height = tileHeight;
                img.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
        }
    }

    private static int GetColumnCount(int count, double width)
        => count switch
        {
            1 => 1,
            2 => 2,
            3 => 3,
            4 => 2,
            _ => width >= 640d && count >= 8 ? 4 : 3,
        };

    private static double GetModelAspect(IReadOnlyList<BiliImage> images)
    {
        var ratios = new List<double>(images.Count);
        foreach (var img in images)
        {
            if (img is { Width: > 0, Height: > 0 })
            {
                ratios.Add(img.Width / img.Height);
            }
        }

        return ratios.Count > 0 ? Median(ratios) : AspectFallback;
    }

    private static double Median(List<double> values)
    {
        var sorted = new List<double>(values);
        sorted.Sort();
        return sorted[sorted.Count / 2];
    }

    private static bool IsSameImageList(IReadOnlyList<BiliImage> a, IReadOnlyList<BiliImage> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!Equals(a[i]?.Uri, b[i]?.Uri))
            {
                return false;
            }
        }

        return true;
    }

    private static string? GetBatchCacheKey(IReadOnlyList<BiliImage>? images)
    {
        if (images is null || images.Count == 0)
        {
            return null;
        }

        var first = images[0]?.Uri?.OriginalString;
        return string.IsNullOrEmpty(first) ? null : $"{first}|{images.Count}";
    }

    private static void SaveCachedAspect(IReadOnlyList<BiliImage>? images, double aspect)
    {
        var key = GetBatchCacheKey(images);
        if (key is null || !double.IsFinite(aspect) || aspect <= 0d)
        {
            return;
        }

        lock (AspectCacheLock)
        {
            if (AspectCache.Count >= MaxAspectCacheEntries && !AspectCache.ContainsKey(key))
            {
                foreach (var old in AspectCache.Keys.Take(MaxAspectCacheEntries / 4).ToList())
                {
                    AspectCache.Remove(old);
                }
            }

            AspectCache[key] = aspect;
        }
    }

    private static double TryGetCachedAspect(IReadOnlyList<BiliImage>? images)
    {
        var key = GetBatchCacheKey(images);
        if (key is null)
        {
            return 0d;
        }

        lock (AspectCacheLock)
        {
            return AspectCache.TryGetValue(key, out var aspect) ? aspect : 0d;
        }
    }

    private void OnImageTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement element || element.Tag is not BiliImage image)
        {
            return;
        }

        // 优先进入全新的 StoriesViewer 动态详情页；若找不到宿主动态条目则回退独立看图窗口.
        var parentMoment = FindParentMomentViewModel(this);
        if (parentMoment is not null)
        {
            var initialIndex = _renderedImages is not null
                ? Math.Max(0, _renderedImages.ToList().FindIndex(i => Equals(i.Uri, image.Uri)))
                : 0;
            this.Get<NavigationViewModel>().NavigateToOver(
                typeof(MomentDetailPage),
                new MomentDetailNavigationArgs(parentMoment, initialIndex));
            return;
        }

        var images = _renderedImages is { Count: > 0 }
            ? _renderedImages.ToList()
            : [image];
        new GalleryWindow(image, images).Activate();
    }

    private static MomentItemViewModel? FindParentMomentViewModel(DependencyObject start)
    {
        DependencyObject? current = start;
        while (current is not null)
        {
            if (current is MomentCardControl card && card.ViewModel is not null)
            {
                return card.ViewModel;
            }

            if (current is MomentCardPresenter presenter && presenter.ViewModel is not null)
            {
                return presenter.ViewModel;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
