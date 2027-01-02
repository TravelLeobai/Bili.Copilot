// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BiliCopilot.LiveParser.Tests;
using BiliCopilot.UI.Services.Live;

internal static class Program
{
    private static int _failures;

    private static int Main(string[] args)
    {
        var fallbackOnly = args.Contains("--fallback-only", StringComparer.OrdinalIgnoreCase);
        Console.WriteLine($"[env] NativeLiveParser.Available = {NativeLiveParser.Available} (fallbackOnly={fallbackOnly})");
        if (!fallbackOnly && !NativeLiveParser.Available)
        {
            Console.WriteLine("[FAIL] bilicopilot_native.dll 不可用，无法执行 Rust FFI 对拍与基准");
            return 1;
        }

        if (fallbackOnly && NativeLiveParser.Available)
        {
            Console.WriteLine("[FAIL] fallback-only 模式下 NativeLiveParser.Available 应为 false");
            return 1;
        }

        RunTest("1. 全命令集对拍（Original C# vs Optimized C# vs Rust FFI，含转义/代理对/protobuf/后置cmd）", () => TestDifferentialAllCommands(fallbackOnly));
        RunTest("2. 真实 ZLibStream (protover=2) 与 BrotliStream (protover=3) 混合批处理对拍", () => TestCompressedMixedBatches(fallbackOnly));
        RunTest("3. 大批量（>100条）触发初始 Arena/数组扩容重试依然 100% 一致", () => TestLargeBatchOverflowResize(fallbackOnly));
        RunTest("4. LiveDanmakuClient.BatchParsed 与 legacy MessageReceived 双路径端到端测试", TestLiveDanmakuClientPaths);
        RunTest("5. 畸形 JSON / 截断包头 / 未知命令安全处理与单条 ParseUtf8 对拍", () => TestEdgeCasesAndSingleJson(fallbackOnly));
        RunTest("6. 直播间状态消息（LIVE/PREPARING/ROOM_CHANGE/ROOM_REAL_TIME_MESSAGE_UPDATE）Rust 与 C# 回退 100% 一致", () => TestRoomStateParity(fallbackOnly));

        Console.WriteLine();
        if (_failures > 0)
        {
            Console.WriteLine($"测试失败：{_failures} 项失败");
            return 1;
        }

        Console.WriteLine("全部 6 组对拍/集成测试 PASS！");
        Console.WriteLine();

        var runBench = !fallbackOnly && (args.Length == 0 || !args.Contains("--no-bench", StringComparer.OrdinalIgnoreCase));
        if (runBench)
        {
            RunBenchmarks();
        }

        return 0;
    }

    private static void RunTest(string name, Action body)
    {
        try
        {
            body();
            Console.WriteLine($"  PASS  {name}");
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"  FAIL  {name}: {ex.Message}");
        }
    }

    private static void TestDifferentialAllCommands(bool fallbackOnly)
    {
        var messages = new List<string>
        {
            // 1) DANMU_MSG 带后缀、emote index 12 (// -> https:)、user.base.face、JSON转义+代理对表情、勋章、等级
            """{"cmd":"DANMU_MSG:4:0:2:2:2:0","info":[[0,1,2,3,4,5,6,7,8,9,10,11,{"emoticon_unique":"upower_1","url":"//i0.hdslb.com/bfs/emote/e1.png"},13,14,{"user":{"base":{"face":"https://i0.hdslb.com/face1.jpg"}}}],"你好 \u4e16\u754c \ud83d\ude00 \"quoted\" \\slash",[1001,"Alice\\1"],[15,"粉丝牌"],[32]]}""",
            // 2) DANMU_MSG emote index 13 (http:// -> https://)、fallback user.face、"cmd" 放在 "info" 后面
            """{"info":[[0,1,2,3,4,5,6,7,8,9,10,11,{"emoticon_unique":"","url":"http://ignored"},{"emoticon_unique":"e_13","url":"http://i0.hdslb.com/e13.png"},14,{"user":{"face":"https://i0.hdslb.com/face2.jpg"}}],"第二条弹幕",[1002,"Bob"],[0,""],[7]],"cmd":"DANMU_MSG"}""",
            // 3) DANMU_MSG emote index 11 & 14 优先级验证（11 优先于 14，且 12/13 不存在）
            """{"cmd":"DANMU_MSG","info":[[0,1,2,3,4,5,6,7,8,9,10,{"emoticon_unique":"e_11","url":"https://i0.hdslb.com/e11.png"},{},{},{"emoticon_unique":"e_14","url":"https://i0.hdslb.com/e14.png"},{"user":{"base":{"face":""},"face":"https://i0.hdslb.com/face3.jpg"}}],"表情优先级",[1003,"Carol"],[8,"牌子"],[18]]}""",
            // 4) SEND_GIFT
            """{"cmd":"SEND_GIFT","data":{"uname":"GiftUser","giftName":"小花花","num":5,"price":100,"coin_type":"gold","face":"https://i0.hdslb.com/g.jpg","medal_info":{"medal_level":12,"medal_name":"花牌"}}}""",
            // 5) SUPER_CHAT_MESSAGE & SUPER_CHAT_MESSAGE_JPN
            """{"cmd":"SUPER_CHAT_MESSAGE","data":{"message":"主播加油！","price":50,"background_color":"#EDF5FF","user_info":{"uname":"ScUser","face":"https://i0.hdslb.com/sc.jpg"},"medal_info":{"medal_level":21,"medal_name":"舰长牌"}}}""",
            """{"cmd":"SUPER_CHAT_MESSAGE_JPN","data":{"message":"がんばって","price":100,"background_color":"#FFE6B5","user_info":{"uname":"JpnUser","face":"https://i0.hdslb.com/jp.jpg"},"medal_info":{"medal_level":3,"medal_name":"日牌"}}}""",
            // 6) GUARD_BUY
            """{"cmd":"GUARD_BUY","data":{"uname":"Captain","gift_name":"舰长","num":1,"price":198000,"guard_level":3}}""",
            // 7) INTERACT_WORD (uinfo.base)
            """{"cmd":"INTERACT_WORD","data":{"msg_type":1,"uinfo":{"base":{"name":"EnterUser","face":"https://i0.hdslb.com/u1.jpg"}}}}""",
            // 8) INTERACT_WORD_V2 (pb protobuf base64: field 2 = "ProtoUser", field 3 = "https://i0.hdslb.com/pb.jpg")
            BuildInteractV2Json(2, "ProtoUser", "https://i0.hdslb.com/pb.jpg"),
            // 9) INTERACT_WORD fallback uname + msg_type 3/4/5/99
            """{"cmd":"INTERACT_WORD","data":{"msg_type":3,"uname":"ShareUser"}}""",
            """{"cmd":"INTERACT_WORD","data":{"msg_type":4,"uname":"SpecialUser"}}""",
            """{"cmd":"INTERACT_WORD","data":{"msg_type":5,"uname":"MutualUser"}}""",
            """{"cmd":"INTERACT_WORD","data":{"msg_type":99,"uname":"OtherUser"}}""",
            // 10) 未识别命令应返回 null / 跳过
            """{"cmd":"WATCHED_CHANGE","data":{"num":12345}}""",
            """{"cmd":"ONLINE_RANK_COUNT","data":{"count":99}}""",
        };

        var rawPacket = BuildMultiFramePacket(messages, protoVer: 0, includeAuthReply: true, includeHeartbeatReply: true);
        AssertThreeWayEqual(rawPacket, expectedAuthReply: true, fallbackOnly);
    }

    private static void TestCompressedMixedBatches(bool fallbackOnly)
    {
        var innerA = BuildMultiFramePacket(
        [
            """{"cmd":"DANMU_MSG:4:0:2","info":[[0,1,2,3,4,5,6,7,8,9,10,11,{"emoticon_unique":"u1","url":"//i0.hdslb.com/e.png"},13,14,{"user":{"base":{"face":"https://f.jpg"}}}],"zlib弹幕1",[1,"U1"],[5,"M1"],[10]]}""",
            """{"cmd":"SEND_GIFT","data":{"uname":"U2","giftName":"小心心","num":10,"price":0,"coin_type":"silver","face":"https://f2.jpg","medal_info":{"medal_level":1,"medal_name":"心"}}}""",
        ], protoVer: 0);

        var innerB = BuildMultiFramePacket(
        [
            """{"cmd":"SUPER_CHAT_MESSAGE","data":{"message":"SC消息\\n换行","price":30,"background_color":"#FFF","user_info":{"uname":"U3","face":"https://f3.jpg"},"medal_info":{"medal_level":9,"medal_name":"牌"}}}""",
            """{"cmd":"GUARD_BUY","data":{"uname":"U4","gift_name":"提督","num":1,"price":1998000,"guard_level":2}}""",
            BuildInteractV2Json(1, "V2进场", "https://i0.hdslb.com/v2.jpg"),
        ], protoVer: 0);

        // 1) protover=2 (ZLibStream 真实动态/固定哈夫曼压缩) + 尾部裸帧
        var zlibPkt = ConcatBytes(
            WrapFrame(protoVer: 1, op: 8, body: """{"code":0}"""u8),
            WrapFrame(protoVer: 2, op: 5, body: CompressZlib(innerA)),
            WrapFrame(protoVer: 2, op: 5, body: CompressZlib(innerB)));
        AssertThreeWayEqual(zlibPkt, expectedAuthReply: true, fallbackOnly);

        // 2) protover=3 (BrotliStream 压缩) 包裹内层帧 + 内嵌 zlib
        var brotliPayload = ConcatBytes(innerA, WrapFrame(protoVer: 2, op: 5, body: CompressZlib(innerB)));
        var brotliPkt = WrapFrame(protoVer: 3, op: 5, body: CompressBrotli(brotliPayload));
        AssertThreeWayEqual(brotliPkt, expectedAuthReply: false, fallbackOnly);
    }

    private static void TestLargeBatchOverflowResize(bool fallbackOnly)
    {
        var list = new List<string>(150);
        for (var i = 0; i < 150; i++)
        {
            list.Add($$$$"""{"cmd":"DANMU_MSG","info":[[0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,{"user":{"base":{"face":"https://i0.hdslb.com/f{{{{i}}}}.jpg"}}}],"第{{{{i}}}}条长文本弹幕内容测试缓冲区自动扩容是否无损通过！",[{{{{i}}}},"User_{{{{i}}}}"],[{{{{i % 30}}}},"粉丝牌{{{{i % 10}}}}"],[{{{{i % 40}}}}]]}""");
        }

        var raw = WrapFrame(protoVer: 2, op: 5, body: CompressZlib(BuildMultiFramePacket(list, protoVer: 0)));
        AssertThreeWayEqual(raw, expectedAuthReply: false, fallbackOnly);
    }

    private static void TestLiveDanmakuClientPaths()
    {
        var pkt = ConcatBytes(
            WrapFrame(protoVer: 1, op: 8, body: """{"code":0}"""u8),
            WrapFrame(protoVer: 3, op: 5, body: CompressBrotli(BuildMultiFramePacket(
            [
                """{"cmd":"DANMU_MSG","info":[[0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,{"user":{"base":{"face":"https://a.jpg"}}}],"客户端批测试",[1,"ClientUser"],[4,"牌"],[11]]}""",
                """{"cmd":"SEND_GIFT","data":{"uname":"Gifter","giftName":"辣条","num":2,"price":100,"coin_type":"silver","face":"https://g.jpg"}}""",
            ], protoVer: 0))));

        // Path A: BatchParsed (Rust FFI fast path)
        var clientBatch = new LiveDanmakuClient();
        var statesA = new List<string>();
        var itemsA = new List<LiveInteractionItem>();
        try
        {
            clientBatch.StateChanged += (_, s) => statesA.Add(s);
            clientBatch.BatchParsed += (_, batch) => itemsA.AddRange(batch);
            clientBatch.ProcessPackets(pkt);
        }
        finally
        {
            clientBatch.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        AssertEqual(1, statesA.Count, "BatchParsed 应收到认证状态");
        AssertEqual("弹幕认证成功", statesA[0], "认证状态文本");
        AssertEqual(2, itemsA.Count, "BatchParsed 应解析出 2 条消息");
        AssertEqual("客户端批测试", itemsA[0].Text, "第一条弹幕文本");
        AssertEqual("辣条", itemsA[1].GiftName, "第二条礼物名");

        // Path B: legacy MessageReceived (PlayerViewModel 兼容路径，无 MemoryStream)
        var clientLegacy = new LiveDanmakuClient();
        var statesB = new List<string>();
        var itemsB = new List<LiveInteractionItem>();
        try
        {
            clientLegacy.StateChanged += (_, s) => statesB.Add(s);
            clientLegacy.MessageReceived += (_, e) =>
            {
                var parsed = LiveMessageParser.Parse(e.Command, e.Data);
                if (parsed is not null)
                {
                    itemsB.Add(parsed);
                }
            };
            clientLegacy.ProcessPackets(pkt);
        }
        finally
        {
            clientLegacy.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        AssertEqual(1, statesB.Count, "MessageReceived 应收到认证状态");
        AssertItemsEqual(itemsA, itemsB, "BatchParsed vs MessageReceived");
    }

    private static void TestEdgeCasesAndSingleJson(bool fallbackOnly)
    {
        var single = Encoding.UTF8.GetBytes("""{"cmd":"DANMU_MSG","info":[[0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,{"user":{"base":{"face":"https://x.jpg"}}}],"单条JSON",[9,"Single"],[2,"牌"],[6]]}""");
        using var doc = JsonDocument.Parse(single);
        var fromDoc = LiveMessageParser.Parse("DANMU_MSG", doc.RootElement);
        var fromUtf8 = LiveMessageParser.ParseUtf8(single);
        var fromManaged = LiveMessageParser.ParseUtf8Managed(single);
        AssertItemEqual(fromDoc!, fromUtf8!, "ParseUtf8(Rust)");
        AssertItemEqual(fromDoc!, fromManaged!, "ParseUtf8Managed");

        // 畸形 JSON 包与正常包混在一起 + 截断尾包：正常包必须照常解析，不得抛异常
        var mixed = ConcatBytes(
            WrapFrame(protoVer: 0, op: 5, body: "{broken json"u8),
            WrapFrame(protoVer: 0, op: 5, body: single),
            new byte[] { 0, 0, 0, 100, 0, 16, 0, 0, 0, 0, 0, 5, 0, 0, 0, 1 });

        var sinkRust = new List<LiveInteractionItem>();
        var usedNative = LiveMessageParser.TryParsePackets(mixed, sinkRust, out _);
        AssertEqual(!fallbackOnly, usedNative, "TryParsePackets 原生使用标志");
        AssertEqual(1, sinkRust.Count, "畸形与截断不应丢掉正常包");
        AssertEqual("单条JSON", sinkRust[0].Text, "正常包文本");
    }

    private static void AssertThreeWayEqual(byte[] packetBytes, bool expectedAuthReply, bool fallbackOnly)
    {
        var orig = new List<LiveInteractionItem>();
        var origAuth = false;
        OriginalBaseline.ParsePacketsOriginal(packetBytes, orig, ref origAuth);

        var opt = new List<LiveInteractionItem>();
        LiveMessageParser.ParsePacketsManaged(packetBytes, opt, out var optAuth);

        var rust = new List<LiveInteractionItem>();
        var usedNative = LiveMessageParser.TryParsePackets(packetBytes, rust, out var rustAuth);

        AssertEqual(!fallbackOnly, usedNative, "TryParsePackets 原生使用标志");
        AssertEqual(expectedAuthReply, origAuth, "Original authReply");
        AssertEqual(origAuth, optAuth, "Optimized authReply");
        AssertEqual(origAuth, rustAuth, "Rust authReply");

        AssertItemsEqual(orig, opt, "Original C# vs Optimized C#");
        AssertItemsEqual(orig, rust, "Original C# vs Rust FFI");
    }

    private static void AssertItemsEqual(List<LiveInteractionItem> expected, List<LiveInteractionItem> actual, string label)
    {
        AssertEqual(expected.Count, actual.Count, $"{label}: Count");
        for (var i = 0; i < expected.Count; i++)
        {
            AssertItemEqual(expected[i], actual[i], $"{label}[{i}]");
        }
    }

    private static void AssertItemEqual(LiveInteractionItem e, LiveInteractionItem a, string ctx)
    {
        AssertEqual(e.Kind, a.Kind, $"{ctx}.Kind");
        AssertEqual(e.Command, a.Command, $"{ctx}.Command");
        AssertEqual(e.UserName, a.UserName, $"{ctx}.UserName");
        AssertEqual(e.Avatar, a.Avatar, $"{ctx}.Avatar");
        AssertEqual(e.Text, a.Text, $"{ctx}.Text");
        AssertEqual(e.UserLevel, a.UserLevel, $"{ctx}.UserLevel");
        AssertEqual(e.MedalLevel, a.MedalLevel, $"{ctx}.MedalLevel");
        AssertEqual(e.MedalName, a.MedalName, $"{ctx}.MedalName");
        AssertEqual(e.GiftName, a.GiftName, $"{ctx}.GiftName");
        AssertEqual(e.GiftCount, a.GiftCount, $"{ctx}.GiftCount");
        AssertEqual(e.GiftPrice, a.GiftPrice, $"{ctx}.GiftPrice");
        AssertEqual(e.CoinType, a.CoinType, $"{ctx}.CoinType");
        AssertEqual(e.GuardLevel, a.GuardLevel, $"{ctx}.GuardLevel");
        AssertEqual(e.BackgroundColor, a.BackgroundColor, $"{ctx}.BackgroundColor");
        AssertEqual(e.EmoteUrl, a.EmoteUrl, $"{ctx}.EmoteUrl");
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{message} 期望=[{expected}] 实际=[{actual}]");
        }
    }

    // ========================================================================
    // 3-Way Benchmark: Original C# vs Optimized C# vs Rust FFI
    // ========================================================================

    private static void RunBenchmarks()
    {
        Console.WriteLine("=== 性能与托管分配对比基准（Release, 20条混合直播消息/批 × 2000批 = 40,000条消息） ===");

        var inner = BuildRealistic20MessageInnerBatch();
        var zlibBatch = WrapFrame(protoVer: 2, op: 5, body: CompressZlib(inner));
        var brotliBatch = WrapFrame(protoVer: 3, op: 5, body: CompressBrotli(inner));

        Console.WriteLine($"样本大小：未压缩内层={inner.Length} B | protover=2(Zlib)={zlibBatch.Length} B | protover=3(Brotli)={brotliBatch.Length} B");
        Console.WriteLine();

        const int warmup = 100;
        const int iters = 2000;

        RunBenchSuite("Workload A: protover=2 (Zlib 压缩包)", zlibBatch, isBrotli: false, warmup, iters);
        Console.WriteLine();
        RunBenchSuite("Workload B: protover=3 (Brotli 压缩包)", brotliBatch, isBrotli: true, warmup, iters);
    }

    private static void RunBenchSuite(string title, byte[] packet, bool isBrotli, int warmup, int iters)
    {
        Console.WriteLine(title);
        var sink = new List<LiveInteractionItem>(32);
        var rawMsgs = new NativeLiveParser.LiveParsedMessageNative[64];
        var rawArena = new byte[64 * 1024];

        var rOrig = Measure(warmup, iters, () =>
        {
            sink.Clear();
            var auth = false;
            OriginalBaseline.ParsePacketsOriginal(packet, sink, ref auth);
            return sink.Count;
        });

        var rOpt = Measure(warmup, iters, () =>
        {
            sink.Clear();
            LiveMessageParser.ParsePacketsManaged(packet, sink, out _);
            return sink.Count;
        });

        var rRustMat = Measure(warmup, iters, () =>
        {
            sink.Clear();
            LiveMessageParser.TryParsePackets(packet, sink, out _);
            return sink.Count;
        });

        var rRustRaw = Measure(warmup, iters, () =>
        {
            if (!isBrotli)
            {
                return (int)NativeLiveParser.TryParseBatchRaw(packet, rawMsgs, rawArena, out _);
            }

            var body = packet.AsSpan(16);
            if (!LiveMessageParser.TryDecompressBrotliPooled(body, out var rented, out var written))
            {
                return 0;
            }

            try
            {
                return (int)NativeLiveParser.TryParseBatchRaw(rented.AsSpan(0, written), rawMsgs, rawArena, out _);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        });

        PrintBenchRow("Original C# (MemoryStream+JsonDoc)", rOrig, iters, rOrig);
        PrintBenchRow("Optimized C# (ArrayPool+Utf8Reader)", rOpt, iters, rOrig);
        PrintBenchRow("Rust FFI (bili_live_parse_batch->Item)", rRustMat, iters, rOrig);
        PrintBenchRow("Rust FFI (bili_live_parse_batch Raw)", rRustRaw, iters, rOrig);
    }

    private static (double Ms, double BytesPerBatch, long TotalMsgs) Measure(int warmup, int iters, Func<int> body)
    {
        long sum = 0;
        for (var i = 0; i < warmup; i++)
        {
            sum += body();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        long totalMsgs = 0;
        for (var i = 0; i < iters; i++)
        {
            totalMsgs += body();
        }

        sw.Stop();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        GC.KeepAlive(sum);
        return (sw.Elapsed.TotalMilliseconds, (allocAfter - allocBefore) / (double)iters, totalMsgs);
    }

    private static void PrintBenchRow(
        string name,
        (double Ms, double BytesPerBatch, long TotalMsgs) r,
        int iters,
        (double Ms, double BytesPerBatch, long TotalMsgs) baseline)
    {
        var msgsPerSec = r.TotalMsgs / (r.Ms / 1000.0);
        var speedup = baseline.Ms / r.Ms;
        var allocRatio = baseline.BytesPerBatch > 0 ? r.BytesPerBatch / baseline.BytesPerBatch : 0;
        Console.WriteLine($"  {name,-40} {r.Ms,8:F2} ms ({speedup,5:F2}x) | {msgsPerSec,10:N0} msg/s | {r.BytesPerBatch,9:F1} B/批 ({allocRatio * 100,5:F1}%)");
    }

    private static byte[] BuildRealistic20MessageInnerBatch()
    {
        var msgs = new List<string>(20);
        for (var i = 0; i < 14; i++)
        {
            var emote = i % 4 == 0
                ? """{"emoticon_unique":"up_1","url":"//i0.hdslb.com/bfs/emote/em.png"}"""
                : "0";
            msgs.Add($$$$"""{"cmd":"DANMU_MSG:4:0:2:2:2:0","info":[[0,1,2,3,4,5,6,7,8,9,10,11,{{{{emote}}}},13,14,{"user":{"base":{"face":"https://i0.hdslb.com/bfs/face/avatar_{{{{i}}}}.jpg"}}}],"高能预警前方名场面弹幕内容 #{{{{i}}}} 哈哈哈",[1000{{{{i}}}},"观众_{{{{i}}}}"],[{{{{(i % 20) + 1}}}},"粉丝勋章"],[{{{{(i % 35) + 1}}}}]]}""");
        }

        for (var i = 0; i < 3; i++)
        {
            msgs.Add(BuildInteractV2Json(1, $"进场路人_{i}", $"https://i0.hdslb.com/bfs/face/enter_{i}.jpg"));
        }

        for (var i = 0; i < 2; i++)
        {
            msgs.Add($$$$"""{"cmd":"SEND_GIFT","data":{"uname":"土豪{{{{i}}}}","giftName":"小花花","num":{{{{i + 1}}}},"price":100,"coin_type":"gold","face":"https://i0.hdslb.com/bfs/face/g{{{{i}}}}.jpg","medal_info":{"medal_level":12,"medal_name":"主牌"}}}""");
        }

        msgs.Add("""{"cmd":"SUPER_CHAT_MESSAGE","data":{"message":"主播这波操作太帅了！","price":50,"background_color":"#EDF5FF","user_info":{"uname":"SC老板","face":"https://i0.hdslb.com/bfs/face/sc.jpg"},"medal_info":{"medal_level":24,"medal_name":"舰长牌"}}}""");
        return BuildMultiFramePacket(msgs, protoVer: 0);
    }

    private static string BuildInteractV2Json(int msgType, string userName, string avatar)
    {
        // Minimal protobuf: field 2 (0x12) = userName, field 3 (0x1A) = avatar
        var unameBytes = Encoding.UTF8.GetBytes(userName);
        var avatarBytes = Encoding.UTF8.GetBytes(avatar);
        var pb = new List<byte>();
        pb.Add(0x12);
        pb.Add((byte)unameBytes.Length);
        pb.AddRange(unameBytes);
        pb.Add(0x1A);
        pb.Add((byte)avatarBytes.Length);
        pb.AddRange(avatarBytes);
        var b64 = Convert.ToBase64String(pb.ToArray());
        return $$$"""{"cmd":"INTERACT_WORD_V2","data":{"msg_type":{{{msgType}}},"pb":"{{{b64}}}"}}""";
    }

    private static byte[] BuildMultiFramePacket(IEnumerable<string> jsons, ushort protoVer, bool includeAuthReply = false, bool includeHeartbeatReply = false)
    {
        using var ms = new MemoryStream();
        if (includeAuthReply)
        {
            ms.Write(WrapFrame(protoVer: 1, op: 8, body: """{"code":0}"""u8));
        }

        if (includeHeartbeatReply)
        {
            ms.Write(WrapFrame(protoVer: 1, op: 3, body: new byte[] { 0, 0, 0x10, 0x00 }));
        }

        foreach (var json in jsons)
        {
            ms.Write(WrapFrame(protoVer, op: 5, body: Encoding.UTF8.GetBytes(json)));
        }

        return ms.ToArray();
    }

    private static byte[] WrapFrame(ushort protoVer, int op, ReadOnlySpan<byte> body)
    {
        var total = 16 + body.Length;
        var buf = new byte[total];
        buf[0] = (byte)(total >> 24);
        buf[1] = (byte)(total >> 16);
        buf[2] = (byte)(total >> 8);
        buf[3] = (byte)total;
        buf[4] = 0;
        buf[5] = 16;
        buf[6] = (byte)(protoVer >> 8);
        buf[7] = (byte)protoVer;
        buf[8] = (byte)(op >> 24);
        buf[9] = (byte)(op >> 16);
        buf[10] = (byte)(op >> 8);
        buf[11] = (byte)op;
        buf[15] = 1;
        body.CopyTo(buf.AsSpan(16));
        return buf;
    }

    private static byte[] CompressZlib(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }

        return ms.ToArray();
    }

    private static byte[] CompressBrotli(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var br = new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            br.Write(raw, 0, raw.Length);
        }

        return ms.ToArray();
    }

    private static byte[] ConcatBytes(params byte[][] parts)
    {
        var total = 0;
        foreach (var p in parts)
        {
            total += p.Length;
        }

        var res = new byte[total];
        var offset = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, res, offset, p.Length);
            offset += p.Length;
        }

        return res;
    }

    private static void TestRoomStateParity(bool fallbackOnly)
    {
        var cases = new (string Json, string ExpectedCmd, string ExpectedText)[]
        {
            ("""{"cmd":"LIVE","roomid":123}""", "LIVE", string.Empty),
            ("""{"cmd":"PREPARING","roomid":123}""", "PREPARING", string.Empty),
            ("""{"cmd":"ROOM_CHANGE","data":{"title":"测试新标题"}}""", "ROOM_CHANGE", "测试新标题"),
            ("""{"cmd":"ROOM_REAL_TIME_MESSAGE_UPDATE","data":{"fans":987654}}""", "ROOM_REAL_TIME_MESSAGE_UPDATE", "987654"),
            ("""{"cmd":"ROOM_REAL_TIME_MESSAGE_UPDATE","data":{"fans":"12345"}}""", "ROOM_REAL_TIME_MESSAGE_UPDATE", "12345"),
        };

        foreach (var (json, expectedCmd, expectedText) in cases)
        {
            var utf8 = Encoding.UTF8.GetBytes(json);

            // 1. Managed Utf8JsonReader fallback path
            var managed = LiveMessageParser.ParseUtf8Managed(utf8);
            if (managed is null || managed.Kind != LiveInteractionKind.System || managed.Command != expectedCmd || managed.Text != expectedText)
            {
                throw new InvalidOperationException($"ParseUtf8Managed 不一致: json={json}, actual={managed?.Kind}/{managed?.Command}/{managed?.Text}");
            }

            // 2. Managed JsonDocument path
            using var doc = JsonDocument.Parse(utf8);
            var dom = LiveMessageParser.Parse(expectedCmd, doc.RootElement);
            if (dom is null || dom.Kind != LiveInteractionKind.System || dom.Command != expectedCmd || dom.Text != expectedText)
            {
                throw new InvalidOperationException($"Parse(DOM) 不一致: json={json}, actual={dom?.Kind}/{dom?.Command}/{dom?.Text}");
            }

            // 3. Rust native path (when available)
            if (!fallbackOnly)
            {
                if (!NativeLiveParser.TryParseSingleJson(utf8, out var native)
                    || native is null
                    || native.Kind != LiveInteractionKind.System
                    || native.Command != expectedCmd
                    || native.Text != expectedText)
                {
                    throw new InvalidOperationException($"Rust TryParseSingleJson 不一致: json={json}");
                }
            }
        }
    }
}
