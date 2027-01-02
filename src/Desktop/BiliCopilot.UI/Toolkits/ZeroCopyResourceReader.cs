// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.InteropServices;
using Microsoft.Windows.ApplicationModel.Resources;
using Windows.Foundation;
using WinRT;

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// IMemoryBufferReference 的原始字节访问接口（Windows.Foundation 的 IMemoryBufferByteAccess）.
/// C#/WinRT 没有投影它，用 ComImport + <c>reference.As&lt;T&gt;()</c> 取原始指针.
/// </summary>
[ComImport]
[Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal unsafe interface IMemoryBufferByteAccess
{
    /// <summary>
    /// 取得缓冲区的原始指针与容量（只在 reference 存活期间有效）.
    /// </summary>
    /// <param name="buffer">数据指针.</param>
    /// <param name="capacity">字节数.</param>
    void GetBuffer(out byte* buffer, out uint capacity);
}

/// <summary>
/// 基于 <see cref="ResourceCandidate.ValueAsMemoryBuffer"/> 的 PRI 内嵌资源零拷贝读取器.
/// <para>
/// 实查 2.7.1-experimental 的 <c>Microsoft.Windows.ApplicationModel.Resources.winmd</c>：
/// <c>ResourceCandidate.ValueAsMemoryBuffer()</c> 在 IResourceCandidate2 上，返回
/// <see cref="IMemoryBuffer"/>；原始指针通过 C#/WinRT 的 <c>reference.As&lt;IMemoryBufferByteAccess&gt;()</c>
/// 取得（规格示例用 <c>WindowsRuntimeMarshal.TryGetDataUnsafe</c>，但本项目同时引用了
/// System.Runtime.InteropServices.WindowsRuntime 包，两处同名类型 CS0433，故走等价接口路径）。
/// 只对 <see cref="ResourceCandidateKind.EmbeddedData"/> 有效，
/// 其他类型按规范会抛 <c>ERROR_MRM_RESOURCE_TYPE_MISMATCH</c>（0x80073B0D）.
/// </para>
/// <para>
/// 生命周期：<see cref="ZeroCopyResourceLease"/> 同时持有 IMemoryBuffer 与 IMemoryBufferReference，
/// 在其 Dispose 之前 <see cref="ZeroCopyResourceLease.Span"/> 有效；不要跨 lease 保存指针.
/// </para>
/// <para>
/// 本应用 PRI 里真实的 EmbeddedData 资源包括全部 XBF（如 <c>Files/App.xbf</c>）.
/// 失败（资源不存在、不是 EmbeddedData、运行时缺 API、TryGetDataUnsafe 返回 false）时由调用方
/// 走 <see cref="TryReadAllBytes"/> 的 ValueAsBytes 回退，不抛异常.
/// </para>
/// </summary>
public static class ZeroCopyResourceReader
{
    /// <summary>自检默认读取的 PRI 内嵌资源（编译后的 App XBF，EmbeddedData）.</summary>
    public const string DefaultProbeResource = "Files/App.xbf";

    private static readonly Lock SyncRoot = new();
    private static ResourceManager? _manager;

    /// <summary>
    /// 以零拷贝方式打开 PRI 内嵌资源. 调用方负责 Dispose 返回的 lease.
    /// </summary>
    /// <param name="resourceName">资源名（如 <c>Files/App.xbf</c>）.</param>
    /// <returns>lease；资源不存在/不是 EmbeddedData/不支持时返回 null（已写 StartupTrace）.</returns>
    public static ZeroCopyResourceLease? TryOpen(string resourceName)
    {
        if (string.IsNullOrWhiteSpace(resourceName))
        {
            return null;
        }

        try
        {
            var candidate = GetManager().MainResourceMap.TryGetValue(resourceName);
            if (candidate is null)
            {
                Services.StartupTrace.Mark("zerocopy-resource:miss", $"name={resourceName}");
                return null;
            }

            if (candidate.Kind != ResourceCandidateKind.EmbeddedData)
            {
                Services.StartupTrace.Mark("zerocopy-resource:not-embedded", $"name={resourceName} kind={candidate.Kind}");
                return null;
            }

            var buffer = candidate.ValueAsMemoryBuffer();
            var reference = buffer.CreateReference();
            var data = IntPtr.Zero;
            uint capacity = 0;
            IMemoryBufferByteAccess? byteAccess = null;
            try
            {
                unsafe
                {
                    // C#/WinRT：ComImport 接口通过 As<T>() 可以拿到（直接用 (T)reference 会 InvalidCastException）.
                    byteAccess = reference.As<IMemoryBufferByteAccess>();
                    byteAccess.GetBuffer(out byte* dataPtr, out capacity);
                    data = (IntPtr)dataPtr;
                }
            }
            catch (Exception ex)
            {
                reference.Dispose();
                buffer.Dispose();
                Services.StartupTrace.Mark("zerocopy-resource:no-raw-view", $"name={resourceName} {ex.GetType().Name}:{ex.Message}");
                return null;
            }
            finally
            {
                if (byteAccess is not null && Marshal.IsComObject(byteAccess))
                {
                    _ = Marshal.ReleaseComObject(byteAccess);
                }
            }

            if (data == IntPtr.Zero || capacity == 0 || capacity > int.MaxValue)
            {
                reference.Dispose();
                buffer.Dispose();
                Services.StartupTrace.Mark("zerocopy-resource:invalid-view", $"name={resourceName} len={capacity}");
                return null;
            }

            return new ZeroCopyResourceLease(resourceName, buffer, reference, data, (int)capacity);
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Fail($"zerocopy-resource:open:{resourceName}", ex);
            return null;
        }
    }

    /// <summary>
    /// 读取资源的完整字节（返回副本数组，非全链路零拷贝；真零拷贝请用 <see cref="TryOpen"/> + <see cref="ZeroCopyResourceLease.Span"/>）.
    /// 优先通过零拷贝 lease 读取并只做一次 <c>ToArray()</c>；失败时回退到 <c>ValueAsBytes</c>.
    /// </summary>
    /// <param name="resourceName">资源名.</param>
    /// <param name="bytes">资源字节.</param>
    /// <returns>是否读取成功.</returns>
    public static bool TryReadAllBytes(string resourceName, out byte[]? bytes)
    {
        bytes = null;
        using (var lease = TryOpen(resourceName))
        {
            if (lease is not null)
            {
                bytes = lease.Span.ToArray();
                Services.StartupTrace.Mark("zerocopy-resource:read", $"name={resourceName} len={lease.Length} path=memorybuffer");
                return true;
            }
        }

        try
        {
            var candidate = GetManager().MainResourceMap.TryGetValue(resourceName);
            if (candidate is null)
            {
                return false;
            }

            bytes = candidate.ValueAsBytes;
            Services.StartupTrace.Mark("zerocopy-resource:read", $"name={resourceName} len={bytes?.Length ?? 0} path=fallback-valueasbytes");
            return bytes is not null;
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Fail($"zerocopy-resource:fallback:{resourceName}", ex);
            return false;
        }
    }

    /// <summary>
    /// 自检：用零拷贝路径与 ValueAsBytes 回退路径各读一次同一 PRI 内嵌资源，
    /// 比对长度与 FNV-1a 哈希（不产生中间 byte[]），结果写 StartupTrace.
    /// </summary>
    /// <param name="resourceName">资源名，默认 <see cref="DefaultProbeResource"/>.</param>
    /// <returns>两条路径都成功且内容一致时为 true.</returns>
    public static bool RunSelfTest(string resourceName = DefaultProbeResource)
    {
        try
        {
            using var lease = TryOpen(resourceName);
            if (lease is null)
            {
                Services.StartupTrace.Mark("zerocopy-resource:selftest", $"name={resourceName} result=no-lease");
                return false;
            }

            var candidate = GetManager().MainResourceMap.TryGetValue(resourceName);
            if (candidate is null)
            {
                Services.StartupTrace.Mark("zerocopy-resource:selftest", $"name={resourceName} result=no-candidate");
                return false;
            }

            var legacy = candidate.ValueAsBytes;
            var viewHash = Hash(lease.Span);
            var legacyHash = Hash(legacy);
            var match = legacy is not null && lease.Length == legacy.Length && viewHash == legacyHash;

            // 负面/回退路径自检：确保不存在的资源不会抛异常且安全返回 null / false.
            var missingLeaseNull = TryOpen("Files/__non_existent_probe__.bin") is null;
            var missingReadFalse = !TryReadAllBytes("Files/__non_existent_probe__.bin", out _);
            var negativeOk = missingLeaseNull && missingReadFalse;

            Services.StartupTrace.Mark(
                "zerocopy-resource:selftest",
                $"name={resourceName} len={lease.Length} hash=0x{viewHash:X8} valueAsBytesLen={legacy?.Length ?? -1} match={match} negativeOk={negativeOk}");
            return match && negativeOk;
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Fail($"zerocopy-resource:selftest:{resourceName}", ex);
            return false;
        }
    }

    private static ResourceManager GetManager()
    {
        lock (SyncRoot)
        {
            return _manager ??= new ResourceManager();
        }
    }

    private static uint Hash(ReadOnlySpan<byte> data)
    {
        // FNV-1a 32：只用于自检比对，不追求密码学强度，也不分配额外内存.
        var hash = 2166136261u;
        foreach (var b in data)
        {
            hash ^= b;
            hash *= 16777619u;
        }

        return hash;
    }

    private static uint Hash(byte[]? data)
        => data is null ? 0u : Hash(data.AsSpan());
}

/// <summary>
/// 一次 PRI 内嵌资源的零拷贝视图. 在 Dispose 之前 <see cref="Span"/> 有效.
/// </summary>
public sealed class ZeroCopyResourceLease : IDisposable
{
    private readonly IntPtr _data;
    private readonly int _length;
    private IMemoryBuffer? _buffer;
    private IMemoryBufferReference? _reference;

    internal ZeroCopyResourceLease(
        string resourceName,
        IMemoryBuffer buffer,
        IMemoryBufferReference reference,
        IntPtr data,
        int length)
    {
        ResourceName = resourceName;
        _buffer = buffer;
        _reference = reference;
        _data = data;
        _length = length;
    }

    /// <summary>
    /// 资源名.
    /// </summary>
    public string ResourceName { get; }

    /// <summary>
    /// 字节数.
    /// </summary>
    public int Length => _length;

    /// <summary>
    /// 只读零拷贝视图（仅在本次 lease 存活期间有效）.
    /// </summary>
    public ReadOnlySpan<byte> Span
    {
        get
        {
            if (_reference is null)
            {
                return default;
            }

            unsafe
            {
                return new ReadOnlySpan<byte>((void*)_data, _length);
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        var reference = _reference;
        _reference = null;
        var buffer = _buffer;
        _buffer = null;
        try
        {
            reference?.Dispose();
        }
        finally
        {
            buffer?.Dispose();
        }
    }
}
