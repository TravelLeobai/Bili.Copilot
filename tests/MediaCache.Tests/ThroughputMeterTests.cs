// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Media;

namespace MediaCache.Tests;

/// <summary>
/// 传输采样器（P0，只观测不改行为）的用例。
/// <para>
/// 守的是三件事：上游真实吞吐只算「真从上游取到的字节」；下游背压（写阻塞）与
/// 上游受限能分开；窗口滚动而不是全程累加 —— 否则恢复判定拿到的会是历史上平均值。
/// </para>
/// </summary>
internal static class ThroughputMeterTests
{
    public static void Register()
    {
        TestHost.Add("采样：缓存命中的字节不计入上游吞吐", () =>
        {
            var meter = new RelayThroughputMeter();

            // 一块从缓存来（1 MiB，无上游开销），一块真去上游（1 MiB，等上游 40ms）.
            meter.RecordBlock(1024 * 1024, true, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(1));
            meter.RecordBlock(1024 * 1024, false, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(1));

            var snapshot = meter.Snapshot();
            Assert.Equal(1024L * 1024, snapshot.Bytes, "上游字节只算非缓存那一块");
            Assert.Equal(1024L * 1024, snapshot.CachedBytes, "缓存字节单独计");
            Assert.True(snapshot.UpstreamBytesPerSecond > 0d, "上游吞吐应可算出");
        });

        TestHost.Add("采样：写阻塞但等上游不长 → 判下游背压，不是上游受限", () =>
        {
            var meter = new RelayThroughputMeter();

            // 播放器不读：写卡 200ms，块其实早就从缓存/上游拿到了.
            var stalled = meter.RecordBlock(64 * 1024, false, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(200));
            Assert.True(stalled, "写阻塞超过 25ms 应记一次 stall");

            var snapshot = meter.Snapshot();
            Assert.Equal(1, snapshot.Stalls, "stall 数");
            Assert.False(snapshot.IsNetworkLimited, "等上游只占墙钟极小部分，不该判上游受限");
        });

        TestHost.Add("采样：等上游占墙钟一半以上 → 判上游受限", () =>
        {
            var meter = new RelayThroughputMeter();
            meter.RecordBlock(256 * 1024, false, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(4));

            var snapshot = meter.Snapshot();
            Assert.True(snapshot.IsNetworkLimited, "等上游 > 墙钟一半应判上游受限");
            Assert.Equal(0, snapshot.Stalls, "写只花 4ms，不该记 stall");
        });

        TestHost.Add("采样：窗口滚动结算，快照不反映全程平均", () =>
        {
            var meter = new RelayThroughputMeter();

            // 先造一个「很快」的窗口：1 MiB / 10ms.
            meter.RecordBlock(1024 * 1024, false, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(1));
            var fast = meter.Snapshot();
            var fastRate = fast.UpstreamBytesPerSecond;

            // 等窗口自然过期（WindowSpan = 2s）后再采一次，应当结算成新窗口而不是继续累加.
            Thread.Sleep((int)RelayThroughputMeter.WindowSpan.TotalMilliseconds + 150);
            meter.RecordBlock(1024 * 1024, false, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1));

            var slow = meter.Snapshot();
            Assert.True(slow.Bytes <= 1024L * 1024, "新窗口不应把上一窗口的字节累加进来");
            Assert.True(slow.UpstreamBytesPerSecond < fastRate, "变慢后吞吐应下降，而不是被历史平均拉平");
        });

        TestHost.Add("采样：报点每 16 块放行一次", () =>
        {
            var meter = new RelayThroughputMeter();
            var allowed = 0;
            for (var i = 0; i < RelayThroughputMeter.ReportInterval * 3; i++)
            {
                if (meter.TryBeginReport())
                {
                    allowed++;
                }
            }

            Assert.Equal(3, allowed, "48 块应恰好放行 3 次");
        });

        TestHost.Add("采样：上游受限只在翻状态时记一次", () =>
        {
            var meter = new RelayThroughputMeter();
            meter.RecordBlock(256 * 1024, false, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(4));

            Assert.True(meter.NoteNetworkLimitedTransition(meter.Snapshot()), "第一次翻成上游受限应返回 true");
            Assert.False(meter.NoteNetworkLimitedTransition(meter.Snapshot()), "状态没变不该重复报");

            var clear = new RelayThroughputSnapshot(256 * 1024, 1000d, 10d, 4d, 0, 8, 0);
            Assert.False(meter.NoteNetworkLimitedTransition(clear), "翻回不受限时不该当成新告警");
        });
    }
}
