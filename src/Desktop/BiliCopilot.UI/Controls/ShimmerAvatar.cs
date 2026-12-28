// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace BiliCopilot.UI.Controls;

/// <summary>
/// 圆形头像：标准 <see cref="Image"/> 负责下载解码，加载期间盖一层 DevWinUI 的
/// <see cref="DevWinUI.Shimmer"/> 动画占位。
/// <para>
/// 不用 <see cref="BasicCoverImage"/> 直接当头像：它走 Win2D 的 ImageExBase，
/// 在头像场景里会出现请求被取消后不再重试、页面只剩一个空圆的情况；
/// 标准 Image + BitmapImage 的加载链路更稳，Shimmer 单独叠在上层控制.
/// </para>
/// </summary>
public sealed class ShimmerAvatar : Grid
{
    /// <summary>头像地址.</summary>
    public static readonly DependencyProperty SourceProperty =
        DependencyProperty.Register(
            nameof(Source),
            typeof(Uri),
            typeof(ShimmerAvatar),
            new PropertyMetadata(null, OnSourceChanged));

    /// <summary>解码宽度上限.</summary>
    public static readonly DependencyProperty DecodeWidthProperty =
        DependencyProperty.Register(
            nameof(DecodeWidth),
            typeof(double),
            typeof(ShimmerAvatar),
            new PropertyMetadata(96d, OnDecodeWidthChanged));

    /// <summary>是否启用加载动画.</summary>
    public static readonly DependencyProperty IsShimmerEnabledProperty =
        DependencyProperty.Register(
            nameof(IsShimmerEnabled),
            typeof(bool),
            typeof(ShimmerAvatar),
            new PropertyMetadata(true, OnShimmerEnabledChanged));

    private readonly Border _clipHost = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    private readonly Grid _content = new();
    private readonly Image _image = new()
    {
        Stretch = Stretch.UniformToFill,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    private readonly DevWinUI.Shimmer _shimmer = new()
    {
        IsActive = false,
        Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    private BitmapImage? _currentBitmap;

    /// <summary>
    /// Initializes a new instance of the <see cref="ShimmerAvatar"/> class.
    /// </summary>
    public ShimmerAvatar()
    {
        _content.Children.Add(_image);
        _content.Children.Add(_shimmer);
        _clipHost.Child = _content;
        Children.Add(_clipHost);
        _image.ImageOpened += OnImageOpened;
        _image.ImageFailed += OnImageFailed;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        RegisterPropertyChangedCallback(CornerRadiusProperty, (_, _) => SyncShimmerShape());
    }

    /// <summary>头像地址.</summary>
    public Uri? Source
    {
        get => (Uri?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>解码宽度上限；默认 96.</summary>
    public double DecodeWidth
    {
        get => (double)GetValue(DecodeWidthProperty);
        set => SetValue(DecodeWidthProperty, value);
    }

    /// <summary>是否启用加载动画.</summary>
    public bool IsShimmerEnabled
    {
        get => (bool)GetValue(IsShimmerEnabledProperty);
        set => SetValue(IsShimmerEnabledProperty, value);
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ShimmerAvatar)d).Reload();

    private static void OnDecodeWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var avatar = (ShimmerAvatar)d;
        if (avatar.IsLoaded && avatar.Source is not null)
        {
            avatar.Reload();
        }
    }

    private static void OnShimmerEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var avatar = (ShimmerAvatar)d;
        if (!avatar.IsShimmerEnabled)
        {
            avatar.SetShimmerActive(false);
        }
        else if (avatar.IsLoaded && avatar.Source is not null && avatar._image.Opacity <= 0)
        {
            avatar.SetShimmerActive(true);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SyncShimmerShape();
        Reload();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _currentBitmap = null;
        _image.Source = null;
        _image.Opacity = 0;
        SetShimmerActive(false);
    }

    private void Reload()
    {
        if (!IsLoaded)
        {
            return;
        }

        _currentBitmap = null;
        _image.Source = null;
        _image.Opacity = 0;

        var uri = Source;
        if (uri is null)
        {
            SetShimmerActive(false);
            return;
        }

        SetShimmerActive(true);
        var bitmap = new BitmapImage();
        var decodeWidth = DecodeWidth;
        if (decodeWidth > 0)
        {
            bitmap.DecodePixelWidth = (int)Math.Round(decodeWidth);
        }

        _currentBitmap = bitmap;
        // 先挂进可视树再设 UriSource，避免 Image 尚未加载时 BitmapImage 不触发下载.
        _image.Source = bitmap;
        bitmap.UriSource = uri;
    }

    private void OnImageOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(_image.Source, _currentBitmap))
        {
            return;
        }

        _image.Opacity = 1;
        SetShimmerActive(false);
    }

    private void OnImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (!ReferenceEquals(_image.Source, _currentBitmap))
        {
            return;
        }

        _image.Opacity = 0;
        SetShimmerActive(false);
    }

    private void SetShimmerActive(bool active)
    {
        if (active && IsShimmerEnabled)
        {
            SyncShimmerShape();
            _shimmer.Visibility = Visibility.Visible;
            _shimmer.IsActive = true;
            return;
        }

        _shimmer.IsActive = false;
        _shimmer.Visibility = Visibility.Collapsed;
    }

    private void SyncShimmerShape()
    {
        _clipHost.CornerRadius = CornerRadius;
        _shimmer.CornerRadius = CornerRadius;
    }
}
