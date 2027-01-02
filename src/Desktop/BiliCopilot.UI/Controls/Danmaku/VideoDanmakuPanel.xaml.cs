// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services.Diagnostics;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Richasy.BiliKernel.Models;
using Richasy.Danmaku;
using Richasy.Danmaku.Enums;
using Richasy.Danmaku.Legacy;
using Richasy.Danmaku.Models;
using System.Buffers;
using System.ComponentModel;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 视频弹幕面板.
/// </summary>
public sealed partial class VideoDanmakuPanel : DanmakuControlBase
{
    private int _lastProgress;
    private DanmakuFrostMaster? _danmakuMaster;
    private NativeDanmakuEngine? _nativeEngine;
    private DanmakuFrameProducer? _frameProducer;
    private NativeDanmakuEngine.DanmakuLayoutReader? _nativeLayoutReader;
    private NativeDanmakuEngine.DanmakuFrameReader? _nativeFrameReader;
    private DanmakuLayoutSnapshot _lastLayoutSnapshot;
    private DanmakuFrameMeta _lastFrameMeta;
    private ulong _lastLoggedLayoutEpoch;
    private ulong _minAcceptedLayoutEpoch;

    /// <summary>Gets 渲染线程经由 Rust 三缓冲无锁读取到的最新不可撕裂布局快照.</summary>
    internal DanmakuLayoutSnapshot LastLayoutSnapshot => _lastLayoutSnapshot;

    /// <summary>Gets 渲染线程经由 Rust 三缓冲无锁获取到的最新完整渲染帧头.</summary>
    internal DanmakuFrameMeta LastFrameMeta => _lastFrameMeta;

    /// <summary>上次成功下发给 Rust 的配置（重复下发去重；引擎换了要重下）.</summary>
    private DanmakuEngineConfig _lastNativeConfig;
    private bool _hasNativeConfig;
    private NativeDanmakuEngine? _configEngine;
    /// <summary>
    /// 是否让 Reactor.Advanced 的 <c>Win2DAnimatedCanvas</c> 接管弹幕画布（t150 落地，t205 转正为默认）.
    /// <para>
    /// 转正依据（t201 配对，verify-d，2026-12-16，Release / 240Hz，synth=1000 各 3 轮）：
    /// Reactor 路径 p50 0.43 / p95 0.58 / p99 0.75 ms，旧路径 0.50 / 0.69 / 0.92 ms；
    /// fps 238.8 vs 238.2；overflow / draw-error / update-error 全 0；普通播放 ≥45s 两路均无 error 无崩溃.
    /// 按「不劣才转正」的口径批准翻默认.
    /// </para>
    /// <para>
    /// 现值：默认走 Reactor 画布；设 <c>BILICOPILOT_DANMAKU_REACTOR_CANVAS=0</c> 可显式回退旧的
    /// <c>CanvasAnimatedControl</c> 路径（旧路径完整保留，可逆）.
    /// </para>
    /// </summary>
    private static readonly bool UseReactorDanmakuCanvas =
        !string.Equals(Environment.GetEnvironmentVariable("BILICOPILOT_DANMAKU_REACTOR_CANVAS"), "0", StringComparison.Ordinal);

    private NativeDanmakuCanvas? _nativeCanvas;
    private List<DanmakuItem> _nativeItems = [];
    /// <summary>
    /// 与 <see cref="_nativeItems"/> 等长的合并重复计数（1 = 未合并；null = 本批未合并）.
    /// 供「合并角标（×N）」绘制使用；不改 <see cref="DanmakuItem.Text"/> —— 它是下一批的输入文本，改了会叠加角标.
    /// </summary>
    private uint[]? _nativeDuplicateCounts;
    /// <summary>
    /// 与 <see cref="_nativeItems"/> 等长的合并时间戳列表（仅对 count &gt; 1 的合并代表分配，升序）.
    /// 用于随播放进度动态递增角标计数（×1 → ×2 → … → ×N）.
    /// </summary>
    private uint[]?[]? _nativeMergeTimestamps;
    private uint[]? _nativeCurrentMergeCounts;
    /// <summary>上一次应用的 pakku 合并设置快照（是否合并/阈值/同类/角标）；设置面板关闭触发 ResetStyle 时它变了就重建批次.</summary>
    private (bool Merge, double Threshold, bool SameType, bool Badge)? _lastMergeSettings;
    /// <summary>上一次回传给 Rust 的排轨度量所用样式（字体/缩放/粗体/描边；变了要重新测量整批）.</summary>
    private DanmakuTextStyle? _lastMeasuredStyle;

    /// <summary>上次排轨度量使用的可变轴值 + 静态字重；变化后必须重测宽度重建轨道，否则新旧字宽不一致会叠字.</summary>
    private (double Weight, double Width, int StaticWeight)? _lastMeasuredVariation;
    private DanmakuRenderCommand[] _nativeVisibleBuffer = new DanmakuRenderCommand[256];

    /// <summary>
    /// 上一有效帧的指令（交给 SetFrame 展示）. 查询成功时与 <see cref="_nativeVisibleBuffer"/> 交换：刚查好的
    /// 缓冲转正当帧展示，旧展示缓冲留作下一帧的查询草稿 —— 零分配.
    /// QueryVisible 失败（code != 0）时 Rust 可能已往查询草稿写了一半，但展示缓冲和计数都还是上一有效帧，
    /// 不会出现「半新半旧的指令配旧 count」.
    /// </summary>
    private DanmakuRenderCommand[] _nativeFrameBuffer = new DanmakuRenderCommand[256];

    /// <summary>可见指令缓冲的扩容上限（同帧按需翻倍，到顶仍放不下才认栽并保留上一帧）.</summary>
    private const int MaxNativeVisibleBuffer = 8192;
    private uint _lastNativeProgressMs;
    private int _lastNativeVisibleCount;

    /// <summary>
    /// 「推进弹幕时间」这条路的串行锁（t123 后有两个线程会进来：UI 线程的 mpv Position 事件、Win2D 游戏线程的 Update 回调）.
    /// Rust 引擎/可见缓冲/时钟/上一帧进度都不是线程安全的，同一时刻只允许一个线程推进.
    /// 加锁顺序固定为 _nativeGate →（画布内部）_gate，Draw 只拿 _gate，不会反向.
    /// </summary>
    private readonly Lock _nativeGate = new();

    /// <summary>
    /// 给 Win2D 游戏线程（Update 回调）用的 ViewModel 引用：UI 线程在 <see cref="OnViewModelChanged"/> 里写入，游戏线程只读它.
    /// <para>
    /// 为什么不能直接在游戏线程读 <c>ViewModel</c>：<c>ViewModel</c> 是 <c>DependencyProperty</c>
    /// （<c>LayoutUserControlBase&lt;T&gt;</c> 的 <c>DependencyObject.GetValue</c>），有线程亲和性；从 Win2D 的
    /// Update 回调（游戏线程）读它会抛 WinRT 跨线程异常 —— 异常从 Update 回调漏回 WinRT ABI 边界，
    /// 进程直接 0xc000027b（CoreMessagingXP）崩溃。529e1bb 把 Update 回调挂上之后才会走到这一句（t124 回归 6/6）.
    /// 这里缓存引用后，游戏线程只读普通字段 + <c>IsPaused</c> 普通属性，不碰任何 XAML 对象.
    /// </para>
    /// </summary>
    private volatile DanmakuRenderViewModel? _gameLoopViewModel;

    /// <summary>上一次记 Update 回调异常的时间（<see cref="Environment.TickCount64"/>），用于日志节流.</summary>
    private long _lastUpdateErrorTick;

    /// <summary>合成密度数据集开关（t124 基线）：N = 同时可见的模拟条数.</summary>
    private const string SyntheticDensityEnvName = "BILICOPILOT_DANMAKU_SYNTH";

    // 弹幕画布与「窗口所在显示器」的刷新率.
    // Win2D 的画布默认按 1/60 秒一步推进（CanvasAnimatedControl.TargetElapsedTime），
    // 在高刷屏上和屏幕刷新对不齐，看起来就是「按 60Hz 一跳一跳」；把步长对齐显示器周期，
    // 弹幕才会跟着屏幕每帧平移（上游 ea18e16 的做法）. 60Hz 屏上目标值恰好等于 Win2D 的默认值，
    // 不写属性、行为与改动前完全一致.
    private CanvasAnimatedControl? _danmakuCanvas;

    /// <summary>弹幕播放时钟：位置来自真实播放时间（锚点 + 单调时钟外推），每帧不再查 mpv.</summary>
    private readonly DanmakuPlaybackClock _clock = new();
    private AppWindow? _observedAppWindow;
    private XamlRoot? _observedRoot;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _viewportSyncTimer;

    /// <summary>
    /// 弹幕帧率上限：只作为安全帽（防异常读数），实际帧率 = 显示器刷新率，上限 240.
    /// <para>
    /// 2026-12-14 用户专项（240FPS 弹幕）起放开原 120 封顶：原「人眼分辨不出 120 与 240」的取舍作废，
    /// 改为「按屏对齐」—— 60/120/144/165/240Hz 屏各走各的周期，**&lt;240Hz 的屏不会画 240**
    /// （hz = Min(panelHz, 240)，240 只是天花板不是目标值）。
    /// </para>
    /// </summary>
    private const int MaxDanmakuFrameRate = 240;

    /// <summary>
    /// 弹幕帧率下限：24/30Hz 这类少见屏保持 60（= 改动前的固定节奏），不因换屏反而更卡.
    /// </summary>
    private const int MinDanmakuFrameRate = 60;

    // 重建代号：只用于判断一份计时结果有没有过期，不参与渲染决策.
    private readonly DanmakuRebuildGeneration _rebuildGeneration = new();

    public VideoDanmakuPanel() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        if (ViewModel is null)
        {
            return;
        }

        // 计时埋点：弹幕面板首次加载（渲染器/图层创建）耗时.
        // 先挂观察者再建渲染器：建画布时就要按当前显示器定步长，不能等下一次窗口事件.
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        if (_nativeEngine is null && _frameProducer is null)
        {
            var created = NativeDanmakuEngine.Create();
            if (DanmakuFrameProducer.TryCreate(created, out var producer, out var frameReader, out var layoutReader))
            {
                // 跨线程三缓冲流水线接管引擎唯一所有权（生产线程独占 &mut BiliDanmakuEngine）.
                _frameProducer = producer;
                _nativeFrameReader = frameReader;
                _nativeLayoutReader = layoutReader;
                _nativeEngine = null;
                Serilog.Log.Information("DANMAKU | 跨线程 240FPS 三缓冲生产流水线已启用");
            }
            else
            {
                // 旧版 DLL 回退路径：保留同步引擎持有权.
                _nativeEngine = created;
                _nativeLayoutReader ??= _nativeEngine.TakeLayoutReader();
            }
        }
        AttachHostObservers();
        ReloadRenderer();
        ResetDanmakuStyle();
        stopwatch.Stop();

        Serilog.Log.Information(
            "计时[{Group}] 视频弹幕面板首次加载：{Elapsed:F2} ms",
            App.DeferContextFlyoutEnabled ? "defer" : "baseline",
            stopwatch.Elapsed.TotalMilliseconds);
    }

    private void ReloadRenderer()
    {
        // 换渲染器时 RootGrid 会被清空重建：旧画布一律作废，只在建出 Win2D 画布时重新取.
        if (_danmakuCanvas is not null)
        {
            _danmakuCanvas.Update -= OnDanmakuCanvasUpdate;
        }

        _danmakuCanvas = null;

        // 生产路径只剩「Rust 计算 + Win2D 只画」；旧的 DirectX 渲染器已移除，仅保留 Win2D DanmakuFrostMaster 作为原生不可用时的回退.
        if (NativeDanmakuEngine.Available)
        {
            if (_nativeCanvas == null)
            {
                // t117：Win2D 路径由 Rust 引擎接管「排序/过滤/时间索引/轨道分配/碰撞检测」，
                // 这里只是一张「只画不计算」的 Win2D 画布：按 Rust 返回的指令坐标画文字.
                // 旧渲染器（DanmakuFrostMaster）在原生路径下也不再创建、不再有 UpdateTime —— 双重计算即消除.
                _nativeCanvas = new NativeDanmakuCanvas(RootGrid, UseReactorDanmakuCanvas);
                _danmakuCanvas = _nativeCanvas.Canvas;

                // Reactor.Advanced 画布路径（BILICOPILOT_DANMAKU_REACTOR_CANVAS=1）：没有 CanvasAnimatedControl 可挂事件，
                // 走 Reactor 组件的 onUpdate 回调（等价旧路径的 `_danmakuCanvas.Update += OnDanmakuCanvasUpdate`）.
                if (_danmakuCanvas is null)
                {
                    _nativeCanvas.ReactorUpdateHandler = args => OnDanmakuCanvasUpdate(null, args);

                    // Reactor 画布的 CanvasAnimatedControl 是挂载后才有的：等它回调过来就立刻补一次步长同步.
                    _nativeCanvas.ReactorControlAttached = _ => SyncDanmakuFrameRate(announce: true);
                }
                SyncDanmakuFrameRate(announce: true);
            }
        }
        else if (_danmakuMaster == null && _nativeCanvas == null)
        {
            _danmakuMaster = new DanmakuFrostMaster(RootGrid);

            // 弹幕内核把 CanvasAnimatedControl 塞进 RootGrid，步长由本面板管（见 SyncDanmakuFrameRate）.
            _danmakuCanvas = RootGrid.Children.OfType<CanvasAnimatedControl>().FirstOrDefault();
            SyncDanmakuFrameRate(announce: true);
        }

        if (_danmakuCanvas is not null && _nativeCanvas is not null)
        {
            // t123 补漏：只写了卸载时的 `-=`，这里的 `+=` 一直没挂 —— OnDanmakuCanvasUpdate 是死代码，
            // 弹幕时间实际只靠 mpv Position 事件（约 12~14 次/秒）驱动，播放一停（playback_stall）就没有更新，
            // update 计量也跟着归零（t124 500 条档「update 样本 0~3/5s」的直接原因）。
            // 只挂原生画布：旧渲染器分支的 UpdateTime 不在游戏线程上调（t123 以来一直如此，保持不动）.
            _danmakuCanvas.Update += OnDanmakuCanvasUpdate;
        }
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        DetachHostObservers();

        // 不在这里拆画布/引擎：它们在下面统一走 _nativeGate 排空后再销毁（游戏线程可能正卡在 Update 回调里用引擎）.
        if (ViewModel is not null)
        {
            ViewModel.RequestClearDanmaku -= OnRequestClearDanmaku;
            ViewModel.ProgressChanged -= OnProgressChanged;
            ViewModel.PauseDanmaku -= OnPauseDanmaku;
            ViewModel.ResumeDanmaku -= OnResumeDanmaku;
            ViewModel.RequestResetStyle -= OnRequestResetStyle;
            ViewModel.ExtraSpeedChanged -= OnExtraSpeedChanged;
            ViewModel.RequestRedrawDanmaku -= OnRedrawDanmaku;
            ViewModel.RequestAddSingleDanmaku -= OnRequestAddSingleDanmaku;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _danmakuMaster?.Close();

        // 关闭前先排空（t126）：游戏线程可能正在 OnDanmakuCanvasUpdate 里调 Rust 引擎（TryQueryVisible）。
        // 拿住 _nativeGate 再解挂 Update 并销毁画布/引擎 —— 等那次 Update 走完才释放，否则就是
        // 「引擎已被 bili_danmaku_engine_destroy 释放、游戏线程还在往里调」的 use-after-free.
        lock (_nativeGate)
        {
            if (_danmakuCanvas is not null)
            {
                _danmakuCanvas.Update -= OnDanmakuCanvasUpdate;
            }

            _danmakuCanvas = null;
            _gameLoopViewModel = null;
            _nativeCanvas?.Dispose();
            _nativeCanvas = null;
            _frameProducer?.Dispose();
            _frameProducer = null;
            _nativeFrameReader?.Dispose();
            _nativeFrameReader = null;
            _nativeLayoutReader?.Dispose();
            _nativeLayoutReader = null;
            _nativeEngine?.Dispose();
            _nativeEngine = null;
        }
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(DanmakuRenderViewModel? oldValue, DanmakuRenderViewModel? newValue)
    {
        // 游戏线程用的纯字段引用：替代在 Update 回调里读 DependencyProperty（会跨线程崩，见 _gameLoopViewModel）.
        _gameLoopViewModel = newValue;

        if (oldValue is not null)
        {
            oldValue.RequestClearDanmaku -= OnRequestClearDanmaku;
            oldValue.ProgressChanged -= OnProgressChanged;
            oldValue.PauseDanmaku -= OnPauseDanmaku;
            oldValue.ResumeDanmaku -= OnResumeDanmaku;
            oldValue.RequestResetStyle -= OnRequestResetStyle;
            oldValue.ExtraSpeedChanged -= OnExtraSpeedChanged;
            oldValue.RequestRedrawDanmaku -= OnRedrawDanmaku;
            oldValue.RequestAddSingleDanmaku -= OnRequestAddSingleDanmaku;
            oldValue.PropertyChanged -= OnViewModelPropertyChanged;
        }

        if (newValue is null)
        {
            return;
        }

        newValue.RequestClearDanmaku += OnRequestClearDanmaku;
        newValue.ProgressChanged += OnProgressChanged;
        newValue.PauseDanmaku += OnPauseDanmaku;
        newValue.ResumeDanmaku += OnResumeDanmaku;
        newValue.RequestResetStyle += OnRequestResetStyle;
        newValue.ExtraSpeedChanged += OnExtraSpeedChanged;
        newValue.RequestRedrawDanmaku += OnRedrawDanmaku;
        newValue.RequestAddSingleDanmaku += OnRequestAddSingleDanmaku;
        newValue.PropertyChanged += OnViewModelPropertyChanged;

        // 延迟执行样式重置,避免在 Layout 期间触发重入
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (IsLoaded && ViewModel == newValue)
            {
                ResetDanmakuStyle();
            }
        });
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DanmakuRenderViewModel.IsShowDanmaku) or nameof(DanmakuRenderViewModel.IsPaused))
        {
            SyncCanvasRunning();
        }
    }

    /// <summary>
    /// 盯住「窗口在哪块屏、那块屏什么模式」的两条信号.
    /// <para>
    /// <see cref="XamlRoot.Changed"/> 覆盖缩放/尺寸变化（换屏后 DPI 不同一定触发）；
    /// <see cref="AppWindow.Changed"/> 覆盖窗口移动、改大小与切全屏——其中位置变化是
    /// 「两块屏 DPI 相同、XamlRoot 不会通知」时唯一的换屏信号.
    /// </para>
    /// </summary>
    private void AttachHostObservers()
    {
        _observedRoot = XamlRoot;
        if (_observedRoot is not null)
        {
            _observedRoot.Changed += OnXamlRootChanged;
        }

        // 窗口大小变化（放大/缩小/全屏）时弹幕视口也要跟着变：Rust 引擎按视口宽高排轨，
        // 原来只在改设置时下发一次，放大窗口后新弹幕还按旧宽度布局、看着像「停在原来的刷新位置」。
        RootGrid.SizeChanged += OnRootGridSizeChanged;

        TryObserveAppWindow();
    }

    /// <summary>
    /// 挂上「窗口位置/大小/Presenter」这条信号.
    /// <para>
    /// 岛环境（<see cref="XamlRoot.ContentIslandEnvironment"/>）有可能比 Loaded 晚一拍才就绪，
    /// 所以这里允许重复调用：每次只在不欠账的时候补挂一次，挂上就不再挂.
    /// </para>
    /// </summary>
    private void TryObserveAppWindow()
    {
        if (_observedAppWindow is not null || XamlRoot?.ContentIslandEnvironment is not { } environment)
        {
            return;
        }

        try
        {
            _observedAppWindow = AppWindow.GetFromWindowId(environment.AppWindowId);
        }
        catch (Exception ex)
        {
            // 岛环境已失效（窗口正关）：只丢了「换屏」这条更细的信号，XamlRoot.Changed 还在.
            Serilog.Log.Debug(ex, "DANMAKU | 取 AppWindow 失败，只保留 XamlRoot 换屏信号");
        }

        if (_observedAppWindow is not null)
        {
            _observedAppWindow.Changed += OnAppWindowChanged;
        }
    }

    private void DetachHostObservers()
    {
        RootGrid.SizeChanged -= OnRootGridSizeChanged;
        if (_viewportSyncTimer is not null)
        {
            _viewportSyncTimer.Stop();
            _viewportSyncTimer = null;
        }

        if (_observedRoot is not null)
        {
            _observedRoot.Changed -= OnXamlRootChanged;
            _observedRoot = null;
        }

        if (_observedAppWindow is not null)
        {
            _observedAppWindow.Changed -= OnAppWindowChanged;
            _observedAppWindow = null;
        }
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
        => SyncDanmakuFrameRate();

    /// <summary>
    /// 面板尺寸变化：120ms 合并一次后再把新视口宽高下发给 Rust 引擎（拖拽时高频触发，
    /// 每次 SetConfig 都会 apply_filters_and_durations + RebuildTracks，不能每帧算）.
    /// </summary>
    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_viewportSyncTimer is null)
        {
            _viewportSyncTimer = DispatcherQueue.CreateTimer();
            _viewportSyncTimer.Interval = TimeSpan.FromMilliseconds(120);
            _viewportSyncTimer.IsRepeating = false;
            _viewportSyncTimer.Tick += (_, _) => SyncNativeEngineConfig();
        }

        _viewportSyncTimer.Stop();
        _viewportSyncTimer.Start();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
        {
            SyncDanmakuFrameRate();
        }
    }

    /// <summary>
    /// 把 Win2D 画布的步长同步成「窗口所在显示器」的刷新周期（带上下限）.
    /// <para>
    /// 60Hz 屏上算出来的周期就是 <c>CanvasAnimatedControl.TargetElapsedTime</c> 的默认值（1/60 秒），
    /// 这里判等后直接返回 —— 不写属性、不打断画布循环，行为与改动前逐字一致。
    /// 高刷屏上才真的变成每帧一步。拿不到显示器信息时 <see cref="DisplayRefreshRateHelper"/>
    /// 回落 60Hz，同样退化成旧行为。只有读数真的变了才写，避免窗口抖动时反复重置画布时钟.
    /// </para>
    /// <para>
    /// 判等留 0.1ms 容差：同一个档位（16.6667ms）在 Win2D 里可能以 tick 取整存成 166666/166667，
    /// 精确相等会把「同一档」当成变化、白写一次属性.
    /// </para>
    /// </summary>
    /// <param name="announce">建画布时打一行「本次生效多少 Hz」，方便真机/日志核对功能有没有接上.</param>
    private void SyncDanmakuFrameRate(bool announce = false)
    {
        // 旧路径用自己 new 的 CanvasAnimatedControl；Reactor 路径等 Win2DAnimatedCanvas 挂载后
        // 通过 .Set(...) 交回来的那个（ActiveCanvas 两路统一）.
        var canvas = _danmakuCanvas ?? _nativeCanvas?.ActiveCanvas;

        // 岛环境晚就绪时，借这次同步补挂窗口信号（挂上之后不再重复）.
        TryObserveAppWindow();

        var panelHz = DisplayRefreshRateHelper.GetRefreshRate(GetHostWindowHandle());

        // 按屏对齐（240FPS 专项）：hz = 显示器刷新率（60/120/144/165/240），MaxDanmakuFrameRate 只是安全帽，
        // 所以 <240Hz 的屏不会画出 240 —— 不是「固定 240 再让屏去丢帧」.
        // 下限 MinDanmakuFrameRate（= 60）：24/30Hz 的少见屏保持改动前的固定节奏，不因换屏反而更卡.
        var hz = Math.Max(MinDanmakuFrameRate, Math.Min(panelHz, MaxDanmakuFrameRate));

        // Reactor.Advanced 画布：把它记下的目标帧率交给 Win2DAnimatedCanvas（.TargetFps）+ 已有控制立刻对齐步长，
        // 否则 Win2DAnimatedCanvas 用自己的默认 60fps（fps 卡 60 的 bug）.
        _nativeCanvas?.ApplyReactorTargetFps(hz);

        if (canvas is null)
        {
            return;
        }

        var period = TimeSpan.FromSeconds(1d / hz);
        var delta = Math.Abs((canvas.TargetElapsedTime - period).TotalMilliseconds);
        if (delta < 0.1)
        {
            if (announce)
            {
                // 60Hz 屏（或封顶后仍是 60）走的就是这一支：一行日志、零属性写入.
                Serilog.Log.Information("DANMAKU | frame-rate hz={Hz} panel-hz={PanelHz} (canvas default)", hz, panelHz);
            }

            return;
        }

        canvas.TargetElapsedTime = period;

        // 只在真变时写一行：换屏/改显示模式本来就是低频事件.
        Serilog.Log.Information("DANMAKU | frame-rate hz={Hz} panel-hz={PanelHz}", hz, panelHz);
    }

    /// <summary>
    /// 取本控件所在窗口的句柄（拿不到就返回 0，刷新率按 60Hz 处理）.
    /// </summary>
    private nint GetHostWindowHandle()
    {
        try
        {
            if (_observedAppWindow is not null)
            {
                return Win32Interop.GetWindowFromWindowId(_observedAppWindow.Id);
            }

            var windowId = XamlRoot?.ContentIslandEnvironment?.AppWindowId;
            return windowId is { } id ? Win32Interop.GetWindowFromWindowId(id) : 0;
        }
        catch (Exception ex)
        {
            // 窗口正在销毁/岛环境还没就绪：按 60Hz 走，不影响弹幕本身.
            Serilog.Log.Debug(ex, "DANMAKU | 取窗口句柄失败，帧步长按 60Hz 处理");
            return 0;
        }
    }

    private void OnRequestAddSingleDanmaku(object? sender, string e)
    {
        var location = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuLocation, DanmakuLocation.Scroll);
        var color = AppToolkit.HexToColor(SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuColor, Microsoft.UI.Colors.White.ToString()));
        var isStandardSize = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsDanmakuStandardSize, true);
        var model = new DanmakuItem
        {
            StartMs = Convert.ToUInt32(_lastProgress * 1000),
            Mode = (DanmakuMode)((int)location),
            TextColor = color,
            BaseFontSize = isStandardSize ? 20 : 24,
            Text = e,
            HasOutline = true,
            HasBorder = true
        };

        if (_nativeCanvas is not null)
        {
            // 原生路径：把新弹幕并入批次后重喂一次（Rust 负责排序/轨道/碰撞）.
            // 画布条目与引擎批次在 SyncNativeEngineBatch 内同一把锁里一起换.
            lock (_nativeGate)
            {
                _nativeItems.Add(model);
            }

            SyncNativeEngineBatch(_nativeItems, Convert.ToUInt32(Math.Max(0, _lastProgress) * 1000));
            return;
        }

        _danmakuMaster?.AddRealtimeDanmaku(model, true);
    }

    private void OnRequestClearDanmaku(object? sender, EventArgs e)
    {
        if (ViewModel.IsShowDanmaku)
        {
            _lastProgress = 0;
        }

        _danmakuMaster?.Clear();
        lock (_nativeGate)
        {
            _nativeCanvas?.Clear();
            _nativeItems.Clear();
            _nativeDuplicateCounts = null;
            _nativeMergeTimestamps = null;
            _nativeCurrentMergeCounts = null;
            if (_frameProducer is { IsActive: true } producer)
            {
                producer.EnqueueClear();
            }
            else
            {
                _nativeEngine?.Clear();
            }

            _lastNativeProgressMs = 0;
            _lastNativeVisibleCount = 0;
        }

        SyncCanvasRunning();
    }

    private void OnRequestResetStyle(object? sender, EventArgs e)
        => ResetDanmakuStyle();

    private void OnExtraSpeedChanged(object? sender, EventArgs e)
        => ResetSpeed();

    private void OnProgressChanged(object? sender, double e)
    {
        if (e < 0 || double.IsNaN(e))
        {
            return;
        }

        // 真实播放位置（mpv 事件，约 20~60 次/秒）作为锚点；两帧之间由单调时钟外推（见 OnDanmakuCanvasUpdate）.
        // 和游戏线程的 Update 回调同一把锁：时钟 / Rust 引擎 / 可见缓冲都不是线程安全的（见 _nativeGate）.
        lock (_nativeGate)
        {
            if (ViewModel?.IsPaused == true)
            {
                // 暂停期间 mpv 仍可能补发位置事件 / 字幕刷新通知：完全不推进弹幕时钟与渲染窗口，
                // 也不预查更靠后的时间点；点播放后由新的 progress 锚点一次性恢复.
                return;
            }

            var jumped = _clock.Anchor(e * 1000d, ViewModel?.ExtraSpeed ?? 1d);
            if (jumped)
            {
                // Seek / 换集：让 native 窗口走 Seek 分支，别按旧窗口插值.
                _lastNativeProgressMs = 0;
            }

            UpdateDanmakuTimeLocked(e);
        }
    }

    /// <summary>
    /// 每帧推进弹幕时间：位置 = 锚点 + 经过的真实时间 × 播放倍速.
    /// <para>这里不读 mpv 属性（锚点只由 OnProgressChanged 更新）、不做固定每帧位移、不起定时器.</para>
    /// </summary>
    private void OnDanmakuCanvasUpdate(object? sender, object e)
    {
        // 游戏线程（Win2D Update 回调）：只能读纯字段，**绝对不能碰 ViewModel 这个 DependencyProperty**
        // （跨线程 GetValue 会抛 WinRT 异常，漏出 Update 回调 → 0xc000027b 崩溃，见 _gameLoopViewModel）.
        var vm = _gameLoopViewModel;
        if (vm is null || vm.IsPaused || !_clock.HasAnchor)
        {
            return;
        }

        try
        {
            lock (_nativeGate)
            {
                var nowMs = _clock.Now();
                if (double.IsNaN(nowMs) || nowMs < 0)
                {
                    return;
                }

                UpdateDanmakuTimeLocked(nowMs / 1000d);
            }
        }
        catch (Exception ex)
        {
            // 兜底：Win2D 的 Update 回调抛出去没人接（游戏线程 → WinRT ABI）→ 进程级崩溃，只能丢一行日志、继续跑.
            var now = Environment.TickCount64;
            if (now - _lastUpdateErrorTick >= 5000)
            {
                _lastUpdateErrorTick = now;
                Serilog.Log.Warning(ex, "DANMAKU | native-update-error");
            }
        }
    }

    /// <summary>
    /// 暂停 / 关闭弹幕时停掉画布循环（无意义绘制），恢复时重新跑起来.
    /// 所有启停入口（可见性/暂停事件、批次变更、清空）都只走这里，不再各自 SetPaused.
    /// </summary>
    private void SyncCanvasRunning()
    {
        if (ViewModel is null)
        {
            return;
        }

        // Reactor 路径（_danmakuCanvas 为 null）额外按「原生引擎里是否真有弹幕」停空转：
        // plain（BV 弹幕 0 条 / 清空后）submit=0 时整张 Win2D 画布卸载，Draw+Present 归零；
        // 有批次时 SyncNativeEngineBatch 结束会再调本方法恢复。旧路径（_danmakuCanvas 非 null）保持原语义不变.
        var hasDrawable = _danmakuCanvas is not null
            || (_nativeCanvas is not null
                && _nativeItems.Count > 0
                && ((_frameProducer is { IsActive: true, ItemCount: > 0 })
                    || (_nativeEngine is { IsNativeActive: true, ItemCount: > 0 })));

        // 「没内容可画」（隐藏 / 空批次）才卸载画布；「视频暂停」不再卸载 ——
        // 时钟停住、时间不推进，画布照上一帧的指令重画，最后一帧留在屏幕上（不掉成空屏、恢复不闪）.
        var suspendCanvas = !(ViewModel.IsShowDanmaku && hasDrawable);
        var frozen = suspendCanvas || ViewModel.IsPaused;

        if (_danmakuCanvas is not null)
        {
            // 旧路径：直接切 CanvasAnimatedControl.Paused（原语义不变: 暂停/隐藏都停）.
            if (_danmakuCanvas.Paused != frozen)
            {
                _danmakuCanvas.Paused = frozen;
            }
        }
        else if (_nativeCanvas is not null)
        {
            if (_nativeCanvas.IsPaused != suspendCanvas)
            {
                _nativeCanvas.SetPaused(suspendCanvas);
            }
        }
        else
        {
            return;
        }

        lock (_nativeGate)
        {
            if (frozen)
            {
                _clock.Pause();
            }
            else
            {
                _clock.Resume();
            }
        }
    }

    private void OnResumeDanmaku(object? sender, EventArgs e)
    {
        _danmakuMaster?.Resume();
        SyncCanvasRunning();
    }

    private void OnPauseDanmaku(object? sender, EventArgs e)
    {
        _danmakuMaster?.Pause();
        SyncCanvasRunning();
    }

    private void OnRedrawDanmaku(object? sender, EventArgs e)
        => Redraw();

    private void ResetDanmakuStyle()
    {
        if (ViewModel is null)
        {
            return;
        }

        if (!ViewModel.IsShowDanmaku)
        {
            _danmakuMaster?.Pause();
            SyncCanvasRunning();
        }

        if (_danmakuMaster != null)
        {
            _danmakuMaster.SetRollingDensity(-1);
            _danmakuMaster.SetOpacity(ViewModel.DanmakuOpacity);
            _danmakuMaster.SetBorderColor(Colors.Gray);
            _danmakuMaster.SetRollingAreaRatio(Convert.ToInt32(ViewModel.DanmakuArea * 10));
            _danmakuMaster.SetDanmakuFontSizeOffset(ViewModel.DanmakuFontSize);
            _danmakuMaster.SetFontFamilyName(ViewModel.DanmakuFontFamily);
            _danmakuMaster.SetIsTextBold(ViewModel.IsDanmakuBold);
            _danmakuMaster.SetDanmakuEnabledType(ViewModel.IsRollingEnabled, ViewModel.IsTopEnabled, ViewModel.IsBottomEnabled);
            _danmakuMaster.SetOutlineSize(ViewModel.OutlineSize);
        }

        _nativeCanvas?.SetStyle(
            ViewModel.DanmakuFontSize,
            ViewModel.DanmakuFontFamily,
            ViewModel.IsDanmakuBold,
            ViewModel.OutlineSize,
            Colors.Gray);
        _nativeCanvas?.SetVariation(ViewModel.DanmakuVariationWeight, ViewModel.DanmakuVariationWidth);
        _nativeCanvas?.SetStaticWeight(ViewModel.DanmakuStaticWeight);

        ResetSpeed();
        SyncNativeEngineConfig();

        // 字体/字号缩放/粗体/描边，或可变字重/字宽/静态字重变了：画布 SetStyle/SetVariation 已作废纹理，
        // 排轨度量也得跟着重算，否则 Rust 仍用旧宽度排轨、画布按新样式栅格 —— 两边又对不上，文字会叠在一起.
        if (_nativeCanvas is not null && _nativeItems.Count > 0)
        {
            var currentStyle = DanmakuTextStyle.Normalize(
                ViewModel.DanmakuFontSize,
                ViewModel.DanmakuFontFamily,
                ViewModel.IsDanmakuBold,
                ViewModel.OutlineSize);
            var currentVariation = (ViewModel.DanmakuVariationWeight, ViewModel.DanmakuVariationWidth, ViewModel.DanmakuStaticWeight);
            if (_lastMeasuredStyle != currentStyle || _lastMeasuredVariation != currentVariation)
            {
                Serilog.Log.Information(
                    "弹幕样式变更：重测排轨宽度 style={StyleChange} variation={Weight:F1}/{Width:F1} static={StaticWeight}",
                    _lastMeasuredStyle != currentStyle,
                    currentVariation.Item1,
                    currentVariation.Item2,
                    currentVariation.Item3);
                SyncNativeEngineBatch(_nativeItems, _lastNativeProgressMs);
            }
        }

        // pakku 合并设置（是否合并/阈值/同类/角标）变化：重建整个批次.
        // 设置面板关闭 → ResetStyle → 这里才检查；拖动滑块不会每一格都全量合批.
        var mergeSettings = (ViewModel.DanmakuMergeSimilar, ViewModel.DanmakuSimilarThreshold, ViewModel.DanmakuSimilarSameType, ViewModel.DanmakuMergeBadge);
        if (_lastMergeSettings is { } previousMerge && previousMerge != mergeSettings)
        {
            ViewModel.Redraw("danmaku-settings");
        }

        _lastMergeSettings = mergeSettings;
    }

    private void ResetSpeed()
    {
        var finalSpeed = ViewModel.DanmakuSpeed * 5 * ViewModel.ExtraSpeed;
        _danmakuMaster?.SetRollingSpeed(finalSpeed);
        SyncNativeEngineConfig();
    }

    private async void Redraw()
    {
        if (!IsLoaded || ViewModel is null)
        {
            return;
        }

        // 诊断默认关闭：只有 perf-probe.txt 打开时才建立计时对象并发重建日志，
        // 平时不分配 DanmakuRebuildTimings、不格式化那条 Information 日志.
        var measureTiming = Services.PerfProbe.IsEnabled;
        var requestedAt = measureTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
        var reason = measureTiming ? ViewModel.LastRebuildReason : null;
        var sessionId = measureTiming ? ViewModel.DiagnosticsSessionId : null;
        var generation = _rebuildGeneration.Begin();

        if (_nativeCanvas is null && _danmakuMaster == null)
        {
            // 旧渲染器路径保留原来的 500ms 等待；原生路径没有这个依赖（原判断在原生路径下
            // 两个渲染器都 null → 每次重建白等 500ms，首帧延迟里占了大头）.
            await Task.Delay(500);
        }

        if (!_rebuildGeneration.IsCurrent(generation))
        {
            // 过期批次：等延迟期间又起了一次重建，别再占 UI 队列 / 做测量.
            return;
        }

        // 确保在 UI 线程空闲时执行弹幕绘制
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            if (!IsLoaded || ViewModel is null || !_rebuildGeneration.IsCurrent(generation))
            {
                return;
            }

            var timings = measureTiming ? new DanmakuRebuildTimings() : null;
            var startedAt = measureTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            var succeeded = false;

            // 注意：这里不 catch —— 渲染层抛异常的行为必须和改动前一致（仍然往上抛）.
            try
            {
                var synthetic = _nativeCanvas is null ? null : TryBuildSyntheticDanmaku();
                if (ViewModel.GetCachedDanmakus().Count > 0 || synthetic is not null)
                {
                    // build：缓存条目 → 渲染器弹幕对象. 仍然按原来的「每个渲染器各转一次」，
                    // 不合并成一份共享列表（渲染层可能改动自己那份，合并就是行为变更）.
                    // t117：原生 Win2D 路径只建**一份**列表 —— 它同时是 Rust 批次的图文来源与画布的文字来源.
                    var buildStartedAt = measureTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                    var masterList = _danmakuMaster is null
                        ? null
                        : BilibiliDanmakuParser.GetDanmakuList(ViewModel.GetCachedDanmakus(), true);
                    var nativeList = _nativeCanvas is null
                        ? null
                        : (synthetic ?? BilibiliDanmakuParser.GetDanmakuList(ViewModel.GetCachedDanmakus(), true));

                    // 旧渲染器不认侧表里的重复计数，角标仍旧拼进文本；原生画布保留原始文本.
                    BilibiliDanmakuParser.AppendDuplicateBadges(masterList);
                    // 画布条目/引擎批次在 SyncNativeEngineBatch 的同一把锁里一起换（见那里），这里只建列表.
                    if (timings is not null)
                    {
                        timings.BuildMilliseconds = DanmakuRebuildTimings.Elapsed(buildStartedAt);
                        timings.Events = masterList?.Count ?? nativeList?.Count ?? 0;
                    }

                    // write：把列表交给渲染层（Win2D 侧会在这一步建池）.
                    var writeStartedAt = measureTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                    if (_danmakuMaster is { } master && masterList is not null)
                    {
                        master.SetDanmakuList(masterList);
                    }

                    var indexSource = masterList ?? nativeList;
                    if (indexSource is not null)
                    {
                        SyncNativeEngineBatch(indexSource, Convert.ToUInt32(Math.Max(0, _lastProgress) * 1000));
                    }

                    if (timings is not null)
                    {
                        timings.WriteMilliseconds = DanmakuRebuildTimings.Elapsed(writeStartedAt);
                    }
                }

                // select：把渲染器时间对准当前进度.
                var selectStartedAt = measureTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                UpdateDanmakuTime(_lastProgress);

                // 空批次（缓存 0 条/弹幕全被过滤）时上面不会进 SyncNativeEngineBatch：在这里补一次启停同步，
                // 让 Reactor 画布在无弹幕可画时卸载停 Present，有批次时（SyncNativeEngineBatch 内）恢复.
                SyncCanvasRunning();
                if (timings is not null)
                {
                    timings.SelectMilliseconds = DanmakuRebuildTimings.Elapsed(selectStartedAt);
                }

                // style：套样式.
                var styleStartedAt = measureTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                ResetDanmakuStyle();
                if (timings is not null)
                {
                    timings.StyleMilliseconds = DanmakuRebuildTimings.Elapsed(styleStartedAt);
                }

                if (!ViewModel.IsPaused)
                {
                    var resumeStartedAt = measureTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                    _danmakuMaster?.Resume();
                    if (timings is not null)
                    {
                        timings.ResumeMilliseconds = DanmakuRebuildTimings.Elapsed(resumeStartedAt);
                    }
                }

                succeeded = true;
            }
            finally
            {
                if (timings is not null)
                {
                    CompleteRebuildTiming(sessionId, reason, generation, requestedAt, startedAt, succeeded, timings);
                }
            }
        });
    }

    /// <summary>
    /// 收尾一次重建计时并写日志. 日志本身包了 try/catch：诊断不许把播放带崩.
    /// </summary>
    private void CompleteRebuildTiming(
        string? sessionId,
        string? reason,
        long generation,
        long requestedAt,
        long startedAt,
        bool succeeded,
        DanmakuRebuildTimings timings)
    {
        try
        {
            timings.Failed = !succeeded;
            timings.Stale = !_rebuildGeneration.IsCurrent(generation);
            timings.QueueMilliseconds = (startedAt - requestedAt) * 1000d / System.Diagnostics.Stopwatch.Frequency;
            timings.TotalMilliseconds = DanmakuRebuildTimings.Elapsed(requestedAt);

            // 控成本：日志级别关着就一点格式化都不做.
            if (!Serilog.Log.IsEnabled(Serilog.Events.LogEventLevel.Information))
            {
                return;
            }

            Serilog.Log.Information(
                "DANMAKU | rebuild session={Session} reason={Reason} events={Events} queue-ms={QueueMs} build-ms={BuildMs} write-ms={WriteMs} style-ms={StyleMs} select-ms={SelectMs} resume-ms={ResumeMs} work-ms={WorkMs} total-ms={TotalMs} stale={Stale} failed={Failed} tick={Tick} utc={Utc}",
                sessionId ?? "-",
                reason ?? "unknown",
                timings.Events,
                timings.QueueMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
                timings.BuildMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
                timings.WriteMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
                timings.StyleMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
                timings.SelectMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
                timings.ResumeMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
                timings.SegmentSumMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
                timings.TotalMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
                timings.Stale,
                timings.Failed,
                startedAt,
                DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            // 诊断失败（日志后端在关闭等）不许影响播放.
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }

    private void UpdateDanmakuTime(double pos)
    {
        lock (_nativeGate)
        {
            UpdateDanmakuTimeLocked(pos);
        }
    }

    /// <summary>
    /// <see cref="UpdateDanmakuTime"/> 的锁内版本（调用方已持 <see cref="_nativeGate"/>）.
    /// 必须和「查可见窗口 → SetFrame」在同一把锁里：否则一个线程刚换掉 <c>_nativeVisibleBuffer</c>，
    /// 另一个线程拿旧计数去 SetFrame，轻则画错一帧，重则把 Rust 引擎/缓冲写坏.
    /// </summary>
    /// <param name="pos">播放位置（秒）.</param>
    private void UpdateDanmakuTimeLocked(double pos)
    {
        if (pos < 0 || double.IsNaN(pos))
        {
            return;
        }

        var posMs = Convert.ToUInt32(pos * 1000);
        UpdateNativeDanmakuWindow(posMs);
        UpdateLiveMergeCounts(posMs);
        if (_nativeCanvas is not null)
        {
            var smartMaskEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuSmartMaskEnabled, true);
            _nativeCanvas.SetSmartMaskEnabled(smartMaskEnabled);
            if (smartMaskEnabled && BiliCopilot.UI.Services.Danmaku.DanmakuWebMaskService.TryGetFrame(posMs, out var maskFrame))
            {
                _nativeCanvas.SetMaskFrame(maskFrame);
            }
            else
            {
                _nativeCanvas.SetMaskFrame(null);
            }
        }

        _nativeCanvas?.SetFrame(_nativeFrameBuffer, _lastNativeVisibleCount);

        // t117：原生画布在跑时，旧渲染器**不再 UpdateTime** —— 时间索引/轨道/碰撞只由 Rust 算一次.
        if (_nativeCanvas is null)
        {
            _danmakuMaster?.UpdateTime(posMs);
        }
    }

    private void SyncNativeEngineConfig()
    {
        if (ViewModel is null || (_frameProducer is not { IsActive: true } && _nativeEngine is not { IsNativeActive: true }))
        {
            return;
        }

        var engine = _nativeEngine;

        var width = RootGrid.ActualWidth > 1 ? (float)RootGrid.ActualWidth : 1920f;
        var height = RootGrid.ActualHeight > 1 ? (float)RootGrid.ActualHeight : 1080f;
        // 倍速只由播放时钟（DanmakuPlaybackClock）乘一次：时钟按 真实时间×ExtraSpeed 推进媒体时间，
        // Rust 的滚动速度只吃用户设的 DanmakuSpeed。原先把 ExtraSpeed 也乘进来 → 2× 时弹幕约 4× 速.
        var finalSpeed = (float)Math.Max(0.5, ViewModel.DanmakuSpeed * 5);
        var config = new DanmakuEngineConfig
        {
            ViewportWidth = width,
            ViewportHeight = height,
            RollingAreaRatio = (float)Math.Clamp(ViewModel.DanmakuArea, 0d, 1d),
            RollingSpeed = finalSpeed,
            FontSizeScale = (float)Math.Clamp(ViewModel.DanmakuFontSize, 0.5d, 3d),
            TextOpacity = (float)Math.Clamp(ViewModel.DanmakuOpacity, 0d, 1d),
            LaneHeight = 0f,
            RollingDurationMs = 8000,
            StaticDurationMs = 3000,
            // 旧引擎 SetRollingDensity(-1)：不限同屏条数，只受轨道容量（每轨道前一条尾进屏+间距 才放行）约束。
            // 之前的 120 条上限是新加的，高密度段会比旧引擎多丢一批弹幕。
            // 同屏密度上限：0 表示沿用旧行为（不限；只受轨道容量约束），>0 时由 Rust 过滤超出的条目.
        RollingDensity = ViewModel.DanmakuMaxVisibleDensity > 0 ? (int)ViewModel.DanmakuMaxVisibleDensity : -1,
            EnableRolling = ViewModel.IsRollingEnabled ? (byte)1 : (byte)0,
            EnableTop = ViewModel.IsTopEnabled ? (byte)1 : (byte)0,
            EnableBottom = ViewModel.IsBottomEnabled ? (byte)1 : (byte)0,
            EnableReverse = ViewModel.IsRollingEnabled ? (byte)1 : (byte)0,
            EnableAdvanced = 1,
            FilterColorful = 0,
            TopToBottom = ViewModel.DanmakuTopToBottom ? (byte)1 : (byte)0,
            TopToRolling = ViewModel.DanmakuTopToRolling ? (byte)1 : (byte)0,
        };

        lock (_nativeGate)
        {
            // 同一份配置会被 ResetDanmakuStyle / ResetSpeed / SyncNativeEngineBatch 连调好几次，
            // 每次 SetConfig 都会 apply_filters_and_durations（O(n)）+ RebuildTracks（O(n)）——
            // 1.2 万条就是白算三遍。配置没变就不再下发.
            if (_hasNativeConfig
                && SameConfig(_lastNativeConfig, config)
                && ((_frameProducer is not null && _configEngine is null)
                    || (_frameProducer is null && ReferenceEquals(_configEngine, engine))))
            {
                return;
            }

            if (_frameProducer is { IsActive: true } producer)
            {
                producer.EnqueueSetConfig(config, _lastNativeProgressMs);
                _configEngine = null;
            }
            else if (engine is not null)
            {
                engine.SetConfig(config);
                if (engine.ItemCount > 0)
                {
                    _ = engine.RebuildTracks(_lastNativeProgressMs);
                }

                _configEngine = engine;
            }

            _lastNativeConfig = config;
            _hasNativeConfig = true;
        }
    }

    private static bool SameConfig(DanmakuEngineConfig a, DanmakuEngineConfig b)
        => a.ViewportWidth == b.ViewportWidth
            && a.ViewportHeight == b.ViewportHeight
            && a.RollingAreaRatio == b.RollingAreaRatio
            && a.RollingSpeed == b.RollingSpeed
            && a.FontSizeScale == b.FontSizeScale
            && a.TextOpacity == b.TextOpacity
            && a.LaneHeight == b.LaneHeight
            && a.RollingDurationMs == b.RollingDurationMs
            && a.StaticDurationMs == b.StaticDurationMs
            && a.RollingDensity == b.RollingDensity
            && a.EnableRolling == b.EnableRolling
            && a.EnableTop == b.EnableTop
            && a.EnableBottom == b.EnableBottom
            && a.EnableReverse == b.EnableReverse
            && a.EnableAdvanced == b.EnableAdvanced
            && a.FilterColorful == b.FilterColorful
            && a.TopToBottom == b.TopToBottom
            && a.TopToRolling == b.TopToRolling;

    private void SyncNativeEngineBatch(IReadOnlyList<DanmakuItem> items, uint seekMs)
    {
        if ((_frameProducer is not { IsActive: true } && _nativeEngine is not { IsNativeActive: true }) || items.Count == 0)
        {
            // 空批次/清屏后不留下空转的 Reactor 画布（plain submit=0 的常见路径）.
            SyncCanvasRunning();
            return;
        }

        var engine = _nativeEngine;

        SyncNativeEngineConfig();

        var inputPool = ArrayPool<DanmakuNativeInput>.Shared;
        var inputs = inputPool.Rent(items.Count);
        var advIndices = new List<uint>();
        var advParams = new List<AdvancedDanmakuParams>();
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var color = ((uint)item.TextColor.R << 16) | ((uint)item.TextColor.G << 8) | item.TextColor.B;
                var durationMs = item.DurationMs > 0 ? (uint)Math.Min(item.DurationMs, uint.MaxValue) : 0u;
                byte flags = 0;
                if (item.HasOutline)
                {
                    flags |= NativeDanmakuEngine.InputFlagHasOutline;
                }

                if (item.AllowDensityControl)
                {
                    flags |= NativeDanmakuEngine.InputFlagAllowDensity;
                }

                inputs[i] = new DanmakuNativeInput
                {
                    Id = ulong.TryParse(item.Id, out var parsedId) ? parsedId : (ulong)i,
                    TextHash = NativeDanmakuEngine.ComputeTextHash(item.Text),
                    SourceIndex = (uint)i,
                    StartMs = item.StartMs,
                    DurationMs = durationMs,
                    Color = color,
                    FontSize = (float)item.BaseFontSize,
                    // 真实文字度量在合批/角标确定后统一填入（见下方 MeasureDanmakuBatch）.
                    MeasuredWidth = 0f,
                    MeasuredHeight = 0f,
                    Mode = (byte)item.Mode,
                    Flags = flags,
                };

                if (item.Mode == DanmakuMode.Advanced)
                {
                    advIndices.Add((uint)i);
                    advParams.Add(new AdvancedDanmakuParams
                    {
                        DurationMs = item.DurationMs,
                        TransDurationMs = item.TranslationDurationMs,
                        TransDelayMs = item.TranslationDelayMs,
                        AlphaDurationMs = item.AlphaDurationMs,
                        AlphaDelayMs = item.AlphaDelayMs,
                        StartX = item.StartX,
                        StartY = item.StartY,
                        EndX = item.EndX,
                        EndY = item.EndY,
                        StartAlpha = item.StartAlpha / 255f,
                        EndAlpha = item.EndAlpha / 255f,
                    });
                }
            }

            // pakku 风格近文本合并（设置里默认关）：交给 Rust 做 2-gram 余弦 + 时间窗合并，
            // 只把代表条目送进引擎（source_index 重排成紧凑下标）。带高级弹幕时不合并，避免参数下标错位.
            var loadItems = items;
            var loadCount = items.Count;
            DanmakuNativeInput[]? mergedInputs = null;
            uint[]? loadCounts = null;
            uint[]?[]? loadMergeTimestamps = null;

            // 重复合并（解析阶段已按内容去重）的原始条数随 item 挂在侧表上；
            // 交给原生画布后它既能按计数缩放字号/字重，也能在角标开关打开时画「×N」.
            uint[]? duplicateCounts = null;
            for (var i = 0; i < items.Count; i++)
            {
                var duplicateCount = BilibiliDanmakuParser.GetDuplicateCount(items[i]);
                if (duplicateCount > 1)
                {
                    duplicateCounts ??= new uint[items.Count];
                    if (duplicateCounts[i] == 0)
                    {
                        Array.Fill(duplicateCounts, 1u);
                    }

                    duplicateCounts[i] = duplicateCount;
                }
            }

            if (duplicateCounts is not null)
            {
                var mergedCount = 0;
                var maxCount = 1u;
                for (var i = 0; i < duplicateCounts.Length; i++)
                {
                    if (duplicateCounts[i] > 1)
                    {
                        mergedCount++;
                        maxCount = Math.Max(maxCount, duplicateCounts[i]);
                    }
                }

                Serilog.Log.Information(
                    "弹幕重复合并：{Batch} 条中 {Merged} 条带重复计数，最大 ×{Max}，角标={Badge}",
                    items.Count,
                    mergedCount,
                    maxCount,
                    ViewModel?.DanmakuMergeBadge == true);
            }

            if (ViewModel is { DanmakuMergeSimilar: true } && items.Count > 1 && advIndices.Count == 0)
            {
                var texts = new string[items.Count];
                for (var i = 0; i < items.Count; i++)
                {
                    texts[i] = items[i].Text ?? string.Empty;
                }

                // 重喂「已合并列表」（改样式 / 加实时弹幕）时，旧计数与旧时间戳按输入下标对齐保留，
                // 否则第二次合并看不到已被别的条目吸收的重复，角标会变成 1.
                var isReingest = ReferenceEquals(items, _nativeItems);
                var priorCounts = isReingest ? _nativeDuplicateCounts : null;
                var priorTimestamps = isReingest ? _nativeMergeTimestamps : null;
                var baseCounts = isReingest ? null : duplicateCounts;

                var mergeBuffer = ArrayPool<DanmakuBatchResult>.Shared.Rent(items.Count);
                var groupBuffer = ArrayPool<uint>.Shared.Rent(items.Count);
                try
                {
                    if (NativeDanmakuEngine.TryMergeSimilarAndSort(
                            inputs.AsSpan(0, items.Count),
                            texts,
                            20000u,
                            (float)Math.Clamp(ViewModel.DanmakuSimilarThreshold, 0.1d, 1d),
                            ViewModel.DanmakuSimilarSameType,
                            mergeBuffer,
                            groupBuffer,
                            out var kept,
                            out var hasGroups)
                        && kept > 0 && kept <= items.Count)
                    {
                        var compactItems = new List<DanmakuItem>(kept);
                        var compactInputs = new DanmakuNativeInput[kept];
                        var counts = new uint[kept];
                        List<uint>?[]? timeBuckets = hasGroups ? new List<uint>?[kept] : null;
                        for (var k = 0; k < kept; k++)
                        {
                            var src = (int)mergeBuffer[k].SourceIndex;
                            compactItems.Add(items[src]);
                            var entry = inputs[src];
                            entry.SourceIndex = (uint)k;
                            compactInputs[k] = entry;
                            var count = mergeBuffer[k].DuplicateCount;
                            if (priorCounts is not null && (uint)src < (uint)priorCounts.Length)
                            {
                                count = MultiplyCount(count, priorCounts[src]);
                            }
                            else if (baseCounts is not null && (uint)src < (uint)baseCounts.Length)
                            {
                                count = MultiplyCount(count, baseCounts[src]);
                            }

                            counts[k] = count;
                            if (timeBuckets is not null && count > 1)
                            {
                                timeBuckets[k] = new List<uint>((int)Math.Min(count, 256u));
                            }
                        }

                        if (timeBuckets is not null)
                        {
                            for (var i = 0; i < items.Count; i++)
                            {
                                var k = groupBuffer[i];
                                if (k >= (uint)kept || timeBuckets[k] is not { } bucket)
                                {
                                    continue;
                                }

                                if (priorTimestamps is not null
                                    && (uint)i < (uint)priorTimestamps.Length
                                    && priorTimestamps[i] is { Length: > 0 } prevTs)
                                {
                                    bucket.AddRange(prevTs);
                                }
                                else
                                {
                                    var repeat = 1u;
                                    if (priorCounts is not null && (uint)i < (uint)priorCounts.Length)
                                    {
                                        repeat = Math.Max(1u, priorCounts[i]);
                                    }
                                    else if (baseCounts is not null && (uint)i < (uint)baseCounts.Length)
                                    {
                                        repeat = Math.Max(1u, baseCounts[i]);
                                    }

                                    for (var r = 0u; r < repeat; r++)
                                    {
                                        bucket.Add(inputs[i].StartMs);
                                    }
                                }
                            }

                            loadMergeTimestamps = new uint[]?[kept];
                            for (var k = 0; k < kept; k++)
                            {
                                if (timeBuckets[k] is { Count: > 1 } bucket)
                                {
                                    bucket.Sort();
                                    loadMergeTimestamps[k] = [.. bucket];
                                    counts[k] = (uint)bucket.Count;
                                }
                            }
                        }

                        loadItems = compactItems;
                        loadCount = kept;
                        mergedInputs = compactInputs;
                        loadCounts = counts;
                    }
                }
                finally
                {
                    ArrayPool<DanmakuBatchResult>.Shared.Return(mergeBuffer);
                    ArrayPool<uint>.Shared.Return(groupBuffer);
                }
            }

            // 最终计数：近文本合并结果优先，否则用重复合并的原始计数；
            // 两者都要参与度量，否则 Rust 按未放大宽度排轨、画布按放大后字号画 → 叠轨.
            var finalCounts = loadCounts ?? duplicateCounts;
            if (mergedInputs is not null)
            {
                var (compactWidths, compactHeights) = MeasureDanmakuBatch(loadItems, BuildDrawTexts(loadItems, finalCounts), finalCounts);
                for (var k = 0; k < loadCount; k++)
                {
                    mergedInputs[k].MeasuredWidth = compactWidths[k];
                    mergedInputs[k].MeasuredHeight = compactHeights[k];
                }
            }
            else
            {
                var drawTexts = finalCounts is not null ? BuildDrawTexts(items, finalCounts) : null;
                var (measuredWidths, measuredHeights) = MeasureDanmakuBatch(items, drawTexts, finalCounts);
                for (var i = 0; i < items.Count; i++)
                {
                    inputs[i].MeasuredWidth = measuredWidths[i];
                    inputs[i].MeasuredHeight = measuredHeights[i];
                }
            }

            var loadInputSpan = mergedInputs is null ? inputs.AsSpan(0, loadCount) : mergedInputs.AsSpan();

            // 写引擎必须在 _nativeGate 里：游戏线程每帧在 OnDanmakuCanvasUpdate 里查可见窗口，
            // 和这里的 LoadBatch/RebuildTracks 并发就是未同步的 FFI 访问（Rust 侧无锁）.
            // 测量（MeasureDanmakuBatch）留在锁外.
            lock (_nativeGate)
            {
                // 在替换批次前抓拍当前仍在屏幕内的合并计数（按条目身份），避免重喂批次/改样式/加实时弹幕时掉回 1.
                var preservedOnScreen = SnapshotPreservedMergeCountsLocked();
                var seedPosMs = _lastNativeProgressMs > seekMs && (_lastNativeProgressMs - seekMs) <= 2000
                    ? _lastNativeProgressMs
                    : seekMs;

                // 画布条目和引擎批次在同一个锁里一起换：否则旧批次的 source_index 会先对上旧列表
                // （SetItems 早于 LoadBatch），中间那几帧会画成别人的字.
                _nativeItems = loadItems as List<DanmakuItem> ?? [.. loadItems];
                _nativeDuplicateCounts = finalCounts;
                _nativeMergeTimestamps = loadMergeTimestamps;
                _nativeCurrentMergeCounts = loadMergeTimestamps is not null ? new uint[loadCount] : null;
                PushNativeItemsToCanvas(seedPosMs, preservedOnScreen);

                if (_frameProducer is { IsActive: true } producer)
                {
                    var advIdxCopy = advIndices.Count > 0 ? advIndices.ToArray() : null;
                    var advParamCopy = advParams.Count > 0 ? advParams.ToArray() : null;
                    _lastNativeVisibleCount = 0;
                    _lastNativeProgressMs = seekMs;
                    _minAcceptedLayoutEpoch = producer.EnqueueLoadBatchAndWait(
                        loadInputSpan.ToArray(),
                        loadInputSpan.Length,
                        advIdxCopy,
                        advParamCopy,
                        seekMs);
                }
                else if (engine is not null)
                {
                    _ = engine.LoadBatch(loadInputSpan, mergeDuplicates: false);
                    if (advIndices.Count > 0)
                    {
                        _ = engine.SetAdvancedParams(
                            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(advIndices),
                            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(advParams));
                    }

                    _lastNativeProgressMs = seekMs;
                    _ = engine.RebuildTracks(seekMs);
                }
            }
        }
        finally
        {
            inputPool.Return(inputs);
        }

        // 新批次已进引擎：若画布此前因无弹幕被卸载，这里重新挂载恢复 Draw.
        SyncCanvasRunning();
    }

    private Dictionary<string, (uint LiveCount, float DisplayCount)>? SnapshotPreservedMergeCountsLocked()
    {
        if (_nativeCanvas is null || _nativeItems.Count == 0)
        {
            return null;
        }

        var visibleCounts = _nativeCanvas.SnapshotVisibleMergeCounts();
        if (visibleCounts.Count == 0)
        {
            return null;
        }

        var preserved = new Dictionary<string, (uint LiveCount, float DisplayCount)>(visibleCounts.Count, StringComparer.Ordinal);
        foreach (var (index, state) in visibleCounts)
        {
            if ((uint)index >= (uint)_nativeItems.Count)
            {
                continue;
            }

            var key = MakeMergeItemKey(_nativeItems[index]);
            if (preserved.TryGetValue(key, out var existing))
            {
                preserved[key] = (
                    Math.Max(existing.LiveCount, state.LiveCount),
                    Math.Max(existing.DisplayCount, state.DisplayCount));
            }
            else
            {
                preserved[key] = state;
            }
        }

        return preserved.Count > 0 ? preserved : null;
    }

    private static string MakeMergeItemKey(DanmakuItem item)
        => !string.IsNullOrEmpty(item.Id)
            ? $"id:{item.Id}"
            : $"t:{(byte)item.Mode}:{item.StartMs}:{item.Text}";

    /// <summary>
    /// 把当前批次的「可绘制内容」推给只画不算的 Win2D 画布（t117）.
    /// 下标 = Rust 批次的 <c>source_index</c>，与 <see cref="SyncNativeEngineBatch"/> 用的是同一份列表.
    /// </summary>
    private void PushNativeItemsToCanvas(
        uint seedPosMs,
        Dictionary<string, (uint LiveCount, float DisplayCount)>? preservedOnScreen = null)
    {
        if (_nativeCanvas is null)
        {
            return;
        }

        var items = _nativeItems;
        var counts = _nativeDuplicateCounts;
        var timestamps = _nativeMergeTimestamps;
        var currentCounts = _nativeCurrentMergeCounts;
        var showBadge = ViewModel?.DanmakuMergeBadge == true;
        var drawItems = new NativeDanmakuDrawItem[items.Count];
        NativeDanmakuCanvas.MergeCountSeed[]? seeds = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var totalCount = counts is not null && (uint)i < (uint)counts.Length
                ? Math.Max(1u, counts[i])
                : 1u;
            // 文本保持原始内容，合并角标由画布按 MergeTotalCount / liveCount 统一追加，
            // 避免「Text 已拼 ×N」和画布角标叠成两层.
            var rawText = item.Text ?? string.Empty;
            drawItems[i] = new NativeDanmakuDrawItem(
                rawText,
                item.TextColor,
                item.BaseFontSize,
                item.IsBold,
                item.HasOutline,
                item.HasBorder,
                item.KeepDefinedFontSize,
                totalCount,
                showBadge);

            if (totalCount <= 1u)
            {
                continue;
            }

            uint targetCount = totalCount;
            if (timestamps is not null && (uint)i < (uint)timestamps.Length && timestamps[i] is { Length: > 1 } ts)
            {
                targetCount = CountArrived(ts, seedPosMs);
                if (currentCounts is not null && (uint)i < (uint)currentCounts.Length)
                {
                    currentCounts[i] = targetCount;
                }
            }

            var liveCount = targetCount;
            float displayCount = targetCount;
            var protectOnScreen = false;
            var pendingLower = 0u;
            if (preservedOnScreen is not null
                && preservedOnScreen.TryGetValue(MakeMergeItemKey(item), out var prev))
            {
                var clampedPrevLive = Math.Min(prev.LiveCount, totalCount);
                if (clampedPrevLive > targetCount)
                {
                    liveCount = clampedPrevLive;
                    displayCount = Math.Clamp(prev.DisplayCount, targetCount, totalCount);
                    protectOnScreen = true;
                    pendingLower = targetCount;
                }
            }

            if (liveCount > 1u || protectOnScreen)
            {
                seeds ??= new NativeDanmakuCanvas.MergeCountSeed[items.Count];
                seeds[i] = new NativeDanmakuCanvas.MergeCountSeed(liveCount, displayCount, protectOnScreen, pendingLower);
            }
        }

        _nativeCanvas.SetItems(drawItems, seeds);
    }

    private void UpdateLiveMergeCounts(uint posMs)
    {
        var canvas = _nativeCanvas;
        var timestampsByItem = _nativeMergeTimestamps;
        var currentCounts = _nativeCurrentMergeCounts;
        if (canvas is null || timestampsByItem is null || currentCounts is null)
        {
            return;
        }

        var count = _lastNativeVisibleCount;
        var commands = _nativeFrameBuffer;
        for (var i = 0; i < count; i++)
        {
            var command = commands[i];
            if (command.Visible == 0)
            {
                continue;
            }

            var src = (int)command.SourceIndex;
            if ((uint)src >= (uint)timestampsByItem.Length)
            {
                continue;
            }

            var ts = timestampsByItem[src];
            if (ts is null || ts.Length <= 1)
            {
                continue;
            }

            var arrived = CountArrived(ts, posMs);
            if (currentCounts[src] != arrived)
            {
                currentCounts[src] = arrived;
                canvas.UpdateItemMergeCount(src, arrived);
            }
        }
    }

    private static uint CountArrived(uint[] sortedTimestamps, uint posMs)
    {
        var lo = 0;
        var hi = sortedTimestamps.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (sortedTimestamps[mid] <= posMs)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return (uint)Math.Clamp(lo, 1, sortedTimestamps.Length);
    }

    private static uint MultiplyCount(uint left, uint right)
        => (uint)Math.Min(uint.MaxValue, (ulong)Math.Max(1u, left) * Math.Max(1u, right));

    /// <summary>
    /// 一条弹幕最终画出来的文本：合并代表（重复计数 &gt; 1）且「合并角标（×N）」打开时补「 ×N」.
    /// 不改 <see cref="DanmakuItem.Text"/> —— 那份文本还会作为下一批的输入，改了角标会越叠越多.
    /// </summary>
    private string GetDrawText(DanmakuItem item, IReadOnlyList<uint>? counts, int index)
    {
        var text = item.Text ?? string.Empty;
        if (ViewModel?.DanmakuMergeBadge == true
            && counts is not null
            && (uint)index < (uint)counts.Count
            && counts[index] > 1)
        {
            return $"{text} \u00D7{counts[index]}";
        }

        return text;
    }

    private string[] BuildDrawTexts(IReadOnlyList<DanmakuItem> items, IReadOnlyList<uint>? counts)
    {
        var texts = new string[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            texts[i] = GetDrawText(items[i], counts, i);
        }

        return texts;
    }

    /// <summary>
    /// C# 侧批量测量文字宽高（t117）：一次量完整批，再随 <see cref="DanmakuNativeInput"/> 回传给 Rust，
    /// **不在 Rust 计算循环里逐条回调 C#**.
    /// <para>
    /// 量不到（无设备/文本为空）时返回 0，Rust 的 <c>effective_width</c> 会按字号估算 —— 与改动前一致.
    /// </para>
    /// </summary>
    /// <param name="items">批次条目.</param>
    /// <param name="textOverrides">与 <paramref name="items"/> 等长的绘制文本覆盖（如带「 ×N」角标）；null 用 <c>item.Text</c>.</param>
    /// <param name="mergeCounts">与 <paramref name="items"/> 等长的合并最大计数（用于预留轻微放大后的字号/字重空间）；null 按未合并处理.</param>
    /// <returns>与 <paramref name="items"/> 等长的宽高数组.</returns>
    private (float[] Widths, float[] Heights) MeasureDanmakuBatch(
        IReadOnlyList<DanmakuItem> items,
        IReadOnlyList<string>? textOverrides = null,
        IReadOnlyList<uint>? mergeCounts = null)
    {
        var count = items.Count;
        var widths = new float[count];
        var heights = new float[count];
        if (count == 0 || ViewModel is null)
        {
            return (widths, heights);
        }

        // 与画布 SetStyle / GetOrCreateSpriteLocked 完全同一份样式口径（限幅、默认字体族）.
        var style = DanmakuTextStyle.Normalize(
            ViewModel.DanmakuFontSize,
            ViewModel.DanmakuFontFamily,
            ViewModel.IsDanmakuBold,
            ViewModel.OutlineSize);
        var formats = new Dictionary<(float Size, ushort Weight), CanvasTextFormat>();
        var badgeFormats = new Dictionary<(float Size, ushort Weight), CanvasTextFormat>();
        try
        {
            var device = CanvasDevice.GetSharedDevice();
            for (var i = 0; i < count; i++)
            {
                var item = items[i];
                var text = textOverrides is not null && i < textOverrides.Count ? textOverrides[i] : item.Text;
                if (string.IsNullOrEmpty(text))
                {
                    continue;
                }

                // 实际字号 = 同 KeepDefinedFontSize 规则 + 不取整 + 下限 8（与栅格一致）；
                // 合并弹幕按最大计数预先留出轻微放大后的字号/字重空间，避免长大时叠轨.
                var mergeCount = mergeCounts is not null && (uint)i < (uint)mergeCounts.Count ? mergeCounts[i] : 1u;
                var fontSize = DanmakuTextMeasurer.ResolveFontSize(style, item.BaseFontSize, item.KeepDefinedFontSize)
                    * DanmakuTextMeasurer.ResolveMergeFontScale(mergeCount);
                var bold = DanmakuTextMeasurer.ResolveBold(style, item.IsBold);
                var staticWeight = ViewModel.DanmakuStaticWeight;
                var baseWeight = staticWeight > 0
                    ? (int)Math.Round(Math.Clamp((double)staticWeight, 1d, 999d))
                    : (bold ? 700 : 400);
                var desiredWeight = mergeCount > 1
                    ? DanmakuTextMeasurer.ResolveMergeWeight(baseWeight, mergeCount)
                    : baseWeight;
                var hasWeightAxis = BiliCopilot.UI.Toolkits.DirectWriteOpsz.HasWeightAxis(style.FontFamily);
                var fontWeight = mergeCount > 1
                    ? DanmakuTextMeasurer.ResolveAvailableFontWeight(
                        style.FontFamily,
                        new Windows.UI.Text.FontWeight { Weight = (ushort)Math.Clamp((int)Math.Round(desiredWeight), 1, 999) })
                    : new Windows.UI.Text.FontWeight { Weight = (ushort)baseWeight };
                var axisWeight = hasWeightAxis ? desiredWeight : 0f;
                var syntheticBold = mergeCount > 1
                    ? DanmakuTextMeasurer.ResolveSyntheticBold(style.FontFamily, baseWeight, desiredWeight)
                    : 0f;
                var outline = DanmakuTextMeasurer.ResolveOutline(style, item.HasOutline);
                var key = (fontSize, fontWeight.Weight);
                if (!formats.TryGetValue(key, out var format))
                {
                    format = DanmakuTextMeasurer.CreateTextFormat(
                        style,
                        fontSize,
                        fontWeight,
                        ViewModel.DanmakuVariationWeight,
                        ViewModel.DanmakuVariationWidth,
                        axisWeight);
                    formats[key] = format;
                }

                // 角标跟正文共用弹幕字体族/字号/字重/opsz；正文与角标各建一份布局再合并测量.
                var showBadge = ViewModel.DanmakuMergeBadge && mergeCount > 1;
                using var layout = new CanvasTextLayout(device, showBadge ? item.Text : text, format, 0f, 0f);
                layout.WordWrapping = CanvasWordWrapping.NoWrap;
                DanmakuTextMetrics metrics;
                if (showBadge)
                {
                    if (!badgeFormats.TryGetValue(key, out var badgeFormat))
                    {
                        badgeFormat = DanmakuTextMeasurer.CreateBadgeTextFormat(
                            style,
                            fontSize,
                            fontWeight,
                            ViewModel.DanmakuVariationWeight,
                            ViewModel.DanmakuVariationWidth,
                            axisWeight);
                        badgeFormats[key] = badgeFormat;
                    }

                    using var badgeLayout = new CanvasTextLayout(device, $" \u00D7{mergeCount}", badgeFormat, 0f, 0f);
                    badgeLayout.WordWrapping = CanvasWordWrapping.NoWrap;
                    metrics = DanmakuTextMeasurer.MeasureWithBadge(layout, badgeLayout, outline, out _, out _);
                }
                else
                {
                    metrics = DanmakuTextMeasurer.Measure(layout, outline);
                }

                widths[i] = metrics.Width + (syntheticBold * 2f);
                heights[i] = metrics.Height + (syntheticBold * 2f);
            }

            // 测量成功后才记录样式与可变轴/静态字重：测量抛异常（设备失效等）时不写，下一次仍会触发重测.
            _lastMeasuredStyle = style;
            _lastMeasuredVariation = (ViewModel.DanmakuVariationWeight, ViewModel.DanmakuVariationWidth, ViewModel.DanmakuStaticWeight);
        }
        catch (Exception)
        {
            // 度量失败不是致命：返回 0，Rust 回退到按字号估算宽度.
            Array.Clear(widths, 0, widths.Length);
            Array.Clear(heights, 0, heights.Length);
        }
        finally
        {
            foreach (var format in formats.Values)
            {
                format.Dispose();
            }

            foreach (var badgeFormat in badgeFormats.Values)
            {
                badgeFormat.Dispose();
            }
        }

        return (widths, heights);
    }

    private void UpdateNativeDanmakuWindow(uint posMs)
    {
        // 真跨线程 240FPS 流水线路径：渲染线程绝不碰 _nativeEngine / _nativeGate，
        // 只向独立生产线程投递合并时间戳，并无锁轮询三缓冲消费端.
        if (_frameProducer is { IsActive: true } producer && _nativeFrameReader is { } frameReader)
        {
            if (producer.ItemCount == 0)
            {
                _lastNativeVisibleCount = 0;
                return;
            }

            var crossStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _lastNativeProgressMs = posMs;
            producer.RequestFrame(posMs);

            var acq = frameReader.TryAcquire(out var frameMeta, _nativeVisibleBuffer);
            while (acq == NativeDanmakuEngine.QueryErrorCapacity && _nativeVisibleBuffer.Length < MaxNativeVisibleBuffer)
            {
                _nativeVisibleBuffer = new DanmakuRenderCommand[Math.Min(Math.Max((int)frameMeta.VisibleCount, _nativeVisibleBuffer.Length * 2), MaxNativeVisibleBuffer)];
                acq = frameReader.CopyCurrent(out frameMeta, _nativeVisibleBuffer);
            }

            if (acq == 1 && frameMeta.LayoutEpoch >= _minAcceptedLayoutEpoch)
            {
                _lastFrameMeta = frameMeta;
                (_nativeFrameBuffer, _nativeVisibleBuffer) = (_nativeVisibleBuffer, _nativeFrameBuffer);
                _lastNativeVisibleCount = (int)frameMeta.VisibleCount;
            }

            PollLayoutSnapshot();
            _nativeCanvas?.RecordUpdate(System.Diagnostics.Stopwatch.GetElapsedTime(crossStartedAt).TotalMilliseconds);
            return;
        }

        if (_nativeEngine is not { IsNativeActive: true } engine || engine.ItemCount == 0)
        {
            _lastNativeVisibleCount = 0;
            return;
        }

        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        if (posMs < _lastNativeProgressMs || posMs - _lastNativeProgressMs > 2000)
        {
            _ = engine.Seek(posMs);
        }

        _lastNativeProgressMs = posMs;
        var code = engine.QueryVisible(posMs, _nativeVisibleBuffer, out var visibleCount);
        while (code == NativeDanmakuEngine.QueryErrorCapacity && _nativeVisibleBuffer.Length < MaxNativeVisibleBuffer)
        {
            _nativeVisibleBuffer = new DanmakuRenderCommand[Math.Min(_nativeVisibleBuffer.Length * 2, MaxNativeVisibleBuffer)];
            code = engine.QueryVisible(posMs, _nativeVisibleBuffer, out visibleCount);
        }

        if (code == 0)
        {
            (_nativeFrameBuffer, _nativeVisibleBuffer) = (_nativeVisibleBuffer, _nativeFrameBuffer);
            _lastNativeVisibleCount = visibleCount;
        }

        PollLayoutSnapshot();
        _nativeCanvas?.RecordUpdate(System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
    }

    private void PollLayoutSnapshot()
    {
        if (_nativeLayoutReader is { } layoutReader && layoutReader.TryRead(out var layoutSnapshot))
        {
            _lastLayoutSnapshot = layoutSnapshot;
            if (_lastLoggedLayoutEpoch == 0 && layoutSnapshot.Epoch > 0)
            {
                _lastLoggedLayoutEpoch = layoutSnapshot.Epoch;
                Serilog.Log.Information(
                    "DANMAKU | layout-snapshot epoch={Epoch} seekMs={SeekMs} assigned={Assigned} maxDur={MaxDur} laneH={LaneH:F1} vp={W:F0}x{H:F0}",
                    layoutSnapshot.Epoch,
                    layoutSnapshot.SeekMs,
                    layoutSnapshot.AssignedCount,
                    layoutSnapshot.MaxDurationMs,
                    layoutSnapshot.ActiveLaneHeight,
                    layoutSnapshot.ViewportWidth,
                    layoutSnapshot.ViewportHeight);
            }
        }
    }

    /// <summary>
    /// 合成密度数据集入口（t124 基线用）：<c>BILICOPILOT_DANMAKU_SYNTH=100|300|500|1000</c> 时
    /// 造出对应条数的常驻弹幕，用来量「N 条同时可见」时 Rust 查询与 Win2D 绘制的帧耗时。
    /// 未设变量时返回 null，零行为差异。
    /// <para>
    /// 为什么不用滚动模式：Rust 滚动轨道有碰撞/间距约束（同轨道要等前一条尾巴进屏才放行），
    /// 把 StartMs 挤在 600ms 内会被裁到每帧只剩 ~9 条可见，量不到 100/300/500/1000 的密度。
    /// 这里改用**高级弹幕**（MODE_ADVANCED）：Rust 对它不做轨道分配/碰撞裁剪（rebuild_tracks 里
    /// 直接 track_index = 0 并计数），位置由 C# 给的 StartX/Y（归一化 0..1，Rust 在 &lt;=1 时乘视口宽高）决定 ——
    /// 于是按网格铺满一屏，N 条可以同时可见。
    /// </para>
    /// <para>
    /// 关键细节：StartMs 全为 0、Id 递增，保证 LoadBatch 按 (start_ms, id, source_index) 排序后
    /// store 下标 == 传入下标 —— 高级参数按 store 下标插入 map（set_advanced_params），顺序一变参数就配错条目。
    /// </para>
    /// </summary>
    /// <returns>合成批次；未设/无效时为 null.</returns>
    private static List<DanmakuItem>? TryBuildSyntheticDanmaku()
    {
        var raw = Environment.GetEnvironmentVariable(SyntheticDensityEnvName);
        if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var count) || count <= 0)
        {
            return null;
        }

        count = Math.Min(count, 4000);
        var colors = new[] { Colors.White, Colors.Yellow, Colors.Cyan, Colors.LightGreen, Colors.Salmon };
        var items = new List<DanmakuItem>(count);
        var cols = (int)Math.Ceiling(Math.Sqrt(count * 16d / 9d));
        var rows = (int)Math.Ceiling(count / (double)cols);
        for (var i = 0; i < count; i++)
        {
            var col = i % cols;
            var row = i / cols;
            var x = (float)((col + 0.5) / cols);
            var y = (float)((row + 0.5) / rows);
            items.Add(new DanmakuItem
            {
                Id = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                Text = "密度合成 " + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + new string('弹', 6 + (i % 12)),
                StartMs = 0,
                Mode = DanmakuMode.Advanced,
                TextColor = colors[i % colors.Length],
                BaseFontSize = 24,
                HasOutline = true,

                // 高级弹幕：位置=归一化网格坐标（Rust 在 <=1 时乘视口），静止不动（位移时长 0 → t_pos=1 → 落在 EndX/Y）.
                StartX = x,
                StartY = y,
                EndX = x,
                EndY = y,
                StartAlpha = 255,
                EndAlpha = 255,
                DurationMs = 3_600_000,
                TranslationDurationMs = 0,
                TranslationDelayMs = 0,
                AlphaDurationMs = 0,
                AlphaDelayMs = 0,
            });
        }

        return items;
    }
}
