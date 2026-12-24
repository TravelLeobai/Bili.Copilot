// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 弹幕文字样式（已限幅）：排轨度量（<c>MeasureDanmakuBatch</c>）与画布栅格
/// （<see cref="NativeDanmakuCanvas.GetOrCreateSpriteLocked"/>）共用同一份口径.
/// </summary>
/// <param name="FontFamily">字体族.</param>
/// <param name="FontScale">字号缩放（0.5–3）.</param>
/// <param name="IsBold">全局加粗.</param>
/// <param name="OutlineSize">描边宽度（0–8 DIP）.</param>
internal readonly record struct DanmakuTextStyle(
    string FontFamily,
    float FontScale,
    bool IsBold,
    float OutlineSize)
{
    /// <summary>默认字体族：跟随界面自定义拉丁字族.</summary>
    public static string DefaultFontFamily => BiliCopilot.UI.Services.UiFontService.LatinFamily;

    /// <summary>
    /// 从设置值规范化出样式（限幅与 <see cref="NativeDanmakuCanvas.SetStyle"/> 完全一致）.
    /// </summary>
    /// <param name="fontScale">字号缩放.</param>
    /// <param name="fontFamily">字体族.</param>
    /// <param name="isBold">全局加粗.</param>
    /// <param name="outlineSize">描边宽度.</param>
    /// <returns>规范化后的样式.</returns>
    public static DanmakuTextStyle Normalize(double fontScale, string? fontFamily, bool isBold, double outlineSize)
        => new(
            string.IsNullOrWhiteSpace(fontFamily) ? DefaultFontFamily : fontFamily!,
            (float)Math.Clamp(fontScale, 0.5d, 3d),
            isBold,
            (float)Math.Clamp(outlineSize, 0d, 8d));
}

/// <summary>
/// 一条弹幕文字的栅格位图度量（DIP）：位图尺寸与墨迹相对布局原点的偏移.
/// </summary>
/// <param name="Width">位图宽（LayoutBounds ∪ DrawBounds + 两侧留边，向上取整）.</param>
/// <param name="Height">位图高.</param>
/// <param name="InkX">并集左上角 X（相对文字布局原点）.</param>
/// <param name="InkY">并集左上角 Y.</param>
/// <param name="Margin">四周留边（描边宽 + 1 DIP 安全边）.</param>
internal readonly record struct DanmakuTextMetrics(
    float Width,
    float Height,
    float InkX,
    float InkY,
    float Margin);

/// <summary>
/// 弹幕文字度量的唯一实现：排轨与画布都从这里取字号、粗体、描边、位图尺寸，
/// 避免「按 A 排轨、按 B 栅格」导致的裁字与叠轨.
/// </summary>
internal static class DanmakuTextMeasurer
{
    /// <summary>基础字号缺失时的兜底.</summary>
    public const float DefaultBaseFontSize = 20f;

    /// <summary>最小实际字号（与画布栅格一致）.</summary>
    public const float MinFontSize = 8f;

    /// <summary>描边之外的 1 DIP 安全边（防字形被位图裁掉，不能缩小）.</summary>
    public const float OutlineSafetyMargin = 1f;

    /// <summary>
    /// 实际绘制字号：<paramref name="keepDefinedFontSize"/> 为 true 时不乘全局缩放，
    /// 否则乘缩放；最后不小于 <see cref="MinFontSize"/>.
    /// </summary>
    /// <param name="style">已规范化的样式.</param>
    /// <param name="baseFontSize">弹幕自带基础字号.</param>
    /// <param name="keepDefinedFontSize">是否保留自带字号.</param>
    /// <returns>实际字号（浮点，不取整）.</returns>
    public static float ResolveFontSize(DanmakuTextStyle style, float baseFontSize, bool keepDefinedFontSize)
    {
        var fontSize = baseFontSize > 0f ? baseFontSize : DefaultBaseFontSize;
        if (!keepDefinedFontSize)
        {
            fontSize *= style.FontScale;
        }

        return Math.Max(MinFontSize, fontSize);
    }

    /// <summary>实际是否加粗：单条指定优先，否则跟随全局.</summary>
    /// <param name="style">已规范化的样式.</param>
    /// <param name="isBold">单条加粗（null = 跟随全局）.</param>
    /// <returns>是否加粗.</returns>
    public static bool ResolveBold(DanmakuTextStyle style, bool? isBold)
        => isBold ?? style.IsBold;

    /// <summary>实际描边宽：不描边或描边设置 &lt;= 0 时为 0.</summary>
    /// <param name="style">已规范化的样式.</param>
    /// <param name="hasOutline">该条是否描边.</param>
    /// <returns>描边宽度（DIP）.</returns>
    public static float ResolveOutline(DanmakuTextStyle style, bool hasOutline)
        => hasOutline && style.OutlineSize > 0f ? style.OutlineSize : 0f;

    /// <summary>
    /// pakku 合并弹幕的字号放大系数：按 <c>log2(count)</c> 增长，封顶 <c>1.24</c>（+24%）.
    /// <c>count &lt;= 1</c> 时严格返回 <c>1.0</c>.
    /// </summary>
    public static float ResolveMergeFontScale(uint count)
        => ResolveMergeFontScale((float)count);

    /// <summary>
    /// 合并弹幕的连续字号系数：按实时重复计数 <c>log2(count)</c> 连续增长，
    /// 封顶 <c>1.24</c>；计数动画期间传入小数计数即可得到连续字号.
    /// </summary>
    public static float ResolveMergeFontScale(float count)
    {
        if (count <= 1f)
        {
            return 1f;
        }

        return 1f + Math.Min(0.24f, 0.06f * MathF.Log2(count));
    }

    /// <summary>
    /// pakku 合并弹幕的字重：以当前实际字重（含用户 wght 轴）为基准，
    /// 随重复计数连续加粗；2 条约 +150，之后按 log2 增长，封顶 +450 / 999.
    /// 不再被用户静态 wght 覆盖回固定值.
    /// </summary>
    public static Windows.UI.Text.FontWeight ResolveMergeFontWeight(bool bold, uint count)
        => ResolveMergeFontWeight(bold ? 700 : 400, (float)count);

    /// <summary>
    /// 基于指定基准字重（如用户设置的 wght 轴值）按重复计数加粗（离散计数入口）.
    /// </summary>
    public static Windows.UI.Text.FontWeight ResolveMergeFontWeight(int baseWeight, uint count)
        => ResolveMergeFontWeight(baseWeight, (float)count);

    /// <summary>
    /// 基于基准字重的连续合并字重：计数可变小数，wght 轴可逐帧插值.
    /// </summary>
    public static Windows.UI.Text.FontWeight ResolveMergeFontWeight(int baseWeight, float count)
        => new() { Weight = (ushort)Math.Clamp(MathF.Round(ResolveMergeWeight(baseWeight, count)), 1f, 999f) };

    /// <summary>
    /// 连续的合并字重数值（保留小数，供可变字体 wght 轴使用）.
    /// </summary>
    public static float ResolveMergeWeight(int baseWeight, float count)
    {
        var baseClamped = Math.Clamp((float)baseWeight, 1f, 999f);
        if (count <= 1f)
        {
            return baseClamped;
        }

        // log2 曲线：count 2 → +150，4 → +300，8 → +450，之后封顶 450.
        var boost = Math.Min(450f, 150f * MathF.Log2(count));
        return Math.Clamp(baseClamped + boost, 1f, 999f);
    }

    /// <summary>
    /// 静态/单一字重字体的后备加粗：字体没有 wght 轴、而且只有一个已装字重时，
    /// 用「同色轮廓描边」按目标字重差轻微外扩字形；多字重静态字体则走已装字重档位，不需要这一层.
    /// </summary>
    public static float ResolveSyntheticBold(string? family, int baseWeight, float desiredWeight)
    {
        if (desiredWeight <= baseWeight
            || BiliCopilot.UI.Toolkits.DirectWriteOpsz.HasWeightAxis(family))
        {
            return 0f;
        }

        var available = BiliCopilot.UI.Toolkits.DirectWriteOpsz.GetAvailableWeights(family);
        if (available.Length > 1)
        {
            return 0f;
        }

        return Math.Clamp((desiredWeight - baseWeight) * 0.003f, 0f, 1.2f);
    }

    /// <summary>
    /// 把期望字重落到指定字体实际有的字重上：取不低于期望值的最轻一档，没有更重的就取最重的；
    /// 测量（MeasureDanmakuBatch）与栅格（NativeDanmakuCanvas）都走这里，口径一致.
    /// </summary>
    public static Windows.UI.Text.FontWeight ResolveAvailableFontWeight(string? family, Windows.UI.Text.FontWeight desired)
    {
        var weight = BiliCopilot.UI.Toolkits.DirectWriteOpsz.ResolveAvailableWeight(family, desired.Weight);
        return weight == desired.Weight
            ? desired
            : new Windows.UI.Text.FontWeight { Weight = (ushort)weight };
    }

    /// <summary>
    /// 建 <see cref="CanvasTextFormat"/>：排轨度量与画布栅格必须用同一组格式参数
    /// （含 <see cref="CanvasDrawTextOptions.NoPixelSnap"/>）.
    /// </summary>
    /// <param name="style">已规范化的样式.</param>
    /// <param name="fontSize">实际字号（<see cref="ResolveFontSize"/> 的结果）.</param>
    /// <param name="bold">实际是否加粗（<see cref="ResolveBold"/> 的结果）.</param>
    /// <returns>新的文本格式（调用方负责 Dispose）.</returns>
    public static CanvasTextFormat CreateTextFormat(DanmakuTextStyle style, float fontSize, bool bold)
        => CreateTextFormat(
            style,
            fontSize,
            bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal);

    /// <summary>
    /// 建 <see cref="CanvasTextFormat"/>（指定字重，供 pakku 合并弹幕微调字重使用）.
    /// </summary>
    public static CanvasTextFormat CreateTextFormat(
        DanmakuTextStyle style,
        float fontSize,
        Windows.UI.Text.FontWeight fontWeight,
        double variationWeight = 0d,
        double variationWidth = 0d,
        float axisWeight = 0f)
    {
        var format = new CanvasTextFormat
        {
            // 默认拉丁字族先归一成带 opsz 轴的基名（Segoe UI Variable），其它字族原样.
            FontFamily = BiliCopilot.UI.Toolkits.OpticalSizeFont.ResolveBaseFamily(style.FontFamily),
            FontSize = fontSize,
            FontWeight = fontWeight,
            WordWrapping = CanvasWordWrapping.NoWrap,
            HorizontalAlignment = CanvasHorizontalAlignment.Left,
            VerticalAlignment = CanvasVerticalAlignment.Top,
            Options = CanvasDrawTextOptions.NoPixelSnap,
        };

        // 优先用 IDWriteTextFormat3::SetFontAxisValues 写 wght + opsz 轴（可变字体直接按轴调字重与光学尺寸）.
        // axisWeight 是连续的合并字重（可带小数）；static/单字重字体没有 wght 轴，则退回 fontWeight 选静态面.
        var effectiveWeight = axisWeight > 0f ? axisWeight : (float)fontWeight.Weight;
        if (variationWeight > 0d && double.IsFinite(variationWeight))
        {
            effectiveWeight = Math.Max(effectiveWeight, (float)variationWeight);
        }
        var widthValue = variationWidth > 0d && double.IsFinite(variationWidth)
            ? (float)variationWidth
            : 0f;
        var axesApplied = BiliCopilot.UI.Toolkits.DirectWriteOpsz.TryApplyFontAxes(
            format,
            style.FontFamily,
            fontSize,
            effectiveWeight,
            widthValue);

        // 没有任何可写轴（静态字体）或写轴失败：退回命名实例选面（Segoe UI Variable Small/Text/Display），
        // 字重由 FontWeight 属性在静态字重里挑最近的一档.
        if (!axesApplied)
        {
            format.FontFamily = BiliCopilot.UI.Toolkits.OpticalSizeFont.ResolveFamily(style.FontFamily, fontSize);
        }

        return format;
    }

    /// <summary>
    /// 合并角标（×N）专用文本格式：不再写死拉丁小字面/opsz 8，和正文共用弹幕字体族、
    /// 字号、字体轴与合并后的字重，保证数字跟着弹幕字体和重复数量一起变.
    /// </summary>
    public static CanvasTextFormat CreateBadgeTextFormat(
        DanmakuTextStyle style,
        float fontSize,
        Windows.UI.Text.FontWeight fontWeight,
        double variationWeight = 0d,
        double variationWidth = 0d,
        float axisWeight = 0f)
    {
        var format = new CanvasTextFormat
        {
            FontFamily = BiliCopilot.UI.Toolkits.OpticalSizeFont.ResolveBaseFamily(style.FontFamily),
            FontSize = fontSize,
            FontWeight = fontWeight,
            WordWrapping = CanvasWordWrapping.NoWrap,
            HorizontalAlignment = CanvasHorizontalAlignment.Left,
            VerticalAlignment = CanvasVerticalAlignment.Top,
            Options = CanvasDrawTextOptions.NoPixelSnap,
        };

        var effectiveWeight = axisWeight > 0f ? axisWeight : (float)fontWeight.Weight;
        if (variationWeight > 0d && double.IsFinite(variationWeight))
        {
            effectiveWeight = Math.Max(effectiveWeight, (float)variationWeight);
        }

        var widthValue = variationWidth > 0d && double.IsFinite(variationWidth)
            ? (float)variationWidth
            : 0f;
        var applied = BiliCopilot.UI.Toolkits.DirectWriteOpsz.TryApplyFontAxes(
            format,
            style.FontFamily,
            fontSize,
            effectiveWeight,
            widthValue);
        if (!applied)
        {
            format.FontFamily = BiliCopilot.UI.Toolkits.OpticalSizeFont.ResolveFamily(style.FontFamily, fontSize);
        }

        return format;
    }

    /// <summary>
    /// 测量「正文 + 独立角标」两段布局的合并位图框；角标基线对齐到正文基线，
    /// 返回的 badgeOffsetX/Y 是角标布局原点相对正文布局原点的偏移.
    /// </summary>
    public static DanmakuTextMetrics MeasureWithBadge(
        CanvasTextLayout main,
        CanvasTextLayout badge,
        float outline,
        out float badgeOffsetX,
        out float badgeOffsetY)
    {
        var mainBounds = main.LayoutBounds;
        var mainDraw = main.DrawBounds;
        var badgeBounds = badge.LayoutBounds;
        var badgeDraw = badge.DrawBounds;

        var mainBaseline = main.LineMetrics.Length > 0 ? (float)main.LineMetrics[0].Baseline : 0f;
        var badgeBaseline = badge.LineMetrics.Length > 0 ? (float)badge.LineMetrics[0].Baseline : 0f;
        badgeOffsetX = (float)mainBounds.Width;
        badgeOffsetY = mainBaseline - badgeBaseline;

        var mainMinX = (float)Math.Min(mainBounds.X, mainDraw.X);
        var mainMinY = (float)Math.Min(mainBounds.Y, mainDraw.Y);
        var mainMaxX = (float)Math.Max(mainBounds.X + mainBounds.Width, mainDraw.X + mainDraw.Width);
        var mainMaxY = (float)Math.Max(mainBounds.Y + mainBounds.Height, mainDraw.Y + mainDraw.Height);
        var badgeMinX = ((float)Math.Min(badgeBounds.X, badgeDraw.X)) + badgeOffsetX;
        var badgeMinY = ((float)Math.Min(badgeBounds.Y, badgeDraw.Y)) + badgeOffsetY;
        var badgeMaxX = ((float)Math.Max(badgeBounds.X + badgeBounds.Width, badgeDraw.X + badgeDraw.Width)) + badgeOffsetX;
        var badgeMaxY = ((float)Math.Max(badgeBounds.Y + badgeBounds.Height, badgeDraw.Y + badgeDraw.Height)) + badgeOffsetY;

        var minX = (float)Math.Min(mainMinX, badgeMinX);
        var minY = (float)Math.Min(mainMinY, badgeMinY);
        var maxX = (float)Math.Max(mainMaxX, badgeMaxX);
        var maxY = (float)Math.Max(mainMaxY, badgeMaxY);
        var margin = outline + OutlineSafetyMargin;
        var width = Math.Max(1f, (float)Math.Ceiling(maxX - minX + (2 * margin)));
        var height = Math.Max(1f, (float)Math.Ceiling(maxY - minY + (2 * margin)));
        return new DanmakuTextMetrics(width, height, minX, minY, margin);
    }

    /// <summary>
    /// 按 LayoutBounds 与 DrawBounds 的并集计算位图框，再在四周各留
    /// 「描边宽 + 1 DIP」安全边并向上取整.
    /// </summary>
    /// <param name="layout">已按 <see cref="CreateTextFormat(DanmakuTextStyle, float, bool)"/> 建好的文本布局.</param>
    /// <param name="outline">实际描边宽（<see cref="ResolveOutline"/> 的结果）.</param>
    /// <returns>位图度量.</returns>
    public static DanmakuTextMetrics Measure(CanvasTextLayout layout, float outline)
    {
        var bounds = layout.LayoutBounds;
        var draw = layout.DrawBounds;
        var minX = (float)Math.Min(bounds.X, draw.X);
        var minY = (float)Math.Min(bounds.Y, draw.Y);
        var maxX = (float)Math.Max(bounds.X + bounds.Width, draw.X + draw.Width);
        var maxY = (float)Math.Max(bounds.Y + bounds.Height, draw.Y + draw.Height);
        var margin = outline + OutlineSafetyMargin;
        var width = Math.Max(1f, (float)Math.Ceiling(maxX - minX + (2 * margin)));
        var height = Math.Max(1f, (float)Math.Ceiling(maxY - minY + (2 * margin)));
        return new DanmakuTextMetrics(width, height, minX, minY, margin);
    }
}
