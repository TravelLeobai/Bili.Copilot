// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// 光学尺寸（opsz）选面.
/// <para>
/// Segoe UI Variable（opsz 8–36pt）在 Windows 上暴露为三个命名实例：Small / Text / Display，
/// 按字号挑最合适的那个即可（小字用 Small、大字用 Display）.
/// </para>
/// <para>
/// 其它带 opsz 轴的字体不写死名单：每次经 DirectWrite 查字族的 opsz 轴范围（IDWriteFontFace5 → IDWriteFontResource），
/// 按字号换算成轴值交给 DirectWriteOpsz 写入；没有 opsz 轴的字体原样返回，不依赖轴值也不会失败.
/// </para>
/// </summary>
internal static class OpticalSizeFont
{
    /// <summary>默认拉丁字族.</summary>
    public const string DefaultLatinFamily = "Segoe UI Variable";

    /// <summary>小字光学面（micro）.</summary>
    public const string SmallFamily = "Segoe UI Variable Small";

    /// <summary>正文光学面.</summary>
    public const string TextFamily = "Segoe UI Variable Text";

    /// <summary>大字光学面（display）.</summary>
    public const string DisplayFamily = "Segoe UI Variable Display";

    /// <summary>低于此字号（DIP）用 Small（micro）面.</summary>
    public const double SmallMaxSize = 13d;

    /// <summary>高于此字号（DIP）用 Display 面.</summary>
    public const double DisplayMinSize = 28d;

    /// <summary>是否属于默认拉丁字族（空 / Segoe UI / Segoe UI Variable）.</summary>
    public static bool IsDefaultLatin(string? family)
        => string.IsNullOrWhiteSpace(family)
            || family.Equals("Segoe UI", StringComparison.OrdinalIgnoreCase)
            || family.Equals("Segoe UI Variable", StringComparison.OrdinalIgnoreCase)
            || family.Equals(DefaultLatinFamily, StringComparison.OrdinalIgnoreCase);

    /// <summary>字族是否带可变 opsz 轴（每次都用 DirectWrite 实测，不写死名单）. </summary>
    public static bool HasOpticalAxis(string? family)
        => DirectWriteOpsz.GetOpticalAxisRange(ResolveBaseFamily(family)).HasValue;

    /// <summary>
    /// 按字号算应该给 opsz 轴的值：字号 DIP→pt（×0.75），再 clamp 到该字族 DirectWrite 报的 opsz 轴范围；
    /// 没有 opsz 轴的字体返回 null（调用方应原样用族名）.
    /// </summary>
    public static double? ResolveOpsz(string? family, double fontSize)
    {
        if (!double.IsFinite(fontSize) || fontSize <= 0)
        {
            return null;
        }

        var range = DirectWriteOpsz.GetOpticalAxisRange(ResolveBaseFamily(family));
        if (!range.HasValue)
        {
            return null;
        }

        return Math.Clamp(fontSize * 0.75d, range.Value.Min, range.Value.Max);
    }

    /// <summary>
    /// 按字号选面：默认拉丁族给 Segoe UI Variable 的光学尺寸命名实例；
    /// 其它字体（含带 opsz 轴的中文字族与没有 opsz 轴的字体）原样返回，靠系统/字体自身的回退.
    /// </summary>
    public static string ResolveFamily(string? family, double fontSize)
    {
        if (!IsDefaultLatin(family))
        {
            return string.IsNullOrWhiteSpace(family) ? DefaultLatinFamily : family!;
        }

        if (!double.IsFinite(fontSize) || fontSize <= 0)
        {
            return DefaultLatinFamily;
        }

        return fontSize <= SmallMaxSize ? SmallFamily
            : fontSize >= DisplayMinSize ? DisplayFamily
            : TextFamily;
    }

    /// <summary>把默认拉丁字族/空值归一成可以带 opsz 轴的基名（"Segoe UI Variable"），其它字族原样返回.</summary>
    public static string ResolveBaseFamily(string? family)
        => IsDefaultLatin(family) ? DefaultLatinFamily : family!.Trim();

    /// <summary>字体链（如 "Segoe UI Variable, vivo Sans SC VF"）逐段按字号选面，空段丢弃.</summary>
    public static string ResolveFamilyChain(string? familyList, double fontSize)
    {
        if (string.IsNullOrWhiteSpace(familyList))
        {
            return ResolveFamily(familyList, fontSize);
        }

        var parts = familyList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return ResolveFamily(familyList, fontSize);
        }

        if (parts.Length == 1)
        {
            return ResolveFamily(parts[0], fontSize);
        }

        return string.Join(", ", parts.Select(part => ResolveFamily(part, fontSize)));
    }
}
