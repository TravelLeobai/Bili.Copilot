// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.Services;
using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls;

public sealed partial class BasicCoverImage : ImageExBase
{
    /// <summary>
    /// 是否保留原图长宽比。默认 false：沿用调用方给的 <c>@宽_高_1c</c> 方形裁剪地址
    /// （列表缩略图对齐好看）。置 true 时把地址里的裁剪参数换成「只限宽」，
    /// 服务端按原比例缩放 —— 动态九宫格需要它才能拿到真实比例.
    /// </summary>
    public static readonly DependencyProperty PreserveSourceAspectProperty =
        DependencyProperty.Register(
            nameof(PreserveSourceAspect),
            typeof(bool),
            typeof(BasicCoverImage),
            new PropertyMetadata(false, OnPreserveSourceAspectChanged));

    // 解码宽度档位：同档位共用一份磁盘缓存与解码结果，不散成一堆相近尺寸.
    private static readonly int[] DecodeBuckets = [64, 96, 128, 160, 200, 256, 320, 400, 480, 600, 720, 960, 1280];

    // 记住同一张原图曾经抬到过的最高解码宽度：控件被回收/重挂时直接从该档位起跳，
    // 不再先拉一遍 @300w 再立刻改写成 @600w 二次下载解码.
    private const int MaxResolvedWidthEntries = 1024;
    private static readonly Lock ResolvedWidthLock = new();
    private static readonly Dictionary<string, int> ResolvedDecodeWidths = new(StringComparer.Ordinal);

    private readonly static BasicScaleEffect _scaleEffect = new();

    private readonly System.Diagnostics.Stopwatch _loadStopwatch = new();

    private bool _isNormalizingSource;

    /// <summary>上一次由本类生成的缩略图地址；再次进来时若与当前相同就直接返回，避免自我循环.</summary>
    private string? _lastNormalizedSource;

    /// <summary>上一次绑定的原图基地址（去掉缩略参数），变化时立即清空旧位图防止回收卡片封面错乱.</summary>
    private string? _lastBaseSource;

    /// <summary>最近一次失败的地址.</summary>
    private string? _lastFailedSource;

    /// <summary>最近一次失败的时刻（UTC ticks）.</summary>
    private long _lastFailedTicks;

    /// <summary>
    /// 是否保留原图长宽比.
    /// </summary>
    public bool PreserveSourceAspect
    {
        get => (bool)GetValue(PreserveSourceAspectProperty);
        set => SetValue(PreserveSourceAspectProperty, value);
    }

    private static void OnPreserveSourceAspectChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BasicCoverImage image)
        {
            image.NormalizeSource();
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BasicCoverImage"/> class.
    /// </summary>
    public BasicCoverImage()
    {
        _ = _loadStopwatch;

        // 诊断开关打开时，解码完成/失败都记一笔，用来判断失败重试风暴和解码开销.
        ImageLoaded += (_, _) =>
        {
            // 加载成功：把失败闸门里这条地址的记录清掉（网络恢复后不必重启应用）.
            ImageFailureGuard.NoteSuccess((Source as Uri)?.OriginalString ?? Source?.ToString());
            var decodeMs = _loadStopwatch.Elapsed.TotalMilliseconds;
            ImageDiagnostics.RecordLoaded(
                Source?.OriginalString,
                (int)DecodeWidth,
                (int)DecodeHeight,
                decodeMs);

            // 性能探针：解码耗时和这次解码用的宽度（像素）各记一笔，探针关闭时是空操作.
            if (PerfProbe.IsEnabled)
            {
                PerfProbe.Record(PerfProbe.CoverDecodeProbeName, decodeMs);
                PerfProbe.Record(PerfProbe.CoverDecodeWidthProbeName, DecodeWidth);
            }
        };

        ImageFailed += (_, _) =>
        {
            // Source 在 ImageExBase 上是 object（既可给 Uri 也可给 string），统一取字符串形态再比较.
            var failed = (Source as Uri)?.OriginalString ?? Source?.ToString();
            ImageDiagnostics.RecordFailed(failed, null);

            // 记下失败地址：同一个地址短期内不再重新赋值。
            // 这是「失败 → 重设 Source → 再失败」风暴的应用层止血点 —— 重试逻辑本身在
            // Richasy.WinUIKernel.Share 的 ImageExBase 里（NuGet，改不到），
            // 但每次 Source 变化都会触发它重试，所以只要不再重设就不会有下一轮。
            _lastFailedSource = failed;
            _lastFailedTicks = System.Diagnostics.Stopwatch.GetTimestamp();

            // 进程级闸门：同一地址失败多次后**主动清空 Source**。
            // 光「不重设」不够：包内的 LoadImageInternalAsync 自己会按固定间隔重试同一个 Source
            // （真机 0.3–0.4 秒一条），只有把 Source 清掉才能让它停手；清空后控件自然回落到占位.
            if (ImageFailureGuard.NoteFailure(failed))
            {
                Serilog.Log.Warning(
                    "封面加载反复失败，已放弃该地址并清空 Source（10 分钟内不再尝试）：{Target}",
                    ImageFailureGuard.Describe(failed));
                SetValue(SourceProperty, null);
            }
        };

        // Source 或解码宽度变化时把地址补成服务端缩略图：列表只下缩略图.
        RegisterPropertyChangedCallback(SourceProperty, (_, _) =>
        {
            _loadStopwatch.Restart();

            // 赋值侧闸门（真机 1114 条 / 36 个 URL 的缺口就在这）：
            // 父级（ItemRepeater 回收 / 重渲 / 重新绑定）会把同一个坏地址**重新赋回来**，
            // 而这些地址通常已经带 `@240w_240h_1c.jpg` 之类的参数，NormalizeSource 里那条
            // 「thumbnail == current 就直接 return」会先命中，导致闸门根本轮不到被查。
            // 所以必须在最前面查一次：冷却中的地址一律清回 null，保持占位、不发请求。
            var incoming = (Source as Uri)?.OriginalString ?? Source?.ToString();
            var incomingBase = StripThumbnailSuffix(incoming);
            if (!string.Equals(incomingBase, _lastBaseSource, StringComparison.Ordinal))
            {
                _lastBaseSource = incomingBase;
                _lastNormalizedSource = null;
                if (CanvasImageSource is not null)
                {
                    CanvasImageSource = null;
                }
            }

            if (ImageFailureGuard.IsBlocked(incoming))
            {
                _isNormalizingSource = true;
                try
                {
                    SetValue(SourceProperty, null);
                }
                finally
                {
                    _isNormalizingSource = false;
                }

                return;
            }

            NormalizeSource();
        });

        RegisterPropertyChangedCallback(DecodeWidthProperty, (_, _) => NormalizeSource());

        // 布局给到真实宽度后再看够不够：只在不足时抬高解码宽度.
        // 只抬不降 —— 往下调会把服务端缩略图钉在很小的尺寸上，放大后就是马赛克.
        SizeChanged += (_, e) => RaiseDecodeWidthIfNeeded(e.NewSize.Width);
        Loaded += (_, _) => RaiseDecodeWidthIfNeeded(ActualWidth);
    }

    protected override string GetCacheSubFolder()
        => "ImageCache";

    protected override HttpClient? GetCustomHttpClient()
        => InternalHttpExtensions.ImageClient;

    /// <inheritdoc/>
    protected override void DrawImage(CanvasBitmap canvasBitmap)
    {
        var width = canvasBitmap.Size.Width;
        var height = canvasBitmap.Size.Height;
        if (width <= 0 || height <= 0 || DecodeWidth <= 0)
        {
            return;
        }

        var device = CanvasDevice.GetSharedDevice();
        // 超长动态长图（如 1280x16429）会超过 D3D11/Win2D MaximumBitmapSizeInPixels (16384)，
        // 按比例收敛目标纹理边长到 8192 以内，既不丢清晰度又彻底避免抛异常留白.
        var maxDim = Math.Min(8192d, device.MaximumBitmapSizeInPixels);
        var aspectRatio = width / height;
        var targetWidth = (double)DecodeWidth;
        var targetHeight = targetWidth / aspectRatio;
        if (targetWidth > maxDim)
        {
            var scale = maxDim / targetWidth;
            targetWidth = maxDim;
            targetHeight *= scale;
        }

        if (targetHeight > maxDim)
        {
            var scale = maxDim / targetHeight;
            targetHeight = maxDim;
            targetWidth *= scale;
        }

        targetWidth = Math.Max(1d, Math.Round(targetWidth));
        targetHeight = Math.Max(1d, Math.Round(targetHeight));

        if (Math.Abs(DecodeHeight - targetHeight) > 1)
        {
            DecodeHeight = targetHeight;
        }

        if (CanvasImageSource is null
            || Math.Abs(CanvasImageSource.Size.Width - targetWidth) > 1
            || Math.Abs(CanvasImageSource.Size.Height - targetHeight) > 1)
        {
            CanvasImageSource = new Microsoft.Graphics.Canvas.UI.Xaml.CanvasImageSource(
                resourceCreator: device,
                width: (float)targetWidth,
                height: (float)targetHeight,
                dpi: 96,
                CanvasAlphaMode.Premultiplied);
        }

        var destRect = new Rect(0, 0, targetWidth, targetHeight);
        var sourceRect = new Rect(0, 0, width, height);
        DrawBlurImage(canvasBitmap, destRect, sourceRect);
    }

    /// <summary>
    /// 实际渲染需要的像素 = 渲染宽度 × DPI 缩放；比当前解码宽度大就抬到最近的档位.
    /// 只抬不降：降了会让服务端缩略图变小，之后放大显示就是马赛克.
    /// </summary>
    /// <param name="renderedWidth">控件渲染宽度（逻辑像素）.</param>
    private void RaiseDecodeWidthIfNeeded(double renderedWidth)
    {
        if (renderedWidth <= 1 || DecodeWidth <= 0)
        {
            return;
        }

        var scale = XamlRoot?.RasterizationScale ?? 1d;
        var needed = renderedWidth * scale;
        if (needed <= DecodeWidth + 1)
        {
            return;
        }

        foreach (var bucket in DecodeBuckets)
        {
            if (bucket >= needed)
            {
                if (bucket > DecodeWidth)
                {
                    DecodeWidth = bucket;
                    RememberDecodeWidth((Source as Uri)?.OriginalString ?? Source?.ToString(), bucket);
                }

                return;
            }
        }
    }

    private void DrawBlurImage(
        CanvasBitmap canvasBitmap,
        Rect destinationRect,
        Rect sourceRect)
    {
        if (destinationRect.Width <= 0 || destinationRect.Height <= 0)
        {
            return;
        }

        _scaleEffect.Source = canvasBitmap;
        _scaleEffect.SourceRectangle = sourceRect;
        _scaleEffect.DestinationRectangle = destinationRect;
        using var ds = CanvasImageSource!.CreateDrawingSession(Colors.Transparent);
        ds.DrawImage(_scaleEffect, destinationRect, destinationRect);
    }

    /// <summary>
    /// 把 Source 换成带服务端缩略参数的地址；不支持或已有参数时保持原样.
    /// </summary>
    private void NormalizeSource()
    {
        if (_isNormalizingSource)
        {
            return;
        }

        var current = Source;
        if (current is null || DecodeWidth <= 0)
        {
            return;
        }

        // 冷却中的地址不再归一化、也不再赋值（DecodeWidth 抬档会直接走到这里）。
        var currentText = (current as Uri)?.OriginalString ?? current.ToString();
        if (ImageFailureGuard.IsBlocked(currentText))
        {
            return;
        }

        // 复用上次已经抬高过的解码档位，避免回收/重挂后先下小图再下大图.
        var rememberedWidth = GetRememberedDecodeWidth(currentText);
        if (rememberedWidth > DecodeWidth)
        {
            _isNormalizingSource = true;
            try
            {
                DecodeWidth = rememberedWidth;
            }
            finally
            {
                _isNormalizingSource = false;
            }
        }

        var thumbnail = PreserveSourceAspect
            ? ImageUrlToolkit.BuildAspectPreservingSource(current, DecodeWidth)
            : ImageUrlToolkit.BuildThumbnailSource(current, DecodeWidth);
        if (thumbnail is null || Equals(thumbnail, current))
        {
            return;
        }

        // 幂等：这个缩略图地址就是本类上一次生成的，说明当前 Source 已经是它 ——
        // 再设一次只会让 ImageExBase 重新拉一遍（失败时就是 0.3~0.4 秒一条的重试风暴）。
        if (Equals(thumbnail, _lastNormalizedSource))
        {
            return;
        }

        // 失败退避：同一地址刚失败过就不再重设，避免「失败→重设→再失败」的循环。
        // 判定交给进程级闸门（60 秒冷却 / 3 次后 10 分钟），本地的 _lastFailed* 只作为兼容保留.
        var thumbnailText = thumbnail.ToString();
        var failedRecently = (_lastFailedSource is not null
                && Equals(thumbnail, _lastFailedSource)
                && System.Diagnostics.Stopwatch.GetElapsedTime(_lastFailedTicks) < TimeSpan.FromSeconds(60))
            || ImageFailureGuard.ShouldSkip(thumbnailText);
        if (failedRecently)
        {
            return;
        }

        _lastNormalizedSource = thumbnail?.ToString();

        _isNormalizingSource = true;
        try
        {
            SetValue(SourceProperty, thumbnail);
        }
        finally
        {
            _isNormalizingSource = false;
        }
    }

    private static string? StripThumbnailSuffix(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var at = url.IndexOf('@');
        var query = url.IndexOf('?');
        if (at >= 0 && (query < 0 || at < query))
        {
            return query < 0 ? url[..at] : string.Concat(url.AsSpan(0, at), url.AsSpan(query));
        }

        return url;
    }

    private static void RememberDecodeWidth(string? url, int bucket)
    {
        var key = StripThumbnailSuffix(url);
        if (key is null || bucket <= 0)
        {
            return;
        }

        lock (ResolvedWidthLock)
        {
            if (ResolvedDecodeWidths.TryGetValue(key, out var existing) && existing >= bucket)
            {
                return;
            }

            if (ResolvedDecodeWidths.Count >= MaxResolvedWidthEntries && !ResolvedDecodeWidths.ContainsKey(key))
            {
                foreach (var old in ResolvedDecodeWidths.Keys.Take(MaxResolvedWidthEntries / 4).ToList())
                {
                    ResolvedDecodeWidths.Remove(old);
                }
            }

            ResolvedDecodeWidths[key] = bucket;
        }
    }

    private static int GetRememberedDecodeWidth(string? url)
    {
        var key = StripThumbnailSuffix(url);
        if (key is null)
        {
            return 0;
        }

        lock (ResolvedWidthLock)
        {
            return ResolvedDecodeWidths.TryGetValue(key, out var width) ? width : 0;
        }
    }
}
