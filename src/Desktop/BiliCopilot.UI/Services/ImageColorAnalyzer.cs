// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Runtime.Intrinsics;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 图片色彩与缩略采样结果（用于计算背景中位色、亮暗按钮自适应以及复用下载字节保存/复制图片）.
/// </summary>
internal sealed record ImageColorAnalysis(
    byte[] Bytes,
    Uri ResolvedUri,
    int Width,
    int Height,
    Color MedianColor,
    Color EdgeColor,
    Color BalancedColor,
    bool HasDarkBorder,
    bool HasUniformBorder,
    Color UniformBorderColor,
    byte[] ThumbBgra,
    int ThumbWidth,
    int ThumbHeight);

/// <summary>
/// 图片中位色与局部亮度分析器（带小容量内存缓存，避免重复下载）.
/// </summary>
internal static class ImageColorAnalyzer
{
    private const int MaxCacheEntries = 20;
    private const long MaxCacheBytes = 48L * 1024 * 1024;
    private const long MaxCacheEntryBytes = 12L * 1024 * 1024;
    private const int MaxThumbDimension = 64;
    private const string UserAgent = SharedHttp.BrowserUserAgent;

    private static readonly HttpClient Client = SharedHttp.Default;

    private static readonly Lock CacheLock = new();
    private static readonly Dictionary<string, ImageColorAnalysis> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> CacheOrder = new();
    private static long _cachedBytes;

    /// <summary>
    /// 下载并分析图片（优先使用缓存）；若主地址失败且提供了回退地址则自动回退.
    /// </summary>
    public static async Task<ImageColorAnalysis?> DownloadAndAnalyzeAsync(
        Uri primaryUri,
        Uri? fallbackUri = null,
        CancellationToken cancellationToken = default)
    {
        var key = primaryUri.OriginalString;
        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var download = await TryDownloadBytesAsync(primaryUri, cancellationToken).ConfigureAwait(false);
        var resolvedUri = primaryUri;
        if (download is null && fallbackUri is not null && !string.Equals(fallbackUri.OriginalString, primaryUri.OriginalString, StringComparison.Ordinal))
        {
            download = await TryDownloadBytesAsync(fallbackUri, cancellationToken).ConfigureAwait(false);
            resolvedUri = fallbackUri;
        }

        if (download is null || download.Length == 0)
        {
            return null;
        }

        var analysis = await DecodeAndAnalyzeAsync(download, resolvedUri).ConfigureAwait(false);
        if (analysis is null)
        {
            return null;
        }

        if (analysis.Bytes.LongLength <= MaxCacheEntryBytes)
        {
            lock (CacheLock)
            {
                if (!Cache.ContainsKey(key))
                {
                    Cache[key] = analysis;
                    CacheOrder.Enqueue(key);
                    _cachedBytes += analysis.Bytes.LongLength;
                    while (CacheOrder.Count > MaxCacheEntries || (_cachedBytes > MaxCacheBytes && CacheOrder.Count > 1))
                    {
                        var evicted = CacheOrder.Dequeue();
                        if (Cache.Remove(evicted, out var removed))
                        {
                            _cachedBytes = Math.Max(0, _cachedBytes - removed.Bytes.LongLength);
                        }
                    }
                }
            }
        }

        return analysis;
    }

    /// <summary>
    /// 将图片色彩适配为亮/暗模式下的柔和背景色；
    /// 特例 1：若图片四周均为同一纯色，直接使用该纯色作为背景，抛弃平衡/亮暗提压色；
    /// 特例 2：亮色模式下若检测到图片四周大面积接近纯黑，则直接采用贴合边缘的深色背景，避免黑图配白边割裂.
    /// </summary>
    public static Color AdaptBackdropColor(ImageColorAnalysis analysis, ElementTheme theme)
    {
        if (analysis.HasUniformBorder)
        {
            return Color.FromArgb(
                255,
                analysis.UniformBorderColor.R,
                analysis.UniformBorderColor.G,
                analysis.UniformBorderColor.B);
        }

        if (theme != ElementTheme.Dark && analysis.HasDarkBorder)
        {
            var e = analysis.EdgeColor;
            var edgeLum = ComputeLuminance(e);
            if (edgeLum > 0.10)
            {
                var scale = 0.10 / edgeLum;
                return Color.FromArgb(
                    255,
                    (byte)Math.Clamp(Math.Round(e.R * scale), 0, 255),
                    (byte)Math.Clamp(Math.Round(e.G * scale), 0, 255),
                    (byte)Math.Clamp(Math.Round(e.B * scale), 0, 255));
            }

            return Color.FromArgb(255, e.R, e.G, e.B);
        }

        return AdaptBackdropColor(analysis.BalancedColor, theme);
    }

    /// <summary>
    /// 将图片中位色适配为亮/暗模式下的柔和背景色.
    /// </summary>
    public static Color AdaptBackdropColor(Color median, ElementTheme theme)
    {
        var isDark = theme == ElementTheme.Dark;

        // 先与中性基准色混合，避免高饱和纯色在两侧留白处显得刺眼.
        var anchorR = isDark ? 20.0 : 244.0;
        var anchorG = isDark ? 20.0 : 244.0;
        var anchorB = isDark ? 24.0 : 246.0;
        const double tintWeight = 0.42;

        var r = (median.R * tintWeight) + (anchorR * (1.0 - tintWeight));
        var g = (median.G * tintWeight) + (anchorG * (1.0 - tintWeight));
        var b = (median.B * tintWeight) + (anchorB * (1.0 - tintWeight));

        var lum = ComputeLuminance(r, g, b);
        if (isDark)
        {
            if (lum > 0.28)
            {
                var scale = 0.28 / lum;
                r *= scale;
                g *= scale;
                b *= scale;
            }
            else if (lum < 0.08 && lum > 0.001)
            {
                var blend = 0.35;
                r = (r * (1.0 - blend)) + (28.0 * blend);
                g = (g * (1.0 - blend)) + (28.0 * blend);
                b = (b * (1.0 - blend)) + (34.0 * blend);
            }
        }
        else
        {
            if (lum < 0.62)
            {
                var lift = Math.Clamp((0.62 - lum) / Math.Max(0.01, 1.0 - lum), 0.0, 0.72);
                r = (r * (1.0 - lift)) + (248.0 * lift);
                g = (g * (1.0 - lift)) + (248.0 * lift);
                b = (b * (1.0 - lift)) + (250.0 * lift);
            }
            else if (lum > 0.90)
            {
                r *= 0.94;
                g *= 0.94;
                b *= 0.95;
            }
        }

        return Color.FromArgb(
            255,
            (byte)Math.Clamp(Math.Round(r), 0, 255),
            (byte)Math.Clamp(Math.Round(g), 0, 255),
            (byte)Math.Clamp(Math.Round(b), 0, 255));
    }

    /// <summary>
    /// 计算图片以 <c>Uniform</c> 方式绘制在容器内后的实际矩形区域.
    /// </summary>
    public static Rect ComputeUniformImageRect(Size containerSize, double imageWidth, double imageHeight)
    {
        if (containerSize.Width <= 0 || containerSize.Height <= 0 || imageWidth <= 0 || imageHeight <= 0)
        {
            return new Rect(0, 0, Math.Max(0, containerSize.Width), Math.Max(0, containerSize.Height));
        }

        var scale = Math.Min(containerSize.Width / imageWidth, containerSize.Height / imageHeight);
        var w = imageWidth * scale;
        var h = imageHeight * scale;
        var x = (containerSize.Width - w) * 0.5;
        var y = (containerSize.Height - h) * 0.5;
        return new Rect(x, y, w, h);
    }

    /// <summary>
    /// 采样右下角按钮覆盖区域的平均感知亮度（若按钮跨过留白区，则自动混入背景色亮度）.
    /// </summary>
    public static double SampleBottomRightLuminance(
        ImageColorAnalysis? analysis,
        Size containerSize,
        Color backdropColor,
        double overlayWidth = 210,
        double overlayHeight = 46,
        double marginRight = 18,
        double marginBottom = 18)
    {
        var backdropLum = ComputeLuminance(backdropColor);
        if (analysis is null || containerSize.Width <= 0 || containerSize.Height <= 0
            || analysis.ThumbWidth <= 0 || analysis.ThumbHeight <= 0)
        {
            return backdropLum;
        }

        var imageRect = ComputeUniformImageRect(containerSize, analysis.Width, analysis.Height);
        var right = containerSize.Width - marginRight;
        var bottom = containerSize.Height - marginBottom;
        var left = Math.Max(0, right - overlayWidth);
        var top = Math.Max(0, bottom - overlayHeight);

        const int samplesX = 12;
        const int samplesY = 5;
        double sumLum = 0;
        var count = 0;

        for (var sy = 0; sy < samplesY; sy++)
        {
            var py = top + ((bottom - top) * (sy + 0.5) / samplesY);
            for (var sx = 0; sx < samplesX; sx++)
            {
                var px = left + ((right - left) * (sx + 0.5) / samplesX);
                if (px >= imageRect.X && px < imageRect.X + imageRect.Width
                    && py >= imageRect.Y && py < imageRect.Y + imageRect.Height)
                {
                    var u = (px - imageRect.X) / Math.Max(1.0, imageRect.Width);
                    var v = (py - imageRect.Y) / Math.Max(1.0, imageRect.Height);
                    var tx = Math.Clamp((int)(u * analysis.ThumbWidth), 0, analysis.ThumbWidth - 1);
                    var ty = Math.Clamp((int)(v * analysis.ThumbHeight), 0, analysis.ThumbHeight - 1);
                    var offset = ((ty * analysis.ThumbWidth) + tx) * 4;
                    var b = analysis.ThumbBgra[offset];
                    var g = analysis.ThumbBgra[offset + 1];
                    var r = analysis.ThumbBgra[offset + 2];
                    var a = analysis.ThumbBgra[offset + 3] / 255.0;
                    var pixelLum = ComputeLuminance(r, g, b);
                    sumLum += (pixelLum * a) + (backdropLum * (1.0 - a));
                }
                else
                {
                    sumLum += backdropLum;
                }

                count++;
            }
        }

        return count > 0 ? sumLum / count : backdropLum;
    }

    /// <summary>
    /// 采样顶部分段进度条区域的平均感知亮度（若进度条跨过左右留白区，则自动混入背景色亮度）.
    /// </summary>
    public static double SampleTopBarLuminance(
        ImageColorAnalysis? analysis,
        Size containerSize,
        Color backdropColor,
        double topOffset = 10,
        double barHeight = 8,
        double marginHorizontal = 14)
    {
        var backdropLum = ComputeLuminance(backdropColor);
        if (analysis is null || containerSize.Width <= 0 || containerSize.Height <= 0
            || analysis.ThumbWidth <= 0 || analysis.ThumbHeight <= 0)
        {
            return backdropLum;
        }

        var imageRect = ComputeUniformImageRect(containerSize, analysis.Width, analysis.Height);
        var left = Math.Max(0, marginHorizontal);
        var right = Math.Max(left + 1, containerSize.Width - marginHorizontal);
        var top = Math.Max(0, topOffset);
        var bottom = Math.Min(containerSize.Height, top + barHeight);

        const int samplesX = 24;
        const int samplesY = 3;
        double sumLum = 0;
        var count = 0;

        for (var sy = 0; sy < samplesY; sy++)
        {
            var py = top + ((bottom - top) * (sy + 0.5) / samplesY);
            for (var sx = 0; sx < samplesX; sx++)
            {
                var px = left + ((right - left) * (sx + 0.5) / samplesX);
                if (px >= imageRect.X && px < imageRect.X + imageRect.Width
                    && py >= imageRect.Y && py < imageRect.Y + imageRect.Height)
                {
                    var u = (px - imageRect.X) / Math.Max(1.0, imageRect.Width);
                    var v = (py - imageRect.Y) / Math.Max(1.0, imageRect.Height);
                    var tx = Math.Clamp((int)(u * analysis.ThumbWidth), 0, analysis.ThumbWidth - 1);
                    var ty = Math.Clamp((int)(v * analysis.ThumbHeight), 0, analysis.ThumbHeight - 1);
                    var offset = ((ty * analysis.ThumbWidth) + tx) * 4;
                    var b = analysis.ThumbBgra[offset];
                    var g = analysis.ThumbBgra[offset + 1];
                    var r = analysis.ThumbBgra[offset + 2];
                    var a = analysis.ThumbBgra[offset + 3] / 255.0;
                    var pixelLum = ComputeLuminance(r, g, b);
                    sumLum += (pixelLum * a) + (backdropLum * (1.0 - a));
                }
                else
                {
                    sumLum += backdropLum;
                }

                count++;
            }
        }

        return count > 0 ? sumLum / count : backdropLum;
    }

    /// <summary>计算颜色的感知亮度 [0, 1].</summary>
    public static double ComputeLuminance(Color c) => ComputeLuminance(c.R, c.G, c.B);

    private static double ComputeLuminance(double r, double g, double b)
        => ((0.2126 * r) + (0.7152 * g) + (0.0722 * b)) / 255.0;

    private static async Task<byte[]?> TryDownloadBytesAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            using var resp = await Client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            return await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<ImageColorAnalysis?> DecodeAndAnalyzeAsync(byte[] bytes, Uri resolvedUri)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream);
            var origW = (int)decoder.PixelWidth;
            var origH = (int)decoder.PixelHeight;
            if (origW <= 0 || origH <= 0)
            {
                return null;
            }

            var scale = Math.Min(1.0, (double)MaxThumbDimension / Math.Max(origW, origH));
            var thumbW = Math.Max(1, (int)Math.Round(origW * scale));
            var thumbH = Math.Max(1, (int)Math.Round(origH * scale));

            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)thumbW,
                ScaledHeight = (uint)thumbH,
                InterpolationMode = BitmapInterpolationMode.Fant,
            };

            var pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);

            var pixels = pixelData.DetachPixelData();
            var median = ComputeMedianColor(pixels);
            var (edge, hasDarkBorder, hasUniformBorder, uniformBorderColor) = AnalyzeEdges(pixels, thumbW, thumbH, median);
            // 结合 DevWinUI ColorHelperEx.GetBalancedImageColorAsync 的思路：
            // 以边缘均值色（权重 0.55）贴合图片四边留白，再用整体中位色（0.45）保持画面主色调一致.
            var balanced = BlendBalancedColor(edge, median, edgeWeight: 0.55);
            return new ImageColorAnalysis(
                bytes,
                resolvedUri,
                origW,
                origH,
                median,
                edge,
                balanced,
                hasDarkBorder,
                hasUniformBorder,
                uniformBorderColor,
                pixels,
                thumbW,
                thumbH);
        }
        catch
        {
            return null;
        }
    }

    private static Color BlendBalancedColor(Color edge, Color median, double edgeWeight)
    {
        var w = Math.Clamp(edgeWeight, 0.0, 1.0);
        var inv = 1.0 - w;
        return Color.FromArgb(
            255,
            (byte)Math.Clamp(Math.Round((edge.R * w) + (median.R * inv)), 0, 255),
            (byte)Math.Clamp(Math.Round((edge.G * w) + (median.G * inv)), 0, 255),
            (byte)Math.Clamp(Math.Round((edge.B * w) + (median.B * inv)), 0, 255));
    }

    private static (Color EdgeColor, bool HasDarkBorder, bool HasUniformBorder, Color UniformBorderColor) AnalyzeEdges(
        byte[] bgra,
        int width,
        int height,
        Color fallback)
    {
        if (width <= 0 || height <= 0)
        {
            return (fallback, false, false, fallback);
        }

        // 取上下左右外圈各 2px 的不透明像素（对齐 ColorHelperEx.GetEdgeAverage 策略），
        // 同时统计：1) 四边中位色与一致度（识别纯色边框）；2) 深黑像素占比（黑边特例）.
        const int uniformColorDistSq = 20 * 20;
        var rim = Math.Clamp(Math.Min(width, height) / 16, 1, 2);
        long sumR = 0, sumG = 0, sumB = 0;
        var count = 0;
        var darkCount = 0;

        var histR = new int[256];
        var histG = new int[256];
        var histB = new int[256];
        var rimSamples = new List<(byte R, byte G, byte B, bool Top, bool Bottom, bool Left, bool Right)>(
            (width + height) * rim * 2);

        int topTotal = 0, topDark = 0;
        int bottomTotal = 0, bottomDark = 0;
        int leftTotal = 0, leftDark = 0;
        int rightTotal = 0, rightDark = 0;
        Span<bool> rowDarkMask = width <= 256 ? stackalloc bool[width] : new bool[width];

        for (var y = 0; y < height; y++)
        {
            var isTop = y < rim;
            var isBottom = y >= height - rim;
            if (isTop || isBottom)
            {
                var rowStart = y * width * 4;
                var rowLen = Math.Min(width * 4, Math.Max(0, bgra.Length - rowStart));
                ComputeDarkRowMaskQ12(bgra.AsSpan(rowStart, rowLen), rowDarkMask[..width]);
            }

            for (var x = 0; x < width; x++)
            {
                var isLeft = x < rim;
                var isRight = x >= width - rim;
                if (!isTop && !isBottom && !isLeft && !isRight)
                {
                    continue;
                }

                var offset = ((y * width) + x) * 4;
                if (offset + 3 >= bgra.Length || bgra[offset + 3] < 32)
                {
                    continue;
                }

                var b = bgra[offset];
                var g = bgra[offset + 1];
                var r = bgra[offset + 2];
                var isDark = (isTop || isBottom) ? rowDarkMask[x] : IsDarkPixelQ12(r, g, b);

                sumB += b;
                sumG += g;
                sumR += r;
                histR[r]++;
                histG[g]++;
                histB[b]++;
                rimSamples.Add((r, g, b, isTop, isBottom, isLeft, isRight));
                count++;
                if (isDark)
                {
                    darkCount++;
                }

                if (isTop)
                {
                    topTotal++;
                    if (isDark) topDark++;
                }

                if (isBottom)
                {
                    bottomTotal++;
                    if (isDark) bottomDark++;
                }

                if (isLeft)
                {
                    leftTotal++;
                    if (isDark) leftDark++;
                }

                if (isRight)
                {
                    rightTotal++;
                    if (isDark) rightDark++;
                }
            }
        }

        if (count == 0)
        {
            return (fallback, false, false, fallback);
        }

        var half = count / 2;
        var uniformColor = Color.FromArgb(
            255,
            FindMedian(histR, half),
            FindMedian(histG, half),
            FindMedian(histB, half));

        int matchTotal = 0;
        int topMatch = 0, bottomMatch = 0, leftMatch = 0, rightMatch = 0;
        foreach (var s in rimSamples)
        {
            var dr = s.R - uniformColor.R;
            var dg = s.G - uniformColor.G;
            var db = s.B - uniformColor.B;
            if ((dr * dr) + (dg * dg) + (db * db) > uniformColorDistSq)
            {
                continue;
            }

            matchTotal++;
            if (s.Top) topMatch++;
            if (s.Bottom) bottomMatch++;
            if (s.Left) leftMatch++;
            if (s.Right) rightMatch++;
        }

        var overallUniformRatio = (double)matchTotal / count;
        var uniformSides = 0;
        if (topTotal > 0 && (double)topMatch / topTotal >= 0.75) uniformSides++;
        if (bottomTotal > 0 && (double)bottomMatch / bottomTotal >= 0.75) uniformSides++;
        if (leftTotal > 0 && (double)leftMatch / leftTotal >= 0.75) uniformSides++;
        if (rightTotal > 0 && (double)rightMatch / rightTotal >= 0.75) uniformSides++;
        var hasUniformBorder = (overallUniformRatio >= 0.86 && uniformSides == 4) || overallUniformRatio >= 0.90;

        var darkEdgeSides = 0;
        if (topTotal > 0 && (double)topDark / topTotal >= 0.55) darkEdgeSides++;
        if (bottomTotal > 0 && (double)bottomDark / bottomTotal >= 0.55) darkEdgeSides++;
        if (leftTotal > 0 && (double)leftDark / leftTotal >= 0.55) darkEdgeSides++;
        if (rightTotal > 0 && (double)rightDark / rightTotal >= 0.55) darkEdgeSides++;

        var overallDarkRatio = (double)darkCount / count;
        var hasDarkBorder = overallDarkRatio >= 0.70 && darkEdgeSides >= 3;

        var edgeColor = Color.FromArgb(
            255,
            (byte)(sumR / count),
            (byte)(sumG / count),
            (byte)(sumB / count));
        return (edgeColor, hasDarkBorder, hasUniformBorder, uniformColor);
    }

    private static Color ComputeMedianColor(byte[] bgra)
    {
        var histR = new int[256];
        var histG = new int[256];
        var histB = new int[256];
        var count = 0;

        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            if (bgra[i + 3] < 32)
            {
                continue;
            }

            histB[bgra[i]]++;
            histG[bgra[i + 1]]++;
            histR[bgra[i + 2]]++;
            count++;
        }

        if (count == 0)
        {
            return Color.FromArgb(255, 128, 128, 128);
        }

        var half = count / 2;
        return Color.FromArgb(
            255,
            FindMedian(histR, half),
            FindMedian(histG, half),
            FindMedian(histB, half));
    }

    // Q12 定点感知亮度系数：round(0.2126*4096)=871, round(0.7152*4096)=2929, round(0.0722*4096)=296（和为 4096）.
    private const int LumCoefR = 871;
    private const int LumCoefG = 2929;
    private const int LumCoefB = 296;
    private const int DarkLumThresholdQ12Scaled = 146_115; // 0.14 * 255 * 4096 = 146,227.2（向下对齐，与原浮点 <= 0.14 一致）

    private static bool IsDarkPixelQ12(byte r, byte g, byte b)
        => ((LumCoefR * r) + (LumCoefG * g) + (LumCoefB * b)) <= DarkLumThresholdQ12Scaled;

    /// <summary>
    /// 用 <see cref="Vector256{T}"/> 批量计算一行 BGRA 像素的 Q12 暗像素掩码（8 像素/批，无堆分配）.
    /// </summary>
    internal static void ComputeDarkRowMaskQ12(ReadOnlySpan<byte> rowBgra, Span<bool> isDarkOut)
    {
        var pixelCount = Math.Min(isDarkOut.Length, rowBgra.Length / 4);
        var px = 0;
        if (Vector256.IsHardwareAccelerated && pixelCount >= Vector256<int>.Count)
        {
            var coefR = Vector256.Create(LumCoefR);
            var coefG = Vector256.Create(LumCoefG);
            var coefB = Vector256.Create(LumCoefB);
            var byteMask = Vector256.Create(0xFF);
            var threshold = Vector256.Create(DarkLumThresholdQ12Scaled);
            var pixels = MemoryMarshal.Cast<byte, int>(rowBgra[..(pixelCount * 4)]);
            var width = Vector256<int>.Count;

            for (; px <= pixelCount - width; px += width)
            {
                var bgra = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(pixels.Slice(px, width)));
                var b = bgra & byteMask;
                var g = (bgra >>> 8) & byteMask;
                var r = (bgra >>> 16) & byteMask;
                var lum = (r * coefR) + (g * coefG) + (b * coefB);
                var mask = Vector256.LessThanOrEqual(lum, threshold).ExtractMostSignificantBits();
                for (var k = 0; k < width; k++)
                {
                    isDarkOut[px + k] = (mask & (1u << k)) != 0;
                }
            }
        }

        for (; px < pixelCount; px++)
        {
            var offset = px * 4;
            isDarkOut[px] = IsDarkPixelQ12(rowBgra[offset + 2], rowBgra[offset + 1], rowBgra[offset]);
        }
    }

    private static byte FindMedian(int[] hist, int half)
    {
        var acc = 0;
        for (var i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc >= half)
            {
                return (byte)i;
            }
        }

        return 128;
    }
}
