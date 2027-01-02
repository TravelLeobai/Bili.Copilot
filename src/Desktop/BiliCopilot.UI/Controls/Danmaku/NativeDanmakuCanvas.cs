// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
using System.Buffers;
using System.Numerics;
using System.Runtime.Intrinsics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 一条弹幕的"可绘制内容"（文字 + 颜色 + 字号），按 <c>source_index</c> 与被查询的批次一一对应.
/// </summary>
/// <param name="Text">弹幕文字.</param>
/// <param name="Color">文字颜色（RGB 有效，A 由 Rust 指令的 alpha 决定）.</param>
/// <param name="FontSize">基础字号.</param>
/// <param name="IsBold">是否加粗（null = 跟随全局设置）.</param>
/// <param name="HasOutline">是否描边.</param>
/// <param name="HasBorder">是否画外框（调试/特殊弹幕）.</param>
/// <param name="KeepDefinedFontSize">是否保留弹幕自带的字号（不乘全局缩放）.</param>
/// <param name="MergeTotalCount">pakku 合并集群的总条数（1 = 未合并）.</param>
/// <param name="ShowMergeBadge">合并时是否在绘制文本末尾追加「 ×N」角标.</param>
internal readonly record struct NativeDanmakuDrawItem(
    string Text,
    Color Color,
    float FontSize,
    bool? IsBold,
    bool HasOutline,
    bool HasBorder,
    bool KeepDefinedFontSize,
    uint MergeTotalCount = 1,
    bool ShowMergeBadge = false);

/// <summary>
/// 「只绘制、不计算」的 Win2D 弹幕层（t117 / t118）.
/// <para>
/// 位置 / 轨道 / 碰撞 / 时间索引全部由 Rust <c>DanmakuEngine.query_visible</c> 给出
/// （<see cref="DanmakuRenderCommand"/>：x / y / alpha / width / height / mode），
/// 这里只做一件事：把每条指令的文字按指令坐标画出来。**不做任何排序、过滤、轨道分配或碰撞检测**，
/// 因此与旧渲染器不再存在"两套引擎同时算"的双重计算。
/// </para>
/// <para>
/// t118 起的绘制策略：文字**不再每帧**走 <c>DrawTextLayout</c>（原来每条 5 次：4 次描边 + 1 次正文），
/// 而是把「文本 + 字体 + 字号 + 加粗 + 描边 + 颜色 + DPI」渲成一次性的小纹理（<see cref="SpriteEntry"/>），
/// 每帧只把可见的纹理通过 <c>CanvasSpriteBatch.DrawFromSpriteSheet</c> 批量贴到画面上；外层 alpha 用
/// tint 的 A 通道乘上去（不重新栅格化）。纹理按 key 缓存并做 LRU 上限，DPI 变化或设备丢失时整体丢弃重建。
/// </para>
/// <para>
/// 线程：<see cref="CanvasAnimatedControl.Draw"/> 在 Win2D 的游戏线程触发，
/// 所以所有跨线程字段都在 <see cref="_gate"/> 下读写，绘制期间不碰任何 XAML 对象.
/// </para>
/// </summary>
internal sealed class NativeDanmakuCanvas : IDisposable
{
    /// <summary>
    /// 纹理缓存下限（超过就淘汰最久未用的一半）. 实际上限按本帧可见条数抬高（见 <see cref="GetOrCreateSpriteLocked"/>）.
    /// <para>
    /// 原来是 512 硬顶：1000 条同时可见（t124 合成密度档）时每帧都在「建 512 条 → 淘汰 256 条 → 再建」地抖，
    /// 而且被淘汰的纹理里混着**本帧刚放进 <c>_pending</c> 等着贴图的那批** —— Dispose 之后同一帧里
    /// <c>SpriteBatch.DrawFromSpriteSheet</c> 画已释放的 CanvasRenderTarget，异常从 Win2D 的 Draw 回调漏出去，
    /// 进程直接 0xc000027b（stowed exception）崩溃（2026-12-14 1000 条档 2/2）.
    /// </para>
    /// </summary>
    private const int MaxSprites = 2048;

    /// <summary>纹理缓存硬上限：到了就不再新建（宁可本帧少画一条，也不无限吃显存）.</summary>
    private const int HardMaxSprites = 8192;

    /// <summary>文字纹理图集单页边长（DIP）：CanvasRenderTarget 的构造尺寸是 DIP，像素 = DIP × dpi/96.</summary>
    private const float AtlasPageDip = 2048f;

    /// <summary>
    /// 最多几张图集页（按需开页；2048 DIP 页实测单页 ~173 条，6 页可装 ~1040 条）.
    /// t215：6 页只够 1000 密度，1500/2000 超容量后每帧触发 LRU 回收 + 重建（t212 实测 draw p50 53/67ms、fps 15–20）.
    /// 提到 12 页（~2080 条容量）让 1500/2000 也能整批常驻、不再每帧回收；每页按当前 DPI 约 36MB（150% 下 3072px 见方），
    /// 多 6 页 ≈ +216MB GPU（t212 实测 GPU 专用基线 1.68–1.88GB，8GB 卡可接受）.
    /// 仅在确实需要容量时才按需开页（AddAtlasPageLocked），1000 档不会多开.
    /// </summary>
    private const int MaxAtlasPages = 12;

    private readonly CanvasAnimatedControl? _canvas;

    private CanvasAnimatedControl? _reactorControl;

    /// <summary>Reactor.Advanced 宿主（走 <c>Win2DAnimatedCanvas</c> 时存在，旧路径为 null）.</summary>
    private readonly Microsoft.UI.Reactor.Hosting.ReactorHostControl? _reactorHost;

    /// <summary>画布所在显示器的 DPI 缩放（Reactor 路径没有 sender.Dpi 可读，构造时从 XamlRoot 取）.</summary>
    /// <summary>窗口 DPI 缩放（1.0 / 1.5 / 2.25 …）：只给 CanvasAnimatedControl.DpiScale 用.</summary>
    private readonly double _dpiScale;

    /// <summary>96-based DPI（= 96 × 缩放，如 216）：给 Win2D API（CanvasRenderTarget / 纹理测量）用.</summary>
    private readonly float _dpi;

    /// <summary>Reactor 画布的目标帧率（0 = 未设置）：面板 SyncDanmakuFrameRate 写进来.</summary>
    private double _reactorTargetFps;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SpriteEntry> _sprites = new(StringComparer.Ordinal);
    /// <summary>
    /// 本帧待贴图的 sprite；<c>Page</c> 是加入时的图集页对象引用。
    /// 拿引用而不是下标：页被回收（换新 RT）后，本帧已排队的贴图仍指向旧 RT，
    /// 旧 RT 延后到本帧 SpriteBatch 画完再 Dispose —— 回收不动本帧已排队的贴图（t193）.
    /// </summary>
    private readonly List<(CanvasRenderTarget Page, SpriteEntry Sprite, Rect Destination, float Alpha)> _pending = [];

    /// <summary>本帧被回收、但本帧已排队的贴图还引用着的旧图集页：等本帧画完再 Dispose（t193）.</summary>
    private readonly List<CanvasRenderTarget> _retiredPages = [];

    /// <summary>
    /// 空闲的图集页池（t208）：本帧画完的 retired 页不再 Dispose，进池等下次回收直接复用
    /// （省掉每次 2048 DIP / 3072px CanvasRenderTarget 的分配）.
    /// </summary>
    private readonly List<CanvasRenderTarget> _sparePages = [];

    /// <summary>
    /// 每个 sprite 的栅格化结果缓存（t208）：文本布局/样式（CanvasTextFormat + CanvasTextLayout +
    /// 描边 DrawTextLayout×4 + 正文）只做一次，缓存成小位图；超容量档页被回收后重建 sprite 只是
    /// DrawImage 贴图（blit），不再重新样式化/测量 —— t203 实测超容量档 style 占 1463ms 的根因.
    /// 键与 <see cref="_sprites"/> 相同（文本+字体+字号+加粗+描边+颜色+DPI）.
    /// </summary>
    private readonly Dictionary<string, RasterSprite> _rasterCache = new(StringComparer.Ordinal);

    /// <summary>栅格化缓存项：小位图 + 与旧 SpriteEntry 相同的度量.</summary>
    private sealed class RasterSprite
    {
        public required CanvasRenderTarget Target { get; init; }

        public required float InkX { get; init; }

        public required float InkY { get; init; }

        public required float Width { get; init; }

        public required float Height { get; init; }

        public required float Outline { get; init; }

        public long LastUsed { get; set; }
    }

    /// <summary>图集页最近一次被用到的递增序号（比 _frame 更细，能在同一帧里分出新旧；LRU 回收按它挑最久没用的页）.</summary>
    private readonly List<long> _atlasPageLastSeq = [];
    private long _atlasUseSeq;

    /// <summary>按 source_index 的精灵快路径：命中时免掉每帧的 key 字符串拼装 + 字典哈希.</summary>
    private SpriteEntry?[] _spriteByItem = [];

    /// <summary>按 source_index 记「本批放不进图集」的条目：本帧直接跳过，不再每帧重建 layout.</summary>
    private bool[] _skippedByItem = [];

    /// <summary>按 source_index 记录当前播放时刻的合并计数（1..MergeTotalCount）.</summary>
    private uint[] _liveMergeCounts = [];

    /// <summary>
    /// 按 source_index 暂存「在屏期间收到的更低合并计数」（0 = 无暂存）.
    /// 弹幕仍在屏幕内时禁止降低计数、字重与字号；等刷出屏幕后再应用该目标值.
    /// </summary>
    private uint[] _pendingMergeCounts = [];

    /// <summary>按 source_index 的连续显示计数：重复数增加时从旧值平滑过渡到新值，供 wght/opsz/字号逐帧插值.</summary>
    private float[] _mergeDisplayCounts = [];
    private float[] _mergeAnimFrom = [];
    private float[] _mergeAnimTo = [];
    private long[] _mergeAnimStart = [];

    /// <summary>按 source_index 记录 <see cref="_spriteByItem"/> 对应的合并计数（用于判断何时换精灵）.</summary>
    private uint[] _spriteMergeCounts = [];

    /// <summary>按 source_index 记录精灵栅格时用的连续显示计数.</summary>
    private float[] _spriteMergeDisplayCounts = [];

    /// <summary>重复弹幕计数增加时，字号/字重/opsz 从旧计数过渡到新计数的时长（毫秒）.</summary>
    private const double MergeCountAnimationMs = 420d;

    /// <summary>按 source_index 锁定首次上屏时的垂直中心 Y（无论滚动或固定，上屏后不再上下跳动）.</summary>
    private float[] _lockedCenterY = [];
    private bool[] _visibleNow = [];
    private readonly List<int> _lockedIndices = [];
    private readonly NativeDanmakuPerfMeter _meter = new();

    private NativeDanmakuDrawItem[] _items = [];

    /// <summary>读者（DrawCore）正在用的指令缓冲.</summary>
    private DanmakuRenderCommand[] _commands = new DanmakuRenderCommand[512];

    /// <summary>写者（SetFrame）专用的填充缓冲：与读者正在用的缓冲分开，写者拷完只换指针.</summary>
    private DanmakuRenderCommand[] _commandsBack = new DanmakuRenderCommand[512];

    /// <summary>三缓冲的中介缓冲.</summary>
    private DanmakuRenderCommand[] _commandsSpare = new DanmakuRenderCommand[512];

    /// <summary>指针交换只在这一把极短的锁里做（不做整块拷贝）.</summary>
    private readonly System.Threading.Lock _frameSwapLock = new();

    /// <summary>
    /// 读者（DrawCore）当前正在读的指令缓冲（t191）：轮换时不能把它当「下一块 back」回收。
    /// 不加这个标记，轮换两次后 back 会落回读者手里那块（A→B→C→back=A），下一次写者的
    /// <c>Array.Copy</c> 就与读者循环并发 = 撕裂读（有 SourceIndex 越界检查，不 UAF，但会错画）.
    /// </summary>
    private DanmakuRenderCommand[]? _readerCommands;

    private int _commandCount;
    private bool _disposed;

    private float _fontScale = 1f;
    private string _fontFamily = DanmakuTextStyle.DefaultFontFamily;
    private bool _isBold;
    private float _outlineSize = 1.5f;
    private double _variationWeight;
    private double _variationWidth;
    private int _staticWeight;
    private Color _borderColor = Colors.Gray;
    private bool _paused;

    private float _spriteDpi;

    /// <summary>图集页（文字纹理按页装箱）；DPI 变化或清缓存时释放重建.</summary>
    private readonly List<CanvasRenderTarget> _atlases = [];

    /// <summary>当前正在填的图集页下标.</summary>
    private int _atlasPageIndex;

    /// <summary>每页最后一次被用的帧号（LRU 回收挑最久没用的页；本帧用过的页不回收——t124 防崩不变量）.</summary>
    private readonly List<long> _atlasPageLastUsed = [];

    /// <summary>图集页回收复用次数（诊断）.</summary>
    private long _atlasPageRecycles;

    /// <summary>因图集放不下而跳过的弹幕条数（累计）.</summary>
    private long _atlasOverflowCount;

    /// <summary>上一次打 overflow 日志的 Environment.TickCount64.</summary>
    private long _lastAtlasOverflowLogTick;

    /// <summary>图集页的 像素/DIP 换算系数（= dpi / 96）.</summary>
    private float _atlasScale = 1f;

    /// <summary>图集页宽（DIP）.</summary>
    private float _atlasPageWidth;

    /// <summary>图集页高（DIP）.</summary>
    private float _atlasPageHeight;

    /// <summary>货架装箱：当前行已用宽度（DIP）.</summary>
    private float _atlasPenX;

    /// <summary>货架装箱：当前行起点 Y（DIP）.</summary>
    private float _atlasPenY;

    /// <summary>货架装箱：当前行高（DIP）.</summary>
    private float _atlasRowHeight;
    private long _frame;

    /// <summary>上一次记绘制异常的时间（<see cref="Environment.TickCount64"/>），用于日志节流.</summary>
    private long _lastDrawErrorTick;

    /// <summary>是否已打过一行「绘制会话用什么单位」的诊断（首帧一次）.</summary>
    private bool _loggedDrawSession;

    /// <summary>是否已打过一行「字形样式/字号解析结果」的诊断（第一条 sprite 一次）.</summary>
    private bool _loggedSpriteStyle;

    private bool _loggedMergeSprite;

    // 智能防挡弹幕（.webmask）状态.
    private bool _smartMaskEnabled = true;
    private Services.Danmaku.MaskFrame? _maskFrame;
    private Services.Danmaku.MaskFrame? _cachedMaskFrameRef;
    private float _cachedMaskWidth;
    private float _cachedMaskHeight;
    private CanvasGeometry? _cachedInvertedMask;

    // 弹幕表情图片缓存（URL → 已解码 Win2D 位图）；下载完成后仅递增版本以刷新含表情的精灵.
    private readonly Dictionary<string, CanvasBitmap?> _emoteBitmaps = new(StringComparer.Ordinal);
    private int _emoteCacheVersion;
    private int _pendingEmoteRefresh;

    /// <summary>
    /// 一条弹幕文字对应的纹理缓存项.
    /// </summary>
    private sealed class SpriteEntry
    {
        /// <summary>纹理整张的源矩形（像素）.</summary>
        public required Rect Source { get; init; }

        /// <summary>纹理所在图集页下标.</summary>
        public required int Page { get; init; }

        /// <summary>墨迹相对文字布局原点的偏移 X（DIP）：贴图落点要减掉它才能和 DrawTextLayout 对齐.</summary>
        public required float InkX { get; init; }

        /// <summary>墨迹相对文字布局原点的偏移 Y（DIP）.</summary>
        public required float InkY { get; init; }

        /// <summary>栅格化时四周留的描边宽度（DIP）.</summary>
        public required float Outline { get; init; }

        /// <summary>纹理宽度（DIP）.</summary>
        public required float Width { get; init; }

        /// <summary>纹理高度（DIP）.</summary>
        public required float Height { get; init; }

        /// <summary>最近一次被用到的帧号（LRU）.</summary>
        public long LastUsed { get; set; }
    }

    /// <summary>
    /// 构造并在 <paramref name="rootGrid"/> 上挂一张只读绘制的 Win2D 画布（与旧渲染器同样清空子元素后加一个 CanvasAnimatedControl）.
    /// </summary>
    /// <param name="rootGrid">宿主网格.</param>
    public NativeDanmakuCanvas(Grid rootGrid)
        : this(rootGrid, useReactorCanvas: false)
    {
    }

    /// <summary>
    /// 构造并在 <paramref name="rootGrid"/> 上挂一张只读绘制的 Win2D 画布.
    /// <para>
    /// <paramref name="useReactorCanvas"/> = true 时改用 Reactor.Advanced 的 <c>Win2DAnimatedCanvas</c>
    /// （经 <c>ReactorHostControl</c> 挂到同一个 Grid）；false 时保留原来的 <c>new CanvasAnimatedControl</c> 路径作回退.
    /// 弹幕绘制逻辑（图集 / SpriteBatch / 防崩守卫）两路共用 <see cref="DrawWith"/>，不改.
    /// </para>
    /// </summary>
    /// <param name="rootGrid">宿主网格.</param>
    /// <param name="useReactorCanvas">是否走 Reactor.Advanced 画布.</param>
    public NativeDanmakuCanvas(Grid rootGrid, bool useReactorCanvas)
    {
        ArgumentNullException.ThrowIfNull(rootGrid);
        _dpiScale = rootGrid.XamlRoot?.RasterizationScale ?? 1.0;
        _dpi = (float)(96d * _dpiScale);
        Services.Danmaku.DanmakuEmoteCatalog.ImageReady += OnEmoteImageReady;
        rootGrid.Children.Clear();
        if (useReactorCanvas)
        {
            _reactorHost = new Microsoft.UI.Reactor.Hosting.ReactorHostControl();
            rootGrid.Children.Add(_reactorHost);
            _reactorHost.Mount(new DanmakuCanvasBody(this));
            return;
        }

        _canvas = new CanvasAnimatedControl
        {
            UseSharedDevice = true,
            DpiScale = (float)_dpiScale,
            ClearColor = Colors.Transparent,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
        };
        _canvas.Draw += OnDraw;
        rootGrid.Children.Add(_canvas);
    }

    /// <summary>底层的画布控件（面板用来同步刷新率步长）；走 Reactor 画布时为 null.</summary>
    public CanvasAnimatedControl? Canvas => _canvas;

    /// <summary>
    /// 实际在跑的 CanvasAnimatedControl：旧路径 = 自己 new 的那个；Reactor 路径 = Win2DAnimatedCanvas 建的那个
    /// （经 <see cref="AttachReactorControl"/> 拿到）. 面板的帧步长同步（TargetElapsedTime）两路共用它.
    /// </summary>
    public CanvasAnimatedControl? ActiveCanvas => _canvas ?? _reactorControl;

    /// <summary>Reactor 画布的控制实例挂上来时触发（面板借它补一次刷新率同步）.</summary>
    public Action<CanvasAnimatedControl>? ReactorControlAttached { get; set; }

    /// <summary>
    /// Reactor.Advanced 的 <c>Win2DAnimatedCanvas</c> 通过 <c>.Set(Action&lt;CanvasAnimatedControl&gt;)</c> 修饰符回调这里，
    /// 把底层控制交给面板做帧步长同步（等价旧路径直接持有 CanvasAnimatedControl）.
    /// </summary>
    internal void AttachReactorControl(CanvasAnimatedControl control)
    {
        _reactorControl = control;
        ReactorControlAttached?.Invoke(control);
    }

    /// <summary>Reactor 画布的 Update 回调（面板用它接 <c>OnDanmakuCanvasUpdate</c>，等价旧路径的 <c>Canvas.Update +=</c>）.</summary>
    public Action<CanvasAnimatedUpdateEventArgs>? ReactorUpdateHandler { get; set; }

    /// <summary>批次内容：按 <c>source_index</c> 排好的可绘制条目（换批次/换集时调）.</summary>
    /// <summary>
    /// 合并计数的初始种子（在 <see cref="SetItems(IReadOnlyList{NativeDanmakuDrawItem})"/> 的同一把锁内写入，避免切批次时闪回 1）.
    /// </summary>
    internal readonly record struct MergeCountSeed(
        uint LiveCount,
        float DisplayCount,
        bool ProtectOnScreen,
        uint PendingLowerCount);

    /// <summary>抓取当前仍在屏幕内的条目合并计数快照（用于在重新合批时保持在屏弹幕不掉回 1）.</summary>
    internal Dictionary<int, (uint LiveCount, float DisplayCount)> SnapshotVisibleMergeCounts()
    {
        lock (_gate)
        {
            var result = new Dictionary<int, (uint LiveCount, float DisplayCount)>();
            if (_disposed)
            {
                return result;
            }

            var now = Stopwatch.GetTimestamp();
            var count = Math.Min(_visibleNow.Length, _liveMergeCounts.Length);
            for (var i = 0; i < count; i++)
            {
                if (!_visibleNow[i])
                {
                    continue;
                }

                var live = Math.Max(1u, _liveMergeCounts[i]);
                if (live <= 1u)
                {
                    continue;
                }

                var display = (uint)i < (uint)_mergeDisplayCounts.Length
                    ? Math.Max(1f, GetMergeDisplayCountLocked(i, now))
                    : live;
                result[i] = (live, display);
            }

            return result;
        }
    }

    /// <summary>替换当前批次的绘制条目（不携带合并计数种子）.</summary>
    /// <param name="items">绘制条目（长度 = Rust 批次条目数）.</param>
    public void SetItems(IReadOnlyList<NativeDanmakuDrawItem> items)
        => SetItems(items, initialMergeSeeds: null);

    /// <summary>
    /// 原子替换绘制条目并可选写入初始合并计数种子（与 <c>SetItems</c> 同锁，防止切批次时在屏弹幕闪回 1）.
    /// </summary>
    internal void SetItems(IReadOnlyList<NativeDanmakuDrawItem> items, MergeCountSeed[]? initialMergeSeeds)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _items = items is NativeDanmakuDrawItem[] array ? array : [.. items];
            _spriteByItem = new SpriteEntry?[_items.Length];
            _skippedByItem = new bool[_items.Length];
            _liveMergeCounts = new uint[_items.Length];
            _pendingMergeCounts = new uint[_items.Length];
            _mergeDisplayCounts = new float[_items.Length];
            _mergeAnimFrom = new float[_items.Length];
            _mergeAnimTo = new float[_items.Length];
            _mergeAnimStart = new long[_items.Length];
            _spriteMergeCounts = new uint[_items.Length];
            _spriteMergeDisplayCounts = new float[_items.Length];
            _lockedCenterY = new float[_items.Length];
            _visibleNow = new bool[_items.Length];
            Array.Fill(_liveMergeCounts, 1u);
            Array.Fill(_mergeDisplayCounts, 1f);
            Array.Fill(_mergeAnimFrom, 1f);
            Array.Fill(_mergeAnimTo, 1f);
            Array.Fill(_lockedCenterY, float.NaN);
            _lockedIndices.Clear();

            if (initialMergeSeeds is not null)
            {
                var seedCount = Math.Min(initialMergeSeeds.Length, _items.Length);
                for (var i = 0; i < seedCount; i++)
                {
                    var seed = initialMergeSeeds[i];
                    var live = Math.Max(1u, seed.LiveCount);
                    var display = seed.DisplayCount > 0f ? Math.Max(1f, seed.DisplayCount) : live;
                    _liveMergeCounts[i] = live;
                    _mergeDisplayCounts[i] = display;
                    _mergeAnimFrom[i] = display;
                    _mergeAnimTo[i] = display;
                    _mergeAnimStart[i] = 0;
                    if (seed.ProtectOnScreen)
                    {
                        _visibleNow[i] = true;
                        _lockedIndices.Add(i);
                        if (seed.PendingLowerCount > 0 && seed.PendingLowerCount < live)
                        {
                            _pendingMergeCounts[i] = Math.Max(1u, seed.PendingLowerCount);
                        }
                    }
                }
            }
        }
    }

    /// <summary>更新某条合并弹幕在当前播放时刻已出现的数量（1..MergeTotalCount）.</summary>
    public void UpdateItemMergeCount(int itemIndex, uint count)
    {
        lock (_gate)
        {
            if (_disposed || (uint)itemIndex >= (uint)_liveMergeCounts.Length)
            {
                return;
            }

            var target = Math.Max(1u, count);
            var previous = _liveMergeCounts[itemIndex];
            if (previous == target)
            {
                if ((uint)itemIndex < (uint)_pendingMergeCounts.Length)
                {
                    _pendingMergeCounts[itemIndex] = 0;
                }

                return;
            }

            if (target < previous)
            {
                // 弹幕还在屏幕上时不允许骤降计数、字重与字号；暂存到刷出屏幕后再应用.
                if ((uint)itemIndex < (uint)_visibleNow.Length && _visibleNow[itemIndex])
                {
                    if ((uint)itemIndex < (uint)_pendingMergeCounts.Length)
                    {
                        _pendingMergeCounts[itemIndex] = target;
                    }

                    return;
                }

                if ((uint)itemIndex < (uint)_pendingMergeCounts.Length)
                {
                    _pendingMergeCounts[itemIndex] = 0;
                }

                ApplyImmediateMergeCountLocked(itemIndex, target);
                return;
            }

            if ((uint)itemIndex < (uint)_pendingMergeCounts.Length)
            {
                _pendingMergeCounts[itemIndex] = 0;
            }

            _liveMergeCounts[itemIndex] = target;
            if ((uint)itemIndex < (uint)_skippedByItem.Length)
            {
                _skippedByItem[itemIndex] = false;
            }

            var now = Stopwatch.GetTimestamp();
            if ((uint)itemIndex >= (uint)_mergeAnimStart.Length)
            {
                return;
            }

            // 新重复弹幕到达：从当前显示值（可能正处在上一段动画中）平滑过渡到新计数.
            var current = GetMergeDisplayCountLocked(itemIndex, now);
            StartMergeAnimationLocked(itemIndex, current, target, now);
        }
    }

    private void ApplyImmediateMergeCountLocked(int itemIndex, uint count)
    {
        var target = Math.Max(1u, count);
        _liveMergeCounts[itemIndex] = target;
        if ((uint)itemIndex < (uint)_skippedByItem.Length)
        {
            _skippedByItem[itemIndex] = false;
        }

        if ((uint)itemIndex < (uint)_mergeDisplayCounts.Length)
        {
            _mergeDisplayCounts[itemIndex] = target;
        }

        if ((uint)itemIndex < (uint)_mergeAnimFrom.Length)
        {
            _mergeAnimFrom[itemIndex] = target;
        }

        if ((uint)itemIndex < (uint)_mergeAnimTo.Length)
        {
            _mergeAnimTo[itemIndex] = target;
        }

        if ((uint)itemIndex < (uint)_mergeAnimStart.Length)
        {
            _mergeAnimStart[itemIndex] = 0;
        }
    }

    private void StartMergeAnimationLocked(int itemIndex, float from, float to, long now)
    {
        _mergeDisplayCounts[itemIndex] = from;
        _mergeAnimFrom[itemIndex] = from;
        _mergeAnimTo[itemIndex] = to;
        _mergeAnimStart[itemIndex] = now;
    }

    /// <summary>
    /// 取某条弹幕当前用于计算字号/wght/opsz 的连续重复计数；没有新重复时不产生任何动画.
    /// </summary>
    private float GetMergeDisplayCountLocked(int itemIndex, long now)
    {
        if ((uint)itemIndex >= (uint)_mergeDisplayCounts.Length)
        {
            return 1f;
        }

        var start = _mergeAnimStart.Length > itemIndex ? _mergeAnimStart[itemIndex] : 0;
        if (start <= 0)
        {
            var settled = _mergeDisplayCounts[itemIndex];
            return settled > 0f ? settled : _liveMergeCounts[itemIndex];
        }

        var elapsedMs = (now - start) * 1000d / Stopwatch.Frequency;
        var progress = Math.Clamp(elapsedMs / MergeCountAnimationMs, 0d, 1d);
        var eased = progress * progress * (3d - 2d * progress);
        var value = _mergeAnimFrom[itemIndex]
            + ((_mergeAnimTo[itemIndex] - _mergeAnimFrom[itemIndex]) * (float)eased);
        _mergeDisplayCounts[itemIndex] = value;
        if (progress >= 1d)
        {
            _mergeDisplayCounts[itemIndex] = _mergeAnimTo[itemIndex];
            _mergeAnimStart[itemIndex] = 0;
            return _mergeDisplayCounts[itemIndex];
        }

        return value;
    }

    /// <summary>一帧要画的指令（Rust <c>query_visible</c> 的输出），按可见窗口覆盖写入.</summary>
    /// <param name="commands">指令缓冲.</param>
    /// <param name="count">有效条数.</param>
    public void SetFrame(DanmakuRenderCommand[] commands, int count)
    {
        if (_disposed)
        {
            return;
        }

        // 写者只往自己的 back 缓冲拷（拷不占读者的锁），拷完再用一次极短的指针轮换交给读者：
        // 原来是 lock(_gate) + Array.Copy，每帧在锁里整块拷 1000 条×~24B；现在锁内只剩 4 次引用赋值.
        if (_commandsBack.Length < count)
        {
            _commandsBack = new DanmakuRenderCommand[Math.Max(count, _commandsBack.Length * 2)];
        }

        Array.Copy(commands, _commandsBack, count);

        lock (_frameSwapLock)
        {
            if (_disposed)
            {
                return;
            }

            var oldFront = _commands;
            _commands = _commandsBack;
            if (ReferenceEquals(_commandsSpare, _readerCommands))
            {
                // 读者还在读 spare（上一轮刚换下来的 front）：不能让它当 back，改让刚空出来的 oldFront 当 back.
                _commandsBack = oldFront;
            }
            else
            {
                _commandsBack = _commandsSpare;
                _commandsSpare = oldFront;
            }

            _commandCount = count;
        }
    }

    /// <summary>开关智能防挡弹幕（.webmask 人物轮廓遮罩）.</summary>
    public void SetSmartMaskEnabled(bool enabled)
    {
        lock (_gate)
        {
            _smartMaskEnabled = enabled;
            if (!enabled)
            {
                _cachedInvertedMask?.Dispose();
                _cachedInvertedMask = null;
                _cachedMaskFrameRef = null;
            }
        }
    }

    /// <summary>更新当前播放时刻的防挡蒙版帧（null 表示当前无遮罩）.</summary>
    public void SetMaskFrame(Services.Danmaku.MaskFrame? frame)
    {
        lock (_gate)
        {
            _maskFrame = frame;
        }
    }

    private void OnEmoteImageReady(object? sender, string url)
        => Interlocked.Exchange(ref _pendingEmoteRefresh, 1);

    private void FlushEmoteRefreshLocked()
    {
        if (Interlocked.Exchange(ref _pendingEmoteRefresh, 0) == 1)
        {
            _emoteCacheVersion++;
            Array.Clear(_spriteByItem);
            Array.Clear(_skippedByItem);
        }
    }

    private CanvasGeometry? GetOrBuildInvertedMaskLocked(ICanvasResourceCreator creator, float width, float height)
    {
        if (!_smartMaskEnabled || _maskFrame is not { Paths.Length: > 0 } frame || width <= 1f || height <= 1f)
        {
            return null;
        }

        if (_cachedInvertedMask is not null
            && ReferenceEquals(_cachedMaskFrameRef, frame)
            && Math.Abs(_cachedMaskWidth - width) < 0.5f
            && Math.Abs(_cachedMaskHeight - height) < 0.5f)
        {
            return _cachedInvertedMask;
        }

        _cachedInvertedMask?.Dispose();
        _cachedInvertedMask = null;
        _cachedMaskFrameRef = frame;
        _cachedMaskWidth = width;
        _cachedMaskHeight = height;

        try
        {
            var sx = width / Math.Max(1f, frame.ViewBoxWidth);
            var sy = height / Math.Max(1f, frame.ViewBoxHeight);
            using var builder = new CanvasPathBuilder(creator);
            builder.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);

            for (var p = 0; p < frame.Paths.Length; p++)
            {
                var cmds = frame.Paths[p];
                var figureOpen = false;
                for (var i = 0; i < cmds.Length; i++)
                {
                    var cmd = cmds[i];
                    switch (cmd.Op)
                    {
                        case Services.Danmaku.MaskPathOp.MoveTo:
                            if (figureOpen)
                            {
                                builder.EndFigure(CanvasFigureLoop.Closed);
                            }

                            builder.BeginFigure(cmd.P0.X * sx, cmd.P0.Y * sy, CanvasFigureFill.Default);
                            figureOpen = true;
                            break;
                        case Services.Danmaku.MaskPathOp.LineTo:
                            if (figureOpen)
                            {
                                builder.AddLine(cmd.P0.X * sx, cmd.P0.Y * sy);
                            }

                            break;
                        case Services.Danmaku.MaskPathOp.CubicTo:
                            if (figureOpen)
                            {
                                builder.AddCubicBezier(
                                    new Vector2(cmd.P0.X * sx, cmd.P0.Y * sy),
                                    new Vector2(cmd.P1.X * sx, cmd.P1.Y * sy),
                                    new Vector2(cmd.P2.X * sx, cmd.P2.Y * sy));
                            }

                            break;
                        case Services.Danmaku.MaskPathOp.QuadraticTo:
                            if (figureOpen)
                            {
                                builder.AddQuadraticBezier(
                                    new Vector2(cmd.P0.X * sx, cmd.P0.Y * sy),
                                    new Vector2(cmd.P1.X * sx, cmd.P1.Y * sy));
                            }

                            break;
                        case Services.Danmaku.MaskPathOp.Close:
                            if (figureOpen)
                            {
                                builder.EndFigure(CanvasFigureLoop.Closed);
                                figureOpen = false;
                            }

                            break;
                    }
                }

                if (figureOpen)
                {
                    builder.EndFigure(CanvasFigureLoop.Closed);
                }
            }

            using var personGeometry = CanvasGeometry.CreatePath(builder);
            using var fullRect = CanvasGeometry.CreateRectangle(creator, 0f, 0f, width, height);
            _cachedInvertedMask = fullRect.CombineWith(personGeometry, Matrix3x2.Identity, CanvasGeometryCombine.Exclude);
            return _cachedInvertedMask;
        }
        catch
        {
            _cachedInvertedMask?.Dispose();
            _cachedInvertedMask = null;
            return null;
        }
    }

    /// <summary>清空画面与批次（换集/清屏）.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            ReleaseSpritesLocked();
            _items = [];
            _liveMergeCounts = [];
            _pendingMergeCounts = [];
            _mergeDisplayCounts = [];
            _mergeAnimFrom = [];
            _mergeAnimTo = [];
            _mergeAnimStart = [];
            _spriteMergeCounts = [];
            _spriteMergeDisplayCounts = [];
            _lockedCenterY = [];
            _visibleNow = [];
            _lockedIndices.Clear();
            lock (_frameSwapLock)
            {
                _commandCount = 0;
            }
        }
    }

    /// <summary>当前是否处于暂停态（旧路径 = CanvasAnimatedControl.Paused；Reactor 路径 = 画布已卸载）.</summary>
    internal bool IsPaused => _paused;

    /// <summary>暂停/恢复画布时钟.</summary>
    /// <param name="paused">true = 暂停.</param>
    public void SetPaused(bool paused)
    {
        if (_paused == paused)
        {
            return;
        }

        _paused = paused;
        if (_canvas is not null)
        {
            _canvas.Paused = paused;
            return;
        }

        if (_reactorHost is null || _disposed)
        {
            return;
        }

        // Reactor 路径：暂停 = 用空壳换根，把 Win2DAnimatedCanvas 整棵卸载（Win2D Unloaded 会停游戏线程，
        // Draw/Present 归零）；恢复 = 重新挂 DanmakuCanvasBody，重新建/租一个 CanvasAnimatedControl。
        // 不直接切 CanvasAnimatedControl.Paused：Win2D-on-WinUI3 下切过去会永久停住游戏线程、恢复不回来。
        if (paused)
        {
            _reactorControl = null;
            _reactorHost.Mount(new DanmakuCanvasPausedBody());
        }
        else
        {
            _reactorHost.Mount(new DanmakuCanvasBody(this));
        }
    }

    /// <summary>样式：字号缩放 / 字体 / 加粗 / 描边宽度 / 描边色（与旧渲染器同名参数语义一致）.</summary>
    /// <param name="fontScale">字号缩放.</param>
    /// <param name="fontFamily">字体族.</param>
    /// <param name="isBold">全局加粗.</param>
    /// <param name="outlineSize">描边宽度（px）.</param>
    /// <param name="borderColor">描边/外框颜色.</param>
    /// <remarks>
    /// 不接收全局不透明度：Rust 的 query_visible 已把 <c>text_opacity</c> 乘进每条指令的 alpha，
    /// 画布再乘一次就变成 opacity²（设 50% 实际画出 25%）. 画布只做 <c>Clamp(command.Alpha)</c>.
    /// </remarks>
    public void SetStyle(double fontScale, string? fontFamily, bool isBold, double outlineSize, Color borderColor)
    {
        lock (_gate)
        {
            // 与排轨度量共用同一份规范化口径（默认字体族 / 缩放 0.5–3 / 描边 0–8）.
            var style = DanmakuTextStyle.Normalize(fontScale, fontFamily, isBold, outlineSize);
            if (Math.Abs(style.FontScale - _fontScale) > 1e-4
                || !string.Equals(style.FontFamily, _fontFamily, StringComparison.Ordinal)
                || style.IsBold != _isBold
                || Math.Abs(style.OutlineSize - _outlineSize) > 1e-4)
            {
                // 字号/字体/加粗/描边变了：已栅格化的文字纹理作废（下一次绘制时重建）.
                ReleaseSpritesLocked();
                _fontScale = style.FontScale;
                _fontFamily = style.FontFamily;
                _outlineSize = style.OutlineSize;
            }

            _isBold = style.IsBold;
            _borderColor = borderColor;
        }
    }

    /// <summary>静态字体选定的字重（0 = 自动）；变化时已栅格化的文字纹理作废.</summary>
    public void SetStaticWeight(int weight)
    {
        lock (_gate)
        {
            if (_staticWeight != weight)
            {
                ReleaseSpritesLocked();
                _staticWeight = weight;
            }
        }
    }

    /// <summary>
    /// 可变字体的 wght / wdth 连续轴值（0 = 不覆盖默认）；变化时已栅格化的文字纹理作废.
    /// </summary>
    public void SetVariation(double weight, double width)
    {
        lock (_gate)
        {
            if (Math.Abs(_variationWeight - weight) > 1e-4 || Math.Abs(_variationWidth - width) > 1e-4)
            {
                ReleaseSpritesLocked();
                _variationWeight = weight;
                _variationWidth = width;
            }
        }
    }

    /// <summary>
    /// 回收最久没被用到的图集页：清掉页上所有 sprite 索引、重建空白 CanvasRenderTarget、复位货架笔.
    /// t193：之前这里跳过所有「本帧用过」的页，6 页都被本帧用到时会返回 false → 新 sprite 无处放 → 那条弹幕被跳过.
    /// 现在按 <see cref="_atlasPageLastSeq"/> 做真 LRU（同帧里也能分出新旧），连本帧用过的页也敢回收：
    /// 本帧已排队的贴图拿着旧页对象引用（见 <see cref="_pending"/>），旧页延后到本帧画完再 Dispose，
    /// 命令一条不丢，被清掉的 sprite 下一帧重新光栅化（只多一次光栅化）.
    /// 只有一张页都没有时才返回 false.
    /// </summary>
    private bool TryRecyclePageLocked(ICanvasResourceCreator sender, float dpi)
    {
        if (_atlases.Count == 0)
        {
            return false;
        }

        var candidate = -1;
        var oldest = long.MaxValue;
        for (var i = 0; i < _atlases.Count; i++)
        {
            var used = i < _atlasPageLastSeq.Count ? _atlasPageLastSeq[i] : 0;
            if (used < oldest)
            {
                oldest = used;
                candidate = i;
            }
        }

        if (candidate < 0)
        {
            return false;
        }

        var usedThisFrame = candidate < _atlasPageLastUsed.Count && _atlasPageLastUsed[candidate] >= _frame;

        List<string>? dead = null;
        foreach (var pair in _sprites)
        {
            if (pair.Value.Page == candidate)
            {
                (dead ??= []).Add(pair.Key);
            }
        }

        if (dead is not null)
        {
            foreach (var key in dead)
            {
                _sprites.Remove(key);
            }
        }

        Array.Clear(_spriteByItem);
        Array.Clear(_skippedByItem);

        if (usedThisFrame)
        {
            // 本帧已经排进 _pending 的贴图还引用着这张旧页：等本帧 SpriteBatch 画完再 Dispose（t193）.
            _retiredPages.Add(_atlases[candidate]);
        }
        else
        {
            _atlases[candidate].Dispose();
        }

        // t208：优先复用空闲页（清空后直接用），省掉一次 3072×3072 CanvasRenderTarget 分配.
        CanvasRenderTarget nextPage;
        if (_sparePages.Count > 0)
        {
            var spareIndex = _sparePages.Count - 1;
            nextPage = _sparePages[spareIndex];
            _sparePages.RemoveAt(spareIndex);
            using (var clearSession = nextPage.CreateDrawingSession())
            {
                clearSession.Clear(Colors.Transparent);
            }
        }
        else
        {
            nextPage = new CanvasRenderTarget(sender, _atlasPageWidth, _atlasPageHeight, dpi);
        }

        _atlases[candidate] = nextPage;
        _atlasPageLastUsed[candidate] = _frame;
        _atlasPageLastSeq[candidate] = ++_atlasUseSeq;
        _atlasPageIndex = candidate;
        _atlasPenX = 0f;
        _atlasPenY = 0f;
        _atlasRowHeight = 0f;
        _atlasPageRecycles++;
        return true;
    }

    private long _lastAtlasSizeLogTick;

    private long _lastBoundsOverflowLogTick;

    /// <summary>墨迹（DrawBounds）超出布局盒（LayoutBounds）时的诊断行（5 秒一条）：之前这类字会被位图截掉半截.</summary>
    private void LogBoundsOverflowLocked(Rect bounds, Rect draw, int textLength)
    {
        var now = Environment.TickCount64;
        if (now - _lastBoundsOverflowLogTick < 5000)
        {
            return;
        }

        _lastBoundsOverflowLogTick = now;
        Serilog.Log.Information(
            "DANMAKU | native-bounds-overflow textLen={Len} layout=({Lx:F1},{Ly:F1},{Lw:F1},{Lh:F1}) draw=({Dx:F1},{Dy:F1},{Dw:F1},{Dh:F1})",
            textLength, bounds.X, bounds.Y, bounds.Width, bounds.Height, draw.X, draw.Y, draw.Width, draw.Height);
    }

    private void LogAtlasSizeLocked(float dpi, float spriteWidth, float spriteHeight, int textLength)
    {
        var now = Environment.TickCount64;
        if (now - _lastAtlasSizeLogTick < 5000)
        {
            return;
        }

        _lastAtlasSizeLogTick = now;
        Serilog.Log.Information(
            "DANMAKU | native-atlas-size dpi={Dpi:F1} pageDip={PageW:F0}x{PageH:F0} pagePx={PagePxW:F0}x{PagePxH:F0} sprite={W:F0}x{H:F0} textLen={Len} pages={Pages} sprites={Sprites}",
            dpi,
            _atlasPageWidth,
            _atlasPageHeight,
            _atlasPageWidth * _atlasScale,
            _atlasPageHeight * _atlasScale,
            spriteWidth,
            spriteHeight,
            textLength,
            _atlases.Count,
            _sprites.Count);
    }

    private void RecordAtlasOverflowLocked()
    {
        _atlasOverflowCount++;
        var now = Environment.TickCount64;
        if (now - _lastAtlasOverflowLogTick < 5000)
        {
            return;
        }

        _lastAtlasOverflowLogTick = now;
        Serilog.Log.Warning(
            "DANMAKU | native-atlas-overflow skipped={Skipped} recycles={Recycles} pages={Pages} page={Page} penX={PenX:F0} penY={PenY:F0} pageW={PageW:F0} pageH={PageH:F0}",
            _atlasOverflowCount,
            _atlasPageRecycles,
            _atlases.Count,
            _atlasPageIndex,
            _atlasPenX,
            _atlasPenY,
            _atlasPageWidth,
            _atlasPageHeight);
    }

    private void ReleaseSpritesLocked()
    {
        _sprites.Clear();
        Array.Clear(_spriteByItem);
        Array.Clear(_skippedByItem);
        _cachedInvertedMask?.Dispose();
        _cachedInvertedMask = null;
        _cachedMaskFrameRef = null;
        foreach (var bmp in _emoteBitmaps.Values)
        {
            bmp?.Dispose();
        }

        _emoteBitmaps.Clear();
        foreach (var page in _atlases)
        {
            page.Dispose();
        }

        foreach (var retired in _retiredPages)
        {
            retired.Dispose();
        }

        foreach (var spare in _sparePages)
        {
            spare.Dispose();
        }

        foreach (var raster in _rasterCache.Values)
        {
            raster.Target.Dispose();
        }

        _retiredPages.Clear();
        _sparePages.Clear();
        _rasterCache.Clear();
        _atlases.Clear();
        _atlasPageLastUsed.Clear();
        _atlasPageLastSeq.Clear();
        _atlasPageIndex = 0;
        _atlasPenX = 0f;
        _atlasPenY = 0f;
        _atlasRowHeight = 0f;
    }

    /// <summary>
    /// 确保图集页存在（DPI 变化时重建）。页 = 一张 CanvasRenderTarget，所有文字纹理都画在里面.
    /// </summary>
    private void EnsureAtlasLocked(ICanvasResourceCreator sender, float dpi)
    {
        var scale = dpi / 96f;
        if (_atlases.Count > 0 && Math.Abs(_atlasScale - scale) < 0.001f)
        {
            return;
        }

        foreach (var oldPage in _atlases)
        {
            oldPage.Dispose();
        }

        _atlases.Clear();
        // 页列表清空了，两个并行列表也必须一起清：否则它们的长度和 _atlases 对不上，
        // 后面 _atlasPageLastUsed[page] 会按旧下标读写（越界/串页），LRU 选页全乱.
        _atlasPageLastUsed.Clear();
        _atlasPageLastSeq.Clear();
        _atlasScale = scale;
        // 页尺寸直接按 DIP 给（不是像素）：CanvasRenderTarget(creator, w, h, dpi) 的 w/h 是 DIP，
        // 像素 = DIP × dpi/96。之前写成 2048/scale，等于把页缩成 2048 像素（2.25× 下只有 910 DIP），
        // 单页容量被砍掉 4 倍多（verify-d 的 pageW=910 就是它）。
        _atlasPageWidth = AtlasPageDip;
        _atlasPageHeight = AtlasPageDip;
        _atlasPageIndex = 0;
        _atlasPenX = 0f;
        _atlasPenY = 0f;
        _atlasRowHeight = 0f;
        _atlases.Add(new CanvasRenderTarget(sender, _atlasPageWidth, _atlasPageHeight, dpi));
        _atlasPageLastUsed.Add(0);
        _atlasPageLastSeq.Add(0);
    }

    /// <summary>加一张新页并把笔移到页首.</summary>
    private void AddAtlasPageLocked(ICanvasResourceCreator sender, float dpi)
    {
        _atlases.Add(new CanvasRenderTarget(sender, _atlasPageWidth, _atlasPageHeight, dpi));
        _atlasPageLastUsed.Add(0);
        _atlasPageLastSeq.Add(0);
        _atlasPageIndex = _atlases.Count - 1;
        _atlasPenX = 0f;
        _atlasPenY = 0f;
        _atlasRowHeight = 0f;
    }

    /// <summary>
    /// 货架装箱：把一块 w×h（DIP）的纹理放到图集页上；放不下返回 false（本帧跳过这条）.
    /// </summary>
    private bool TryPlaceInAtlasLocked(ICanvasResourceCreator sender, float dpi, float width, float height, out int page, out float x, out float y)
    {
        // 1 DIP 的 gutter，避免相邻纹理线性采样时互相渗色.
        const float gutter = 1f;
        while (true)
        {
            if (_atlasPenX + width > _atlasPageWidth)
            {
                _atlasPenX = 0f;
                _atlasPenY += _atlasRowHeight + gutter;
                _atlasRowHeight = 0f;
            }

            if (_atlasPenY + height <= _atlasPageHeight)
            {
                page = _atlasPageIndex;
                x = _atlasPenX;
                y = _atlasPenY;
                _atlasPenX += width + gutter;
                if (height > _atlasRowHeight)
                {
                    _atlasRowHeight = height;
                }

                _atlasPageLastUsed[page] = _frame;
                _atlasPageLastSeq[page] = ++_atlasUseSeq;
                return true;
            }

            if (_atlases.Count < MaxAtlasPages)
            {
                AddAtlasPageLocked(sender, dpi);
                continue;
            }

            // 页数到顶：回收最久没用过、且**本帧没用过**的一页（重建成空白 RT 后复用其面积）.
            // 本帧用过的页（_atlasPageLastUsed[page] >= _frame）绝不回收：它的 sprite 已经排进本帧 _pending，
            // 换掉 RT 会让本帧的贴图指向已作废的纹理 —— t124 0xc000027b 那条老路.
            if (!TryRecyclePageLocked(sender, dpi))
            {
                page = 0;
                x = 0f;
                y = 0f;
                return false;
            }
        }
    }

    /// <summary>
    /// 记录一次 Update（Rust query_visible）耗时，与 Draw 分开统计（t124 基线计量）.
    /// </summary>
    /// <param name="elapsedMs">耗时毫秒.</param>
    public void RecordUpdate(double elapsedMs) => _meter.RecordUpdate(elapsedMs);

    private void OnDraw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
        => DrawWith(sender, (float)sender.Dpi, args);

    /// <summary>Reactor.Advanced 的 onDraw 入口（session 也是 ICanvasResourceCreator；DPI 用构造时保存的 _dpi）.</summary>
    /// <param name="session">绘图会话.</param>
    /// <param name="args">Win2D 绘制参数.</param>
    internal void DrawFromReactor(CanvasDrawingSession session, CanvasAnimatedDrawEventArgs args)
        => DrawWith(session, session.Dpi > 0 ? session.Dpi : _dpi, args);

    /// <summary>
    /// 面板的 SyncDanmakuFrameRate 算完 hz 后调用：记下目标帧率，并把底层控制的步长立刻对齐
    /// （Reactor.Advanced 的 Win2DAnimatedCanvas 默认 60fps；不写的话 fps 会卡在 60）.
    /// </summary>
    public void ApplyReactorTargetFps(double hz)
    {
        if (hz <= 0)
        {
            return;
        }

        _reactorTargetFps = hz;
        var control = _reactorControl;
        if (control is null)
        {
            return;
        }

        var period = TimeSpan.FromSeconds(1d / hz);
        if (Math.Abs((control.TargetElapsedTime - period).TotalMilliseconds) >= 0.1)
        {
            control.TargetElapsedTime = period;
        }
    }

    /// <summary>Reactor 画布的目标帧率（给 DanmakuCanvasBody 的 .TargetFps 修饰符读）.</summary>
    internal double ReactorTargetFps => _reactorTargetFps;

    private void DrawWith(ICanvasResourceCreator sender, float dpi, CanvasAnimatedDrawEventArgs args)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var drawn = 0;
        if (!_loggedDrawSession && sender is CanvasDrawingSession session)
        {
            _loggedDrawSession = true;
            // 图集源矩形按 DIP（UnitMode=DIPS）；真机上 units=pixels 时上面的换算就不对了，留一行证词.
            Serilog.Log.Information(
                "DANMAKU | draw-session units={Units} dpi={Dpi} atlas-scale={Scale}",
                session.Units,
                dpi,
                _atlasScale);
        }

        try
        {
            DrawCore(sender, dpi, args, ref drawn);
        }
        catch (Exception ex)
        {
            // Win2D 的 Draw 回调里抛出去的异常没人接（游戏线程 → WinRT ABI 边界）→ 进程 0xc000027b failfast 崩掉.
            // 这里兜底：丢掉纹理表（下一帧重建）并记一行（最多 5 秒一条），别让坏状态每帧重复也绝不带崩进程.
            lock (_gate)
            {
                if (!_disposed)
                {
                    ReleaseSpritesLocked();
                }

                LogDrawErrorLocked(ex);
            }
        }
        finally
        {
            lock (_frameSwapLock)
            {
                // t191：读者读完，放回轮换池（下一轮写者才可能把它当 back）.
                _readerCommands = null;
            }

            _meter.RecordFrame(Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, drawn);
        }
    }

    private void LogDrawErrorLocked(Exception ex)
    {
        var now = Environment.TickCount64;
        if (now - _lastDrawErrorTick < 5000)
        {
            return;
        }

        _lastDrawErrorTick = now;
        Serilog.Log.Warning(
            ex,
            "DANMAKU | native-draw-error frame={Frame} commands={Commands} items={Items} sprites={Sprites}",
            _frame,
            _commandCount,
            _items.Length,
            _sprites.Count);
    }

    private void DrawCore(ICanvasResourceCreator sender, float dpi, CanvasAnimatedDrawEventArgs args, ref int drawn)
    {
        lock (_gate)
        {
            if (_disposed || _commandCount <= 0 || _items.Length == 0)
            {
                return;
            }

            if (Math.Abs(dpi - _spriteDpi) > 0.01f)
            {
                // DPI 变了（换屏/缩放）：之前按旧 DPI 栅格化的纹理作废.
                ReleaseSpritesLocked();
                _spriteDpi = dpi;
            }

            _frame++;
            _pending.Clear();
            FlushEmoteRefreshLocked();
            var nowTicks = Stopwatch.GetTimestamp();

            var items = _items;
            DanmakuRenderCommand[] commands;
            int count;
            lock (_frameSwapLock)
            {
                commands = _commands;
                count = _commandCount;
                // t191：记下读者手里的缓冲，写者轮换时避开它（OnDraw 的 finally 里清掉）.
                _readerCommands = commands;
            }

            for (var li = 0; li < _lockedIndices.Count; li++)
            {
                var idx = _lockedIndices[li];
                if ((uint)idx < (uint)_visibleNow.Length)
                {
                    _visibleNow[idx] = false;
                }
            }

            for (var i = 0; i < count; i++)
            {
                var command = commands[i];
                if (command.Visible == 0 || command.SourceIndex >= items.Length)
                {
                    continue;
                }

                var item = items[(int)command.SourceIndex];
                if (string.IsNullOrEmpty(item.Text))
                {
                    continue;
                }

                var itemIndex = (int)command.SourceIndex;
                if ((uint)itemIndex < (uint)_visibleNow.Length)
                {
                    _visibleNow[itemIndex] = true;
                }

                var liveCount = item.MergeTotalCount > 1 && (uint)itemIndex < (uint)_liveMergeCounts.Length
                    ? Math.Clamp(_liveMergeCounts[itemIndex], 1u, item.MergeTotalCount)
                    : 1u;
                var displayCount = item.MergeTotalCount > 1 && (uint)itemIndex < (uint)_mergeDisplayCounts.Length
                    ? GetMergeDisplayCountLocked(itemIndex, nowTicks)
                    : 1f;
                var sameDisplay = (uint)itemIndex < (uint)_spriteMergeDisplayCounts.Length
                    && Math.Abs(_spriteMergeDisplayCounts[itemIndex] - displayCount) <= 0.0005f;

                if ((uint)itemIndex < (uint)_skippedByItem.Length
                    && _skippedByItem[itemIndex]
                    && _spriteMergeCounts[itemIndex] == liveCount
                    && sameDisplay)
                {
                    // 本批这条已经命过图集满：本帧直接跳过（不再每帧重建 layout）.
                    continue;
                }

                SpriteEntry? sprite = (uint)itemIndex < (uint)_spriteByItem.Length
                    && _spriteMergeCounts[itemIndex] == liveCount
                    && sameDisplay
                    ? _spriteByItem[itemIndex]
                    : null;
                if (sprite is null)
                {
                    sprite = GetOrCreateSpriteLocked(sender, item, liveCount, displayCount, dpi);
                    if (sprite is null)
                    {
                        if ((uint)itemIndex < (uint)_skippedByItem.Length)
                        {
                            _skippedByItem[itemIndex] = true;
                            _spriteMergeCounts[itemIndex] = liveCount;
                            _spriteMergeDisplayCounts[itemIndex] = displayCount;
                        }

                        continue;
                    }

                    if ((uint)itemIndex < (uint)_spriteByItem.Length)
                    {
                        _spriteByItem[itemIndex] = sprite;
                        _spriteMergeCounts[itemIndex] = liveCount;
                        _spriteMergeDisplayCounts[itemIndex] = displayCount;
                    }
                }

                sprite.LastUsed = _frame;
                if ((uint)sprite.Page < (uint)_atlasPageLastUsed.Count)
                {
                    // 缓存命中的页也要盖本帧戳：不然它会被当成「本帧没用的旧页」回收掉.
                    _atlasPageLastUsed[sprite.Page] = _frame;
                    _atlasPageLastSeq[sprite.Page] = ++_atlasUseSeq;
                }

                // 全局不透明度已经在 Rust 的 alpha 里（query_visible 乘 text_opacity），这里只夹一下：
                // 再乘一次就是 opacity²（设置 50% → 实际 25%）.
                var alpha = Math.Clamp(command.Alpha, 0f, 1f);
                // 垂直中心锁定：任何弹幕（滚动/固定）上屏后都不再上下变动位置；
                // pakku 合并弹幕随计数轻微放大字号时，绕同一垂直中心对称微扩.
                float destY;
                if ((uint)itemIndex < (uint)_lockedCenterY.Length)
                {
                    var lockedCenter = _lockedCenterY[itemIndex];
                    if (float.IsNaN(lockedCenter))
                    {
                        var initialHeight = command.Height > 0f ? command.Height : sprite.Height;
                        lockedCenter = command.Y + (initialHeight * 0.5f);
                        _lockedCenterY[itemIndex] = lockedCenter;
                        _lockedIndices.Add(itemIndex);
                    }

                    destY = lockedCenter - (sprite.Height * 0.5f);
                }
                else
                {
                    destY = command.Y + sprite.InkY - sprite.Outline;
                }

                var destination = new Rect(
                    command.X + sprite.InkX - sprite.Outline,
                    destY,
                    sprite.Width,
                    sprite.Height);
                _pending.Add((_atlases[sprite.Page], sprite, destination, alpha));
                drawn++;
            }

            // 清理本帧已离开屏幕的条目锁，以便之后 seek 回来时重新取当前轨道；
            // 同时应用在屏期间暂存的更低合并计数，确保只有刷出屏幕后才会降低数值、减小字重与字号.
            for (var li = _lockedIndices.Count - 1; li >= 0; li--)
            {
                var idx = _lockedIndices[li];
                if ((uint)idx >= (uint)_visibleNow.Length || !_visibleNow[idx])
                {
                    if ((uint)idx < (uint)_lockedCenterY.Length)
                    {
                        _lockedCenterY[idx] = float.NaN;
                    }

                    if ((uint)idx < (uint)_pendingMergeCounts.Length && _pendingMergeCounts[idx] > 0)
                    {
                        var pending = _pendingMergeCounts[idx];
                        _pendingMergeCounts[idx] = 0;
                        ApplyImmediateMergeCountLocked(idx, pending);
                    }

                    var last = _lockedIndices.Count - 1;
                    _lockedIndices[li] = _lockedIndices[last];
                    _lockedIndices.RemoveAt(last);
                }
            }

            if (_pending.Count == 0)
            {
                return;
            }

            if (_pending.Count > 0 && _atlases.Count > 0)
            {
                var canvasSize = _reactorControl?.Size ?? _canvas?.Size ?? default;
                var invertedMask = GetOrBuildInvertedMaskLocked(sender, (float)canvasSize.Width, (float)canvasSize.Height);
                if (invertedMask is not null)
                {
                    using (args.DrawingSession.CreateLayer(1f, invertedMask))
                    using (var batch = args.DrawingSession.CreateSpriteBatch())
                    {
                        foreach (var (page, sprite, destination, alpha) in _pending)
                        {
                            batch.DrawFromSpriteSheet(page, destination, sprite.Source, new Vector4(1f, 1f, 1f, alpha));
                        }
                    }
                }
                else
                {
                    // 纹理都在少数几张图集页里 → 一个 SpriteBatch，按页分组提交（每页才断一次批）.
                    using (var batch = args.DrawingSession.CreateSpriteBatch())
                    {
                        foreach (var (page, sprite, destination, alpha) in _pending)
                        {
                            // tint 只乘 alpha（RGB 保持 1）：纹理里已按本条的正文色与描边色栅格化过.
                            // t193：用加入时记录的页对象（而不是 _atlases[下标]）—— 页可能在本帧被回收换新.
                            batch.DrawFromSpriteSheet(page, destination, sprite.Source, new Vector4(1f, 1f, 1f, alpha));
                        }
                    }
                }
            }

            // t193：本帧被回收、又被本帧贴图引用过的旧页，等 SpriteBatch 画完再 Dispose.
            // 不能提前 Dis：提前会画到已释放的 RT → Draw 回调抛异常 → 0xc000027b（t124 老路）.
            if (_retiredPages.Count > 0)
            {
                // t208：不再 Dispose，进空闲池让下次回收直接复用（池到 MaxAtlasPages 封顶，多的才释放）.
                foreach (var retired in _retiredPages)
                {
                    if (_sparePages.Count >= MaxAtlasPages)
                    {
                        retired.Dispose();
                    }
                    else
                    {
                        _sparePages.Add(retired);
                    }
                }

                _retiredPages.Clear();
            }
        }
    }

    /// <summary>
    /// 取或建一条文字的纹理：key = 文本 + 字体 + 字号 + 字重 + 描边宽 + 文字色 + 描边色 + DPI.
    /// </summary>
    private SpriteEntry? GetOrCreateSpriteLocked(ICanvasResourceCreator sender, NativeDanmakuDrawItem item, uint liveCount, float displayCount, float dpi)
    {
        // 排轨度量（VideoDanmakuPanel.MeasureDanmakuBatch）走同一套字号/粗体/描边口径，
        // 这里不再自己算：否则 Rust 按一套尺寸排轨、画布按另一套尺寸栅格 → 叠轨/裁字.
        var style = new DanmakuTextStyle(_fontFamily, _fontScale, _isBold, _outlineSize);
        var baseSize = DanmakuTextMeasurer.ResolveFontSize(style, item.FontSize, item.KeepDefinedFontSize);
        var mergeScale = item.MergeTotalCount > 1 ? DanmakuTextMeasurer.ResolveMergeFontScale(displayCount) : 1f;
        var size = baseSize * mergeScale;
        var bold = DanmakuTextMeasurer.ResolveBold(style, item.IsBold);
        var baseWeight = _staticWeight > 0
            ? (int)Math.Round(Math.Clamp((double)_staticWeight, 1d, 999d))
            : (bold ? 700 : 400);
        var desiredWeight = item.MergeTotalCount > 1
            ? DanmakuTextMeasurer.ResolveMergeWeight(baseWeight, displayCount)
            : baseWeight;
        var hasWeightAxis = BiliCopilot.UI.Toolkits.DirectWriteOpsz.HasWeightAxis(_fontFamily);
        // 可变字体走连续 wght 轴；静态多字重字体退回最接近的已装字重（逐档变化）；
        // 单字重字体没有别的字重可用，保持该唯一字重，只继续放大字号/opsz.
        var fontWeight = item.MergeTotalCount > 1
            ? DanmakuTextMeasurer.ResolveAvailableFontWeight(
                _fontFamily,
                new Windows.UI.Text.FontWeight { Weight = (ushort)Math.Clamp((int)Math.Round(desiredWeight), 1, 999) })
            : new Windows.UI.Text.FontWeight { Weight = (ushort)baseWeight };
        var axisWeight = hasWeightAxis ? desiredWeight : 0f;
        var syntheticBold = item.MergeTotalCount > 1
            ? DanmakuTextMeasurer.ResolveSyntheticBold(_fontFamily, baseWeight, desiredWeight)
            : 0f;

        if (!_loggedMergeSprite && item.MergeTotalCount > 1)
        {
            _loggedMergeSprite = true;
            Serilog.Log.Information(
                "DANMAKU | merge-sprite count={Live}/{Total} display={Display:F2} base={Base:F1} scale={Scale:F3} size={Size:F2} weight={Weight:F1} fallback={Fallback} font={Font}",
                liveCount,
                item.MergeTotalCount,
                displayCount,
                baseSize,
                mergeScale,
                size,
                desiredWeight,
                !hasWeightAxis,
                _fontFamily);
        }

        var outline = DanmakuTextMeasurer.ResolveOutline(style, item.HasOutline);
        var showBadge = item.ShowMergeBadge && liveCount > 1;
        var badgeText = showBadge ? $" \u00D7{liveCount}" : string.Empty;
        var drawText = showBadge
            ? $"{item.Text} \u00D7{liveCount}"
            : item.Text;
        if (!_loggedSpriteStyle)
        {
            _loggedSpriteStyle = true;
            Serilog.Log.Information(
                "DANMAKU | sprite-style family={Family} fontScale={Scale:F2} outlineSize={OutlineSize:F2} globalBold={GlobalBold} base={Base:F1} keep={Keep} -> size={Size:F2} bold={BoldResolved} outline={Outline:F2}",
                _fontFamily,
                _fontScale,
                _outlineSize,
                _isBold,
                item.FontSize,
                item.KeepDefinedFontSize,
                size,
                bold,
                outline);
        }

        var outlineWhite = item.Color.R + item.Color.G + item.Color.B < 32;
        var outlineColor = outlineWhite
            ? Color.FromArgb(255, 255, 255, 255)
            : Color.FromArgb(255, 0, 0, 0);

        var hasEmotes = Services.Danmaku.DanmakuEmoteCatalog.TrySplit(item.Text, out var emoteSegments);
        var key = hasEmotes
            ? $"{drawText}\u0001{_fontFamily}\u0001{size:F2}\u0001{fontWeight.Weight}\u0001{axisWeight:F2}\u0001{syntheticBold:F2}\u0001{outline:F2}\u0001{item.Color.R:X2}{item.Color.G:X2}{item.Color.B:X2}\u0001{(outlineWhite ? 1 : 0)}\u0001{dpi:F1}\u0001{_variationWeight:F1}\u0001{_variationWidth:F1}\u0001em{_emoteCacheVersion}"
            : $"{drawText}\u0001{_fontFamily}\u0001{size:F2}\u0001{fontWeight.Weight}\u0001{axisWeight:F2}\u0001{syntheticBold:F2}\u0001{outline:F2}\u0001{item.Color.R:X2}{item.Color.G:X2}{item.Color.B:X2}\u0001{(outlineWhite ? 1 : 0)}\u0001{dpi:F1}\u0001{_variationWeight:F1}\u0001{_variationWidth:F1}\u0001badge-follow-font";
        if (_sprites.TryGetValue(key, out var cached))
        {
            return cached;
        }

        // 超上限：按「最近最少用」淘汰一半，避免整表清空后每帧重建.
        // 上限随本帧可见条数抬高（1000 条可见就要 1000 条纹理；512 条硬顶会让 1000 条档每帧「建→淘汰→再建」抖动，
        // 而且旧实现会把本帧已经进了 _pending 的纹理 Dispose 掉 —— t124 1000 条档崩溃的根因）.
        var limit = Math.Max(MaxSprites, _commandCount + 64);
        if (_sprites.Count >= limit)
        {
            if (_sprites.Count >= HardMaxSprites)
            {
                // 到硬顶就不再建纹理：本帧宁可少画这一条，也不把显存无上限吃下去.
                return null;
            }

            EvictOldestLocked(limit / 2);
        }

        CanvasTextFormat? format = null;
        CanvasTextLayout? layout = null;
        CanvasTextFormat? badgeFormat = null;
        CanvasTextLayout? badgeLayout = null;
        try
        {
            if (!_rasterCache.TryGetValue(key, out var raster))
            {
                if (hasEmotes)
                {
                    raster = RenderEmoteSpriteLocked(sender, dpi, item, emoteSegments, showBadge, badgeText, style, size, fontWeight, axisWeight, syntheticBold, outline, outlineColor);
                    if (raster is null)
                    {
                        return null;
                    }
                }
                else
                {
                // t208：文本样式化/测量只做一次 —— 结果缓存成小位图；超容量档页被回收后重建 sprite 只 blit.
                format = DanmakuTextMeasurer.CreateTextFormat(style, size, fontWeight, _variationWeight, _variationWidth, axisWeight);

                // requestedWidth/Height 用 0（NoWrap + requestedWidth 0 是 Win2D 官方口径的测量写法）：
                // 布局盒不再被撑到请求宽，LayoutBounds 就是文字本身大小。
                // 之前传 4096f：LayoutBounds 是布局盒宽 ≈4096、DrawBounds 宽度也 ≈4096、GetCharacterRegions 并集也偏大，
                // 三重回归（72 / 105 / 172）同一个根因 —— 都将「一行只能放一张」当成了容量。
                layout = new CanvasTextLayout(sender, item.Text, format, 0f, 0f);
                layout.WordWrapping = CanvasWordWrapping.NoWrap;
                var bounds = layout.LayoutBounds;
                var draw = layout.DrawBounds;
                var badgeOffsetX = 0f;
                var badgeOffsetY = 0f;
                DanmakuTextMetrics metrics;
                if (showBadge)
                {
                    badgeFormat = DanmakuTextMeasurer.CreateBadgeTextFormat(style, size, fontWeight, _variationWeight, _variationWidth, axisWeight);
                    badgeLayout = new CanvasTextLayout(sender, badgeText, badgeFormat, 0f, 0f);
                    badgeLayout.WordWrapping = CanvasWordWrapping.NoWrap;
                    metrics = DanmakuTextMeasurer.MeasureWithBadge(layout, badgeLayout, outline, out badgeOffsetX, out badgeOffsetY);
                }
                else
                {
                    metrics = DanmakuTextMeasurer.Measure(layout, outline);
                }

                // 尺寸取 LayoutBounds 与 DrawBounds 的并集，再留「描边宽 + 1 DIP」安全边：
                // 只用 LayoutBounds 时，个别文本的墨迹（DrawBounds）会超出布局盒 —— 栅格位图按 LayoutBounds 建，
                // 溢出的半截字形直接被 CanvasRenderTarget 截掉（弹幕一多、图集/栅格缓存紧张后就冒出来）.
                // 这套计算与 MeasureDanmakuBatch 共用 DanmakuTextMeasurer.Measure（带角标时含角标布局）.
                var margin = metrics.Margin + syntheticBold;
                var inkX = metrics.InkX;
                var inkY = metrics.InkY;
                var width = metrics.Width + (syntheticBold * 2f);
                var height = metrics.Height + (syntheticBold * 2f);

                if (draw.X < bounds.X - 0.5f || draw.Y < bounds.Y - 0.5f
                    || draw.X + draw.Width > bounds.X + bounds.Width + 0.5f
                    || draw.Y + draw.Height > bounds.Y + bounds.Height + 0.5f)
                {
                    LogBoundsOverflowLocked(bounds, draw, drawText.Length);
                }

                EnsureAtlasLocked(sender, dpi);
                LogAtlasSizeLocked(dpi, width, height, drawText.Length);
                if (width > _atlasPageWidth || height > _atlasPageHeight)
                {
                    // 单条比整页还大（超长弹幕）：本帧跳过，不能让它把整页挤满.
                    return null;
                }

                // 小位图（DPI 与图集页一致）：画好与旧路径同样的描边 + 正文，之后只当贴图用.
                var target = new CanvasRenderTarget(sender, width, height, dpi);
                using (var rs = target.CreateDrawingSession())
                {
                    var rx = -inkX + margin;
                    var ry = -inkY + margin;
                    if (outline > 0f)
                    {
                        // 旧引擎（Danmaku.Legacy.DanmakuRender.RenderDanmakuItem）的画法：
                        // CanvasGeometry.CreateText(layout) 取字形轮廓 → DrawGeometry 按 outlineSize 沿轮廓描一圈。
                        // 之前是上下左右各偏 outline 画一遍文字（四向偏移），斜角处呈菱形、笔画比旧版粗，
                        // 这里换回旧引擎的「轮廓描边 + 正文填充」两步.
                        using var glyph = CanvasGeometry.CreateText(layout);
                        rs.DrawGeometry(glyph, rx, ry, outlineColor, outline);
                        if (badgeLayout is not null)
                        {
                            using var badgeGlyph = CanvasGeometry.CreateText(badgeLayout);
                            rs.DrawGeometry(badgeGlyph, rx + badgeOffsetX, ry + badgeOffsetY, outlineColor, outline);
                        }
                    }

                    var textColor = Color.FromArgb(255, item.Color.R, item.Color.G, item.Color.B);
                    if (syntheticBold > 0f)
                    {
                        // 单一字重静态字体的后备加粗：用同色轮廓描边把字形按目标字重差外扩.
                        using var boldGlyph = CanvasGeometry.CreateText(layout);
                        rs.DrawGeometry(boldGlyph, rx, ry, textColor, syntheticBold);
                        if (badgeLayout is not null)
                        {
                            using var boldBadgeGlyph = CanvasGeometry.CreateText(badgeLayout);
                            rs.DrawGeometry(boldBadgeGlyph, rx + badgeOffsetX, ry + badgeOffsetY, textColor, syntheticBold);
                        }
                    }

                    rs.DrawTextLayout(layout, rx, ry, textColor);
                    if (badgeLayout is not null)
                    {
                        rs.DrawTextLayout(badgeLayout, rx + badgeOffsetX, ry + badgeOffsetY, textColor);
                    }
                }

                raster = new RasterSprite
                {
                    Target = target,
                    InkX = inkX,
                    InkY = inkY,
                    Width = width,
                    Height = height,
                    Outline = margin,
                };
                }

                // 缓存上限：跟 sprite 上限同口径（可见条数 + 余量）；超了按 LastUsed 淘汰四分之一.
                var cacheLimit = Math.Max(MaxSprites, _commandCount + 64);
                if (_rasterCache.Count >= cacheLimit)
                {
                    var frameNow = _frame;
                    var victims = _rasterCache
                        .Where(pair => pair.Value.LastUsed < frameNow)
                        .OrderBy(static pair => pair.Value.LastUsed)
                        .Take(Math.Max(1, cacheLimit / 4))
                        .Select(static pair => pair.Key)
                        .ToList();
                    foreach (var victim in victims)
                    {
                        _rasterCache[victim].Target.Dispose();
                        _rasterCache.Remove(victim);
                    }
                }

                _rasterCache[key] = raster;
            }

            raster.LastUsed = _frame;
            EnsureAtlasLocked(sender, dpi);
            if (!TryPlaceInAtlasLocked(sender, dpi, raster.Width, raster.Height, out var pageIndex, out var slotX, out var slotY))
            {
                // 图集满了（页数到顶）：不重建整页（重建会把本帧已排队的纹理作废），本帧跳过这一条并计数.
                RecordAtlasOverflowLocked();
                return null;
            }

            // t208：重建 sprite = 一次 DrawImage blit（不再 DrawTextLayout 重画/重排）.
            using (var session = _atlases[pageIndex].CreateDrawingSession())
            {
                session.DrawImage(raster.Target, new Rect(slotX, slotY, raster.Width, raster.Height));
            }

            var sprite = new SpriteEntry
            {
                Page = pageIndex,
                // Win2D CanvasSpriteBatch.DrawFromSpriteSheet 的源矩形是 DIP 不是像素：它取 device context 的
                // UnitMode（默认 DIPS），DIPS 时按「位置 DIP → bitmap.Dpi」换算（DipsToPixels，Win2D 源码
                // CanvasSpriteBatch.cpp MakeSourceRect）。这里 slotX/slotY/raster.Width/Height 本来就是 DIP，
                // 再乘 _atlasScale（dpi/96=1.5）就是源区起点 ×2.25 px、尺寸 ×1.5 —— 字被压成 2/3 并取到邻块.
                // 探针实测（CanvasRenderTarget dpi=144，源矩形 0..100 DIP 正好取到 DIP 0..100 的内容）.
                Source = new Rect(slotX, slotY, raster.Width, raster.Height),
                InkX = raster.InkX,
                InkY = raster.InkY,
                Outline = raster.Outline,
                Width = raster.Width,
                Height = raster.Height,
                LastUsed = _frame,
            };
            _sprites[key] = sprite;
            return sprite;
        }
        catch (Exception ex)
        {
            var now = Environment.TickCount64;
            if (now - _lastDrawErrorTick > 5000)
            {
                _lastDrawErrorTick = now;
                Serilog.Log.Warning(ex, "DANMAKU | sprite 生成失败 hasEmotes={HasEmotes}", hasEmotes);
            }

            return null;
        }
        finally
        {
            badgeLayout?.Dispose();
            badgeFormat?.Dispose();
            layout?.Dispose();
            format?.Dispose();
        }
    }

    private RasterSprite? RenderEmoteSpriteLocked(
        ICanvasResourceCreator sender,
        float dpi,
        NativeDanmakuDrawItem item,
        List<Services.Danmaku.DanmakuSegment> segments,
        bool showBadge,
        string badgeText,
        DanmakuTextStyle style,
        float size,
        Windows.UI.Text.FontWeight fontWeight,
        float axisWeight,
        float syntheticBold,
        float outline,
        Color outlineColor)
    {
        using var format = DanmakuTextMeasurer.CreateTextFormat(style, size, fontWeight, _variationWeight, _variationWidth, axisWeight);
        var margin = outline + DanmakuTextMeasurer.OutlineSafetyMargin + syntheticBold;
        var textColor = Color.FromArgb(255, item.Color.R, item.Color.G, item.Color.B);
        var runLayouts = new List<(bool IsEmote, CanvasTextLayout? Layout, CanvasBitmap? Bitmap, float Width, float Height)>(segments.Count + 1);

        try
        {
            var totalWidth = 0f;
            var maxHeight = size * 1.25f;
            for (var i = 0; i < segments.Count; i++)
            {
                var seg = segments[i];
                if (seg.IsEmote)
                {
                    CanvasBitmap? bmp = null;
                    if (_emoteBitmaps.TryGetValue(seg.Url, out var cachedBmp))
                    {
                        bmp = cachedBmp;
                    }
                    else if (Services.Danmaku.DanmakuEmoteCatalog.TryGetOrFetchDecodedImage(seg.Url, out var decoded))
                    {
                        bmp = Services.Danmaku.DanmakuEmoteCatalog.CreateBitmap(sender, decoded);
                        if (bmp is not null)
                        {
                            _emoteBitmaps[seg.Url] = bmp;
                        }
                    }

                    if (bmp is not null)
                    {
                        var bmpSize = bmp.SizeInPixels;
                        var emoteHeight = MathF.Ceiling(size * (seg.Size > 1 ? 1.45f : 1.25f));
                        var aspect = bmpSize.Height > 0 ? (float)bmpSize.Width / bmpSize.Height : 1f;
                        // 保留表情原始宽高比（如 [泪目] 这类横幅图不再被压成正方形）.
                        var emoteWidth = MathF.Ceiling(emoteHeight * Math.Clamp(aspect, 0.5f, 4.0f));
                        runLayouts.Add((true, null, bmp, emoteWidth, emoteHeight));
                        totalWidth += emoteWidth + 2f;
                        if (emoteHeight > maxHeight)
                        {
                            maxHeight = emoteHeight;
                        }

                        continue;
                    }
                }

                var layout = new CanvasTextLayout(sender, seg.Text, format, 0f, 0f)
                {
                    WordWrapping = CanvasWordWrapping.NoWrap,
                };
                var w = MathF.Max(1f, (float)layout.LayoutBounds.Width);
                var h = MathF.Max(size, (float)layout.LayoutBounds.Height);
                runLayouts.Add((false, layout, null, w, h));
                totalWidth += w;
                if (h > maxHeight)
                {
                    maxHeight = h;
                }
            }

            if (showBadge)
            {
                using var badgeFormat = DanmakuTextMeasurer.CreateBadgeTextFormat(style, size, fontWeight, _variationWeight, _variationWidth, axisWeight);
                var badgeLayout = new CanvasTextLayout(sender, badgeText, badgeFormat, 0f, 0f)
                {
                    WordWrapping = CanvasWordWrapping.NoWrap,
                };
                var bw = MathF.Max(1f, (float)badgeLayout.LayoutBounds.Width);
                var bh = MathF.Max(size * 0.8f, (float)badgeLayout.LayoutBounds.Height);
                runLayouts.Add((false, badgeLayout, null, bw, bh));
                totalWidth += bw;
            }

            var width = MathF.Ceiling(totalWidth + (margin * 2f));
            var height = MathF.Ceiling(maxHeight + (margin * 2f));
            EnsureAtlasLocked(sender, dpi);
            if (width > _atlasPageWidth || height > _atlasPageHeight)
            {
                return null;
            }

            var target = new CanvasRenderTarget(sender, width, height, dpi);
            using (var rs = target.CreateDrawingSession())
            {
                var x = margin;
                for (var i = 0; i < runLayouts.Count; i++)
                {
                    var run = runLayouts[i];
                    var y = margin + ((maxHeight - run.Height) * 0.5f);
                    if (run.IsEmote && run.Bitmap is not null)
                    {
                        rs.DrawImage(run.Bitmap, new Rect(x, y, run.Width, run.Height));
                        x += run.Width + 2f;
                    }
                    else if (run.Layout is not null)
                    {
                        if (outline > 0f)
                        {
                            using var glyph = CanvasGeometry.CreateText(run.Layout);
                            rs.DrawGeometry(glyph, x, y, outlineColor, outline);
                        }

                        if (syntheticBold > 0f)
                        {
                            using var boldGlyph = CanvasGeometry.CreateText(run.Layout);
                            rs.DrawGeometry(boldGlyph, x, y, textColor, syntheticBold);
                        }

                        rs.DrawTextLayout(run.Layout, x, y, textColor);
                        x += run.Width;
                    }
                }
            }

            return new RasterSprite
            {
                Target = target,
                InkX = 0f,
                InkY = 0f,
                Width = width,
                Height = height,
                Outline = margin,
            };
        }
        finally
        {
            for (var i = 0; i < runLayouts.Count; i++)
            {
                runLayouts[i].Layout?.Dispose();
            }
        }
    }

    /// <summary>
    /// 淘汰最久未用的纹理. 只挑「本帧没用到」的（<c>LastUsed &lt; _frame</c>）：
    /// 本帧用过的 sprite 已经进了 <c>_pending</c>，要在同一帧的 SpriteBatch 里贴图，
    /// 中途 Dispose 掉它的 CanvasRenderTarget 会让 DrawFromSpriteSheet 抛异常 → Draw 回调 → 进程 0xc000027b 崩溃.
    /// </summary>
    private void EvictOldestLocked(int take)
    {
        if (take <= 0 || _sprites.Count == 0)
        {
            return;
        }

        var frame = _frame;
        var victims = _sprites
            .Where(pair => pair.Value.LastUsed < frame)
            .OrderBy(static pair => pair.Value.LastUsed)
            .Take(take)
            .Select(static pair => pair.Key)
            .ToList();
        if (victims.Count > 0)
        {
            foreach (var key in victims)
            {
                _sprites.Remove(key);
            }

            // 纹理都在同一页图集里，淘汰条目不影响页面内容；只清掉按索引的快路径，下一帧按 key 重新命中.
            Array.Clear(_spriteByItem);
        }
    }

    /// <summary>丢弃文字纹理缓存（设备丢失后由调用方触发，下一次绘制重建）.</summary>
    public void InvalidateResources()
    {
        lock (_gate)
        {
            ReleaseSpritesLocked();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Services.Danmaku.DanmakuEmoteCatalog.ImageReady -= OnEmoteImageReady;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseSpritesLocked();
            _items = [];
            _commandCount = 0;
        }

        if (_canvas is not null)
        {
            _canvas.Draw -= OnDraw;
            _canvas.Paused = true;
        }

        _reactorHost?.Dispose();
    }
}

internal sealed class NativeDanmakuPerfMeter
{
    private const int FlushIntervalMs = 5000;
    private const double FrameBudgetMs = 4.167;
    private const int Capacity = 8192;

    private readonly Lock _sync = new();
    private readonly double[] _draw = new double[Capacity];
    private readonly double[] _update = new double[Capacity];
    private int _drawCount;
    private int _updateCount;
    private int _frames;
    private int _drawOverBudget;
    private int _updateOverBudget;
    private long _submittedTotal;
    private int _submittedMax;
    private long _windowStart = Stopwatch.GetTimestamp();

    /// <summary>记录一帧 Draw 耗时（毫秒）与本次提交条数.</summary>
    /// <param name="elapsedMs">Draw 回调耗时.</param>
    /// <param name="submitted">本帧提交给绘图会话的条数.</param>
    public void RecordFrame(double elapsedMs, int submitted)
    {
        lock (_sync)
        {
            _frames++;
            if (elapsedMs > FrameBudgetMs)
            {
                _drawOverBudget++;
            }

            if (_submittedTotal >= 0)
            {
                _submittedTotal += submitted;
                if (submitted > _submittedMax)
                {
                    _submittedMax = submitted;
                }
            }

            if (_drawCount < Capacity)
            {
                _draw[_drawCount++] = elapsedMs;
            }

            FlushIfDueLocked();
        }
    }

    /// <summary>记录一次 Update（Rust query_visible）耗时（毫秒）.</summary>
    /// <param name="elapsedMs">Update 耗时.</param>
    public void RecordUpdate(double elapsedMs)
    {
        lock (_sync)
        {
            if (elapsedMs > FrameBudgetMs)
            {
                _updateOverBudget++;
            }

            if (_updateCount < Capacity)
            {
                _update[_updateCount++] = elapsedMs;
            }
        }
    }

    private void FlushIfDueLocked()
    {
        var elapsed = Stopwatch.GetElapsedTime(_windowStart).TotalMilliseconds;
        if (elapsed < FlushIntervalMs || _frames == 0)
        {
            return;
        }

        Percentiles(_draw, _drawCount, out var d50, out var d95, out var d99);
        Percentiles(_update, _updateCount, out var u50, out var u95, out var u99);
        var drawAverage = Mean(_draw, _drawCount);
        var updateAverage = Mean(_update, _updateCount);
        var seconds = elapsed / 1000d;
        Serilog.Log.Information(
            // 注意：Serilog 的消息模板按**从左到右**把命名属性配给实参，属性名不能重复 ——
            // 之前 {Frames} 出现两次、{UpdateSamples} 没有对应实参（15 占位 / 14 实参），
            // 导致 frames / 分母印成了 update p50 的值、update 三列整体右移、{UpdateSamples} 原样打印。
            // 现在每个属性名唯一，且占位与实参一一对应（17/17）。
            "DANMAKU | native-perf window={Window:F1}s frames={Frames} fps={Fps:F1} submit-avg={Avg:F1} submit-max={Max} draw-ms p50={D50:F2} avg={DAvg:F2} p95={D95:F2} p99={D99:F2} over-4.17ms={DrawOver}/{DrawTotal} update-ms p50={U50:F2} avg={UAvg:F2} p95={U95:F2} p99={U99:F2} update-over-4.17ms={UpdateOver}/{UpdateTotal} gpu=unavailable",
            seconds,
            _frames,
            _frames / Math.Max(0.001, seconds),
            _submittedTotal / (double)_frames,
            _submittedMax,
            d50, drawAverage, d95, d99,
            _drawOverBudget,
            _frames,
            u50, updateAverage, u95, u99,
            _updateOverBudget,
            _updateCount);

        _drawCount = 0;
        _updateCount = 0;
        _frames = 0;
        _drawOverBudget = 0;
        _updateOverBudget = 0;
        _submittedTotal = 0;
        _submittedMax = 0;
        _windowStart = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// 求样本均值（诊断日志里的 draw/update 平均耗时）。
    /// <para>
    /// AVX2 路径用 <see cref="Vector256.Dot{T}(Vector256{T}, Vector256{T})"/> 对全 1 向量做点积：
    /// 乘 1 不改变数值，点积的水平归约就是各 lane 之和；剩下的不足 4 个样本逐项累加。
    /// 这只是新增的日志指标，原来的 p50/p95/p99 与超预算计数都保持原算法不动。
    /// </para>
    /// </summary>
    private static double Mean(double[] samples, int count)
    {
        if (count <= 0)
        {
            return 0d;
        }

        var sum = 0d;
        var i = 0;
        if (Vector256.IsHardwareAccelerated && count >= Vector256<double>.Count)
        {
            var width = Vector256<double>.Count;
            var acc = Vector256<double>.Zero;
            for (; i <= count - width; i += width)
            {
                acc += Vector256.LoadUnsafe(ref samples[i]);
            }

            sum = Vector256.Dot(acc, Vector256.Create(1d));
        }

        for (; i < count; i++)
        {
            sum += samples[i];
        }

        return sum / count;
    }

    private static void Percentiles(double[] samples, int count, out double p50, out double p95, out double p99)
    {
        if (count <= 0)
        {
            p50 = p95 = p99 = 0d;
            return;
        }

        var copy = ArrayPool<double>.Shared.Rent(count);
        try
        {
            Array.Copy(samples, copy, count);
            Array.Sort(copy, 0, count);
            p50 = copy[(int)((count - 1) * 0.50)];
            p95 = copy[(int)((count - 1) * 0.95)];
            p99 = copy[(int)((count - 1) * 0.99)];
        }
        finally
        {
            ArrayPool<double>.Shared.Return(copy);
        }
    }
}
