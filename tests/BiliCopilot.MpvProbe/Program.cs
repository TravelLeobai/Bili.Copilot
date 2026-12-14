// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Mpv;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel;

namespace BiliCopilot.MpvProbe;

/// <summary>
/// 真机探针：连真实 libmpv，验证缓冲参数「真的被接受并读回」。
/// <para>
/// 探针自己实现 <see cref="IMpvPropertyBridge"/>（直接调 <see cref="MpvNative"/>），
/// 但被测对象是<b>生产的</b> <see cref="MpvCacheOptionPlanner"/> 与 <see cref="MpvCacheOptionApplier"/>：
/// 这才能证明「我们下发的属性名与值被 mpv 接受」，而不是只证明计划对象长得对。
/// 生产侧的 <c>MpvPropertyBridge</c> 调的是同一批 MpvNative 方法，所以这里不重复造它，
/// 只用同样的调用约定。
/// </para>
/// </summary>
internal static class Program
{
    private static readonly string[] ReadBackInt64 =
    [
        "demuxer-max-bytes",
        "demuxer-max-back-bytes",
        "demuxer-readahead-secs",
        "cache-secs",
    ];

    private static readonly string[] ReadBackFlag =
    [
        "demuxer-donate-buffer",
        "demuxer-seekable-cache",
        "cache-on-disk",
    ];

    private static int Main(string[] args)
    {
        var libDir = args.Length > 0
            ? args[0]
            : Path.Combine("src", "Desktop", "BiliCopilot.UI", "Assets", "libmpv", "x64");

        if (!Directory.Exists(libDir))
        {
            Console.Error.WriteLine($"[fatal] libmpv 目录不存在：{libDir}");
            return 2;
        }

        var dll = Path.Combine(libDir, "libmpv-2.dll");
        if (!File.Exists(dll))
        {
            Console.Error.WriteLine($"[fatal] 找不到 libmpv-2.dll：{dll}");
            return 2;
        }

        // 让 P/Invoke 能找到 libmpv-2.dll（不依赖把 dll 拷到输出目录）.
        var envPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        Environment.SetEnvironmentVariable("PATH", libDir + Path.PathSeparator + envPath);

        Console.WriteLine("== MPV 缓冲参数真机探针 ==");
        Console.WriteLine($"libmpv: {dll}");

        MpvInteropHandle handle;
        try
        {
            handle = MpvNative.Create();
            MpvNative.Initialize(handle);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[fatal] 创建 mpv 失败：{ex.GetType().Name}: {ex.Message}");
            return 3;
        }

        try
        {
            var bridge = new NativeBridge(handle);
            var failures = 0;

            Console.WriteLine();
            Console.WriteLine("--- 1) mpv 默认值（下发前） ---");
            failures += DumpAll(bridge);

            var applier = new MpvCacheOptionApplier(bridge);
            var settings = new MpvCacheSettings
            {
                ForwardCache = MpvCacheOptionValue.FromMiB(false, 300),
                BackCache = MpvCacheOptionValue.FromMiB(false, 0),
                ReadAheadSeconds = MpvCacheOptionValue.FromNumber(false, 360),
                CacheSeconds = MpvCacheOptionValue.FromNumber(false, 60),
                DonateBuffer = MpvCacheOptionValue.FromText("yes"),
                SeekableCache = MpvCacheOptionValue.FromText("yes"),
                CacheOnDisk = false,
            };

            Console.WriteLine();
            Console.WriteLine("--- 2) 下发（期望 300MiB / 0 / 360 / 60） ---");
            var result = applier.Apply(settings);
            foreach (var attempt in result.Attempts)
            {
                var mark = attempt.State == MpvCacheAttemptState.Sent ? "ok  " : "FAIL";
                Console.WriteLine($"  [{mark}] {attempt.Property}={attempt.Value}{(attempt.Error is null ? string.Empty : " → " + attempt.Error)}");
            }

            Console.WriteLine($"  [result] sent={result.SentCount} failed={result.FailedCount} all={result.AllSucceeded} skipped={string.Join(",", result.SkippedAuto)}");
            if (!result.AllSucceeded)
            {
                failures++;
            }

            Console.WriteLine();
            Console.WriteLine("--- 3) 读回（mpv 真的收下了的证据） ---");
            failures += ExpectInt64(bridge, "demuxer-max-bytes", 300L * 1024 * 1024);
            failures += ExpectInt64(bridge, "demuxer-max-back-bytes", 0L);
            failures += ExpectInt64(bridge, "demuxer-readahead-secs", 360L);
            failures += ExpectInt64(bridge, "cache-secs", 60L);
            failures += ExpectFlag(bridge, "demuxer-donate-buffer", expected: true);
            failures += ExpectFlag(bridge, "cache-on-disk", expected: false);

            Console.WriteLine();
            Console.WriteLine("--- 4) 二次下发（420MiB，模拟换集复用播放器） ---");
            var second = applier.Apply(settings with
            {
                ForwardCache = MpvCacheOptionValue.FromMiB(false, 420),
            });
            Console.WriteLine($"  [result] sent={second.SentCount} failed={second.FailedCount}");
            failures += ExpectInt64(bridge, "demuxer-max-bytes", 420L * 1024 * 1024);

            Console.WriteLine();
            Console.WriteLine("--- 5) 自动模式（前向/预读不下发，值应保持） ---");
            var auto = applier.Apply(settings with
            {
                ForwardCache = MpvCacheOptionValue.Auto,
                ReadAheadSeconds = MpvCacheOptionValue.Auto,
                CacheSeconds = MpvCacheOptionValue.Auto,
            });
            Console.WriteLine($"  [result] sent={auto.SentCount} skipped={string.Join(",", auto.SkippedAuto)}");
            failures += ExpectInt64(bridge, "demuxer-max-bytes", 420L * 1024 * 1024);
            failures += ExpectInt64(bridge, "demuxer-readahead-secs", 360L);

            Console.WriteLine();
            Console.WriteLine("--- 6) demuxer-cache-state 可读性 ---");
            var nodeOk = bridge.TryProbeNode("demuxer-cache-state", out var entryCount);
            Console.WriteLine($"  TryProbeNode={nodeOk} entries={entryCount} CanReadNodeFields={bridge.CanReadNodeFields}");

            Console.WriteLine();
            Console.WriteLine(failures == 0
                ? "[PASS] 全部断言通过：mpv 确实接受并读回了我们下发的值"
                : $"[FAIL] {failures} 项断言失败");
            return failures == 0 ? 0 : 1;
        }
        finally
        {
            try
            {
                MpvNative.Destroy(handle);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[warn] 销毁 mpv 时抛异常（探针已出结论，不影响判定）：{ex.Message}");
            }
        }
    }

    private static int DumpAll(IMpvPropertyBridge bridge)
    {
        var failures = 0;
        foreach (var name in ReadBackInt64)
        {
            if (bridge.TryGetInt64(name, out var value))
            {
                Console.WriteLine($"  {name,-26} = {value}");
            }
            else
            {
                Console.WriteLine($"  {name,-26} = <读不出来>");
                failures++;
            }
        }

        foreach (var name in ReadBackFlag)
        {
            if (bridge.TryGetFlag(name, out var value))
            {
                Console.WriteLine($"  {name,-26} = {value}");
            }
            else
            {
                Console.WriteLine($"  {name,-26} = <不可按 Flag 读>");
            }
        }

        return failures;
    }

    private static int ExpectInt64(IMpvPropertyBridge bridge, string name, long expected)
    {
        if (!bridge.TryGetInt64(name, out var actual))
        {
            Console.WriteLine($"  [FAIL] {name} 读不出来（期望 {expected}）");
            return 1;
        }

        if (actual != expected)
        {
            Console.WriteLine($"  [FAIL] {name} = {actual}（期望 {expected}）");
            return 1;
        }

        Console.WriteLine($"  [ok  ] {name} = {actual}（期望 {expected}）");
        return 0;
    }

    private static int ExpectFlag(IMpvPropertyBridge bridge, string name, bool expected)
    {
        if (!bridge.TryGetFlag(name, out var actual))
        {
            Console.WriteLine($"  [FAIL] {name} 读不出来（期望 {expected}）");
            return 1;
        }

        if (actual != expected)
        {
            Console.WriteLine($"  [FAIL] {name} = {actual}（期望 {expected}）");
            return 1;
        }

        Console.WriteLine($"  [ok  ] {name} = {actual}（期望 {expected}）");
        return 0;
    }

    /// <summary>
    /// 探针本地的桥：调用的 MpvNative 原生方法与生产侧 <c>MpvPropertyBridge</c> 完全一致。
    /// 读取只用数值/布尔格式，绝不调 <c>GetPropertyString</c>（那个会以 0xC0000374 崩进程）。
    /// </summary>
    private sealed class NativeBridge : IMpvPropertyBridge
    {
        private readonly MpvInteropHandle _handle;

        public NativeBridge(MpvInteropHandle handle) => _handle = handle;

        public bool CanReadNodeFields => false;

        public bool TrySetString(string name, string value, out string? error)
        {
            var result = MpvNative.SetPropertyString(_handle, name, value);
            error = result == MpvError.Success ? null : result.ToString();
            return result == MpvError.Success;
        }

        public bool TryGetInt64(string name, out long value)
        {
            value = 0;
            if (MpvNative.GetProperty(_handle, name, MpvFormat.Int64, out var node) != MpvError.Success)
            {
                return false;
            }

            value = node.IntegerValue;
            return true;
        }

        public bool TryGetDouble(string name, out double value)
        {
            value = 0;
            if (MpvNative.GetProperty(_handle, name, MpvFormat.Double, out var node) != MpvError.Success)
            {
                return false;
            }

            value = node.DoubleValue;
            return true;
        }

        public bool TryGetFlag(string name, out bool value)
        {
            value = false;
            if (MpvNative.GetProperty(_handle, name, MpvFormat.Flag, out var node) != MpvError.Success)
            {
                return false;
            }

            value = node.Flag != 0;
            return true;
        }

        public bool TryProbeNode(string name, out int entryCount)
        {
            entryCount = 0;
            if (MpvNative.GetProperty(_handle, name, MpvFormat.Node, out var node) != MpvError.Success)
            {
                return false;
            }

            entryCount = node.Format is MpvFormat.NodeMap or MpvFormat.NodeArray
                ? node.RemoteNodeListValue.Num
                : 0;
            return node.Format is MpvFormat.NodeMap or MpvFormat.NodeArray;
        }

        public bool TryReadCacheNode(out MpvNodeCacheState state)
            => MpvNodePropertyReader.TryReadDemuxerCacheState(_handle, out state);
    }
}
