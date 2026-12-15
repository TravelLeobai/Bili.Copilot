// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Core;
using Richasy.WinUIKernel.Share.Base;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;
using WinUIEx;

namespace BiliCopilot.UI.Controls.Dialogs;

/// <summary>
/// 图片灯箱：点开一张图后铺满窗口查看，支持 ←/→ 切换、滚轮/双指缩放（1x~4x）、保存原图.
/// <para>
/// 为什么是 <see cref="ContentDialog"/> 而不是自建浮层：对话框天生吃焦点、天生把背景输入挡在外面，
/// 弹出期间播放器的快捷键收不到键，关闭后 WinUI 会把焦点还给打开它的元素；我们只需要在
/// <see cref="ShowAsync"/> 里再显式补一次 <see cref="UIElement.Focus"/>，把焦点稳定还给原图卡.
/// </para>
/// <para>
/// 尺寸不走 <c>Width/MaxWidth</c>：ContentDialog 的宽高被主题资源
/// <c>ContentDialogMaxWidth</c>/<c>ContentDialogMaxHeight</c>（默认 548×756）钉死，
/// 设 Width 会破坏居中与窗口缩放跟随，所以这里只覆写 dialog 自己的那两个资源.
/// </para>
/// </summary>
internal sealed partial class ImageLightboxDialog : ContentDialog
{
    /// <summary>最小缩放：不允许缩到比视口还小（1x 就是「刚好铺满视口」）.</summary>
    private const double MinZoomFactor = 1d;

    /// <summary>最大缩放.</summary>
    private const double MaxZoomFactor = 4d;

    /// <summary>缩放回到这个值以下（含浮点误差）就补一次居中复位.</summary>
    private const double ResetZoomThreshold = 1.0001d;

    /// <summary>预取窗口：当前图前后各取一张，切图不白屏.</summary>
    private const int PrefetchRadius = 1;

    /// <summary>相册里的一张图：展示用的 Uri（可能带 @ 缩放后缀）与剥掉后缀的原图 Uri.</summary>
    private readonly record struct Frame(Uri Display, Uri Original);

    private readonly List<Frame> _frames;
    private readonly Dictionary<int, BitmapImage> _prefetched = new();
    private readonly ScrollViewer _viewer;
    private readonly Image _picture;
    private readonly TextBlock _counter;
    private readonly TextBlock _failed;
    private readonly Button _previous;
    private readonly Button _next;
    private int _index;
    private bool _usingFallback;

    private ImageLightboxDialog(IReadOnlyList<Uri> images)
    {
        _frames = images.Where(static uri => uri is not null).Select(static uri => new Frame(uri, GetOriginalUri(uri))).ToList();

        _picture = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _picture.ImageFailed += OnImageFailed;

        // Viewbox 把图约束在视口内；放大后靠 ScrollViewer 平移（官方口径：
        // 保持滚动条可用 + Viewbox 的 MaxWidth/MaxHeight 跟视口走，否则放大后拖不动）.
        var viewbox = new Viewbox
        {
            Child = _picture,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _viewer = new ScrollViewer
        {
            Content = viewbox,
            ZoomMode = ZoomMode.Enabled,
            MinZoomFactor = (float)MinZoomFactor,
            MaxZoomFactor = (float)MaxZoomFactor,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollMode = ScrollMode.Enabled,
            IsTabStop = false,
        };
        _viewer.SizeChanged += (_, _) =>
        {
            viewbox.MaxWidth = Math.Max(0, _viewer.ViewportWidth);
            viewbox.MaxHeight = Math.Max(0, _viewer.ViewportHeight);
        };
        _viewer.ViewChanged += OnViewChanged;

        _counter = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
            FontSize = 12,
        };
        _failed = new TextBlock
        {
            Text = "图片加载失败",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
        };

        _previous = CreateNavButton("&#xE76B;", "上一张", -1);
        _previous.Click += (_, _) => Step(-1);
        _next = CreateNavButton("&#xE76C;", "下一张", 1);
        _next.Click += (_, _) => Step(1);

        var save = new Button
        {
            Content = new FontIcon { Glyph = "\uE74E", FontSize = 14 },
            Padding = new Thickness(8),
            Background = null,
            BorderThickness = new Thickness(0),
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(save, "保存图片");
        save.Click += async (_, _) => await SaveCurrentAsync();

        var close = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 14 },
            Padding = new Thickness(8),
            Background = null,
            BorderThickness = new Thickness(0),
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(close, "关闭");
        close.Click += (_, _) => Hide();

        var topBar = new Grid { VerticalAlignment = VerticalAlignment.Top, Height = 44 };
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topBar.Children.Add(HoldInGrid(_counter, 0, 0));
        topBar.Children.Add(HoldInGrid(save, 0, 1, HorizontalAlignment.Right));
        topBar.Children.Add(HoldInGrid(close, 0, 2, HorizontalAlignment.Right));

        var root = new Grid();
        root.Children.Add(new Grid
        {
            // 深色底：灯箱必须是黑底，否则图片边界看不出来.
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xF2, 0x0B, 0x0B, 0x0D)),
        });
        root.Children.Add(_viewer);
        root.Children.Add(_failed);
        root.Children.Add(_previous);
        root.Children.Add(_next);
        root.Children.Add(topBar);

        Content = root;
        Padding = new Thickness(0);
        BorderThickness = new Thickness(0);

        // 键盘只在灯箱自己身上处理：对话框期间焦点在它里面，播放器收不到这些键.
        KeyDown += OnDialogKeyDown;

        ApplySizing();
        LoadCurrent(announce: false);
    }

    /// <summary>
    /// 打开灯箱.
    /// </summary>
    /// <param name="xamlRoot">宿主窗口的 XamlRoot.</param>
    /// <param name="images">同一个相册里的图片（顺序即 ←/→ 的顺序）.</param>
    /// <param name="startIndex">从第几张开始.</param>
    /// <param name="origin">打开灯箱的原图元素；关闭后焦点回到它.</param>
    public static async Task ShowAsync(XamlRoot xamlRoot, IReadOnlyList<Uri> images, int startIndex, FrameworkElement? origin)
    {
        if (xamlRoot is null || images is null || images.Count == 0)
        {
            return;
        }

        var dialog = new ImageLightboxDialog(images)
        {
            XamlRoot = xamlRoot,
        };
        dialog._index = Math.Clamp(startIndex, 0, dialog._frames.Count - 1);
        dialog.LoadCurrent(announce: true);
        dialog.Closed += (_, _) =>
        {
            // 焦点还给原图卡：不还的话关闭后焦点落回窗口里「上一次的位置」，
            // 键盘用户得重新 Tab 一圈才回到刚才那张图.
            origin?.Focus(FocusState.Programmatic);
        };

        await dialog.ShowAsync();
    }

    /// <summary>
    /// 把带 <c>@xxx</c> 缩放后缀的 URL 剥成原图；没有后缀就原样返回.
    /// B 站图片常见形态：<c>https://i0.hdslb.com/bfs/xxx.jpg@672w_378h_1c.webp</c>.
    /// </summary>
    internal static Uri GetOriginalUri(Uri uri)
    {
        var text = uri.OriginalString;
        var at = text.LastIndexOf('@');
        if (at <= 0 || at == text.Length - 1)
        {
            return uri;
        }

        return Uri.TryCreate(text[..at], UriKind.Absolute, out var original) ? original : uri;
    }

    private static Button CreateNavButton(string glyph, string name, int offset)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = System.Net.WebUtility.HtmlDecode(glyph), FontSize = 18 },
            Width = 44,
            Height = 64,
            Padding = new Thickness(0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x66, 0x00, 0x00, 0x00)),
            BorderThickness = new Thickness(0),
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = offset < 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            Margin = new Thickness(8, 0, 8, 0),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
        return button;
    }

    private static UIElement HoldInGrid(UIElement element, int row, int column, HorizontalAlignment align = HorizontalAlignment.Left)
    {
        element.SetValue(Grid.RowProperty, row);
        element.SetValue(Grid.ColumnProperty, column);
        if (element is FrameworkElement framework)
        {
            framework.HorizontalAlignment = align;
            framework.Margin = new Thickness(align == HorizontalAlignment.Right ? 4 : 12, 0, align == HorizontalAlignment.Right ? 4 : 12, 0);
        }

        return element;
    }

    /// <summary>
    /// 覆写对话框自己的尺寸资源（不动 Width/MaxWidth，免得破坏居中）.
    /// </summary>
    private void ApplySizing()
    {
        Resources["ContentDialogMaxWidth"] = 4096d;
        Resources["ContentDialogMaxHeight"] = 2304d;
        Resources["ContentDialogMinWidth"] = 320d;
    }

    private void OnDialogKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                Hide();
                e.Handled = true;
                break;
            case VirtualKey.Left:
                Step(-1);
                e.Handled = true;
                break;
            case VirtualKey.Right:
                Step(1);
                e.Handled = true;
                break;
        }
    }

    private void Step(int delta)
    {
        var next = _index + delta;
        if (next < 0 || next >= _frames.Count)
        {
            return;
        }

        _index = next;
        LoadCurrent(announce: true);
    }

    /// <summary>
    /// 载入当前这张：默认先试原图（剥掉 @ 后缀），失败再退回带后缀的那张并打一行 Warning.
    /// </summary>
    private void LoadCurrent(bool announce)
    {
        if (_frames.Count == 0)
        {
            return;
        }

        _usingFallback = false;
        _failed.Visibility = Visibility.Collapsed;
        _picture.Visibility = Visibility.Visible;
        _picture.Source = GetOrCreate(_index, useOriginal: true);

        _counter.Text = _frames.Count > 1 ? $"{_index + 1} / {_frames.Count}" : string.Empty;
        _previous.IsEnabled = _index > 0;
        _next.IsEnabled = _index < _frames.Count - 1;
        _previous.Visibility = _frames.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _next.Visibility = _frames.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        PrefetchNeighbours();

        if (announce)
        {
            // 换图后缩放归位：上一张的缩放不该带到下一张.
            ResetZoomToFit();
        }
    }

    private void PrefetchNeighbours()
    {
        for (var offset = -PrefetchRadius; offset <= PrefetchRadius; offset++)
        {
            var index = _index + offset;
            if (index < 0 || index >= _frames.Count || _prefetched.ContainsKey(index))
            {
                continue;
            }

            // 创建一个已挂 UriSource 的 BitmapImage 就等于把解码排上队；
            // 切到它时不会白屏（相邻图已经解过）.
            _prefetched[index] = GetOrCreate(index, useOriginal: true);
        }
    }

    private BitmapImage GetOrCreate(int index, bool useOriginal)
    {
        if (useOriginal && _prefetched.TryGetValue(index, out var cached))
        {
            return cached;
        }

        var uri = useOriginal ? _frames[index].Original : _frames[index].Display;
        return new BitmapImage(uri);
    }

    private void OnImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (!_usingFallback && _frames.Count > _index)
        {
            // 原图 404 / 解码失败：退回带后缀那张，别白屏.
            _usingFallback = true;
            var display = _frames[_index].Display;
            Serilog.Log.Warning(
                "图片灯箱：原图取不到，回退到带后缀地址（index={Index} original={Original} fallback={Fallback} error={Error}）",
                _index,
                _frames[_index].Original,
                display,
                e.ErrorMessage);
            _prefetched.Remove(_index);
            _picture.Source = new BitmapImage(display);
            return;
        }

        Serilog.Log.Warning("图片灯箱：图片彻底加载失败（index={Index} uri={Uri} error={Error}）", _index, _frames[_index].Display, e.ErrorMessage);
        _picture.Visibility = Visibility.Collapsed;
        _failed.Visibility = Visibility.Visible;
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_viewer.ZoomFactor <= ResetZoomThreshold)
        {
            // 回到 1x：把滚动偏移也归零，图回到视口正中（否则会停在放大时拖到的角上）.
            _viewer.ChangeView(0, 0, (float)MinZoomFactor, disableAnimation: false);
        }
    }

    private void ResetZoomToFit() => _viewer.ChangeView(0, 0, (float)MinZoomFactor, disableAnimation: true);

    private async Task SaveCurrentAsync()
    {
        if (_frames.Count <= _index)
        {
            return;
        }

        var uri = _usingFallback ? _frames[_index].Display : _frames[_index].Original;
        var fileName = Path.GetFileName(uri.LocalPath);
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
            using var client = new HttpClient();
            using var response = await client.GetAsync(uri);
            response.EnsureSuccessStatusCode();
            await using var stream = await file.OpenStreamForWriteAsync();
            await response.Content.CopyToAsync(stream);
            this.Get<AppViewModel>().ShowTipCommand.Execute((
                Toolkits.ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.Saved),
                InfoType.Success));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "图片灯箱：保存失败（uri={Uri}）", uri);
        }
    }
}
