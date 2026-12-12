// Copyright (c) Bili Copilot. All rights reserved.

using Windows.Foundation;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 一块可用于摆放互动弹幕卡片的区域：画面矩形、首选范围、兜底范围与卡片宽度.
/// </summary>
internal readonly record struct CommandDanmakuArea(Rect Picture, Rect Bounds, Rect Safe, double CardWidth);

/// <summary>
/// 互动弹幕卡片的纯几何计算（移植自上游 BiliFluent <c>CommandDanmakuPlacement</c>，去掉与
/// 播放器内部状态耦合的部分）. 所有关于「服务端坐标系」和「锚点含义」的假设都收在这一个文件里，
/// 以后要按真机观感校准只改这里.
/// </summary>
internal static class CommandDanmakuPlacement
{
    /// <summary>extra.posX / posY 参照的画布宽度.</summary>
    internal const double ReferenceWidth = 667;

    /// <summary>extra.posX / posY 参照的画布高度.</summary>
    internal const double ReferenceHeight = 375;

    /// <summary>posX_2 / posY_2 是画面百分比.</summary>
    internal const double PercentScale = 100;

    /// <summary>卡片常规最大宽度.</summary>
    internal const double CardMaxWidth = 300;

    /// <summary>卡片最小宽度，再小就放不下两行字.</summary>
    internal const double CardMinWidth = 248;

    /// <summary>一张卡片最多占可用宽度的比例，超过就压到最小宽度.</summary>
    internal const double CardWidthFraction = 0.42;

    /// <summary>可用宽 / 高低于这个值就认为画面太小，不摆卡片.</summary>
    internal const double MinAreaWidth = 400;

    /// <summary>可用高度下限.</summary>
    internal const double MinAreaHeight = 180;

    /// <summary>与画面边缘留的距离.</summary>
    internal const double EdgeMargin = 12;

    /// <summary>卡片之间（以及卡片与别的浮层）留的间隔.</summary>
    internal const double CardGap = 8;

    /// <summary>没有坐标的卡片贴到这条水位线以上，避开字幕带.</summary>
    internal const double DockedBottomInset = 0.14;

    /// <summary>
    /// 把一个服务端坐标归一化成 0..1（原点左上角）：百分比字段优先，参考画布坐标兜底.
    /// 两个都没有（或非法）返回 null.
    /// </summary>
    internal static double? Normalize(double? percent, double? reference, double referenceSize)
    {
        if (percent is { } p && double.IsFinite(p))
        {
            return Math.Clamp(p / PercentScale, 0, 1);
        }

        if (reference is { } r && double.IsFinite(r) && referenceSize > 0)
        {
            return Math.Clamp(r / referenceSize, 0, 1);
        }

        return null;
    }

    /// <summary>
    /// 算出一块可摆放区域. <paramref name="topReserved"/> / <paramref name="bottomReserved"/>
    /// 是顶栏与控制条占掉的带高；画面太小返回 null（这一帧不摆卡片）.
    /// </summary>
    internal static CommandDanmakuArea? GetArea(Size host, Rect picture, double topReserved, double bottomReserved)
    {
        if (!IsUsable(host))
        {
            return null;
        }

        var safe = FromEdges(EdgeMargin, Math.Max(0, topReserved) + EdgeMargin,
            host.Width - EdgeMargin, host.Height - Math.Max(0, bottomReserved) - EdgeMargin);
        if (safe.Width < MinAreaWidth || safe.Height <= 0)
        {
            return null;
        }

        var inner = FromEdges(
            Math.Max(picture.Left + EdgeMargin, safe.Left),
            Math.Max(picture.Top + EdgeMargin, safe.Top),
            Math.Min(picture.Right - EdgeMargin, safe.Right),
            Math.Min(picture.Bottom - EdgeMargin, safe.Bottom));

        // 竖屏 / 窄画面：坐标仍按画面算锚点，但卡片可以借用画面以外的空间.
        var bounds = inner.Width >= MinAreaWidth && inner.Height >= MinAreaHeight ? inner : safe;
        var width = Math.Round(Math.Clamp(bounds.Width * CardWidthFraction, CardMinWidth, CardMaxWidth));
        return new CommandDanmakuArea(picture, bounds, safe, Math.Min(width, bounds.Width));
    }

    /// <summary>
    /// 锚点策略：位置比例就是锚点比例 —— (0,0) 落在画面左上角、(1,1) 落在右下角，
    /// 中间的按比例插值，卡片永远不会被锚点推出画面.
    /// </summary>
    internal static Point GetCardOrigin(double x, double y, Rect picture, Size card)
        => new(picture.Left + (x * (picture.Width - card.Width)), picture.Top + (y * (picture.Height - card.Height)));

    /// <summary>把卡片挪回 <paramref name="bounds"/> 内（走最短方向）.</summary>
    internal static Point ClampOrigin(Point origin, Size card, Rect bounds)
        => new(
            Math.Clamp(origin.X, bounds.Left, Math.Max(bounds.Left, bounds.Right - card.Width)),
            Math.Clamp(origin.Y, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - card.Height)));

    /// <summary>
    /// 一张卡片的最终矩形：<paramref name="x"/> / <paramref name="y"/> 是归一化后的服务端坐标，
    /// 没有就贴底部（避开字幕带）；与 <paramref name="occupied"/> 里的矩形打架时上下挪一步；
    /// 挪不开返回 null（这一帧不显示）.
    /// </summary>
    internal static Rect? Place(double? x, double? y, Size card, CommandDanmakuArea area, IReadOnlyList<Rect> occupied)
    {
        if (!(card.Width > 0) || !(card.Height > 0))
        {
            return null;
        }

        for (var pass = 0; pass < 2; pass++)
        {
            var region = pass == 0 ? area.Bounds : area.Safe;
            if (pass == 1 && region == area.Bounds)
            {
                break;
            }

            if (card.Width > region.Width || card.Height > region.Height)
            {
                continue;
            }

            var origin = x is { } horizontal && y is { } vertical
                ? ClampOrigin(GetCardOrigin(horizontal, vertical, area.Picture, card), card, region)
                : GetDockedOrigin(card, area.Picture, region);

            if (Separate(new Rect(Math.Round(origin.X), Math.Round(origin.Y), card.Width, card.Height), region, occupied) is { } rect)
            {
                return rect;
            }
        }

        return null;
    }

    private static Point GetDockedOrigin(Size card, Rect picture, Rect region)
    {
        var bottom = Math.Min(region.Bottom, picture.Bottom - (picture.Height * DockedBottomInset));
        return new Point(region.Left, Math.Max(region.Top, bottom - card.Height));
    }

    private static Rect? Separate(Rect rect, Rect region, IReadOnlyList<Rect> occupied)
    {
        // 一步躲开一个障碍；两张卡片 + 一条提示的量级，几步足够.
        for (var step = 0; step <= occupied.Count + 1; step++)
        {
            var hit = FindOverlap(rect, occupied);
            if (hit is not { } other)
            {
                return rect;
            }

            var up = other.Top - CardGap - rect.Height;
            var down = other.Bottom + CardGap;
            var canUp = up >= region.Top;
            var canDown = down + rect.Height <= region.Bottom;
            if (!canUp && !canDown)
            {
                return null;
            }

            var top = canUp && (!canDown || rect.Top - up <= down - rect.Top) ? up : down;
            rect = new Rect(rect.Left, Math.Round(top), rect.Width, rect.Height);
        }

        return FindOverlap(rect, occupied) is null ? rect : null;
    }

    private static Rect? FindOverlap(Rect rect, IReadOnlyList<Rect> occupied)
    {
        for (var index = 0; index < occupied.Count; index++)
        {
            var other = occupied[index];
            if (rect.Left < other.Right + CardGap && other.Left < rect.Right + CardGap
                && rect.Top < other.Bottom + CardGap && other.Top < rect.Bottom + CardGap)
            {
                return other;
            }
        }

        return null;
    }

    private static Rect FromEdges(double left, double top, double right, double bottom)
        => new(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));

    private static bool IsUsable(Size size)
        => size.Width > 0 && size.Height > 0 && double.IsFinite(size.Width) && double.IsFinite(size.Height);
}
