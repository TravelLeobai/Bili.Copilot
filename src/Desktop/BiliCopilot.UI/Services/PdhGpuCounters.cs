// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.InteropServices;

namespace BiliCopilot.UI.Services;

/// <summary>
/// PDH 采样 <c>\GPU Engine(*)\Utilization Percentage</c>，按「适配器 LUID + 引擎类型」汇总.
/// <para>
/// 实例名形如 <c>pid_1234_luid_0x00000000_0x0001737D_phys_0_eng_3_engtype_3D</c>；
/// 同一引擎上会有多个进程各报一份，所以先把同引擎的进程相加，再取最忙的引擎
/// （任务管理器就是这么算的，直接取 max 会在多进程共享引擎时偏低）.
/// </para>
/// </summary>
internal sealed partial class PdhGpuCounters
{
    private const string CounterPath = @"\GPU Engine(*)\Utilization Percentage";

    private static readonly Lazy<PdhGpuCounters> LazyInstance = new(() => new PdhGpuCounters());
    private readonly List<Counter> _counters = new();
    private IntPtr _query;

    private PdhGpuCounters()
    {
        if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0)
        {
            _query = IntPtr.Zero;
        }
    }

    internal static PdhGpuCounters Instance => LazyInstance.Value;

    /// <summary>采一次；返回各引擎占用（按引擎类型聚合），以及最忙的适配器信息.</summary>
    internal GpuUsage? Collect(uint? luidLow, int? luidHigh)
    {
        if (_query == IntPtr.Zero)
        {
            return null;
        }

        EnsureCounters();
        if (_counters.Count == 0)
        {
            return null;
        }

        if (PdhCollectQueryData(_query) != 0)
        {
            return null;
        }

        var perEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var perAdapter = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        string? busiestAdapterLuid = null;

        foreach (var counter in _counters)
        {
            if (PdhGetFormattedCounterValue(counter.Handle, PdhFmtDouble, IntPtr.Zero, out var value) != 0)
            {
                continue;
            }

            if (value.CStatus != 0 || value.DoubleValue <= 0)
            {
                continue;
            }

            var matchesTarget = (luidLow is null || counter.LuidLow == luidLow)
                && (luidHigh is null || counter.LuidHigh == luidHigh);

            var key = counter.EngineType;
            if (matchesTarget)
            {
                perEngine[key] = perEngine.GetValueOrDefault(key) + value.DoubleValue;
            }

            var adapterKey = counter.LuidText;
            perAdapter[adapterKey] = perAdapter.GetValueOrDefault(adapterKey) + value.DoubleValue;
        }

        var busiestSum = 0.0;
        foreach (var (key, sum) in perAdapter)
        {
            if (sum > busiestSum)
            {
                busiestSum = sum;
                busiestAdapterLuid = key;
            }
        }

        // 没有命中目标 LUID 时（比如滤镜还没挂），退回全系统数据，避免整块 UI 空着.
        if (perEngine.Count == 0 && luidLow is not null)
        {
            foreach (var counter in _counters)
            {
                if (PdhGetFormattedCounterValue(counter.Handle, PdhFmtDouble, IntPtr.Zero, out var value) != 0
                    || value.CStatus != 0 || value.DoubleValue <= 0)
                {
                    continue;
                }

                perEngine[counter.EngineType] = perEngine.GetValueOrDefault(counter.EngineType) + value.DoubleValue;
            }
        }

        return new GpuUsage(perEngine, busiestAdapterLuid);
    }

    private void EnsureCounters()
    {
        if (_counters.Count > 0 || _query == IntPtr.Zero)
        {
            return;
        }

        if (PdhAddEnglishCounterW(_query, CounterPath, IntPtr.Zero, out var wildcard) != 0)
        {
            return;
        }

        // 先采一次，让 PDH 建立实例表.
        PdhCollectQueryData(_query);

        if (PdhGetFormattedCounterArrayW(wildcard, PdhFmtDouble, ref _bufferSize, out var itemCount, IntPtr.Zero) != PdhMoreData
            || _bufferSize == 0)
        {
            return;
        }

        var buffer = Marshal.AllocHGlobal((int)_bufferSize);
        try
        {
            if (PdhGetFormattedCounterArrayW(wildcard, PdhFmtDouble, ref _bufferSize, out itemCount, buffer) != 0)
            {
                return;
            }

            var itemSize = Marshal.SizeOf<PdhFmtCounterValueItem>();
            for (var i = 0; i < itemCount; i++)
            {
                var itemPtr = IntPtr.Add(buffer, i * itemSize);
                var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(itemPtr);
                if (item.Name is null || !TryParseInstance(item.Name, out var luidLow, out var luidHigh, out var engine))
                {
                    continue;
                }

                if (PdhAddEnglishCounterW(_query, $@"\GPU Engine({item.Name})\Utilization Percentage", IntPtr.Zero, out var handle) == 0)
                {
                    _counters.Add(new Counter(handle, luidLow, luidHigh, engine));
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>从 <c>pid_1234_luid_0x1_0x2_phys_0_eng_3_engtype_3D</c> 里抠出 LUID 与引擎名.</summary>
    private static bool TryParseInstance(string instance, out uint luidLow, out int luidHigh, out string engine)
    {
        luidLow = 0;
        luidHigh = 0;
        engine = "未知";

        var luidIndex = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (luidIndex < 0)
        {
            return false;
        }

        var parts = instance[luidIndex..].Split('_');
        if (parts.Length >= 3
            && parts[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && parts[2].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(parts[1][2..], System.Globalization.NumberStyles.HexNumber, null, out var low)
            && uint.TryParse(parts[2][2..], System.Globalization.NumberStyles.HexNumber, null, out var high))
        {
            luidLow = low;
            luidHigh = unchecked((int)high);
        }

        var typeIndex = instance.LastIndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
        if (typeIndex >= 0)
        {
            engine = instance[(typeIndex + 8)..];
        }

        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Name;

        public uint CStatus;
        public double DoubleValue;
    }

    private sealed record Counter(IntPtr Handle, uint LuidLow, int LuidHigh, string EngineType)
    {
        internal string LuidText => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"luid:{LuidHigh:X8}{LuidLow:X8}");
    }

    /// <summary>一次 PDH 采样结果.</summary>
    internal sealed record GpuUsage(IReadOnlyDictionary<string, double> Engines, string? BusiestLuid)
    {
        internal string? BusiestAdapterName => null;
    }

    private const uint PdhFmtDouble = 0x00000200;
    private const int PdhMoreData = unchecked((int)0x800007D2);
    private uint _bufferSize;

    [LibraryImport("pdh.dll", EntryPoint = "PdhOpenQueryW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int PdhOpenQueryW(string? dataSource, nint userData, out nint query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);

    [LibraryImport("pdh.dll", EntryPoint = "PdhCollectQueryData")]
    private static partial int PdhCollectQueryData(nint query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterValue")]
    private static partial int PdhGetFormattedCounterValue(nint counter, uint format, nint type, out PdhFmtCounterValue value);

    [LibraryImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static partial int PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint bufferSize, out uint itemCount, nint buffer);
}
