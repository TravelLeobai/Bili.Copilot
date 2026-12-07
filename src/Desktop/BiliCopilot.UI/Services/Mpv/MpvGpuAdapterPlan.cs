// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using Richasy.MpvKernel.Core.Enums;

namespace BiliCopilot.UI.Services.Mpv;

/// <summary>
/// 一次播放实例的 GPU 适配器计划：把设置里的适配器选项落到 <see cref="GpuMonitor"/> 枚举出来的
/// 真实 DXGI 适配器上，再决定这次 mpv 该下发 <c>--d3d11-adapter</c> 还是 <c>--vulkan-device</c>.
/// <para>
/// 为什么只认 <see cref="GpuMonitor"/>：LUID 是解码、DirectML、PDH 计数器之间唯一可靠的共同标识，
/// 适配器序号在混合显卡机器上会骗人（见 GpuMonitor 的类注释）。设置里存的是 DXGI 描述名
/// （下拉框本来就来自同一份枚举），解析时先按 LUID 精确匹配（允许 <c>luid:</c> 前缀），
/// 再退回描述名精确匹配；两个都不命中就按「跟随 mpv 默认」处理并把
/// <see cref="AdapterMatched"/> 置 false —— 不把过期/手打的字符串硬塞给 mpv，
/// 因为 mpv 找不到名字会静默退回 0 号适配器，日志里看不出差别.
/// </para>
/// <para>
/// RIFE 不另选设备：<c>vf_rife</c> 的 D3D11 侧直接吃 VO 的 device（零拷贝的前提），
/// 所以钉住 mpv 的适配器等于同时钉住 RIFE 的 <c>d3d11-luid</c>；DirectML 侧的 device_id
/// 仍由补帧菜单的「设备 N」决定，两边不一致时 FrameInterpolationService 会用回执里的
/// <c>gpu-luid</c> / <c>d3d11-luid</c> 报出来.
/// </para>
/// </summary>
/// <param name="GpuApi">这次 client 的 gpu-api；自定义配置或 Custom 解码为 null（交给用户的 mpv.conf）.</param>
/// <param name="Adapter">解析到的真实适配器（含 LUID）；未指定或没命中为 null.</param>
/// <param name="EffectiveD3D11Adapter">要下发的 <c>--d3d11-adapter</c> 值；不属于 D3D11 或未命中为 null.</param>
/// <param name="EffectiveVulkanDevice">要下发的 <c>--vulkan-device</c> 值；不属于 Vulkan 或未命中为 null.</param>
/// <param name="WasPreferredRequested">用户是否在设置里指定了适配器（"Auto"/空白不算）.</param>
/// <param name="AdapterMatched">指定的适配器是否在 DXGI 枚举里找到了.</param>
internal readonly record struct MpvGpuAdapterPlan(
    GpuApiType? GpuApi,
    GpuAdapter? Adapter,
    string? EffectiveD3D11Adapter,
    string? EffectiveVulkanDevice,
    bool WasPreferredRequested,
    bool AdapterMatched)
{
    /// <summary>这次实际下发的是哪一路选择器，给日志用.</summary>
    internal string AppliedTarget => EffectiveD3D11Adapter is not null
        ? "d3d11"
        : EffectiveVulkanDevice is not null
            ? "vulkan"
            : "none";
}

/// <summary>
/// 适配器选择规则：解码模式 → gpu-api，设置值 → 真实 DXGI 适配器 → 下发的选项值.
/// 纯函数，唯一的设备枚举入口是 <see cref="GpuMonitor.Adapters"/>.
/// </summary>
internal static class MpvGpuAdapterPolicy
{
    private const uint MicrosoftVendorId = 0x1414;

    /// <summary>解码模式 → 这次 client 的 gpu-api.</summary>
    /// <param name="decodeType">用户选的解码模式.</param>
    /// <param name="hasCustomConfig">是否在用自定义 mpv.conf（此时不改用户的链）.</param>
    internal static GpuApiType? ResolveGpuApi(PreferDecodeType decodeType, bool hasCustomConfig)
    {
        if (hasCustomConfig || decodeType == PreferDecodeType.Custom)
        {
            return null;
        }

        return decodeType == PreferDecodeType.Vulkan ? GpuApiType.Vulkan : GpuApiType.D3D11;
    }

    /// <summary>设置值归一化：空白与 "Auto" 都表示「不指定」，其余去掉首尾空白.</summary>
    /// <param name="adapterName">设置里读出来的原始值.</param>
    internal static string? NormalizeAdapterPreference(string? adapterName)
    {
        if (string.IsNullOrWhiteSpace(adapterName))
        {
            return null;
        }

        var trimmed = adapterName.Trim();
        return string.Equals(trimmed, "Auto", StringComparison.OrdinalIgnoreCase) ? null : trimmed;
    }

    /// <summary>当前 gpu-api 下用户在设置里指定的适配器；未指定返回 null.</summary>
    /// <param name="decodeType">用户选的解码模式.</param>
    /// <param name="hasCustomConfig">是否在用自定义 mpv.conf.</param>
    /// <param name="d3d11AdapterName">D3D11 适配器设置.</param>
    /// <param name="vulkanDeviceName">Vulkan 设备设置.</param>
    internal static string? SelectPreferredAdapterName(
        PreferDecodeType decodeType,
        bool hasCustomConfig,
        string? d3d11AdapterName,
        string? vulkanDeviceName)
        => ResolveGpuApi(decodeType, hasCustomConfig) switch
        {
            GpuApiType.D3D11 => NormalizeAdapterPreference(d3d11AdapterName),
            GpuApiType.Vulkan => NormalizeAdapterPreference(vulkanDeviceName),
            _ => null,
        };

    /// <summary>解析出这次的适配器计划.</summary>
    /// <param name="decodeType">用户选的解码模式.</param>
    /// <param name="hasCustomConfig">是否在用自定义 mpv.conf.</param>
    /// <param name="d3d11AdapterName">D3D11 适配器设置.</param>
    /// <param name="vulkanDeviceName">Vulkan 设备设置.</param>
    internal static MpvGpuAdapterPlan Resolve(
        PreferDecodeType decodeType,
        bool hasCustomConfig,
        string? d3d11AdapterName,
        string? vulkanDeviceName)
    {
        var gpuApi = ResolveGpuApi(decodeType, hasCustomConfig);
        var preferred = SelectPreferredAdapterName(decodeType, hasCustomConfig, d3d11AdapterName, vulkanDeviceName);
        var matched = preferred is null ? null : FindAdapter(preferred);
        var effectiveName = matched is null ? null : matched.Name.Trim();

        return new MpvGpuAdapterPlan(
            gpuApi,
            matched,
            gpuApi == GpuApiType.D3D11 ? effectiveName : null,
            gpuApi == GpuApiType.Vulkan ? effectiveName : null,
            WasPreferredRequested: preferred is not null,
            AdapterMatched: matched is not null);
    }

    /// <summary>LUID 优先、描述名兜底；软件适配器（Basic Render Driver）不算命中.</summary>
    /// <param name="preference">已归一化的设置值.</param>
    private static GpuAdapter? FindAdapter(string preference)
    {
        foreach (var adapter in GpuMonitor.Adapters)
        {
            if (!IsSoftwareAdapter(adapter) && adapter.MatchesLuidText(preference))
            {
                return adapter;
            }
        }

        foreach (var adapter in GpuMonitor.Adapters)
        {
            if (!IsSoftwareAdapter(adapter)
                && string.Equals(adapter.Name.Trim(), preference, StringComparison.OrdinalIgnoreCase))
            {
                return adapter;
            }
        }

        return null;
    }

    private static bool IsSoftwareAdapter(GpuAdapter adapter)
        => adapter.VendorId == MicrosoftVendorId
            || adapter.Name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase);
}