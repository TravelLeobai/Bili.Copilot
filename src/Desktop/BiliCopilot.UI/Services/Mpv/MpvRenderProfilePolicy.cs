// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;

namespace BiliCopilot.UI.Services.Mpv;

internal readonly record struct RenderAdapterInfo(bool QuerySucceeded, uint VendorId, ulong DedicatedVideoMemory)
{
    public ulong DedicatedMebibytes => DedicatedVideoMemory / (1024 * 1024);
}

internal readonly record struct RenderProfileDecision(bool UseFast, string Reason);

/// <summary>
/// mpv 内置渲染配置（high-quality / fast / auto）的纯决策策略，直接复用
/// <see cref="MpvGpuAdapterPolicy"/> 与 <see cref="GpuMonitor.Adapters"/> 的真实 DXGI 适配器信息.
/// </summary>
internal static class MpvRenderProfilePolicy
{
    internal const ulong WeakGpuMemoryThreshold = 1536UL * 1024 * 1024;
    private const uint MicrosoftVendorId = 0x1414;

    internal static string? NormalizeAdapterPreference(string? adapterName)
        => MpvGpuAdapterPolicy.NormalizeAdapterPreference(adapterName);

    internal static RenderAdapterInfo ToRenderAdapterInfo(GpuAdapter adapter)
        => new(true, adapter.VendorId, adapter.DedicatedVideoMemory > 0 ? (ulong)adapter.DedicatedVideoMemory : 0UL);

    internal static RenderAdapterInfo ResolveAdapterInfo(MpvGpuAdapterPlan plan, IReadOnlyList<GpuAdapter> adapters)
    {
        if (plan.Adapter is { } matched)
        {
            return ToRenderAdapterInfo(matched);
        }

        if (adapters is null || adapters.Count == 0)
        {
            return default;
        }

        for (var i = 0; i < adapters.Count; i++)
        {
            var candidate = adapters[i];
            if (!IsSoftwareAdapter(candidate))
            {
                return ToRenderAdapterInfo(candidate);
            }
        }

        return ToRenderAdapterInfo(adapters[0]);
    }

    internal static RenderProfileDecision Decide(MpvBuiltInProfile setting, RenderAdapterInfo adapter, bool hasCustomConfig = false)
    {
        if (hasCustomConfig || setting != MpvBuiltInProfile.Auto)
        {
            return new(!hasCustomConfig && setting == MpvBuiltInProfile.Fast, "manual");
        }

        if (!adapter.QuerySucceeded)
        {
            return new(false, "query-failed");
        }

        if (adapter.VendorId == MicrosoftVendorId)
        {
            return new(true, "software");
        }

        return adapter.DedicatedVideoMemory < WeakGpuMemoryThreshold
            ? new(true, "weak-gpu")
            : new(false, "capable-gpu");
    }

    internal static int ToComboBoxIndex(MpvBuiltInProfile setting)
        => setting switch
        {
            MpvBuiltInProfile.HighQuality => 1,
            MpvBuiltInProfile.Fast => 2,
            _ => 0,
        };

    internal static MpvBuiltInProfile FromComboBoxIndex(int index)
        => index switch
        {
            1 => MpvBuiltInProfile.HighQuality,
            2 => MpvBuiltInProfile.Fast,
            _ => MpvBuiltInProfile.Auto,
        };

    private static bool IsSoftwareAdapter(GpuAdapter adapter)
        => adapter.VendorId == MicrosoftVendorId
            || adapter.Name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase);
}
