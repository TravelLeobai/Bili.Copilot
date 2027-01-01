// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.InteropServices;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel;
using Richasy.MpvKernel.Core;
using Richasy.MpvKernel.Core.Enums;
using Richasy.MpvKernel.Core.Models;
using Windows.ApplicationModel;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 搜索页动态背景的 mpv/VSR 播放器。
/// <para>
/// 背景视频原先走 MediaPlayerElement，而本应用的 NVIDIA RTX VSR 只挂在 mpv 的
/// <c>d3d11vpp=scaling-mode=nvidia</c> 滤镜上；这里单独起一个背景 mpv client，
/// 把它创建的 mpv 子窗口裁到搜索页内容区，并用窗口 region 给搜索框/设置按钮让出交互区域。
/// 这样背景视频默认经过与播放器相同的 VSR 滤镜，而不需要把整个搜索页搬进播放器窗口。
/// </para>
/// </summary>
internal sealed class BackgroundVsrPlayer : IAsyncDisposable
{
    private const double DefaultScale = 2.0;
    private const uint SwpNoActivate = 0x0010;
    private const int SwHide = 0;
    private const int RgnDiff = 4;

    private static readonly Lock ActiveLock = new();
    private static readonly List<BackgroundVsrPlayer> ActivePlayers = [];
    private static int _activeVideoPlaybackCount;

    private readonly IntPtr _parentWindow;
    private readonly Uri _source;
    private readonly string _sourceUri;
    private readonly SemaphoreSlim _replayGate = new(1, 1);

    private MpvClient? _client;
    private IntPtr _mpvWindow;
    private int _width;
    private int _height;
    private bool _disposed;
    private bool _vsrApplied;
    private bool _fileLoaded;
    private bool _suspendedForVideo;

    /// <summary>
    /// 主播放器打开时调用：引用计数 0→1 时暂停全部背景 mpv 并卸掉其 @NVvsr，
    /// 避免背景与主播放器同时在同一块 GPU 上运行 d3d11vpp 增大 DXGI_ERROR_DEVICE_REMOVED 风险。
    /// </summary>
    public static void AcquireVideoPlaybackGuard()
    {
        var count = Interlocked.Increment(ref _activeVideoPlaybackCount);
        if (count != 1)
        {
            return;
        }

        BackgroundVsrPlayer[] snapshot;
        lock (ActiveLock)
        {
            snapshot = ActivePlayers.ToArray();
        }

        foreach (var player in snapshot)
        {
            _ = player.SuspendForVideoAsync();
        }
    }

    /// <summary>主播放器关闭时调用：最后一个播放器退出时恢复背景 mpv 与 @NVvsr。</summary>
    public static void ReleaseVideoPlaybackGuard()
    {
        var next = Interlocked.Decrement(ref _activeVideoPlaybackCount);
        if (next < 0)
        {
            Interlocked.Exchange(ref _activeVideoPlaybackCount, 0);
            return;
        }

        if (next != 0)
        {
            return;
        }

        BackgroundVsrPlayer[] snapshot;
        lock (ActiveLock)
        {
            snapshot = ActivePlayers.ToArray();
        }

        foreach (var player in snapshot)
        {
            _ = player.ResumeAfterVideoAsync();
        }
    }

    private async Task SuspendForVideoAsync()
    {
        if (_disposed || _suspendedForVideo || _client is null)
        {
            return;
        }

        _suspendedForVideo = true;
        try
        {
            if (_vsrApplied)
            {
                await _client.SetNvidiaVsrAsync(false).ConfigureAwait(false);
                _vsrApplied = false;
            }

            await _client.PauseAsync().ConfigureAwait(false);
            Serilog.Log.Information("背景超分：主播放器活跃中，已暂停背景 mpv 并卸掉 @NVvsr");
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "背景超分：暂停背景 mpv 失败");
        }
    }

    private async Task ResumeAfterVideoAsync()
    {
        if (_disposed || !_suspendedForVideo || _client is null || Volatile.Read(ref _activeVideoPlaybackCount) > 0)
        {
            return;
        }

        _suspendedForVideo = false;
        try
        {
            await _client.ResumeAsync().ConfigureAwait(false);
            if (!_disposed && Volatile.Read(ref _activeVideoPlaybackCount) == 0)
            {
                await _client.SetNvidiaVsrAsync(true, DefaultScale).ConfigureAwait(false);
                _vsrApplied = true;
                Serilog.Log.Information("背景超分：主播放器已关闭，已恢复背景 mpv 并重挂 @NVvsr");
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "背景超分：恢复背景 mpv 失败");
        }
    }

    public BackgroundVsrPlayer(IntPtr parentWindow, string videoPath)
    {
        _parentWindow = parentWindow;
        _source = new Uri(videoPath);
        _sourceUri = _source.AbsoluteUri;
    }

    public bool IsVsrApplied => _vsrApplied;

    public bool IsValid => !_disposed && _mpvWindow != IntPtr.Zero && IsWindow(_mpvWindow);

    /// <summary>
    /// mpv 的 class=mpv 子窗口在窗口形态变化（最大化/还原、点击激活等）后可能被重建；
    /// 这里重新绑定当前子窗口，避免继续给已经销毁的旧 hwnd 设 region，新窗口则默认铺满父窗口.
    /// </summary>
    public bool RefreshWindow()
    {
        if (_disposed)
        {
            return false;
        }

        var current = MpvSurfaceService.FindMpvSurface(_parentWindow);
        if (current != IntPtr.Zero && current != _mpvWindow)
        {
            _mpvWindow = current;
            MpvSurfaceService.EnsureClickThrough(_parentWindow);
            Serilog.Log.Information("背景超分：mpv 子窗口已重新绑定 hwnd={Hwnd:X}", current.ToInt64());
        }

        return IsValid;
    }

    /// <summary>
    /// 启动背景 mpv，并在载入后给滤镜链挂上 VSR.
    /// </summary>
    public async Task<bool> StartAsync()
    {
        if (_parentWindow == IntPtr.Zero || _disposed)
        {
            return false;
        }

        try
        {
            var mpvPath = ResolveMpvPath();
            if (string.IsNullOrEmpty(mpvPath) || !File.Exists(mpvPath))
            {
                Serilog.Log.Warning("背景超分：找不到 libmpv（{Path}），保留 MediaPlayerElement", mpvPath);
                return false;
            }

            // 背景视频需要无缝循环；MpvClient 没有单独的 loop 设置，用一份最小 mpv.conf 打开 loop-file.
            var configDir = Path.Combine(Path.GetTempPath(), "BiliCopilotBackgroundMpv");
            Directory.CreateDirectory(configDir);
            File.WriteAllText(
                Path.Combine(configDir, "mpv.conf"),
                "loop-file=inf\naudio=no\nmute=yes\npanscan=1.0\n");

            var options = new MpvInitializeOptions
            {
                UseConfig = true,
                ConfigDirectory = configDir,
                LoadScripts = false,
            };
            _client = await MpvClient.CreateAsync(mpvPath, options, new BackgroundMpvLogger());
            if (_disposed)
            {
                await DisposeAsync();
                return false;
            }

            // 背景画面固定走 vo=gpu：实测 gpu-next 在 d3d11vpp 放大输出时整块黑屏（scale > 1），
            // 经典 gpu 输出能正常渲染并保留 VSR 滤镜链.
            await _client.SetVideoOutputAsync(VideoOutputType.Gpu);
            await _client.SetGpuApiAsync(GpuApiType.D3D11);
            await _client.SetGpuContextAsync(GpuContextType.Auto);
            await _client.SetHardwareDecodeAsync(HardwareDecodeType.D3D11va);

            // 背景 VSR 必须落在 NVIDIA 卡上；播放器设置里的 d3d11 adapter 可能选的是别的卡.
            var nvidia = GpuMonitor.Adapters.FirstOrDefault(
                p => p.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
            if (nvidia is not null)
            {
                await _client.SetD3D11AdapterAsync(nvidia.Name);
            }
            else
            {
                Serilog.Log.Warning("背景超分：没有识别到 NVIDIA 显卡，跳过 mvp VSR");
                await DisposeAsync();
                return false;
            }

            await _client.SetLogLevelAsync(MpvLogLevel.Info);
            await _client.SetPanscanAsync(1.0);
            await _client.UseIdleAsync(true);
            await _client.UseKeepOpenAsync(true);
            await _client.SetMuteAsync(true);
            _client.ReachFileEnd += OnReachFileEnd;
            _client.ReachFileLoaded += OnReachFileLoaded;

            await PlayOnceAsync();
            await _client.ResumeAsync();
            if (_disposed)
            {
                return false;
            }

            for (var i = 0; i < 60 && !_disposed; i++)
            {
                _mpvWindow = MpvSurfaceService.FindMpvSurface(_parentWindow);
                if (_mpvWindow != IntPtr.Zero && _fileLoaded)
                {
                    break;
                }

                await Task.Delay(40);
            }

            if (_mpvWindow == IntPtr.Zero)
            {
                Serilog.Log.Warning("背景超分：mpv 子窗口在 2.4 秒内没有创建出来，保留 MediaPlayerElement");
                await DisposeAsync();
                return false;
            }

            // mpv 子窗口默认盖在 XAML 岛上，鼠标会全部落到 mpv；背景不需要 mpv 自己处理输入.
            MpvSurfaceService.EnsureClickThrough(_parentWindow);

            // 等首帧稳定后再挂滤镜，避免 d3d11 输出链没配好时被 mpv 判死（实测挂太早会整块黑屏）.
            await Task.Delay(700);
            if (_disposed)
            {
                return false;
            }

            if (Volatile.Read(ref _activeVideoPlaybackCount) > 0)
            {
                _suspendedForVideo = true;
                await _client.PauseAsync();
                lock (ActiveLock)
                {
                    if (!ActivePlayers.Contains(this))
                    {
                        ActivePlayers.Add(this);
                    }
                }

                Serilog.Log.Information("背景超分：启动时检测到主播放器活跃中，暂缓挂载 @NVvsr 并保持暂停");
                return true;
            }

            await _client.SetNvidiaVsrAsync(true, DefaultScale);
            _vsrApplied = true;
            lock (ActiveLock)
            {
                if (!ActivePlayers.Contains(this))
                {
                    ActivePlayers.Add(this);
                }
            }

            Serilog.Log.Information(
                "背景超分：已启动 mpv 背景播放并挂上 @NVvsr（scale={Scale}，adapter={Adapter}，hwnd={Hwnd:X}，source={Source}）",
                DefaultScale,
                nvidia.Name,
                _mpvWindow.ToInt64(),
                _sourceUri);
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "背景超分：启动失败，保留 MediaPlayerElement");
            await DisposeAsync();
            return false;
        }
    }

    /// <summary>
    /// 把 mpv 画面摆到搜索页内容区（坐标相对父窗口客户区）.
    /// </summary>
    public void SetBounds(int x, int y, int width, int height)
    {
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);
        if (!IsValid)
        {
            return;
        }

        _ = SetWindowPos(_mpvWindow, IntPtr.Zero, x, y, _width, _height, SwpNoActivate);
    }

    /// <summary>
    /// 裁剪窗口区域：整块画面挖掉搜索框与设置按钮所在的洞，让底下的 XAML 控件可见、可交互.
    /// </summary>
    public void SetHoles(IReadOnlyList<BackgroundHole> holes)
    {
        if (!IsValid || _width <= 0 || _height <= 0)
        {
            return;
        }

        var region = CreateRectRgn(0, 0, _width, _height);
        if (region == IntPtr.Zero)
        {
            return;
        }

        foreach (var hole in holes)
        {
            if (hole.Width <= 0 || hole.Height <= 0)
            {
                continue;
            }

            var holeRegion = CreateRoundRectRgn(
                hole.X,
                hole.Y,
                hole.X + hole.Width,
                hole.Y + hole.Height,
                Math.Max(1, hole.Radius * 2),
                Math.Max(1, hole.Radius * 2));
            if (holeRegion == IntPtr.Zero)
            {
                continue;
            }

            _ = CombineRgn(region, region, holeRegion, RgnDiff);
            _ = DeleteObject(holeRegion);
        }

        _ = SetWindowRgn(_mpvWindow, region, true);
    }

    private async Task PlayOnceAsync()
    {
        if (_client is null || _disposed)
        {
            return;
        }

        await _client.PlayAsync(_sourceUri, new MpvPlayOptions
        {
            WindowHandle = _parentWindow,
            InitialVolume = 0,
        });
    }

    private void OnReachFileLoaded(object? sender, EventArgs e)
    {
        _fileLoaded = true;
        Serilog.Log.Information("背景超分：mpv 已载入背景视频 {Source}", _sourceUri);
    }

    private void OnReachFileEnd(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _ = ReplayAsync();
    }

    private async Task ReplayAsync()
    {
        if (!await _replayGate.WaitAsync(150))
        {
            return;
        }

        try
        {
            if (_disposed || _client is null || _client.IsDisposed)
            {
                return;
            }

            await _client.PlayAsync(_sourceUri, new MpvPlayOptions
            {
                WindowHandle = _parentWindow,
                InitialVolume = 0,
            });
            await _client.ResumeAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                Serilog.Log.Warning(ex, "背景超分：循环重播失败");
            }
        }
        finally
        {
            _replayGate.Release();
        }
    }

    private static string ResolveMpvPath()
    {
        var custom = SettingsToolkit.ReadLocalSetting(SettingNames.CustomLibmpvPath, string.Empty);
        if (!string.IsNullOrEmpty(custom) && File.Exists(custom))
        {
            return custom;
        }

        var architecture = RuntimeInformation.ProcessArchitecture;
        var identifier = architecture == Architecture.Arm64 ? "arm64" : "x64";
        var baseDir = Package.Current.InstalledPath;
        return Path.Combine(baseDir, "Assets", "libmpv", identifier, "libmpv-2.dll");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // 离页时要立刻退出全局活跃集合，并先把 mpv 子窗口藏掉；
        // 否则 StopAsync/DisposeAsync 在 UI 线程上排队期间，子窗口还会盖在别的页面上，
        // 而主播放器关闭时的 Resume 也可能把正在释放的实例重新唤醒.
        var client = _client;
        var mpvWindow = _mpvWindow;
        _client = null;
        _mpvWindow = IntPtr.Zero;
        _vsrApplied = false;
        _suspendedForVideo = false;
        lock (ActiveLock)
        {
            ActivePlayers.Remove(this);
        }

        if (mpvWindow != IntPtr.Zero && IsWindow(mpvWindow))
        {
            try
            {
                _ = ShowWindow(mpvWindow, SwHide);
            }
            catch
            {
                // 窗口可能已经随 mpv 销毁.
            }
        }

        if (client is not null)
        {
            client.ReachFileEnd -= OnReachFileEnd;
            client.ReachFileLoaded -= OnReachFileLoaded;
            try
            {
                await client.StopAsync();
            }
            catch
            {
                // 释放期失败不掩盖主流程.
            }

            try
            {
                await client.DisposeAsync();
            }
            catch
            {
                // 同上.
            }
        }

        _replayGate.Dispose();
        Serilog.Log.Information("背景超分：已释放背景 mpv（离页释放）");
    }

    private sealed class BackgroundMpvLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel)
            => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (!string.IsNullOrWhiteSpace(message))
            {
                Serilog.Log.Information("[背景mpv] {Message}", message);
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("gdi32.dll")]
    private static extern int CombineRgn(IntPtr hrgnDst, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}

internal readonly record struct BackgroundHole(int X, int Y, int Width, int Height, int Radius);
