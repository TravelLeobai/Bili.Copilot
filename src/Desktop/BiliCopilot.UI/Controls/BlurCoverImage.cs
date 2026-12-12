// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.Services;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Richasy.WinUI.Share.Effects;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls;

public sealed partial class BlurCoverImage : ImageExBase
{
    /// <summary>
    /// <see cref="Offset"/> 依赖属性.
    /// </summary>
    public static readonly DependencyProperty OffsetProperty =
        DependencyProperty.Register(nameof(Offset), typeof(double), typeof(BlurCoverImage), new PropertyMetadata(0.31d));

    public bool ShouldAppendOffsetHeight { get; set; } = true;

    private static readonly BlurCanvasEffect _blurEffect = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="BlurCoverImage"/> class.
    /// </summary>
    public BlurCoverImage()
    {
        DecodeWidth = 320;
        DecodeHeight = 420;

        // 失败闸门（t111 问题 3）：这个控件原来**完全没有**失败处理，而它被用在
        // 「背景模糊图」这类每轮渲染都可能重设 Source 的位置上——真机 0.3–0.4 秒一条的
        // `Failed to load image from …@300w.webp` 风暴里就有它的份。
        // 包内 ImageExBase 的重试改不到，只能：失败计数 → 到上限清空 Source（回落到占位）+ 冷却。
        ImageLoaded += (_, _) =>
            ImageFailureGuard.NoteSuccess((Source as Uri)?.OriginalString ?? Source?.ToString());

        // 赋值侧闸门：这个控件没有 NormalizeSource（不改写地址），所以必须在 Source 变化时查。
        // 真机风暴里背景模糊图属于「每轮渲染都可能重设 Source」的一类，只记失败不查赋值等于没闸门。
        RegisterPropertyChangedCallback(SourceProperty, (_, _) =>
        {
            var incoming = (Source as Uri)?.OriginalString ?? Source?.ToString();
            if (ImageFailureGuard.IsBlocked(incoming))
            {
                SetValue(SourceProperty, null);
            }
        });
        ImageFailed += (_, _) =>
        {
            var failed = (Source as Uri)?.OriginalString ?? Source?.ToString();
            if (ImageFailureGuard.NoteFailure(failed))
            {
                Serilog.Log.Warning(
                    "背景模糊图反复失败，已放弃该地址并清空 Source（10 分钟内不再尝试）：{Target}",
                    ImageFailureGuard.Describe(failed));
                SetValue(SourceProperty, null);
            }
        };

        // 赋值侧闸门（与 BasicCoverImage.cs:243 的 ShouldSkip 成对）。
        // 只记失败是不够的：这个控件被用在「每轮渲染都可能重设 Source」的位置上，
        // 父级一重设就会重新起跑一轮加载，冷却永远命中不了 —— 真机 1114 条失败只对应 36 个 URL
        // （平均每 URL 30 次、最高 160 次）就是这条造成的。命中冷却时直接清空，保持占位。
        RegisterPropertyChangedCallback(SourceProperty, (_, _) =>
        {
            var url = (Source as Uri)?.OriginalString ?? Source?.ToString();
            if (!string.IsNullOrEmpty(url) && ImageFailureGuard.ShouldSkip(url))
            {
                SetValue(SourceProperty, null);
            }
        });
    }

    /// <summary>
    /// 模糊效果偏移量.
    /// </summary>
    public double Offset
    {
        get => (double)GetValue(OffsetProperty);
        set => SetValue(OffsetProperty, value);
    }

    protected override HttpClient? GetCustomHttpClient()
        => InternalHttpExtensions.ImageClient;

    /// <inheritdoc/>
    protected override void DrawImage(CanvasBitmap canvasBitmap)
    {
        var width = canvasBitmap.Size.Width;
        var height = canvasBitmap.Size.Height;
        var aspectRatio = width / height;
        var actualHeight = DecodeWidth / aspectRatio;
        if (Offset > 0 && ShouldAppendOffsetHeight)
        {
            actualHeight += actualHeight * Offset;
        }

        if (Math.Abs(DecodeHeight - actualHeight) > 1)
        {
            DecodeHeight = Math.Round(actualHeight);
            CanvasImageSource = new Microsoft.Graphics.Canvas.UI.Xaml.CanvasImageSource(
                resourceCreator: CanvasDevice.GetSharedDevice(),
                width: (float)DecodeWidth,
                height: (float)DecodeHeight,
                dpi: 96,
                CanvasAlphaMode.Premultiplied);
        }

        var destRect = new Rect(0, 0, DecodeWidth, DecodeHeight);
        var sourceRect = new Rect(0, 0, width, height);
        DrawBlurImage(canvasBitmap, destRect, sourceRect);
    }

    protected override string GetCacheSubFolder()
        => "ImageCache";

    private void DrawBlurImage(
        CanvasBitmap canvasBitmap,
        Rect destinationRect,
        Rect sourceRect)
    {
        if (destinationRect.Width <= 0 || destinationRect.Height <= 0)
        {
            return;
        }

        var crossfadeOffset = CanvasImageSource!.ConvertDipsToPixels((float)(DecodeHeight - (DecodeHeight * Offset)), CanvasDpiRounding.Round);
        var crossfadeLength = CanvasImageSource.ConvertDipsToPixels(68, CanvasDpiRounding.Round);

        _blurEffect.Source = canvasBitmap;
        _blurEffect.BlurAmount = CanvasImageSource.ConvertDipsToPixels(28, CanvasDpiRounding.Round);
        _blurEffect.CrossfadeVerticalOffset = crossfadeOffset;
        _blurEffect.CrossfadeVerticalLength = crossfadeLength;
        _blurEffect.SourceRectangle = sourceRect;
        _blurEffect.DestinationRectangle = destinationRect;
        using var ds = CanvasImageSource!.CreateDrawingSession(ClearColor);
        ds.DrawImage(_blurEffect, destinationRect, destinationRect);
    }
}
