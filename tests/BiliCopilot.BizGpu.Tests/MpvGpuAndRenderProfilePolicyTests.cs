// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Mpv;
using Richasy.MpvKernel.Core.Enums;
using Xunit;

namespace BiliCopilot.BizGpu.Tests;

public sealed class MpvGpuAndRenderProfilePolicyTests
{
    private const uint NvidiaVendorId = 0x10DE;
    private const uint IntelVendorId = 0x8086;
    private const uint MicrosoftVendorId = 0x1414;
    private const long Gibibyte = 1024L * 1024 * 1024;

    [Theory]
    [InlineData(PreferDecodeType.Auto, false, GpuApiType.D3D11)]
    [InlineData(PreferDecodeType.D3D11, false, GpuApiType.D3D11)]
    [InlineData(PreferDecodeType.D3D12, false, GpuApiType.D3D11)]
    [InlineData(PreferDecodeType.NVDEC, false, GpuApiType.D3D11)]
    [InlineData(PreferDecodeType.Vulkan, false, GpuApiType.Vulkan)]
    [InlineData(PreferDecodeType.Custom, false, null)]
    [InlineData(PreferDecodeType.D3D11, true, null)]
    public void ResolveGpuApi_MapsDecodeModesCorrectly(PreferDecodeType decodeType, bool hasCustomConfig, GpuApiType? expected)
    {
        var actual = MpvGpuAdapterPolicy.ResolveGpuApi(decodeType, hasCustomConfig);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("Auto", null)]
    [InlineData(" auto ", null)]
    [InlineData("  NVIDIA GeForce RTX 4080  ", "NVIDIA GeForce RTX 4080")]
    public void NormalizeAdapterPreference_HandlesAutoAndWhitespace(string? raw, string? expected)
    {
        Assert.Equal(expected, MpvGpuAdapterPolicy.NormalizeAdapterPreference(raw));
    }

    [Fact]
    public void SelectPreferredAdapterName_SelectsMatchingApiPreference()
    {
        Assert.Equal(
            "Intel UHD Graphics",
            MpvGpuAdapterPolicy.SelectPreferredAdapterName(PreferDecodeType.D3D11, false, " Intel UHD Graphics ", "RTX 4070"));
        Assert.Equal(
            "RTX 4070",
            MpvGpuAdapterPolicy.SelectPreferredAdapterName(PreferDecodeType.Vulkan, false, "Intel UHD Graphics", " RTX 4070 "));
        Assert.Null(MpvGpuAdapterPolicy.SelectPreferredAdapterName(PreferDecodeType.Custom, false, "Intel UHD Graphics", "RTX 4070"));
        Assert.Null(MpvGpuAdapterPolicy.SelectPreferredAdapterName(PreferDecodeType.D3D11, true, "Intel UHD Graphics", "RTX 4070"));
    }

    [Fact]
    public void ResolveAdapterInfo_PrefersMatchedPlanAdapterOverFallbackList()
    {
        var weakIgpus = new GpuAdapter(1, 0, "Intel(R) UHD Graphics", IntelVendorId, 512 * 1024 * 1024, 4 * Gibibyte);
        var strongDiscrete = new GpuAdapter(2, 0, "NVIDIA GeForce RTX 4080", NvidiaVendorId, 16 * Gibibyte, 8 * Gibibyte);
        var plan = new MpvGpuAdapterPlan(GpuApiType.D3D11, strongDiscrete, strongDiscrete.Name, null, true, true);

        var info = MpvRenderProfilePolicy.ResolveAdapterInfo(plan, [weakIgpus, strongDiscrete]);

        Assert.True(info.QuerySucceeded);
        Assert.Equal(NvidiaVendorId, info.VendorId);
        Assert.Equal(16UL * 1024, info.DedicatedMebibytes);
    }

    [Fact]
    public void ResolveAdapterInfo_SkipsSoftwareAdapterWhenNoMatchedAdapter()
    {
        var basicRender = new GpuAdapter(1, 0, "Microsoft Basic Render Driver", MicrosoftVendorId, 0, 4 * Gibibyte);
        var discrete = new GpuAdapter(2, 0, "NVIDIA GeForce RTX 3060", NvidiaVendorId, 12 * Gibibyte, 8 * Gibibyte);
        var plan = new MpvGpuAdapterPlan(GpuApiType.D3D11, null, null, null, false, false);

        var info = MpvRenderProfilePolicy.ResolveAdapterInfo(plan, [basicRender, discrete]);

        Assert.True(info.QuerySucceeded);
        Assert.Equal(NvidiaVendorId, info.VendorId);
        Assert.Equal(12UL * 1024, info.DedicatedMebibytes);
    }

    [Fact]
    public void ResolveAdapterInfo_EmptyAdaptersReturnsFailedQuery()
    {
        var plan = new MpvGpuAdapterPlan(GpuApiType.D3D11, null, null, null, false, false);
        var info = MpvRenderProfilePolicy.ResolveAdapterInfo(plan, []);

        Assert.False(info.QuerySucceeded);
    }

    [Theory]
    [InlineData(MpvBuiltInProfile.HighQuality, true, NvidiaVendorId, 256UL, false, false, "manual")]
    [InlineData(MpvBuiltInProfile.Fast, true, NvidiaVendorId, 8192UL, false, true, "manual")]
    [InlineData(MpvBuiltInProfile.Fast, true, NvidiaVendorId, 8192UL, true, false, "manual")]
    [InlineData(MpvBuiltInProfile.Auto, false, 0u, 0UL, false, false, "query-failed")]
    [InlineData(MpvBuiltInProfile.Auto, true, MicrosoftVendorId, 4096UL, false, true, "software")]
    [InlineData(MpvBuiltInProfile.Auto, true, IntelVendorId, 1024UL, false, true, "weak-gpu")]
    [InlineData(MpvBuiltInProfile.Auto, true, NvidiaVendorId, 1536UL, false, false, "capable-gpu")]
    [InlineData(MpvBuiltInProfile.Auto, true, NvidiaVendorId, 8192UL, false, false, "capable-gpu")]
    public void Decide_EvaluatesAutoAndManualRulesCorrectly(
        MpvBuiltInProfile setting,
        bool querySucceeded,
        uint vendorId,
        ulong dedicatedMiB,
        bool hasCustomConfig,
        bool expectedUseFast,
        string expectedReason)
    {
        var adapter = new RenderAdapterInfo(querySucceeded, vendorId, dedicatedMiB * 1024 * 1024);
        var decision = MpvRenderProfilePolicy.Decide(setting, adapter, hasCustomConfig);

        Assert.Equal(expectedUseFast, decision.UseFast);
        Assert.Equal(expectedReason, decision.Reason);
    }

    [Theory]
    [InlineData(MpvBuiltInProfile.Auto, 0)]
    [InlineData(MpvBuiltInProfile.HighQuality, 1)]
    [InlineData(MpvBuiltInProfile.Fast, 2)]
    public void ComboBoxIndexRoundTrip_PreservesProfile(MpvBuiltInProfile profile, int index)
    {
        Assert.Equal(index, MpvRenderProfilePolicy.ToComboBoxIndex(profile));
        Assert.Equal(profile, MpvRenderProfilePolicy.FromComboBoxIndex(index));
    }
}
