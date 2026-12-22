// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Richasy.WinUIKernel.Share.Base;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Pickers;

namespace BiliCopilot.UI.Pages;

/// <summary>
/// 搜索首页，界面上只有一个搜索框加右下角的背景设置入口.
/// 背景支持：B 站主题 JSON 导入、本地图片、透明；导入过的都留在本地可选.
/// </summary>
public sealed partial class SearchHomePage : SearchHomePageBase
{
    private MediaPlayer? _player;
    private BackgroundVsrPlayer? _backgroundVsr;
    private int _backgroundGeneration;
    private bool _isBusy;
    private bool _vsrBoundsFailureLogged;
    private bool _isPageLoaded;
    private bool _regionUpdateQueued;
    private BiliCopilot.UI.Forms.MainWindow? _hookedWindow;
    private Windows.Foundation.Point? _lastGoodOrigin;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchHomePage"/> class.
    /// </summary>
    public SearchHomePage()
    {
        InitializeComponent();

        // 构造里就跑一次清理，Loaded 只触发一次且页面可能被 Frame 缓存复用.
        try
        {
            BackgroundLibrary.CleanupOrphanCache();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "清理背景缓存失败");
        }

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
        SearchBox.SizeChanged += OnSearchBoxSizeChanged;
        RootGrid.LayoutUpdated += OnRootGridLayoutUpdated;
        RegisterPropertyChangedCallback(VisibilityProperty, OnPageVisibilityChanged);
    }

    private void OnPageVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (!_isPageLoaded)
        {
            return;
        }

        // MainFrame 切页只切 Visibility，不卸载页面；背景 mpv 子窗口不会自己消失，
        // 必须在页面被隐藏时主动停掉，否则会盖到别的页面上.
        if (Visibility == Visibility.Visible)
        {
            ApplyCurrentBackground();
            DispatcherQueue.TryEnqueue(UpdateVsrBoundsAndRegion);
        }
        else
        {
            StopVideo();
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _isPageLoaded = true;
        HookWindowEvents();
        // 顺手把没被任何记录引用的残留目录清掉（比如旧版本下的 ThemeCache）.
        BackgroundLibrary.CleanupOrphanCache();
        RefreshBackgroundList();
        ApplyCurrentBackground();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _isPageLoaded = false;
        UnhookWindowEvents();
        StopVideo();
    }

    private void HookWindowEvents()
    {
        var window = this.Get<BiliCopilot.UI.ViewModels.Core.AppViewModel>()
            .Windows
            .OfType<BiliCopilot.UI.Forms.MainWindow>()
            .FirstOrDefault();
        if (window is null || ReferenceEquals(window, _hookedWindow))
        {
            return;
        }

        UnhookWindowEvents();
        _hookedWindow = window;
        window.Activated += OnMainWindowActivated;
        window.AppWindow.Changed += OnMainWindowChanged;
    }

    private void UnhookWindowEvents()
    {
        if (_hookedWindow is null)
        {
            return;
        }

        _hookedWindow.Activated -= OnMainWindowActivated;
        _hookedWindow.AppWindow.Changed -= OnMainWindowChanged;
        _hookedWindow = null;
    }

    private void OnMainWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        // 点击窗口/最小化还原/焦点变化后都重新校准一次：mpv 子窗口可能被重建，
        // 或 XAML 岛在激活瞬间的坐标/尺寸还没跟上。
        QueueRegionUpdate();
        _ = QueueRegionAfterDelayAsync();
    }

    private void OnMainWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidVisibilityChange || args.DidPresenterChange || args.DidPositionChange)
        {
            QueueRegionUpdate();
            _ = QueueRegionAfterDelayAsync();
        }
    }

    private async Task QueueRegionAfterDelayAsync()
    {
        try
        {
            await Task.Delay(180);
            QueueRegionUpdate();
        }
        catch
        {
        }
    }

    private void OnRootGridLayoutUpdated(object? sender, object e)
        => QueueRegionUpdate();

    private async void StartBackgroundVsr(string videoPath, int generation)
    {
        try
        {
            if (!GpuMonitor.Adapters.Any(p => p.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            var window = this.Get<BiliCopilot.UI.ViewModels.Core.AppViewModel>()
                .Windows
                .OfType<BiliCopilot.UI.Forms.MainWindow>()
                .FirstOrDefault();
            if (window is null)
            {
                return;
            }

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            var player = new BackgroundVsrPlayer(hwnd, videoPath);
            var started = await player.StartAsync();
            if (!started)
            {
                return;
            }

            if (generation != _backgroundGeneration)
            {
                await player.DisposeAsync();
                return;
            }

            _backgroundVsr = player;

            // VSR 背景已经起来，停掉作为兜底的 MediaPlayerElement，避免两路解码同时跑.
            _player?.Pause();
            _player?.Dispose();
            _player = null;
            VideoBackground.SetMediaPlayer(null);
            VideoBackground.Opacity = 0;

            // 搜索框/设置按钮所在的窗口 region 洞会露出 XAML 底层；把静态图收起来，
            // 用一层深色底衬着，避免洞里露出与视频不同帧的静态背景.
            StaticBackground.Visibility = Visibility.Collapsed;
            RootGrid.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Microsoft.UI.ColorHelper.FromArgb(0x66, 0, 0, 0));

            UpdateVsrBoundsAndRegion();
            DispatcherQueue.TryEnqueue(UpdateVsrBoundsAndRegion);
            await Task.Delay(120);
            UpdateVsrBoundsAndRegion();
            Serilog.Log.Information("背景超分：搜索页动态背景已切换为 mpv VSR（{Video}）", videoPath);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "背景超分：启动后台流程失败，保留 MediaPlayerElement");
        }
    }

    private void StopVideo()
    {
        _backgroundGeneration++;
        var vsr = _backgroundVsr;
        _backgroundVsr = null;
        if (vsr is not null)
        {
            _ = vsr.DisposeAsync();
        }

        _player?.Pause();
        _player?.Dispose();
        _player = null;
        VideoBackground.SetMediaPlayer(null);
        VideoBackground.Opacity = 0;
        RootGrid.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
        => QueueRegionUpdate();

    private void OnSearchBoxSizeChanged(object sender, SizeChangedEventArgs e)
        => QueueRegionUpdate();

    private void QueueRegionUpdate()
    {
        if (_regionUpdateQueued || _backgroundVsr is null || DispatcherQueue is null)
        {
            return;
        }

        _regionUpdateQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _regionUpdateQueued = false;
            UpdateVsrBoundsAndRegion();
        });
    }

    private void UpdateVsrBoundsAndRegion()
    {
        var vsr = _backgroundVsr;
        if (vsr is null || XamlRoot is null)
        {
            return;
        }

        try
        {
            // 子窗口可能被 mpv 重建：先重新绑定，再重新摆位置/设 region.
            if (!vsr.RefreshWindow())
            {
                return;
            }

            var mainWindow = this.Get<BiliCopilot.UI.ViewModels.Core.AppViewModel>()
                .Windows
                .OfType<BiliCopilot.UI.Forms.MainWindow>()
                .FirstOrDefault();
            var rootVisual = mainWindow?.Content as UIElement ?? XamlRoot.Content as UIElement;
            if (RootGrid.ActualWidth <= 0 || RootGrid.ActualHeight <= 0)
            {
                return;
            }

            var origin = new Windows.Foundation.Point();
            if (rootVisual is not null && !ReferenceEquals(rootVisual, RootGrid))
            {
                origin = RootGrid.TransformToVisual(rootVisual).TransformPoint(new Windows.Foundation.Point());
            }

            // 布局/激活过渡的某一帧里 TransformToVisual 可能暂时回到 (0,0)；
            // 这时沿用上一次有效原点，避免把 mpv 子窗口摆到 (0,0) 盖住侧栏.
            if (origin.X <= 0 && origin.Y <= 0 && _lastGoodOrigin is not null)
            {
                origin = _lastGoodOrigin.Value;
            }
            else if (origin.X > 0 || origin.Y > 0)
            {
                _lastGoodOrigin = origin;
            }

            var scale = XamlRoot.RasterizationScale;
            var rootSize = XamlRoot.Size;
            var pageX = (int)Math.Round(origin.X * scale);
            var pageY = (int)Math.Round(origin.Y * scale);
            var maxW = Math.Max(1, (int)Math.Round(rootSize.Width * scale) - pageX);
            var maxH = Math.Max(1, (int)Math.Round(rootSize.Height * scale) - pageY);
            var pageW = Math.Min(maxW, Math.Max(1, (int)Math.Round(RootGrid.ActualWidth * scale)));
            var pageH = Math.Min(maxH, Math.Max(1, (int)Math.Round(RootGrid.ActualHeight * scale)));
            vsr.SetBounds(pageX, pageY, pageW, pageH);

            var holes = new List<BackgroundHole>();
            AddHole(SearchBox, 0, 8, scale, holes);
            AddHole(BackgroundButton, 2, 20, scale, holes);
            vsr.SetHoles(holes);
        }
        catch (Exception ex)
        {
            if (!_vsrBoundsFailureLogged)
            {
                _vsrBoundsFailureLogged = true;
                Serilog.Log.Warning(ex, "背景超分：同步 mpv 子窗口位置/裁剪区域失败");
            }
        }
    }

    private void AddHole(
        FrameworkElement element,
        double paddingDip,
        double radiusDip,
        double scale,
        List<BackgroundHole> holes)
    {
        if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return;
        }

        var point = element.TransformToVisual(RootGrid).TransformPoint(new Windows.Foundation.Point());
        var x = (int)Math.Round((point.X - paddingDip) * scale);
        var y = (int)Math.Round((point.Y - paddingDip) * scale);
        var width = (int)Math.Round((element.ActualWidth + (paddingDip * 2)) * scale);
        var height = (int)Math.Round((element.ActualHeight + (paddingDip * 2)) * scale);
        holes.Add(new BackgroundHole(x, y, width, height, (int)Math.Round(radiusDip * scale)));
    }

    /// <summary>
    /// 按当前选中的背景刷新画面.
    /// </summary>
    private void ApplyCurrentBackground()
    {
        StopVideo();

        var entry = BackgroundLibrary.Current;
        if (entry.IsTransparent)
        {
            StaticBackground.Source = null;
            StaticBackground.Visibility = Visibility.Collapsed;
            Scrim.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            return;
        }

        StaticBackground.Visibility = Visibility.Visible;
        Scrim.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            Microsoft.UI.ColorHelper.FromArgb(0x40, 0, 0, 0));

        if (!string.IsNullOrEmpty(entry.ImagePath) && System.IO.File.Exists(entry.ImagePath))
        {
            StaticBackground.Source = new BitmapImage(new Uri(entry.ImagePath));
        }
        else
        {
            StaticBackground.Source = null;
        }

        if (!string.IsNullOrEmpty(entry.VideoPath) && System.IO.File.Exists(entry.VideoPath))
        {
            try
            {
                _player = new MediaPlayer
                {
                    IsLoopingEnabled = true,
                    IsMuted = true,
                    AutoPlay = true,
                };
                _player.Source = MediaSource.CreateFromUri(new Uri(entry.VideoPath));
                VideoBackground.SetMediaPlayer(_player);
                VideoBackground.Opacity = 1;
                _player.Play();
                StartBackgroundVsr(entry.VideoPath, _backgroundGeneration);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "动态背景播放失败");
                VideoBackground.Opacity = 0;
            }
        }
    }

    /// <summary>
    /// 重建背景选择列表.
    /// </summary>
    private void RefreshBackgroundList()
    {
        BackgroundListPanel.Children.Clear();
        var currentId = BackgroundLibrary.CurrentId;

        foreach (var entry in BackgroundLibrary.Load())
        {
            var row = new Grid { Height = 56, ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 左边小预览图，右边名字；透明那项没有图就留空.
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrEmpty(entry.PreviewPath) && System.IO.File.Exists(entry.PreviewPath))
            {
                content.Children.Add(new Border
                {
                    Width = 72,
                    Height = 44,
                    CornerRadius = new CornerRadius(4),
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black),
                    Child = new Image
                    {
                        Source = new BitmapImage(new Uri(entry.PreviewPath)),
                        Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                    },
                });
            }

            content.Children.Add(new TextBlock
            {
                Text = (entry.Id == currentId ? "✓ " : string.Empty) + entry.Name,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 210,
            });

            var pick = new Button
            {
                Content = content,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(6, 4, 6, 4),
                Tag = entry.Id,
            };
            pick.Click += OnBackgroundPickClick;

            row.Children.Add(pick);
            if (!entry.IsTransparent)
            {
                var del = new Button
                {
                    Content = "✕",
                    Width = 36,
                    Tag = entry.Id,
                };
                del.Click += OnBackgroundDeleteClick;
                Grid.SetColumn(del, 1);
                row.Children.Add(del);
            }

            BackgroundListPanel.Children.Add(row);
        }
    }

    private void OnBackgroundPickClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string id)
        {
            return;
        }

        BackgroundLibrary.CurrentId = id;
        ApplyCurrentBackground();
        RefreshBackgroundList();
    }

    private void OnBackgroundDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string id)
        {
            return;
        }

        // 删除前先把这个视频停掉，否则文件被 MediaPlayer 占着，目录删不干净.
        StopVideo();
        BackgroundLibrary.Remove(id);
        ApplyCurrentBackground();
        RefreshBackgroundList();
    }

    private async void OnImportThemeClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        var path = await PickFileAsync(".json");
        if (path is null)
        {
            return;
        }

        _isBusy = true;
        StatusText.Text = "正在下载并解析主题包…";
        try
        {
            var entry = await BackgroundLibrary.ImportThemeAsync(path);
            BackgroundLibrary.CurrentId = entry.Id;
            ApplyCurrentBackground();
            RefreshBackgroundList();
            StatusText.Text = $"已导入：{entry.Name}";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "导入主题失败");
            StatusText.Text = "导入失败：" + ex.Message;
        }
        finally
        {
            _isBusy = false;
        }
    }

    private async void OnImportImageClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        var path = await PickFileAsync(".jpg", ".jpeg", ".png", ".webp", ".bmp");
        if (path is null)
        {
            return;
        }

        _isBusy = true;
        StatusText.Text = "正在保存图片…";
        try
        {
            var entry = BackgroundLibrary.ImportImage(path);
            BackgroundLibrary.CurrentId = entry.Id;
            ApplyCurrentBackground();
            RefreshBackgroundList();
            StatusText.Text = $"已导入：{entry.Name}";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "导入图片失败");
            StatusText.Text = "导入失败：" + ex.Message;
        }
        finally
        {
            _isBusy = false;
        }
    }

    private async void OnImportVideoClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        var path = await PickFileAsync(".mp4", ".webm", ".mkv", ".mov", ".avi");
        if (path is null)
        {
            return;
        }

        _isBusy = true;
        StatusText.Text = "正在保存视频…";
        try
        {
            var entry = BackgroundLibrary.ImportVideo(path);
            BackgroundLibrary.CurrentId = entry.Id;
            ApplyCurrentBackground();
            RefreshBackgroundList();
            StatusText.Text = $"已导入：{entry.Name}";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "导入视频失败");
            StatusText.Text = "导入失败：" + ex.Message;
        }
        finally
        {
            _isBusy = false;
        }
    }

    /// <summary>
    /// 弹文件选择器，返回选中文件的本地路径.
    /// </summary>
    private async System.Threading.Tasks.Task<string?> PickFileAsync(params string[] extensions)
    {
        var picker = new FileOpenPicker();
        foreach (var extension in extensions)
        {
            picker.FileTypeFilter.Add(extension);
        }

        var window = this.Get<BiliCopilot.UI.ViewModels.Core.AppViewModel>()
            .Windows
            .OfType<BiliCopilot.UI.Forms.MainWindow>()
            .FirstOrDefault();
        if (window is null)
        {
            return null;
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }
}

/// <summary>
/// 搜索首页基类.
/// </summary>
public abstract class SearchHomePageBase : LayoutPageBase<SearchBoxViewModel>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SearchHomePageBase"/> class.
    /// </summary>
    protected SearchHomePageBase() => ViewModel = this.Get<SearchBoxViewModel>();
}




