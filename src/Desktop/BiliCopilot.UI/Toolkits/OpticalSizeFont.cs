// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// 光学尺寸（opsz）选面.
/// <para>
/// Segoe UI Variable（opsz 8–36pt）在 Windows 上暴露为三个命名实例：Small / Text / Display，
/// 按字号挑最合适的那个即可（小字用 Small、大字用 Display）.
/// </para>
/// <para>
/// 其余带 opsz 轴的字体（如本机实测的 vivo Sans SC VF：wght 100–850（默认 400）、opsz 10–22（默认 16）；
/// 官方档位 Micro ≤10sp / Text 16sp / Display ≥22sp，中间连续插值）没有光学尺寸命名实例，
/// 直接保留原始族名，由 DirectWrite 的自动光学尺寸按字号写 opsz 轴；
/// 没有 opsz 轴的字体（Microsoft YaHei UI 等）同样原样返回，不依赖轴值也不会失败.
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

    /// <summary>vivo Sans SC VF 的 opsz 轴下限（Micro 档，≤10sp）.</summary>
    public const double VivoOpticalMicro = 10d;

    /// <summary>vivo Sans SC VF 的 opsz 轴默认值（Text 档，16sp）.</summary>
    public const double VivoOpticalText = 16d;

    /// <summary>vivo Sans SC VF 的 opsz 轴上限（Display 档，≥22sp）.</summary>
    public const double VivoOpticalDisplay = 22d;

    /// <summary>未知字族的 opsz 兜底下限（按 OpenType 常见范围 8–36）.</summary>
    public const double GenericMinOpsz = 8d;

    /// <summary>未知字族的 opsz 兜底上限.</summary>
    public const double GenericMaxOpsz = 36d;

    private const double SegoeOpticalMinPt = 8d;
    private const double SegoeOpticalMaxPt = 36d;

    private static readonly string[] ChineseOpticalFamilies =
    [
        "vivo Sans SC VF",
        "vivo Sans EN VF0423",
    ];

    /// <summary>是否属于默认拉丁字族（空 / Segoe UI / Segoe UI Variable）.</summary>
    public static bool IsDefaultLatin(string? family)
        => string.IsNullOrWhiteSpace(family)
            || family.Equals("Segoe UI", StringComparison.OrdinalIgnoreCase)
            || family.Equals("Segoe UI Variable", StringComparison.OrdinalIgnoreCase)
            || family.Equals(DefaultLatinFamily, StringComparison.OrdinalIgnoreCase);

    /// <summary>是否已知带 opsz 轴的字族.</summary>
    public static bool HasOpticalAxis(string? family)
    {
        if (string.IsNullOrWhiteSpace(family))
        {
            return false;
        }

        var name = family.Trim();
        if (IsDefaultLatin(name))
        {
            return true;
        }

        foreach (var item in ChineseOpticalFamilies)
        {
            if (name.Equals(item, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 按字号算应该给 opsz 轴的值；没有 opsz 轴的字体返回 null（调用方应原样用族名）.
    /// <para>Segoe UI Variable：opsz 按 pt 解释（1 DIP = 0.75pt），范围 8–36.</para>
    /// <para>vivo Sans SC VF：opsz = clamp(字号DIP, 10, 22)，即 ≤10 Micro / 16 Text / ≥22 Display，中间线性.</para>
    /// </summary>
    public static double? ResolveOpsz(string? family, double fontSize)
    {
        if (!double.IsFinite(fontSize) || fontSize <= 0)
        {
            return null;
        }

        var name = family?.Trim();
        if (string.IsNullOrEmpty(name) || IsDefaultLatin(name))
        {
            return Math.Clamp(fontSize * 0.75d, SegoeOpticalMinPt, SegoeOpticalMaxPt);
        }

        foreach (var item in ChineseOpticalFamilies)
        {
            if (name.Equals(item, StringComparison.OrdinalIgnoreCase))
            {
                return Math.Clamp(fontSize, VivoOpticalMicro, VivoOpticalDisplay);
            }
        }

        return null;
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
