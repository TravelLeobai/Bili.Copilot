// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 补帧档位的硬约束：输出帧率上限 60，源已经是高帧率时不给补帧入口.
/// <para>
/// 规则（按用户口径）：
/// 24/25fps → 2× 与 3×（48/72、50/75，这两档是明确要保留的）；
/// 30fps → 只有 2×（正好 60）；
/// 源 ≥ 60fps → 整个帧插值菜单不显示；
/// 其它帧率 → 只放行输出不超过 60 的倍数，超了就没有档位.
/// </para>
/// </summary>
internal static class FrameInterpolationLimits
{
    /// <summary>输出帧率上限. 30fps 源的 2× 正好压在这条线上.</summary>
    internal const double MaxOutputFps = 60.0;

    /// <summary>源帧率到这个值以上就认为「已经是高帧率」，不提供补帧.</summary>
    internal const double HighFrameRateThreshold = 59.5;

    private static readonly FrameInterpolationFactor[] LowFpsFactors = [FrameInterpolationFactor.X1_5, FrameInterpolationFactor.X2, FrameInterpolationFactor.X3];
    private static readonly FrameInterpolationFactor[] StandardFactors = [FrameInterpolationFactor.X1_5, FrameInterpolationFactor.X2];
    private static readonly FrameInterpolationFactor[] MidHighFactors = [FrameInterpolationFactor.X1_5];
    private static readonly FrameInterpolationFactor[] NoFactors = [];

    /// <summary>源帧率未知时按「只给 2×」处理：宁可少给档位，也别让用户点到跑不动的组合.</summary>
    internal static IReadOnlyList<FrameInterpolationFactor> GetAllowedFactors(double sourceFps)
    {
        if (sourceFps >= HighFrameRateThreshold)
        {
            return NoFactors;
        }

        if (sourceFps <= 0)
        {
            return StandardFactors;
        }

        // 24 / 25：明确保留 2× 与 3×
        if (sourceFps is >= 22.5 and <= 26.5)
        {
            return LowFpsFactors;
        }

        // 30 上下：只有 2×（30×2=60，正好卡在上限）
        if (sourceFps is > 26.5 and <= 31.5)
        {
            return StandardFactors;
        }

        // 其它（如 40~50fps）：先看 2×，不行再看 1.5× 是否不超过 60
        if (sourceFps * 2 <= MaxOutputFps)
        {
            return StandardFactors;
        }

        if (sourceFps * 1.5 <= MaxOutputFps)
        {
            return MidHighFactors;
        }

        return NoFactors;
    }

    /// <summary>这个源帧率下该不该把整个「帧插值」菜单藏起来.</summary>
    internal static bool ShouldHideMenu(double sourceFps)
        => sourceFps >= HighFrameRateThreshold || GetAllowedFactors(sourceFps).Count == 0;

    /// <summary>把用户选的倍数收进允许集合；不允许时返回 null.</summary>
    internal static FrameInterpolationFactor? Clamp(double sourceFps, FrameInterpolationFactor factor)
    {
        var allowed = GetAllowedFactors(sourceFps);
        if (allowed.Contains(factor))
        {
            return factor;
        }

        return allowed.Count == 0 ? null : allowed[^1];
    }

    internal static double OutputFps(double sourceFps, FrameInterpolationFactor factor)
        => sourceFps * factor switch
        {
            FrameInterpolationFactor.X1_5 => 1.5,
            FrameInterpolationFactor.X2 => 2,
            FrameInterpolationFactor.X3 => 3,
            _ => 4,
        };
}
