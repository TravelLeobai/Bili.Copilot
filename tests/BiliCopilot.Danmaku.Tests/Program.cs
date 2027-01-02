// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.Danmaku.Tests;
using BiliCopilot.UI.Controls.Danmaku;
using BiliCopilot.UI.Toolkits;
using Richasy.BiliKernel.Models.Danmaku;
using Richasy.Danmaku.Enums;
using Richasy.Danmaku.Models;
using System.Diagnostics;
using System.Globalization;

var allowFallback = args.Contains("--fallback", StringComparer.OrdinalIgnoreCase);

Console.WriteLine("== Rust 弹幕计算引擎 · 单元测试 / 差分对拍 / 端到端基准 ==");
Console.WriteLine($"NativeDanmakuEngine.Available = {NativeDanmakuEngine.Available} (fallbackMode={allowFallback})");
Console.WriteLine();

if (!NativeDanmakuEngine.Available && !allowFallback)
{
    Console.Error.WriteLine("FAIL: NativeDanmakuEngine.Available 为 false（缺少 bilicopilot_native.dll 或 ABI 版本不匹配）");
    return 1;
}

var failed = 0;

void RunTest(string name, Action body)
{
    try
    {
        body();
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex}");
    }
}

void AssertTrue(bool cond, string message)
{
    if (!cond)
    {
        throw new InvalidOperationException(message);
    }
}

void AssertEqual<T>(T expected, T actual, string label)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"{label}: expected={expected}, actual={actual}");
    }
}

RunTest("解析与去重排序：空输入与边界时间戳（负数 / 20s 窗口边界 / 模式 6 & 7）", () =>
{
    AssertEqual(0, BilibiliDanmakuParser.GetDanmakuList([], true).Count, "空输入");

    var items = new List<DanmakuInformation>
    {
        new("100", "前方高能", 1, 25.000, 0xFFFFFF, 25),
        new("101", "前方高能", 1, 5.000, 0xFFFFFF, 25),
        new("102", "前方高能", 1, 15.000, 0xFFFFFF, 25),
        new("103", "前方高能", 1, 25.001, 0xFFFFFF, 25), // > 20,000ms from 5.000s -> 新代表
        new("104", "逆向", 6, 5.000, 0xFF0000, 25),     // 模式 6 不去重
        new("105", "逆向", 6, 5.500, 0xFF0000, 25),
        new("106", "负数时间", 1, -2.0, 0xFFFFFF, 25),  // 负数不参与去重，StartMs 钳位到 0
        new("107", "负数时间", 1, 1.0, 0xFFFFFF, 25),
        new("200", "[\"0.1\",\"0.2\",\"1-0\",\"3.5\",\"高级弹幕\",\"10\",\"20\",\"0.8\",\"0.7\",\"2000\",\"500\"]", 7, 10.0, 0x00FF00, 25),
        new("199", "[\"0.2\",\"0.3\",\"0.5-1\",\"2.0\",\"高级同时间\", \"0\", \"0\"]", 7, 10.0, 0x00FF00, 25),
        new("201", "bad-json", 7, 10.0, 0x00FF00, 25),
    };

    var nativeMerged = BilibiliDanmakuParser.GetDanmakuList(items, mergeDuplicate: true);
    var managedMerged = BilibiliDanmakuParser.GetDanmakuListManagedOnly(items, mergeDuplicate: true);

    AssertEqual(managedMerged.Count, nativeMerged.Count, "去重后条数");
    for (var i = 0; i < managedMerged.Count; i++)
    {
        AssertEqual(managedMerged[i].Id, nativeMerged[i].Id, $"Id[{i}]");
        AssertEqual(managedMerged[i].StartMs, nativeMerged[i].StartMs, $"StartMs[{i}]");
        AssertEqual(managedMerged[i].Mode, nativeMerged[i].Mode, $"Mode[{i}]");
        AssertEqual(managedMerged[i].Text, nativeMerged[i].Text, $"Text[{i}]");
    }

    // 验证第 0 条（StartMs=0）和模式 7 排序在相同 StartMs=10000 时按 Id 升序（199 在 200 前）
    AssertEqual(0u, nativeMerged[0].StartMs, "负数钳位到 0ms");
    var advItems = nativeMerged.Where(x => x.Mode == DanmakuMode.Advanced).ToList();
    AssertEqual(2, advItems.Count, "有效高级弹幕数");
    AssertEqual("199", advItems[0].Id, "同时间高级弹幕按 Id 排序");
    AssertEqual("200", advItems[1].Id, "同时间高级弹幕按 Id 排序");
    AssertEqual(0.8f, advItems[1].EndX, "11 字段高级弹幕 EndX");
    AssertEqual(2000UL, advItems[1].TranslationDurationMs, "11 字段高级弹幕平移动画时长");
    AssertEqual(500UL, advItems[1].TranslationDelayMs, "11 字段高级弹幕平移延迟");

    // 关闭去重时，原生与托管一致保留全部有效条数
    var nativeAll = BilibiliDanmakuParser.GetDanmakuList(items, mergeDuplicate: false);
    var managedAll = BilibiliDanmakuParser.GetDanmakuListManagedOnly(items, mergeDuplicate: false);
    AssertEqual(managedAll.Count, nativeAll.Count, "不去重总条数");
});

RunTest("解析与去重排序：200 组随机时间有序数据对拍（Original C# vs Optimized C# vs Rust FFI）", () =>
{
    var rng = new Random(20261213);
    for (var c = 0; c < 200; c++)
    {
        var raw = GenerateDataset(rng, count: rng.Next(0, 300), sortedByTime: true);
        var orig = LegacyDanmakuParserBaseline.GetDanmakuList(raw, mergeDuplicate: true);
        var opt = BilibiliDanmakuParser.GetDanmakuListManagedOnly(raw, mergeDuplicate: true);
        var rust = BilibiliDanmakuParser.GetDanmakuList(raw, mergeDuplicate: true);

        AssertEqual(opt.Count, rust.Count, $"case#{c} rust vs opt count");
        for (var i = 0; i < rust.Count; i++)
        {
            AssertEqual(opt[i].StartMs, rust[i].StartMs, $"case#{c} StartMs[{i}]");
            AssertEqual(opt[i].Text, rust[i].Text, $"case#{c} Text[{i}]");
            AssertEqual(opt[i].Mode, rust[i].Mode, $"case#{c} Mode[{i}]");
        }

        // 当各条 StartMs 单调不减、同时间同内容不跨多代表时，与原版 C# 计数一致
        AssertEqual(orig.Count, rust.Count, $"case#{c} rust vs orig count");
    }
});

RunTest("密度曲线：200 组随机数据原生分桶与托管分桶逐点完全一致", () =>
{
    var rng = new Random(12345);
    for (var c = 0; c < 200; c++)
    {
        var count = rng.Next(0, 1200);
        var list = new List<DanmakuInformation>(count);
        var maxSec = rng.Next(20, 45000);
        for (var i = 0; i < count; i++)
        {
            var t = rng.NextDouble() < 0.02
                ? (rng.NextDouble() < 0.5 ? -5.0 : 50000.0)
                : rng.NextDouble() * maxSec;
            if (rng.NextDouble() < 0.005)
            {
                t = double.NaN;
            }

            list.Add(new DanmakuInformation(i.ToString(CultureInfo.InvariantCulture), "t", 1, t, 0xFFFFFF, 25));
        }

        var managed = DanmakuDensityCurveToolkit.SampleManagedOnly(list);
        var native = DanmakuDensityCurveToolkit.Sample(list);

        AssertEqual(managed.Count, native.Count, $"density case#{c} count");
        for (var i = 0; i < managed.Count; i++)
        {
            AssertTrue(Math.Abs(managed[i].X - native[i].X) < 1e-9, $"density case#{c} X[{i}]");
            AssertTrue(Math.Abs(managed[i].Y - native[i].Y) < 1e-9, $"density case#{c} Y[{i}]");
        }
    }
});

RunTest("高级弹幕数学插值：500 组随机参数原生与托管等价", () =>
{
    var rng = new Random(998877);
    for (var i = 0; i < 500; i++)
    {
        var dur = (ulong)rng.Next(0, 8000);
        var p = new AdvancedDanmakuParams
        {
            DurationMs = dur,
            TransDurationMs = (ulong)rng.Next(0, 5000),
            TransDelayMs = (ulong)rng.Next(0, 3000),
            AlphaDurationMs = (ulong)rng.Next(0, 5000),
            AlphaDelayMs = (ulong)rng.Next(0, 3000),
            StartX = (float)rng.NextDouble(),
            StartY = (float)rng.NextDouble(),
            EndX = (float)rng.NextDouble(),
            EndY = (float)rng.NextDouble(),
            StartAlpha = (float)rng.NextDouble(),
            EndAlpha = (float)rng.NextDouble(),
        };

        var elapsed = rng.NextDouble() * 9000.0 - 500.0;
        var expected = NativeDanmakuEngine.EvalAdvancedManaged(p, elapsed);
        var actual = NativeDanmakuEngine.EvalAdvanced(p, elapsed);

        AssertEqual(expected.Visible, actual.Visible, $"adv#{i} visible");
        AssertTrue(Math.Abs(expected.X - actual.X) < 1e-5f, $"adv#{i} X");
        AssertTrue(Math.Abs(expected.Y - actual.Y) < 1e-5f, $"adv#{i} Y");
        AssertTrue(Math.Abs(expected.Alpha - actual.Alpha) < 1e-5f, $"adv#{i} Alpha");
    }
});

RunTest("持久化引擎：轨道分配 / 碰撞不重叠 / 过滤 / Seek 重建 / 二分窗口查询", () =>
{
    using var engine = NativeDanmakuEngine.Create();
    if (!NativeDanmakuEngine.Available)
    {
        AssertTrue(!engine.IsNativeActive, "回退模式下 IsNativeActive 应为 false");
        AssertEqual(-1, engine.LoadBatch([], true), "回退模式 LoadBatch 安全返回 -1");
        AssertEqual(-1, engine.Seek(0), "回退模式 Seek 安全返回 -1");
        AssertTrue(!engine.TryQueryVisible(0, [], out _), "回退模式 TryQueryVisible 安全返回 false");
        return;
    }

    AssertTrue(engine.IsNativeActive, "引擎句柄有效");

    var cfg = DanmakuEngineConfig.CreateDefault();
    cfg.ViewportWidth = 1000f;
    cfg.ViewportHeight = 300f;
    cfg.LaneHeight = 30f; // 10 条轨道
    cfg.RollingAreaRatio = 0.5f; // 滚动限制前 5 条轨道 (0..4)
    cfg.RollingDurationMs = 8000;
    cfg.StaticDurationMs = 4000;

    var blockedKw = new[] { NativeDanmakuEngine.ComputeTextHash("剧透") };
    var blockedColors = new[] { 0xFF0000u };
    AssertTrue(engine.SetConfig(cfg, blockedKw, blockedColors), "SetConfig 成功");

    var inputs = new List<DanmakuNativeInput>();
    for (var i = 0; i < 40; i++)
    {
        inputs.Add(new DanmakuNativeInput
        {
            Id = (ulong)(i + 1),
            TextHash = NativeDanmakuEngine.ComputeTextHash($"普通弹幕{i}"),
            SourceIndex = (uint)i,
            StartMs = (uint)(1000 + (i * 50)),
            DurationMs = 0,
            Color = 0xFFFFFF,
            FontSize = 25f,
            MeasuredWidth = 160f,
            MeasuredHeight = 28f,
            Mode = NativeDanmakuEngine.ModeRolling,
        });
    }

    // 注入被关键词和颜色屏蔽的弹幕 + 1 条 60s 处的后期弹幕
    inputs.Add(new DanmakuNativeInput
    {
        Id = 100,
        TextHash = NativeDanmakuEngine.ComputeTextHash("剧透"),
        SourceIndex = 40,
        StartMs = 1200,
        Color = 0xFFFFFF,
        FontSize = 25f,
        MeasuredWidth = 100f,
        MeasuredHeight = 28f,
        Mode = NativeDanmakuEngine.ModeRolling,
    });
    inputs.Add(new DanmakuNativeInput
    {
        Id = 101,
        TextHash = NativeDanmakuEngine.ComputeTextHash("红字"),
        SourceIndex = 41,
        StartMs = 1200,
        Color = 0xFF0000,
        FontSize = 25f,
        MeasuredWidth = 100f,
        MeasuredHeight = 28f,
        Mode = NativeDanmakuEngine.ModeRolling,
    });
    inputs.Add(new DanmakuNativeInput
    {
        Id = 102,
        TextHash = NativeDanmakuEngine.ComputeTextHash("后期弹幕"),
        SourceIndex = 42,
        StartMs = 60_000,
        Color = 0xFFFFFF,
        FontSize = 25f,
        MeasuredWidth = 120f,
        MeasuredHeight = 28f,
        Mode = NativeDanmakuEngine.ModeRolling,
    });

    var loaded = engine.LoadBatch(inputs.ToArray(), mergeDuplicates: true);
    AssertEqual(43, loaded, "LoadBatch 计数");

    var cmdBuf = new DanmakuRenderCommand[64];
    AssertTrue(engine.TryQueryVisible(1500, cmdBuf, out var earlyCount), "QueryVisible(1500)");
    // 防重叠策略：滚动区（5 轨）放不下时可竖向扩展到屏幕 75% 高度（300*0.75/30 = 8 轨上限）。
    // t=1500 时前 5 条各占 1 轨，随后 3 条落到扩展轨道，因此可见数 >= 5 且 <= 8.
    AssertTrue(earlyCount >= 5 && earlyCount <= 8, $"t=1500 刚入场阶段滚动轨道应占满 5 条且扩展不超过 8 轨，实际={earlyCount}");

    AssertTrue(engine.TryQueryVisible(2500, cmdBuf, out var visCount), "QueryVisible(2500)");
    AssertTrue(visCount >= 5, $"t=2500 前批已进屏后轨道复用，应 >= 5 条，实际={visCount}");
    for (var i = 0; i < visCount; i++)
    {
        AssertTrue(cmdBuf[i].SourceIndex != 40 && cmdBuf[i].SourceIndex != 41, "屏蔽词和屏蔽色不得出现在可见指令中");
        AssertTrue(cmdBuf[i].TrackIndex >= 0 && cmdBuf[i].TrackIndex < 8, $"轨道索引越界（滚动区 5 轨 + 扩展至 75% 屏高共 8 轨）: {cmdBuf[i].TrackIndex}");
    }

    // 检查同轨道在 t=2500 无水平重叠
    for (var a = 0; a < visCount; a++)
    {
        for (var b = a + 1; b < visCount; b++)
        {
            if (cmdBuf[a].TrackIndex == cmdBuf[b].TrackIndex)
            {
                var overlap = !(cmdBuf[a].X + cmdBuf[a].Width <= cmdBuf[b].X || cmdBuf[b].X + cmdBuf[b].Width <= cmdBuf[a].X);
                AssertTrue(!overlap, $"同轨道 {cmdBuf[a].TrackIndex} 出现碰撞重叠");
            }
        }
    }

    // Seek 到 60_500ms：只看到后期弹幕（分配到轨道 0）
    AssertTrue(engine.Seek(60_000) >= 1, "Seek(60000)");
    AssertTrue(engine.TryQueryVisible(60_500, cmdBuf, out var seekVis), "QueryVisible(60500)");
    AssertEqual(1, seekVis, "Seek 后可见数量");
    AssertEqual(42u, cmdBuf[0].SourceIndex, "Seek 后可见条目");
    AssertEqual(0, cmdBuf[0].TrackIndex, "Seek 后重启轨道 0");
});

Console.WriteLine();
if (failed > 0)
{
    Console.Error.WriteLine($"FAILED: {failed} 个测试未通过");
    return 1;
}

RunTest("三缓冲布局快照 FFI：单消费者唯一取走 / 逐字段无撕裂 / 先释放引擎再读与释放读者安全", () =>
{
    var engine = NativeDanmakuEngine.Create();
    AssertTrue(engine is { IsNativeActive: true }, "NativeDanmakuEngine.Create 失败");

    using var reader = engine!.TakeLayoutReader();
    AssertTrue(reader is not null, "TakeLayoutReader 应返回有效消费端");
    AssertTrue(engine.TakeLayoutReader() is null, "二次 TakeLayoutReader 必须返回 null（单消费者所有权）");

    AssertTrue(!reader.TryRead(out _), "未发布前 TryRead 应返回 false");

    var cfg = new DanmakuEngineConfig
    {
        ViewportWidth = 1280f,
        ViewportHeight = 720f,
        TextOpacity = 0.75f,
    };
    engine.SetConfig(cfg, [], []);
    AssertTrue(engine.RebuildTracks(1234) == 0, "空引擎 RebuildTracks 应返回 0");

    AssertTrue(reader.TryRead(out var snap1), "RebuildTracks 后 TryRead 应读到新快照");
    AssertTrue(snap1.Epoch > 0, $"Epoch 应大于 0，实际 {snap1.Epoch}");
    AssertTrue(snap1.SeekMs == 1234, $"SeekMs 应为 1234，实际 {snap1.SeekMs}");
    AssertTrue(Math.Abs(snap1.ViewportWidth - 1280f) < 0.01f, $"ViewportWidth 应为 1280，实际 {snap1.ViewportWidth}");
    AssertTrue(Math.Abs(snap1.ViewportHeight - 720f) < 0.01f, $"ViewportHeight 应为 720，实际 {snap1.ViewportHeight}");
    AssertTrue(Math.Abs(snap1.TextOpacity - 0.75f) < 0.001f, $"TextOpacity 应为 0.75，实际 {snap1.TextOpacity}");
    AssertTrue(!reader.TryRead(out _), "无新发布时第二次 TryRead 应返回 false");

    // 再次发布后先销毁引擎，验证底层 Arc 解耦生命周期（零 UAF）
    AssertTrue(engine.RebuildTracks(5678) == 0, "第二次 RebuildTracks 应返回 0");
    engine.Dispose();

    AssertTrue(reader.TryRead(out var snap2), "引擎先释放后 reader 仍应安全读到最新快照");
    AssertTrue(snap2.Epoch > snap1.Epoch, $"snap2.Epoch ({snap2.Epoch}) 应大于 snap1.Epoch ({snap1.Epoch})");
    AssertTrue(snap2.SeekMs == 5678, $"snap2.SeekMs 应为 5678，实际 {snap2.SeekMs}");
    AssertTrue(!reader.TryRead(out _), "读完后 TryRead 应再次返回 false");
});

RunTest("完整渲染帧三缓冲 FFI：指令级跨语言传递 / 容量不足扩容不丢帧 / 先释放引擎后读取安全", () =>
{
    var engine = NativeDanmakuEngine.Create();
    AssertTrue(engine is { IsNativeActive: true }, "NativeDanmakuEngine.Create 失败");

    using var frameReader = engine!.TakeFrameReader();
    AssertTrue(frameReader is not null, "TakeFrameReader 应返回有效消费端");
    AssertTrue(engine.TakeFrameReader() is null, "二次 TakeFrameReader 必须返回 null");

    var cfg = new DanmakuEngineConfig
    {
        ViewportWidth = 1280f,
        ViewportHeight = 720f,
        LaneHeight = 36f,
        TextOpacity = 0.9f,
        EnableRolling = 1,
        RollingAreaRatio = 1.0f,
        RollingDurationMs = 5000,
    };
    engine.SetConfig(cfg, [], []);
    var inputs = new DanmakuNativeInput[6];
    for (uint i = 0; i < 6; i++)
    {
        inputs[i] = new DanmakuNativeInput
        {
            Id = 100 + i,
            SourceIndex = i,
            StartMs = 100,
            DurationMs = 5000,
            TextHash = i,
            FontSize = 24f,
            MeasuredWidth = 80f,
            MeasuredHeight = 28f,
            Color = 0xFFFFFF,
            Mode = NativeDanmakuEngine.ModeRolling,
        };
    }

    AssertTrue(engine.LoadBatch(inputs, false) == 6, "LoadBatch 应返回 6");
    AssertTrue(engine.RebuildTracks(100) > 0, "RebuildTracks 应分配轨道");
    AssertTrue(engine.PublishRenderFrame(500) == 6, "PublishRenderFrame(500) 应发布 6 条可见指令");

    var small = new DanmakuRenderCommand[2];
    var rc = frameReader!.TryAcquire(out var meta, small);
    AssertTrue(rc == NativeDanmakuEngine.QueryErrorCapacity, $"缓冲过小应返回 QueryErrorCapacity，实际 {rc}");
    AssertTrue(meta.VisibleCount == 6 && meta.PlayMs == 500, "容量不足时 meta 应准确返回所需数量");

    var full = new DanmakuRenderCommand[16];
    var retryRc = frameReader.CopyCurrent(out meta, full);
    AssertTrue(retryRc == 1 && meta.VisibleCount == 6, "CopyCurrent 扩容重试应完整取回 6 条渲染指令");
    for (var i = 0; i < 6; i++)
    {
        AssertTrue(full[i].Mode == NativeDanmakuEngine.ModeRolling && full[i].Visible == 1, "渲染指令模式与可见位应一致");
        AssertTrue(Math.Abs(full[i].Alpha - 0.9f) < 0.001f, "渲染指令透明度应一致");
    }

    // 再发布一帧并先释放引擎，证明 Arc 解耦生命周期
    AssertTrue(engine.PublishRenderFrame(900) == 6, "PublishRenderFrame(900) 应发布 6 条");
    var prevSeq = meta.FrameSeq;
    engine.Dispose();

    var postRc = frameReader.TryAcquire(out meta, full);
    AssertTrue(postRc == 1 && meta.FrameSeq > prevSeq && meta.PlayMs == 900 && meta.VisibleCount == 6,
        "引擎先释放后 frameReader 仍应无撕裂读出最新渲染帧");
    AssertTrue(frameReader.TryAcquire(out _, full) == 0, "读完后应返回 0");
});

if (failed > 0)
{
    Console.Error.WriteLine($"FAIL: {failed} 个新增测试失败");
    return 1;
}

// ==================== 端到端性能与分配基准 ====================
Console.WriteLine("== 端到端性能与托管分配基准（Original C# vs Optimized C# Fallback vs Rust FFI）==");
RunParseSortBenchmark(5_000);
RunParseSortBenchmark(30_000);
RunDensityBenchmark(30_000);
RunEngineQueryBenchmark(30_000);
RunEvalAdvancedBenchmark(10_000);

return 0;

static List<DanmakuInformation> GenerateDataset(Random rng, int count, bool sortedByTime)
{
    var list = new List<DanmakuInformation>(count);
    var hotTexts = new[] { "前方高能", "哈哈哈", "AWSL", "名场面", "好听", "泪目", "666666", "全体起立", "打卡", "妙啊" };
    for (var i = 0; i < count; i++)
    {
        var t = sortedByTime
            ? (i * (1800.0 / Math.Max(count, 1)))
            : rng.NextDouble() * 1800.0;
        var r = rng.NextDouble();
        int mode;
        string content;
        if (r < 0.01)
        {
            mode = 7;
            content = "[\"0.1\",\"0.2\",\"1-0.2\",\"3.0\",\"高级弹幕\",\"0\",\"0\",\"0.8\",\"0.7\",\"2500\",\"200\"]";
        }
        else if (r < 0.35)
        {
            mode = rng.NextDouble() < 0.8 ? 1 : (rng.NextDouble() < 0.5 ? 5 : 4);
            content = hotTexts[rng.Next(hotTexts.Length)];
        }
        else
        {
            mode = rng.NextDouble() < 0.85 ? 1 : (rng.NextDouble() < 0.5 ? 5 : 4);
            content = $"普通弹幕内容_{i % 4000}";
        }

        list.Add(new DanmakuInformation(
            (1_000_000_000L + i).ToString(CultureInfo.InvariantCulture),
            content,
            mode,
            t,
            (uint)(rng.NextDouble() < 0.8 ? 0xFFFFFF : 0x66CCFF),
            25));
    }

    return list;
}

static (double Ms, long Bytes) Measure(int warmup, int iters, Action action)
{
    for (var i = 0; i < warmup; i++)
    {
        action();
    }

    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();

    var allocBefore = GC.GetAllocatedBytesForCurrentThread();
    var sw = Stopwatch.StartNew();
    for (var i = 0; i < iters; i++)
    {
        action();
    }

    sw.Stop();
    var allocAfter = GC.GetAllocatedBytesForCurrentThread();
    return (sw.Elapsed.TotalMilliseconds / iters, (allocAfter - allocBefore) / iters);
}

static void RunParseSortBenchmark(int n)
{
    var data = GenerateDataset(new Random(42 + n), n, sortedByTime: false);
    var iters = n >= 20_000 ? 5 : 15;

    var (origMs, origBytes) = Measure(1, iters, () => _ = LegacyDanmakuParserBaseline.GetDanmakuList(data, true));
    var (optMs, optBytes) = Measure(1, iters, () => _ = BilibiliDanmakuParser.GetDanmakuListManagedOnly(data, true));
    var (rustMs, rustBytes) = Measure(1, iters, () => _ = BilibiliDanmakuParser.GetDanmakuList(data, true));

    Console.WriteLine($"[GetDanmakuList N={n,5}] Original C#: {origMs,7:F2} ms ({origBytes / 1024.0,7:F1} KB) | Optimized C#: {optMs,7:F2} ms ({optBytes / 1024.0,7:F1} KB) | Rust FFI: {rustMs,7:F2} ms ({rustBytes / 1024.0,7:F1} KB) | Speedup vs Orig: {origMs / Math.Max(rustMs, 0.001):F2}x");
}

static void RunDensityBenchmark(int n)
{
    var data = GenerateDataset(new Random(77), n, sortedByTime: false);
    var (csMs, csBytes) = Measure(3, 50, () => _ = DanmakuDensityCurveToolkit.SampleManagedOnly(data));
    var (rustMs, rustBytes) = Measure(3, 50, () => _ = DanmakuDensityCurveToolkit.Sample(data));
    Console.WriteLine($"[DensityCurve   N={n,5}] C# Managed : {csMs,7:F3} ms ({csBytes / 1024.0,7:F1} KB) | Rust FFI    : {rustMs,7:F3} ms ({rustBytes / 1024.0,7:F1} KB) | Speedup: {csMs / Math.Max(rustMs, 0.0001):F2}x");
}

static void RunEngineQueryBenchmark(int n)
{
    var rng = new Random(88);
    var inputs = new DanmakuNativeInput[n];
    for (var i = 0; i < n; i++)
    {
        inputs[i] = new DanmakuNativeInput
        {
            Id = (ulong)(i + 1),
            TextHash = (ulong)(i % 2000),
            SourceIndex = (uint)i,
            StartMs = (uint)rng.Next(0, 1_800_000),
            Color = 0xFFFFFF,
            FontSize = 25f,
            MeasuredWidth = 140f,
            MeasuredHeight = 28f,
            Mode = NativeDanmakuEngine.ModeRolling,
        };
    }

    using var engine = NativeDanmakuEngine.Create();
    var cfg = DanmakuEngineConfig.CreateDefault();
    engine.SetConfig(cfg);

    var (loadMs, loadBytes) = Measure(2, 10, () => _ = engine.LoadBatch(inputs, mergeDuplicates: true));
    var (seekMs, _) = Measure(2, 20, () => _ = engine.Seek(900_000));

    var cmdBuf = new DanmakuRenderCommand[512];
    var totalVisible = 0;
    var allocBefore = GC.GetAllocatedBytesForCurrentThread();
    var sw = Stopwatch.StartNew();
    for (var f = 0; f < 1000; f++)
    {
        if (engine.TryQueryVisible((uint)(900_000 + (f * 16)), cmdBuf, out var c))
        {
            totalVisible += c;
        }
    }

    sw.Stop();
    var allocAfter = GC.GetAllocatedBytesForCurrentThread();
    Console.WriteLine($"[EngineSession  N={n,5}] LoadBatch  : {loadMs,7:F2} ms ({loadBytes} B) | Seek Rebuild: {seekMs,7:F3} ms | 1000x QueryVisible: {sw.Elapsed.TotalMilliseconds:F2} ms ({sw.Elapsed.TotalMilliseconds:F3} us/frame, alloc={allocAfter - allocBefore} B, avgVis={totalVisible / 1000.0:F1})");
}

static void RunEvalAdvancedBenchmark(int n)
{
    var p = new AdvancedDanmakuParams
    {
        DurationMs = 4000,
        TransDurationMs = 2000,
        TransDelayMs = 500,
        AlphaDurationMs = 3000,
        AlphaDelayMs = 500,
        StartX = 0.1f,
        StartY = 0.2f,
        EndX = 0.9f,
        EndY = 0.8f,
        StartAlpha = 1f,
        EndAlpha = 0f,
    };

    var (csMs, _) = Measure(2, 20, () =>
    {
        float acc = 0;
        for (var i = 0; i < n; i++)
        {
            acc += NativeDanmakuEngine.EvalAdvancedManaged(p, i % 4000).X;
        }

        if (acc < 0)
        {
            Console.WriteLine(acc);
        }
    });

    var (rustMs, _) = Measure(2, 20, () =>
    {
        float acc = 0;
        for (var i = 0; i < n; i++)
        {
            acc += NativeDanmakuEngine.EvalAdvanced(p, i % 4000).X;
        }

        if (acc < 0)
        {
            Console.WriteLine(acc);
        }
    });

    Console.WriteLine($"[EvalAdvanced   N={n,5}] C# Managed : {csMs,7:F3} ms | Rust FFI    : {rustMs,7:F3} ms");
}
