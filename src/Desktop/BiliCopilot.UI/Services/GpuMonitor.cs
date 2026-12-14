// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 显卡探测与实时占用：DXGI 枚举适配器（名字 + LUID + 显存），
/// PDH 采 <c>\GPU Engine(*)\Utilization Percentage</c> 按 LUID/引擎汇总.
/// <para>
/// 为什么不用注册表或 WMI：LUID 才是解码、DirectML、PDH 计数器三者之间唯一可靠的共同标识，
/// 适配器序号在混合显卡机器上会骗人（实测 gpu=1 落到 AMD 核显）.
/// </para>
/// </summary>
internal static partial class GpuMonitor
{
    private static readonly object Gate = new();
    private static IReadOnlyList<GpuAdapter>? _adapters;

    /// <summary>DXGI 枚举到的适配器（首次调用后缓存）.</summary>
    internal static IReadOnlyList<GpuAdapter> Adapters
    {
        get
        {
            lock (Gate)
            {
                return _adapters ??= EnumerateAdapters();
            }
        }
    }

    /// <summary>按 LUID 文本（luid:000000000001737D）找适配器；找不到返回 null.</summary>
    internal static GpuAdapter? FindByLuid(string? luidText)
    {
        if (string.IsNullOrWhiteSpace(luidText))
        {
            return null;
        }

        foreach (var adapter in Adapters)
        {
            if (adapter.MatchesLuidText(luidText))
            {
                return adapter;
            }
        }

        return null;
    }

    /// <summary>一次采样的结果.</summary>
    internal sealed record GpuSample(
        string AdapterName,
        string Luid,
        double Busiest,
        string BusiestEngine,
        IReadOnlyDictionary<string, double> Engines);

    /// <summary>
    /// 采一次占用. <paramref name="luidText"/> 为空时取全系统最忙的那块卡.
    /// 首次调用只拿到 0（PDH 计数器需要两次采集），调用方按 1 秒节奏轮询即可.
    /// </summary>
    internal static GpuSample? Sample(string? luidText = null)
    {
        var target = FindByLuid(luidText);
        var usage = PdhGpuCounters.Instance.Collect(target?.LuidLow, target?.LuidHigh);
        if (usage is null)
        {
            return null;
        }

        var engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var busiest = 0.0;
        var busiestEngine = "—";
        foreach (var (engine, value) in usage.Engines)
        {
            engines[engine] = value;
            if (value > busiest)
            {
                busiest = value;
                busiestEngine = engine;
            }
        }

        var name = target?.Name;
        if (string.IsNullOrEmpty(name))
        {
            name = usage.BusiestAdapterName ?? "未知适配器";
        }

        var luid = target is not null
            ? target.LuidText
            : usage.BusiestLuid ?? string.Empty;

        return new GpuSample(name, luid, Math.Round(busiest, 1), busiestEngine, engines);
    }

    private static IReadOnlyList<GpuAdapter> EnumerateAdapters()
    {
        var list = new List<GpuAdapter>();
        var iidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        if (CreateDXGIFactory1(in iidFactory1, out var factoryPtr) != 0 || factoryPtr == IntPtr.Zero)
        {
            return list;
        }

        try
        {
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(
                Marshal.ReadIntPtr(Marshal.ReadIntPtr(factoryPtr), 12 * IntPtr.Size));
            for (uint i = 0; ; i++)
            {
                var hr = enumAdapters1(factoryPtr, i, out var adapterPtr);
                if (hr != 0 || adapterPtr == IntPtr.Zero)
                {
                    break;
                }

                try
                {
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(
                        Marshal.ReadIntPtr(Marshal.ReadIntPtr(adapterPtr), 10 * IntPtr.Size));
                    var desc = new DxgiAdapterDesc1();
                    if (getDesc1(adapterPtr, ref desc) != 0)
                    {
                        continue;
                    }

                    list.Add(new GpuAdapter(
                        desc.LuidLow,
                        desc.LuidHigh,
                        desc.Description.TrimEnd('\0'),
                        desc.VendorId,
                        (long)desc.DedicatedVideoMemory,
                        (long)desc.SharedSystemMemory));
                }
                finally
                {
                    Marshal.Release(adapterPtr);
                }
            }
        }
        finally
        {
            Marshal.Release(factoryPtr);
        }

        return list;
    }

    [LibraryImport("dxgi.dll", EntryPoint = "CreateDXGIFactory1")]
    private static partial int CreateDXGIFactory1(in Guid riid, out nint factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr self, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr self, ref DxgiAdapterDesc1 desc);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;

        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }
}

/// <summary>一块显卡.</summary>
internal sealed record GpuAdapter(uint LuidLow, int LuidHigh, string Name, uint VendorId, long DedicatedVideoMemory, long SharedSystemMemory)
{
    internal string LuidText => string.Create(
        CultureInfo.InvariantCulture,
        $"luid:{LuidHigh:X8}{LuidLow:X8}");

    internal string VendorName => VendorId switch
    {
        0x10DE => "NVIDIA",
        0x1002 or 0x1022 => "AMD",
        0x8086 => "Intel",
        0x1414 => "Microsoft",
        _ => "未知厂商",
    };

    internal string MemoryText => DedicatedVideoMemory > 0
        ? (DedicatedVideoMemory / 1024d / 1024d / 1024d).ToString("F1", CultureInfo.InvariantCulture) + " GB"
        : "共享内存";

    internal bool MatchesLuidText(string text)
    {
        var normalized = text.Trim();
        if (normalized.StartsWith("luid:", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[5..];
        }

        normalized = normalized.Replace("-", string.Empty).Replace("_", string.Empty);
        return string.Equals(normalized, LuidHigh.ToString("X8", CultureInfo.InvariantCulture) + LuidLow.ToString("X8", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }
}
