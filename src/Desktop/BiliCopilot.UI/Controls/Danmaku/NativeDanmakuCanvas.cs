// Copyright (c) Bili Copilot. All rights reserved.

using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls;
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
internal readonly record struct NativeDanmakuDrawItem(
    string Text,
    Color Color,
    float FontSize,
    bool? IsBold,
    bool HasOutline,
    bool HasBorder,
    bool KeepDefinedFontSize);

/// <summary>
/// 「只绘制、不计算」的 Win2D 弹幕层（t117）.
/// <para>
/// 位置 / 轨道 / 碰撞 / 时间索引全部由 Rust <c>DanmakuEngine.query_visible</c> 给出
/// （<see cref="DanmakuRenderCommand"/>：x / y / alpha / width / height / mode），
/// 这里只做一件事：把每条指令的文字按指令坐标画出来。**不做任何排序、过滤、轨道分配或碰撞检测**，
/// 因此与旧渲染器不再存在"两套引擎同时算"的双重计算。
/// </para>
/// <para>
/// 线程：<see cref="CanvasAnimatedControl.Draw"/> 在 Win2D 的游戏线程触发，
/// 所以所有跨线程字段都在 <see cref="_gate"/> 下读写，绘制期间不碰任何 XAML 对象.
/// </para>
/// </summary>
internal sealed class NativeDanmakuCanvas : IDisposable
{
    private readonly CanvasAnimatedControl _canvas;
    private readonly object _gate = new();
    private readonly List<CanvasTextLayout> _layouts = [];

    private NativeDanmakuDrawItem[] _items = [];
    private DanmakuRenderCommand[] _commands = new DanmakuRenderCommand[512];
    private int _commandCount;
    private bool _disposed;

    private float _opacity = 0.8f;
    private float _fontScale = 1f;
    private string _fontFamily = "Microsoft YaHei UI";
    private bool _isBold;
    private float _outlineSize = 1.5f;
    private Color _borderColor = Colors.Gray;
    private bool _paused;

    /// <summary>
    /// 构造并在 <paramref name="rootGrid"/> 上挂一张只读绘制的 Win2D 画布（与旧渲染器同样清空子元素后加一个 CanvasAnimatedControl）.
    /// </summary>
    /// <param name="rootGrid">宿主网格.</param>
    public NativeDanmakuCanvas(Grid rootGrid)
    {
        ArgumentNullException.ThrowIfNull(rootGrid);
        rootGrid.Children.Clear();
        _canvas = new CanvasAnimatedControl
        {
            UseSharedDevice = true,
            DpiScale = (float)(rootGrid.XamlRoot?.RasterizationScale ?? 1.0),
            ClearColor = Colors.Transparent,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
        };
        _canvas.Draw += OnDraw;
        rootGrid.Children.Add(_canvas);
    }

    /// <summary>底层的画布控件（面板用来同步刷新率步长）.</summary>
    public CanvasAnimatedControl Canvas => _canvas;

    /// <summary>批次内容：按 <c>source_index</c> 排好的可绘制条目（换批次/换集时调）.</summary>
    /// <param name="items">绘制条目（长度 = Rust 批次条目数）.</param>
    public void SetItems(IReadOnlyList<NativeDanmakuDrawItem> items)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            ReleaseLayoutsLocked();
            _items = items is NativeDanmakuDrawItem[] array ? array : [.. items];
        }
    }

    /// <summary>一帧要画的指令（Rust <c>query_visible</c> 的输出），按可见窗口覆盖写入.</summary>
    /// <param name="commands">指令缓冲.</param>
    /// <param name="count">有效条数.</param>
    public void SetFrame(DanmakuRenderCommand[] commands, int count)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_commands.Length < count)
            {
                _commands = new DanmakuRenderCommand[Math.Max(count, _commands.Length * 2)];
            }

            Array.Copy(commands, _commands, count);
            _commandCount = count;
        }
    }

    /// <summary>清空画面与批次（换集/清屏）.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            ReleaseLayoutsLocked();
            _items = [];
            _commandCount = 0;
        }
    }

    /// <summary>暂停/恢复画布时钟.</summary>
    /// <param name="paused">true = 暂停.</param>
    public void SetPaused(bool paused)
    {
        if (_paused == paused)
        {
            return;
        }

        _paused = paused;
        _canvas.Paused = paused;
    }

    /// <summary>样式：透明度 / 字号缩放 / 字体 / 加粗 / 描边宽度 / 描边色（与旧渲染器同名参数语义一致）.</summary>
    /// <param name="opacity">文字不透明度（0~1）.</param>
    /// <param name="fontScale">字号缩放.</param>
    /// <param name="fontFamily">字体族.</param>
    /// <param name="isBold">全局加粗.</param>
    /// <param name="outlineSize">描边宽度（px）.</param>
    /// <param name="borderColor">描边/外框颜色.</param>
    public void SetStyle(double opacity, double fontScale, string? fontFamily, bool isBold, double outlineSize, Color borderColor)
    {
        lock (_gate)
        {
            _opacity = (float)Math.Clamp(opacity, 0d, 1d);
            var newScale = (float)Math.Clamp(fontScale, 0.5d, 3d);
            var newFamily = string.IsNullOrWhiteSpace(fontFamily) ? "Microsoft YaHei UI" : fontFamily!;
            if (Math.Abs(newScale - _fontScale) > 1e-4 || !string.Equals(newFamily, _fontFamily, StringComparison.Ordinal))
            {
                // 字号/字体变了：已建的文字布局作废（下一次绘制时重建）.
                ReleaseLayoutsLocked();
                _fontScale = newScale;
                _fontFamily = newFamily;
            }

            _isBold = isBold;
            _outlineSize = (float)Math.Clamp(outlineSize, 0d, 8d);
            _borderColor = borderColor;
        }
    }

    private void ReleaseLayoutsLocked()
    {
        foreach (var layout in _layouts)
        {
            layout?.Dispose();
        }

        _layouts.Clear();
    }

    private void OnDraw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
    {
        lock (_gate)
        {
            if (_disposed || _commandCount <= 0 || _items.Length == 0)
            {
                return;
            }

            var session = args.DrawingSession;
            var opacity = _opacity;
            var items = _items;
            var commands = _commands;
            var count = _commandCount;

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

                var layout = GetOrCreateLayoutLocked(sender, (int)command.SourceIndex, item);
                if (layout is null)
                {
                    continue;
                }

                var alpha = (byte)Math.Clamp(command.Alpha * opacity * 255f, 0f, 255f);
                var textColor = Color.FromArgb(alpha, item.Color.R, item.Color.G, item.Color.B);

                if (item.HasOutline && _outlineSize > 0f)
                {
                    // 亮度太低的文字用白描边，否则看不清（与旧渲染器一致）.
                    var outline = item.Color.R + item.Color.G + item.Color.B < 32
                        ? Color.FromArgb(alpha, 255, 255, 255)
                        : Color.FromArgb(alpha, 0, 0, 0);

                    session.DrawTextLayout(layout, command.X - _outlineSize, command.Y, outline);
                    session.DrawTextLayout(layout, command.X + _outlineSize, command.Y, outline);
                    session.DrawTextLayout(layout, command.X, command.Y - _outlineSize, outline);
                    session.DrawTextLayout(layout, command.X, command.Y + _outlineSize, outline);
                }

                session.DrawTextLayout(layout, command.X, command.Y, textColor);
            }
        }
    }

    private CanvasTextLayout? GetOrCreateLayoutLocked(ICanvasAnimatedControl sender, int index, NativeDanmakuDrawItem item)
    {
        while (_layouts.Count <= index)
        {
            _layouts.Add(null!);
        }

        var cached = _layouts[index];
        if (cached is not null)
        {
            return cached;
        }

        var fontSize = (float)item.FontSize;
        if (!item.KeepDefinedFontSize)
        {
            fontSize *= _fontScale;
        }

        var format = new CanvasTextFormat
        {
            FontFamily = _fontFamily,
            FontSize = Math.Max(8f, fontSize),
            FontWeight = (item.IsBold ?? _isBold)
                ? Microsoft.UI.Text.FontWeights.Bold
                : Microsoft.UI.Text.FontWeights.Normal,
            WordWrapping = CanvasWordWrapping.NoWrap,
            HorizontalAlignment = CanvasHorizontalAlignment.Left,
            VerticalAlignment = CanvasVerticalAlignment.Top,
            Options = CanvasDrawTextOptions.NoPixelSnap,
        };

        try
        {
            var layout = new CanvasTextLayout(sender, item.Text, format, 4096f, 0f);
            if (item.HasBorder)
            {
                _ = _borderColor;
            }

            _layouts[index] = layout;
            return layout;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            format.Dispose();
        }
    }

    /// <summary>丢弃文字布局缓存（设备丢失后由调用方触发，下一次绘制重建）.</summary>
    public void InvalidateResources()
    {
        lock (_gate)
        {
            ReleaseLayoutsLocked();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseLayoutsLocked();
            _items = [];
            _commandCount = 0;
        }

        _canvas.Draw -= OnDraw;
        _canvas.Paused = true;
    }
}
