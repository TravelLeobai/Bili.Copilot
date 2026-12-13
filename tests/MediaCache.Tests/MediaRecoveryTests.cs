// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Net;
using BiliCopilot.UI.Services.Media;

namespace MediaCache.Tests;

/// <summary>
/// 上游异常恢复（P2）：换地址 / 续期 / 退避的状态机与代理内真实取块路径。
/// <para>
/// 守的边界：签名过期不能原地重试同一 URL；换地址只换同一实体（同路径）的备用节点；
/// 短时故障先退避、连输两次才换节点；确定性错误立刻放弃；缓存 key 不因换地址改变。
/// </para>
/// </summary>
internal static class MediaRecoveryTests
{
    private const string EntityPath = "/media/test.m4s";
    private const int BlockSize = 256 * 1024;

    public static void Register()
    {
        RegisterPlannerTests();
        RegisterProxyTests();
        RegisterTrackIndependenceTests();
    }

    private static void RegisterPlannerTests()
    {
        TestHost.Add("恢复：签名临近过期 + 有续期 → 先续期", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var address = new MediaUpstreamAddress(UrlFor(now.AddSeconds(30)));
            var state = new MediaUpstreamRecoveryState(new MediaUpstreamRecoveryOptions { RetryBackoff = TimeSpan.Zero });

            state.NoteAttempt();
            var action = state.NoteFailure(MediaUpstreamFailureKind.Retryable, address, hasAlternate: true, canRefresh: true);
            Assert.Equal(MediaUpstreamRecoveryAction.RefreshAddress, action, "剩 30 秒应先续期");
        });

        TestHost.Add("恢复：签名临近过期 + 没续期但有备用 → 换地址，不原地重试过期 URL", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var address = new MediaUpstreamAddress(UrlFor(now.AddSeconds(30)));
            var state = new MediaUpstreamRecoveryState(new MediaUpstreamRecoveryOptions { RetryBackoff = TimeSpan.Zero });

            state.NoteAttempt();
            var action = state.NoteFailure(MediaUpstreamFailureKind.Retryable, address, hasAlternate: true, canRefresh: false);
            Assert.Equal(MediaUpstreamRecoveryAction.RotateAddress, action, "过期地址不许原地重试");
        });

        TestHost.Add("恢复：签名临近过期 + 没续期也没备用 → 直接放弃", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var address = new MediaUpstreamAddress(UrlFor(now.AddSeconds(30)));
            var state = new MediaUpstreamRecoveryState(new MediaUpstreamRecoveryOptions { RetryBackoff = TimeSpan.Zero });

            state.NoteAttempt();
            var action = state.NoteFailure(MediaUpstreamFailureKind.Retryable, address, hasAlternate: false, canRefresh: false);
            Assert.Equal(MediaUpstreamRecoveryAction.GiveUp, action, "没有可换的地址就如实失败");
        });

        TestHost.Add("恢复：签名新鲜却 403 → 换节点比原地重试更优先", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var address = new MediaUpstreamAddress(UrlFor(now.AddSeconds(3600)));
            var state = new MediaUpstreamRecoveryState(new MediaUpstreamRecoveryOptions { RetryBackoff = TimeSpan.Zero });

            state.NoteAttempt();
            var action = state.NoteFailure(MediaUpstreamFailureKind.Retryable, address, hasAlternate: true, canRefresh: true);
            Assert.Equal(MediaUpstreamRecoveryAction.RotateAddress, action, "签名还有效时 403 是节点级拒绝");
        });

        TestHost.Add("恢复：确定性错误（404）立刻放弃，不浪费重试", () =>
        {
            var address = new MediaUpstreamAddress(UrlFor(DateTimeOffset.UtcNow.AddSeconds(3600)));
            var state = new MediaUpstreamRecoveryState(new MediaUpstreamRecoveryOptions { RetryBackoff = TimeSpan.Zero });

            state.NoteAttempt();
            var action = state.NoteFailure(MediaUpstreamFailureKind.Permanent, address, hasAlternate: true, canRefresh: true);
            Assert.Equal(MediaUpstreamRecoveryAction.GiveUp, action, "404 换节点也没用");
        });

        TestHost.Add("恢复：短时故障先退避，连输两次才换节点", () =>
        {
            var address = new MediaUpstreamAddress(UrlFor(DateTimeOffset.UtcNow.AddSeconds(3600)));
            var state = new MediaUpstreamRecoveryState(new MediaUpstreamRecoveryOptions { RetryBackoff = TimeSpan.Zero });

            state.NoteAttempt();
            var first = state.NoteFailure(MediaUpstreamFailureKind.Transient, address, hasAlternate: true, canRefresh: false);
            Assert.Equal(MediaUpstreamRecoveryAction.RetrySameAddress, first, "一次抖动先原地重试");

            state.NoteAttempt();
            var second = state.NoteFailure(MediaUpstreamFailureKind.Transient, address, hasAlternate: true, canRefresh: false);
            Assert.Equal(MediaUpstreamRecoveryAction.RotateAddress, second, "连续两次才换节点");
        });

        TestHost.Add("恢复：总尝试次数用尽就放弃，不无限循环", () =>
        {
            var address = new MediaUpstreamAddress(UrlFor(DateTimeOffset.UtcNow.AddSeconds(3600)));
            var options = new MediaUpstreamRecoveryOptions { MaxAttempts = 4, MaxAddressRotations = 2, RetryBackoff = TimeSpan.Zero };
            var state = new MediaUpstreamRecoveryState(options);

            MediaUpstreamRecoveryAction action = default;
            for (var i = 0; i < options.MaxAttempts; i++)
            {
                state.NoteAttempt();
                action = state.NoteFailure(MediaUpstreamFailureKind.Transient, address, hasAlternate: false, canRefresh: false);
            }

            Assert.Equal(MediaUpstreamRecoveryAction.GiveUp, action, "第 4 次失败后必须放弃");
            Assert.Equal(4, state.Attempts, "尝试次数");
        });

        TestHost.Add("恢复：退避按 200ms 起翻倍", () =>
        {
            var state = new MediaUpstreamRecoveryState(new MediaUpstreamRecoveryOptions());
            Assert.Equal(TimeSpan.Zero, state.NextDelay(), "首发不退避");
            state.NoteAttempt();
            Assert.Equal(TimeSpan.FromMilliseconds(200), state.NextDelay(), "第一次失败后退 200ms");
            state.NoteAttempt();
            Assert.Equal(TimeSpan.FromMilliseconds(400), state.NextDelay(), "第二次失败后退 400ms");
        });

        TestHost.Add("恢复：签名新鲜但备用节点用尽仍 403 → 触发续期拿新签名", () =>
        {
            var address = new MediaUpstreamAddress(UrlFor(DateTimeOffset.UtcNow.AddSeconds(3600)));
            var state = new MediaUpstreamRecoveryState(new MediaUpstreamRecoveryOptions { RetryBackoff = TimeSpan.Zero });

            state.NoteAttempt();
            Assert.Equal(MediaUpstreamRecoveryAction.RotateAddress, state.NoteFailure(MediaUpstreamFailureKind.Retryable, address, hasAlternate: true, canRefresh: true), "第 1 次换节点");
            state.NoteAttempt();
            Assert.Equal(MediaUpstreamRecoveryAction.RotateAddress, state.NoteFailure(MediaUpstreamFailureKind.Retryable, address, hasAlternate: true, canRefresh: true), "第 2 次换节点");
            state.NoteAttempt();
            Assert.Equal(MediaUpstreamRecoveryAction.RefreshAddress, state.NoteFailure(MediaUpstreamFailureKind.Retryable, address, hasAlternate: true, canRefresh: true), "备用节点全 403 后应触发续期");
        });
    }

    private static void RegisterProxyTests()
    {
        TestHost.Add("恢复：主地址 403 → 代理内换到同实体备用地址，缓存与内容身份不变", async () =>
        {
            using var primary = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize), EntityPath);
            using var backup = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize), EntityPath);
            primary.FailNextRequests(1000);

            using var proxy = CreateProxy();
            proxy.Start();

            var descriptor = new MediaStreamSourceDescriptor(primary.Url, IdentityOf("recovery-video"))
            {
                DisplayName = "recovery",
                OwnerKey = "player:BV1recover:1",
                BackupUrls = [backup.Url],
            };
            var registration = proxy.Register(descriptor);
            registration.Lease.Length = 2 * BlockSize;

            using var client = ProxyLifecycleTests.CreateClient();
            var (response, body) = await ProxyLifecycleTests.GetRangeAsync(client, registration.ProxyUrl, 0, 1023);

            Assert.True(response.IsSuccessStatusCode, $"取块应成功，实际 {(int)response.StatusCode}");
            Assert.Equal(1024, body.Length, "取到 1024 字节");
            Assert.True(primary.Payload.AsSpan(0, 1024).SequenceEqual(body), "字节必须来自同一份内容");
            Assert.Equal(1, registration.AddressRotations, "应换过一次地址");
            Assert.Equal(backup.Url, registration.Source.Url, "当前地址指向备用节点");
            Assert.Equal(0, registration.AddressRefreshes, "这一路不需要续期");
            Assert.True(registration.Identity.Equals(IdentityOf("recovery-video")), "内容身份不因换地址而变（缓存还能命中）");
            Assert.True(registration.Lease.TryGetBlock(0, out _), "取到的块进了缓存");
        });

        TestHost.Add("恢复：签名已过期 + 有续期回调 → 续期拿到新地址后成功", async () =>
        {
            using var expired = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize), EntityPath);
            using var fresh = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize), EntityPath);
            expired.FailNextRequests(1000);

            var expiredUrl = string.Create(
                CultureInfo.InvariantCulture,
                $"http://127.0.0.1:{expired.Port}{EntityPath}?deadline={DateTimeOffset.UtcNow.AddSeconds(-30).ToUnixTimeSeconds()}&upsig=old");
            var freshUrl = string.Create(
                CultureInfo.InvariantCulture,
                $"http://127.0.0.1:{fresh.Port}{EntityPath}?deadline={DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()}&upsig=new");

            using var proxy = CreateProxy();
            proxy.Start();

            var refreshes = 0;
            var descriptor = new MediaStreamSourceDescriptor(expiredUrl, IdentityOf("recovery-refresh"))
            {
                DisplayName = "recovery-refresh",
                OwnerKey = "player:BV1refresh:1",
                RefreshAddressAsync = _ =>
                {
                    refreshes++;
                    return Task.FromResult<string?>(freshUrl);
                },
            };
            var registration = proxy.Register(descriptor);
            registration.Lease.Length = 2 * BlockSize;

            using var client = ProxyLifecycleTests.CreateClient();
            var (response, body) = await ProxyLifecycleTests.GetRangeAsync(client, registration.ProxyUrl, 0, 1023);

            Assert.True(response.IsSuccessStatusCode, $"续期后应成功，实际 {(int)response.StatusCode}");
            Assert.Equal(1024, body.Length, "取到 1024 字节");
            Assert.Equal(1, refreshes, "续期只调一次");
            Assert.Equal(1, registration.AddressRefreshes, "登记上记一次续期");
            Assert.Equal(freshUrl, registration.Source.Url, "当前地址换成续期后的地址");
        });

        TestHost.Add("恢复：备用地址路径不同（不是同一实体）→ 拒绝拼接，地址不变", async () =>
        {
            using var primary = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize), EntityPath);
            using var other = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize), "/media/other.m4s");
            primary.FailNextRequests(1000);

            using var proxy = CreateProxy();
            proxy.Start();

            var descriptor = new MediaStreamSourceDescriptor(primary.Url, IdentityOf("recovery-cross"))
            {
                DisplayName = "recovery-cross",
                OwnerKey = "player:BV1cross:1",
                BackupUrls = [other.Url],
            };
            var registration = proxy.Register(descriptor);
            registration.Lease.Length = 2 * BlockSize;

            using var client = ProxyLifecycleTests.CreateClient();
            var received = 0;
            HttpStatusCode? status = null;
            try
            {
                var (response, body) = await ProxyLifecycleTests.GetRangeAsync(client, registration.ProxyUrl, 0, 1023);
                using (response)
                {
                    status = response.StatusCode;
                    received = body.Length;
                }
            }
            catch (Exception)
            {
                // 代理取块失败会直接断流，客户端看到的是截断/异常，这也算「如实失败」.
            }

            Assert.Equal(0, registration.AddressRotations, "跨实体地址不得被采用");
            Assert.Equal(primary.Url, registration.Source.Url, "地址保持原样");
            Assert.True(received == 0 || status is null || (int)status.Value < 200 || (int)status.Value >= 300, "拿不到块就如实失败，不编造数据");
            Assert.False(registration.Lease.TryGetBlock(0, out _), "失败的块不进缓存");
        });

        TestHost.Add("恢复：视频换地址不动音频登记（A/V 独立）", async () =>
        {
            using var videoPrimary = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize), EntityPath);
            using var videoBackup = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize), EntityPath);
            using var audioCdn = new FakeCdn(FakeCdn.CreatePayload(BlockSize), "/media/audio.m4s");
            videoPrimary.FailNextRequests(1000);

            using var proxy = CreateProxy();
            proxy.Start();

            var video = proxy.Register(new MediaStreamSourceDescriptor(videoPrimary.Url, IdentityOf("av-video"))
            {
                DisplayName = "av-video",
                OwnerKey = "player:BV1av:1",
                BackupUrls = [videoBackup.Url],
            });
            video.Lease.Length = 2 * BlockSize;

            var audio = proxy.Register(new MediaStreamSourceDescriptor(audioCdn.Url, IdentityOf("av-audio"))
            {
                DisplayName = "av-audio",
                OwnerKey = "player:BV1av:1",
                BackupUrls = [],
            });
            audio.Lease.Length = BlockSize;

            using var client = ProxyLifecycleTests.CreateClient();
            var (videoResponse, _) = await ProxyLifecycleTests.GetRangeAsync(client, video.ProxyUrl, 0, 1023);
            var (audioResponse, _) = await ProxyLifecycleTests.GetRangeAsync(client, audio.ProxyUrl, 0, 1023);

            Assert.True(videoResponse.IsSuccessStatusCode, "视频应恢复到备用节点");
            Assert.True(audioResponse.IsSuccessStatusCode, "音频本来就好，应照常出字节");
            Assert.Equal(1, video.AddressRotations, "视频换了一次地址");
            Assert.Equal(0, audio.AddressRotations, "音频不该被牵连换地址");
            Assert.Equal(audioCdn.Url, audio.Source.Url, "音频地址原样");
            Assert.Equal(1, audioCdn.RequestCount, "音频只打了一次上游（没有多余探测/重试）");
        });
    }

    private static void RegisterTrackIndependenceTests()
    {
        TestHost.Add("轨道：没取过块也没失败过 → 没有上游证据，不能据此下结论", () =>
        {
            using var cdn = new FakeCdn(FakeCdn.CreatePayload(BlockSize), "/media/audio.m4s");
            using var proxy = CreateProxy();
            proxy.Start();

            var audio = proxy.Register(new MediaStreamSourceDescriptor(cdn.Url, AudioIdentityOf()) { OwnerKey = "player:BV1evidence:1" });

            Assert.True(audio.IsAudioTrack, "MimeType 为 audio/mp4 应识别成音频轨");
            Assert.False(audio.HasUpstreamEvidence, "既没取到字节也没失败过，就是没有证据");
            Assert.Equal(MediaUpstreamFailureKind.None, audio.LastFailureKind, "没失败过就是 None");
            Assert.True(audio.DescribeRecovery().Contains("evidence=none", StringComparison.Ordinal), "诊断行应写明没有证据");
        });

        TestHost.Add("轨道：成功取块后才算有证据，失败分类仍是 None", async () =>
        {
            using var cdn = new FakeCdn(FakeCdn.CreatePayload(BlockSize), "/media/audio.m4s");
            using var proxy = CreateProxy();
            proxy.Start();

            var audio = proxy.Register(new MediaStreamSourceDescriptor(cdn.Url, AudioIdentityOf()) { OwnerKey = "player:BV1evidence2:1" });
            audio.Lease.Length = BlockSize;

            using var client = ProxyLifecycleTests.CreateClient();
            var (response, body) = await ProxyLifecycleTests.GetRangeAsync(client, audio.ProxyUrl, 0, 1023);

            Assert.True(response.IsSuccessStatusCode, "取块应成功");
            Assert.Equal(1024, body.Length, "字节数");
            Assert.True(audio.HasUpstreamEvidence, "取到字节就算有证据");
            Assert.Equal(MediaUpstreamFailureKind.None, audio.LastFailureKind, "这次没失败");
            Assert.Equal(1, audio.LastRecoveryAttempts, "一次就成，不该触发恢复");
        });

        TestHost.Add("轨道：视频路失败/换地址不写进音频轨，音频仍无证据", async () =>
        {
            using var videoPrimary = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize), EntityPath);
            using var videoBackup = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize), EntityPath);
            using var audioCdn = new FakeCdn(FakeCdn.CreatePayload(BlockSize), "/media/audio.m4s");
            videoPrimary.FailNextRequests(1000);

            using var proxy = CreateProxy();
            proxy.Start();

            var video = proxy.Register(new MediaStreamSourceDescriptor(videoPrimary.Url, IdentityOf("track-video"))
            {
                OwnerKey = "player:BV1track:1",
                BackupUrls = [videoBackup.Url],
            });
            video.Lease.Length = 2 * BlockSize;

            var audio = proxy.Register(new MediaStreamSourceDescriptor(audioCdn.Url, AudioIdentityOf()) { OwnerKey = "player:BV1track:1" });
            audio.Lease.Length = BlockSize;

            using var client = ProxyLifecycleTests.CreateClient();
            var (videoResponse, _) = await ProxyLifecycleTests.GetRangeAsync(client, video.ProxyUrl, 0, 1023);

            Assert.True(videoResponse.IsSuccessStatusCode, "视频应恢复到备用节点");
            Assert.Equal(MediaUpstreamFailureKind.Retryable, video.LastFailureKind, "视频这条记录了 403 分类");
            Assert.Equal(1, video.AddressRotations, "视频换过一次地址");

            Assert.Equal(MediaUpstreamFailureKind.None, audio.LastFailureKind, "音频这条没失败过");
            Assert.Equal(0, audio.AddressRotations, "音频不该被视频的恢复牵连");
            Assert.Equal(0, audio.AddressRefreshes, "音频也不该续期");
            Assert.False(audio.HasUpstreamEvidence, "音频一次都没读，仍然没有证据");
            Assert.True(audio.DescribeRecovery().StartsWith("audio", StringComparison.Ordinal), "诊断行要标出这是音频轨");
        });

        TestHost.Add("轨道：音频失败且无可用备用/续期时，视频正常播放且不降档", async () =>
        {
            var videoPayload = FakeCdn.CreatePayload(2 * BlockSize, seed: 404);
            using var videoCdn = new FakeCdn(videoPayload, "/media/video-120.m4s");
            using var audioCdn = new FakeCdn(FakeCdn.CreatePayload(BlockSize, seed: 405), "/media/audio.m4s");
            audioCdn.FailNextRequests(1000);

            using var proxy = CreateProxy();
            proxy.Start();

            var video = proxy.Register(new MediaStreamSourceDescriptor(videoCdn.Url, IdentityOf("120"))
            {
                OwnerKey = "player:BV1audiofail:1:w1",
            });
            video.Lease.Length = 2 * BlockSize;

            var audio = proxy.Register(new MediaStreamSourceDescriptor(audioCdn.Url, AudioIdentityOf())
            {
                OwnerKey = "player:BV1audiofail:1:w1",
                BackupUrls = [],
                RefreshAddressAsync = _ => Task.FromResult<string?>(null),
            });
            audio.Lease.Length = BlockSize;

            using var client = ProxyLifecycleTests.CreateClient();
            try
            {
                _ = await ProxyLifecycleTests.GetRangeAsync(client, audio.ProxyUrl, 0, 1023);
            }
            catch
            {
                // 音频失败会断流，属如实失败
            }

            var (videoResponse, videoBody) = await ProxyLifecycleTests.GetRangeAsync(client, video.ProxyUrl, 0, 1023);
            Assert.True(videoResponse.IsSuccessStatusCode, "音频失败绝不能拖垮视频");
            Assert.True(videoBody.AsSpan().SequenceEqual(videoPayload.AsSpan(0, 1024)), "视频字节完整");
            Assert.Equal("120", video.Identity.QualityId, "视频画质标识绝不降档");
            Assert.Equal(0, video.AddressRotations, "视频不因音频失败换节点");
            Assert.Equal(0, video.AddressRefreshes, "视频不因音频失败续期");
            Assert.Equal(MediaUpstreamFailureKind.None, video.LastFailureKind, "视频未失败");
        });

        TestHost.Add("恢复：续期返回不同路径（低画质降档地址）时拒绝替换，守住不降档底线", async () =>
        {
            using var expiredHigh = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize, seed: 501), "/media/video-120.m4s");
            using var downgradeLow = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize, seed: 502), "/media/video-80.m4s");
            expiredHigh.FailNextRequests(1000);

            var expiredUrl = string.Create(
                CultureInfo.InvariantCulture,
                $"http://127.0.0.1:{expiredHigh.Port}/media/video-120.m4s?deadline={DateTimeOffset.UtcNow.AddSeconds(-30).ToUnixTimeSeconds()}&upsig=old");
            var downgradeUrl = string.Create(
                CultureInfo.InvariantCulture,
                $"http://127.0.0.1:{downgradeLow.Port}/media/video-80.m4s?deadline={DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()}&upsig=low");

            using var proxy = CreateProxy();
            proxy.Start();

            var descriptor = new MediaStreamSourceDescriptor(expiredUrl, IdentityOf("120"))
            {
                OwnerKey = "player:BV1nodowngrade:1:w1",
                RefreshAddressAsync = _ => Task.FromResult<string?>(downgradeUrl),
            };
            var registration = proxy.Register(descriptor);
            registration.Lease.Length = 2 * BlockSize;

            using var client = ProxyLifecycleTests.CreateClient();
            try
            {
                _ = await ProxyLifecycleTests.GetRangeAsync(client, registration.ProxyUrl, 0, 1023);
            }
            catch
            {
                // 拒绝降档后如实失败断流
            }

            Assert.Equal(0, registration.AddressRefreshes, "降档路径必须被拒绝，不得记为续期成功");
            Assert.Equal(expiredUrl, registration.Source.Url, "原地址不得被替换为不同画质路径");
            Assert.False(registration.Lease.TryGetBlock(0, out _), "未通过校验的数据不得写入缓存");
        });

        TestHost.Add("恢复：续期后不会换回到旧的已过期备用地址", async () =>
        {
            using var expiredPrimary = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize, seed: 601), EntityPath);
            using var expiredBackup = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize, seed: 601), EntityPath);
            using var freshPrimary = new FakeCdn(FakeCdn.CreatePayload(2 * BlockSize, seed: 601), EntityPath);
            expiredPrimary.FailNextRequests(1000);
            expiredBackup.FailNextRequests(1000);

            var past = DateTimeOffset.UtcNow.AddSeconds(-30).ToUnixTimeSeconds();
            var future = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
            var expiredUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{expiredPrimary.Port}{EntityPath}?deadline={past}&upsig=old");
            var expiredBackupUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{expiredBackup.Port}{EntityPath}?deadline={past}&upsig=old2");
            var freshUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{freshPrimary.Port}{EntityPath}?deadline={future}&upsig=new");

            using var proxy = CreateProxy();
            proxy.Start();

            var registration = proxy.Register(new MediaStreamSourceDescriptor(expiredUrl, IdentityOf("refresh-no-stale-backup"))
            {
                OwnerKey = "player:BV1stalebak:1:w1",
                BackupUrls = [expiredBackupUrl],
                RefreshAddressAsync = _ => Task.FromResult<string?>(freshUrl),
            });
            registration.Lease.Length = 2 * BlockSize;

            using var client = ProxyLifecycleTests.CreateClient();
            var (res1, _) = await ProxyLifecycleTests.GetRangeAsync(client, registration.ProxyUrl, 0, 1023);
            Assert.True(res1.IsSuccessStatusCode, "续期后首块应成功");
            Assert.Equal(1, registration.AddressRefreshes, "应走一次续期");

            // 续期后如果再次 403，不得回退到旧的已过期备用地址
            freshPrimary.FailNextRequests(1000);
            try
            {
                _ = await ProxyLifecycleTests.GetRangeAsync(client, registration.ProxyUrl, BlockSize, BlockSize + 1023);
            }
            catch
            {
            }

            Assert.Equal(0, expiredBackup.RequestCount, "已过期的备用节点绝不能被轮换使用");
            Assert.Equal(0, registration.AddressRotations, "不该换到过期备用地址");
        });
    }

    private static string UrlFor(DateTimeOffset deadline)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"https://upos-sz-mirrorcos.bilivideo.com{EntityPath}?deadline={deadline.ToUnixTimeSeconds()}&upsig=x");

    private static MediaStreamIdentity IdentityOf(string tag)
        => MediaStreamIdentity.Create(
            "BV1recover",
            "4004",
            tag,
            "7",
            "video/mp4",
            2_000_000,
            null,
            null,
            $"https://upos-sz-mirrorcos.bilivideo.com/upgcxcode/cc/dd/{tag}.m4s?deadline=1&upsig=x");

    private static MediaStreamIdentity AudioIdentityOf()
        => MediaStreamIdentity.Create(
            "BV1recover",
            "4004",
            "30280",
            "mp4a",
            "audio/mp4",
            320_000,
            null,
            null,
            "https://upos-sz-mirrorcos.bilivideo.com/upgcxcode/cc/dd/audio.m4s?deadline=1&upsig=x");

    private static MediaBufferProxy CreateProxy()
        => new(new MediaProxyOptions
        {
            CapacityBytes = 4L * BlockSize,
            BlockSize = BlockSize,
            UpstreamTimeout = TimeSpan.FromSeconds(10),
            Recovery = new MediaUpstreamRecoveryOptions
            {
                RetryBackoff = TimeSpan.FromMilliseconds(20),
            },
        })
        {
            Log = (level, message) =>
            {
                if (level >= MediaProxyLogLevel.Warning)
                {
                    Console.WriteLine($"        [proxy:{level}] {message}");
                }
            },
        };
}
