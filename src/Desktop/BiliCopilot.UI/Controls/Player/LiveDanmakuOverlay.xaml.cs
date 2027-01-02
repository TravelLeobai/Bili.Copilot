// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Specialized;
using System.Diagnostics;
using BiliCopilot.UI.Controls.Danmaku;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Danmaku;
using BiliCopilot.UI.Services.Live;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Richasy.BiliKernel.Bili.Authorization;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 直播弹幕浮层：与视频弹幕统一使用 <see cref="NativeDanmakuCanvas"/>（Reactor.Advanced 的 <c>Win2DAnimatedCanvas</c>）渲染.
/// <para>
/// 保留直播间既有后台抓取链路（<see cref="PlayerViewModel.LiveInteractions"/>），
/// 前台渲染、响应式布局尺寸刷新、字重/字宽/描边/不透明度/速度/区域设置、账号屏蔽规则、
/// pakku 相似合并角标及 B 站/装扮/直播间表情包绘制全部对齐视频弹幕管线.
/// </para>
/// </summary>
public sealed partial class LiveDanmakuOverlay : UserControl
{
    private const int MaxActiveDanmaku = 512;
    private const double MergeWindowSeconds = 15d;
    private const int BaseDanmakuFontSize = 22;

    private readonly Lock _gate = new();
    private readonly List<ActiveLiveItem> _active = [];
    private readonly List<NativeDanmakuDrawItem> _drawItems = [];
    private readonly List<uint> _liveCounts = [];
    private readonly Dictionary<string, int> _recentTextToSlot = new(StringComparer.OrdinalIgnoreCase);

    private NativeDanmakuCanvas? _nativeCanvas;
    private DanmakuRenderCommand[] _frameBuffer = new DanmakuRenderCommand[256];
    private PlayerViewModel? _viewModel;

    private float _viewportWidth = 1280f;
    private float _viewportHeight = 720f;
    private double _opacity = 0.85d;
    private double _fontScale = 1.15d;
    private double _speed = 1.2d;
    private double _area = 0.85d;
    private double _outlineSize = 1.0d;
    private string _fontFamily = DanmakuTextStyle.DefaultFontFamily;
    private double _variationWeight;
    private double _variationWidth;
    private int _staticWeight;
    private bool _isShowDanmaku = true;
    private bool _isRollingEnabled = true;
    private bool _mergeSimilar;
    private bool _mergeBadge = true;
    private int _maxVisibleDensity;
    private int _laneCursor;
    private double[] _laneReadyAt = [];
    private long _lastSettingsRefreshTick;
    private string _loadedRoomId = string.Empty;

    private sealed class ActiveLiveItem
    {
        public required int SlotIndex { get; init; }

        public required string Text { get; init; }

        public required double SpawnSec { get; init; }

        public required double DurationSec { get; set; }

        public required float EstimatedWidth { get; set; }

        public required float Height { get; set; }

        public required int Lane { get; set; }

        public required float NormalizedY { get; set; }

        public required uint Count { get; set; }

        public required double LastSeenSec { get; set; }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveDanmakuOverlay"/> class.
    /// </summary>
    public LiveDanmakuOverlay()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    /// <summary>播放器视图模型.</summary>
    public PlayerViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value))
            {
                return;
            }

            if (_viewModel is not null)
            {
                _viewModel.LiveInteractions.CollectionChanged -= OnInteractionsChanged;
            }

            _viewModel = value;
            if (_viewModel is not null)
            {
                _viewModel.LiveInteractions.CollectionChanged += OnInteractionsChanged;
                EnsureEmotesLoadedAsync();
            }
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshSettings();
        UpdateViewportSize(ActualWidth, ActualHeight);
        EnsureCanvas();
        _nativeCanvas?.SetPaused(false);
        EnsureEmotesLoadedAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.LiveInteractions.CollectionChanged -= OnInteractionsChanged;
        }

        _nativeCanvas?.SetPaused(true);
        _nativeCanvas?.Dispose();
        _nativeCanvas = null;

        lock (_gate)
        {
            _active.Clear();
            _drawItems.Clear();
            _liveCounts.Clear();
            _recentTextToSlot.Clear();
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateViewportSize(e.NewSize.Width, e.NewSize.Height);

    private void EnsureCanvas()
    {
        if (_nativeCanvas is not null)
        {
            return;
        }

        _nativeCanvas = new NativeDanmakuCanvas(RootGrid, useReactorCanvas: true);
        _nativeCanvas.ReactorUpdateHandler = OnCanvasUpdate;
        _nativeCanvas.ReactorControlAttached = _ => SyncFrameRate();
        ApplyCanvasStyle();
        SyncFrameRate();
    }

    private void SyncFrameRate()
    {
        if (_nativeCanvas is null)
        {
            return;
        }

        var hz = 60d;
        try
        {
            var window = this.Get<AppViewModel>().ActivatedWindow;
            if (window is not null)
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                hz = DisplayRefreshRateHelper.GetRefreshRate(hwnd);
            }
        }
        catch
        {
        }

        var target = Math.Clamp(hz, 60d, 240d);
        _nativeCanvas.ApplyReactorTargetFps(target);
    }

    private void RefreshSettings()
    {
        _lastSettingsRefreshTick = Environment.TickCount64;
        _isShowDanmaku = SettingsToolkit.ReadLocalSetting(SettingNames.IsShowDanmaku, true);
        _opacity = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuOpacity, 0.85d), 0d, 1d);
        _fontScale = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuFontSize, 1.15d), 0.5d, 2.5d);
        _speed = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuSpeed, 1.2d), 0.1d, 2d);
        _area = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuArea, 0.85d), 0.05d, 1d);
        _outlineSize = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuOutlineSize, 1.0d), 0.1d, 10d);
        _fontFamily = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuFontFamily, UiFontService.LatinFamily);
        _variationWeight = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuVariationWeight, 0d);
        _variationWidth = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuVariationWidth, 0d);
        _staticWeight = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuStaticWeight, 0);
        _isRollingEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.IsRollingDanmakuEnabled, true);
        _mergeSimilar = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuMergeSimilar, false);
        _mergeBadge = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuMergeBadge, true);
        _maxVisibleDensity = (int)Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuMaxVisibleDensity, 0d), 0d, 200d);

        ApplyCanvasStyle();
    }

    private void ApplyCanvasStyle()
    {
        if (_nativeCanvas is null)
        {
            return;
        }

        _nativeCanvas.SetStyle(_fontScale, _fontFamily, false, _outlineSize, Colors.Black);
        _nativeCanvas.SetVariation(_variationWeight, _variationWidth);
        _nativeCanvas.SetStaticWeight(_staticWeight);
        // 直播暂不具备官方 .webmask（B 站仅对部分点播/番剧离线生成）.
        _nativeCanvas.SetSmartMaskEnabled(false);
    }

    private void UpdateViewportSize(double width, double height)
    {
        if (width <= 1 || height <= 1)
        {
            return;
        }

        lock (_gate)
        {
            var prevWidth = Math.Max(1f, _viewportWidth);
            _viewportWidth = (float)width;
            _viewportHeight = (float)height;
            var laneCount = ComputeLaneCount();
            if (_laneReadyAt.Length != laneCount)
            {
                var next = new double[laneCount];
                Array.Copy(_laneReadyAt, next, Math.Min(_laneReadyAt.Length, laneCount));
                _laneReadyAt = next;
            }

            // 响应式布局：窗口缩放/全屏切换时按新宽高刷新活动弹幕时长与轨道位置.
            var ratio = _viewportWidth / prevWidth;
            for (var i = 0; i < _active.Count; i++)
            {
                var item = _active[i];
                item.DurationSec = Math.Max(2.5d, (_viewportWidth + item.EstimatedWidth) / GetPixelsPerSecond());
                item.Lane = Math.Clamp(item.Lane, 0, Math.Max(0, laneCount - 1));
                if (ratio is > 0.2f and < 5f)
                {
                    item.NormalizedY = Math.Clamp(item.NormalizedY, 0f, (float)_area);
                }
            }
        }
    }

    private double GetPixelsPerSecond()
        => Math.Max(60d, 150d * _speed);

    private float ComputeLaneHeight()
        => MathF.Max(24f, (float)(BaseDanmakuFontSize * _fontScale * 1.45d));

    private int ComputeLaneCount()
    {
        var usableHeight = Math.Max(30f, _viewportHeight * (float)_area);
        return Math.Max(1, (int)(usableHeight / ComputeLaneHeight()));
    }

    private void EnsureEmotesLoadedAsync()
    {
        if (_viewModel is null)
        {
            return;
        }

        // 先把 PlayerViewModel 已拉取到的直播间表情注册进统一表情目录.
        foreach (var emote in _viewModel.LiveEmotes)
        {
            DanmakuEmoteCatalog.Register(emote.Text, emote.Url, 1);
        }

        var roomId = _viewModel.CurrentLiveRoomId ?? string.Empty;
        if (string.IsNullOrEmpty(roomId) || string.Equals(_loadedRoomId, roomId, StringComparison.Ordinal))
        {
            return;
        }

        _loadedRoomId = roomId;
        var cookie = string.Empty;
        try
        {
            cookie = this.Get<IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
        }
        catch
        {
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await BiliEmoteService.EnsureLoadedAsync(cookie).ConfigureAwait(false);
                var packages = await LiveEmoteService.GetRoomEmotesAsync(roomId, cookie).ConfigureAwait(false);
                if (packages.Count > 0)
                {
                    DanmakuEmoteCatalog.RegisterRoomEmotes(packages);
                }
            }
            catch
            {
            }
        });
    }

    private void OnInteractionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || e.NewItems is null)
        {
            return;
        }

        if (Environment.TickCount64 - _lastSettingsRefreshTick > 1500)
        {
            RefreshSettings();
        }

        if (!_isShowDanmaku || !_isRollingEnabled)
        {
            return;
        }

        EnsureCanvas();
        foreach (var item in e.NewItems)
        {
            if (item is LiveInteractionViewModel { Kind: LiveInteractionKind.Danmaku } danmaku)
            {
                if (!string.IsNullOrWhiteSpace(danmaku.EmoteUrl) && !string.IsNullOrWhiteSpace(danmaku.Text))
                {
                    DanmakuEmoteCatalog.Register(danmaku.Text, danmaku.EmoteUrl, 2);
                }

                EnqueueLiveDanmaku(danmaku.Text);
            }
        }
    }

    private void EnqueueLiveDanmaku(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || DanmakuAccountFilterService.ShouldBlock(text))
        {
            return;
        }

        var nowSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        var canvas = _nativeCanvas;
        if (canvas is null)
        {
            return;
        }

        lock (_gate)
        {
            PruneExpiredLocked(nowSec);

            if (_mergeSimilar && _recentTextToSlot.TryGetValue(text, out var existingSlot))
            {
                var found = _active.Find(a => a.SlotIndex == existingSlot);
                if (found is not null && nowSec - found.LastSeenSec <= MergeWindowSeconds)
                {
                    found.Count++;
                    found.LastSeenSec = nowSec;
                    if (existingSlot < _drawItems.Count)
                    {
                        _drawItems[existingSlot] = _drawItems[existingSlot] with
                        {
                            MergeTotalCount = found.Count,
                            ShowMergeBadge = _mergeBadge,
                        };
                        _liveCounts[existingSlot] = found.Count;
                    }

                    canvas.SetItems(_drawItems.ToArray(), BuildMergeSeedsLocked(canvas, animateSlot: existingSlot));
                    canvas.UpdateItemMergeCount(existingSlot, found.Count);
                    return;
                }
            }

            if (_maxVisibleDensity > 0 && _active.Count >= _maxVisibleDensity)
            {
                return;
            }

            var laneCount = ComputeLaneCount();
            if (_laneReadyAt.Length != laneCount)
            {
                _laneReadyAt = new double[laneCount];
            }

            var lane = PickLaneLocked(nowSec, laneCount);
            var laneHeight = ComputeLaneHeight();
            var estWidth = Math.Max(48f, (float)(text.Length * BaseDanmakuFontSize * _fontScale * 0.9d));
            var duration = Math.Max(2.5d, (_viewportWidth + estWidth) / GetPixelsPerSecond());
            _laneReadyAt[lane] = nowSec + Math.Max(0.45d, estWidth / GetPixelsPerSecond());

            var slotIndex = _drawItems.Count;
            if (slotIndex >= MaxActiveDanmaku)
            {
                // 回绕复用：清空重建批次避免长时间挂机内存无界增长.
                _active.Clear();
                _drawItems.Clear();
                _liveCounts.Clear();
                _recentTextToSlot.Clear();
                slotIndex = 0;
            }

            var drawItem = new NativeDanmakuDrawItem(
                Text: text,
                Color: Colors.White,
                FontSize: BaseDanmakuFontSize,
                IsBold: null,
                HasOutline: true,
                HasBorder: false,
                KeepDefinedFontSize: false,
                MergeTotalCount: 1,
                ShowMergeBadge: _mergeBadge);

            var top = (lane * laneHeight) + 8f;
            _drawItems.Add(drawItem);
            _liveCounts.Add(1);
            _active.Add(new ActiveLiveItem
            {
                SlotIndex = slotIndex,
                Text = text,
                SpawnSec = nowSec,
                DurationSec = duration,
                EstimatedWidth = estWidth,
                Height = laneHeight,
                Lane = lane,
                NormalizedY = top / Math.Max(1f, _viewportHeight),
                Count = 1,
                LastSeenSec = nowSec,
            });
            _recentTextToSlot[text] = slotIndex;

            canvas.SetItems(_drawItems.ToArray(), BuildMergeSeedsLocked(canvas));
        }
    }

    private NativeDanmakuCanvas.MergeCountSeed[]? BuildMergeSeedsLocked(NativeDanmakuCanvas canvas, int animateSlot = -1)
    {
        if (_drawItems.Count == 0)
        {
            return null;
        }

        var visible = canvas.SnapshotVisibleMergeCounts();
        NativeDanmakuCanvas.MergeCountSeed[]? seeds = null;
        for (var i = 0; i < _drawItems.Count; i++)
        {
            var count = i < _liveCounts.Count ? Math.Max(1u, _liveCounts[i]) : 1u;
            var isVisible = visible.TryGetValue(i, out var vis);
            if (i == animateSlot)
            {
                var prev = Math.Max(1u, count - 1u);
                var display = isVisible ? Math.Clamp(vis.DisplayCount, 1f, prev) : prev;
                seeds ??= new NativeDanmakuCanvas.MergeCountSeed[_drawItems.Count];
                seeds[i] = new NativeDanmakuCanvas.MergeCountSeed(prev, display, ProtectOnScreen: isVisible, PendingLowerCount: 0);
            }
            else if (count > 1u)
            {
                var display = isVisible ? Math.Max(count, vis.DisplayCount) : count;
                seeds ??= new NativeDanmakuCanvas.MergeCountSeed[_drawItems.Count];
                seeds[i] = new NativeDanmakuCanvas.MergeCountSeed(count, display, ProtectOnScreen: isVisible, PendingLowerCount: 0);
            }
        }

        return seeds;
    }

    private int PickLaneLocked(double nowSec, int laneCount)
    {
        for (var i = 0; i < laneCount; i++)
        {
            var lane = (_laneCursor + i) % laneCount;
            if (_laneReadyAt[lane] <= nowSec)
            {
                _laneCursor = (lane + 1) % laneCount;
                return lane;
            }
        }

        var chosen = _laneCursor % laneCount;
        _laneCursor = (chosen + 1) % laneCount;
        return chosen;
    }

    private void PruneExpiredLocked(double nowSec)
    {
        for (var i = _active.Count - 1; i >= 0; i--)
        {
            var item = _active[i];
            if (nowSec - item.SpawnSec > item.DurationSec)
            {
                if (_recentTextToSlot.TryGetValue(item.Text, out var mapped) && mapped == item.SlotIndex)
                {
                    _recentTextToSlot.Remove(item.Text);
                }

                _active.RemoveAt(i);
            }
        }
    }

    private void OnCanvasUpdate(CanvasAnimatedUpdateEventArgs args)
    {
        var canvas = _nativeCanvas;
        if (canvas is null || !_isShowDanmaku || !_isRollingEnabled)
        {
            return;
        }

        var nowSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        var count = 0;
        lock (_gate)
        {
            PruneExpiredLocked(nowSec);
            if (_frameBuffer.Length < _active.Count)
            {
                _frameBuffer = new DanmakuRenderCommand[Math.Max(_active.Count, _frameBuffer.Length * 2)];
            }

            var alpha = (float)Math.Clamp(_opacity, 0d, 1d);
            for (var i = 0; i < _active.Count; i++)
            {
                var item = _active[i];
                var progress = (nowSec - item.SpawnSec) / item.DurationSec;
                if (progress < 0d || progress > 1d)
                {
                    continue;
                }

                var x = (float)(_viewportWidth - (progress * (_viewportWidth + item.EstimatedWidth)));
                var y = item.NormalizedY * _viewportHeight;
                _frameBuffer[count++] = new DanmakuRenderCommand
                {
                    SourceIndex = (uint)item.SlotIndex,
                    TrackIndex = item.Lane,
                    X = x,
                    Y = y,
                    Alpha = alpha,
                    Width = item.EstimatedWidth,
                    Height = item.Height,
                    Mode = NativeDanmakuEngine.ModeRolling,
                    Visible = 1,
                };
            }
        }

        canvas.SetFrame(_frameBuffer, count);
    }
}
