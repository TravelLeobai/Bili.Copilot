// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// 光学尺寸（opsz）选面：Segoe UI Variable 按字号提供 Small / Text / Display 三个命名实例
/// （对应光学尺寸轴上的小字 micro、正文、大字 display）.
/// 小字号尽量用 Small、大字号尽量用 Display，中间用 Text；其它字体（含中文）原样返回.
/// 若系统里没有这些命名实例，字体回退会落到系统默认字体，不影响其它字体使用.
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

    /// <summary>
    /// 按字号给 Segoe UI Variable 挑光学尺寸命名实例；非默认拉丁字族原样返回.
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
}
