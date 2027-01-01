// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Danmaku;
using BiliCopilot.UI.Services.Danmaku;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Bili.Media;
using Richasy.BiliKernel.Models.Danmaku;
using Richasy.BiliKernel.Models.Media;

namespace BiliCopilot.UI.ViewModels.Core;

public sealed partial class PlayerViewModel
{
    /// <summary>
    /// 弹幕初始化进行时的一轮取消源：换集/重载/退出时取消上一轮（t155）.
    /// </summary>
    private CancellationTokenSource? _danmakuInitCts;

    [RelayCommand]
    private async Task InitializeDanmakuAsync()
    {
        SettingsToolkit.DeleteLocalSetting(Models.Constants.SettingNames.IsDanmakuEnabled);
        IsDanmakuEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsDanmakuEnabled, true);
        IsDanmakuControlVisible = IsDanmakuEnabled;
        if (!IsDanmakuEnabled)
        {
            // 弹幕关掉就没有密度数据源，进度条上的高能曲线同时下线，别留上一集/上一次的残影。
            ClearDanmakuDensity();
            return;
        }

        IsDanmakuLoading = true;
        // 性能探针：整段弹幕初始化（分段拉取 + 落进渲染层）的起点，探针关闭时为空操作.
        var danmakuWatch = Services.PerfProbe.BeginLoadSegment();

        // t155：这一轮取消源。新一轮初始化会取消上一轮（换集/重载），进程退出由 _lifetimeCts 兜底.
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var token = cts.Token;
        if (Interlocked.Exchange(ref _danmakuInitCts, cts) is { } previousCts)
        {
            // 上一轮可能还有分片请求在飞：取消它（不阻塞当前初始化；CancelAsync 的异常由它自己的回调处理）.
            _ = previousCts.CancelAsync();
        }

        // 受控并发：最多 4 个分段同时在飞（原 6）。空响应风暴多在并发请求被服务端整体拒绝之后出现，
        // 降一点并发、加上失败预算与退避，避免「一条失败 → 立刻补发下一条 → 继续失败」把日志刷满.
        using var semaphore = new SemaphoreSlim(4, 4);
        var danmakus = new List<DanmakuInformation>();
        var danmakuLock = new Lock();
        var segmentCount = 0;
        var failedAttempts = 0;
        var skippedSegments = 0;
        Exception? firstError = null;
        try
        {
            if (_snapshot.Type == Models.Constants.BiliMediaType.Video)
            {
                var connector = Connector as VideoConnectorViewModel;
                var aid = connector?._view?.Information?.Identifier.Id;
                var cid = connector?._part?.Identifier.Id;
                if (string.IsNullOrEmpty(aid) || string.IsNullOrEmpty(cid))
                {
                    logger.LogInformation("弹幕初始化跳过：连接器尚未就绪（aid/cid 为空）");
                    IsDanmakuLoading = false;
                    return;
                }

                Danmaku.Title = connector!._view!.Information.Identifier.Title;
                // 按当前分 P 的时长算分片数（整稿 Duration 是多 P 之和：10 P 的 34016s 会被算成 95 段，
                // 而当前 P 只有 ~54 分钟 → 10 段；多出来的 85 段请求全是白跑 + 空响应）.
                var durationSeconds = connector._part?.Duration > 0
                    ? connector._part.Duration
                    : connector._view.Information.Duration ?? 0;
                var totalMinutes = Math.Ceiling(TimeSpan.FromSeconds(durationSeconds).TotalMinutes);
                segmentCount = Convert.ToInt32(Math.Ceiling(totalMinutes / 6.0)); // 6 minutes per segment
                var tasks = new List<Task>(segmentCount);
                for (var i = 0; i < segmentCount; i++)
                {
                    var index = i + 1;
                    tasks.Add(Task.Run(() => GetDanmakuAsync(index, aid, cid), token));
                }

                // 并行预热表情面板缓存与官方 .webmask 防挡蒙版（无蒙版或关闭时静默跳过）.
                var emoteCookie = this.Get<IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
                _ = Task.Run(() => Services.BiliEmoteService.EnsureLoadedAsync(emoteCookie), token);
                if (SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuSmartMaskEnabled, true))
                {
                    _ = Task.Run(() => DanmakuWebMaskService.LoadForVideoAsync(aid, cid, emoteCookie, token), token);
                }
                else
                {
                    DanmakuWebMaskService.Clear();
                }

                await Task.WhenAll(tasks);
            }
            else if (_snapshot.Type == Models.Constants.BiliMediaType.Pgc)
            {
                var connector = Connector as PgcConnectorViewModel;
                if (connector?._episode is null)
                {
                    logger.LogInformation("弹幕初始化跳过：番剧连接器尚未就绪（episode 为空）");
                    IsDanmakuLoading = false;
                    return;
                }

                var aid = connector._episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Aid).ToString();
                var cid = connector._episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Cid).ToString();
                var totalMinutes = Math.Ceiling(TimeSpan.FromSeconds(connector._episode.Duration ?? 0).TotalMinutes);
                segmentCount = Convert.ToInt32(Math.Ceiling(totalMinutes / 6.0)); // 6 minutes per segment
                var tasks = new List<Task>(segmentCount);
                for (var i = 0; i < segmentCount; i++)
                {
                    var index = i + 1;
                    tasks.Add(Task.Run(() => GetDanmakuAsync(index, aid, cid), token));
                }

                Danmaku.Title = $"{connector.SeasonTitle} - {connector.EpisodeTitle}";
                var pgcCookie = this.Get<IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
                _ = Task.Run(() => Services.BiliEmoteService.EnsureLoadedAsync(pgcCookie), token);
                if (SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuSmartMaskEnabled, true))
                {
                    _ = Task.Run(() => DanmakuWebMaskService.LoadForVideoAsync(aid, cid, pgcCookie, token), token);
                }
                else
                {
                    DanmakuWebMaskService.Clear();
                }

                await Task.WhenAll(tasks);
            }

            if (token.IsCancellationRequested)
            {
                // 被新一轮初始化 / 退出取代：不写 UI、不清理密度（新一轮会接管）.
                return;
            }

            // 聚合日志：原来每条失败刷一行 [ERR]（一集 230+ 条），现在只在收尾打一行汇总 + 首个错误.
            if (Volatile.Read(ref failedAttempts) > 0)
            {
                logger.LogWarning(
                    "弹幕分片获取：{Failed} 次请求失败、{Skipped} 段未请求（共 {Total} 段）；首个错误：{Error}",
                    Volatile.Read(ref failedAttempts),
                    Volatile.Read(ref skippedSegments),
                    segmentCount,
                    firstError?.Message);
            }

            Danmaku.DanmakuCountText = danmakus.Count > 0
                ? string.Format(ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.DanmakuCountTemplate), danmakus.Count.ToString("N0"))
                : ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.DanmakuEmpty);
            Danmaku.Initialize(danmakus);
            BuildJumpCandidates(danmakus);
            // 高能进度条：同一份弹幕列表就地分桶采样（O(n)，只在这里跑一次），不再发 PBP 之类的新请求.
            UpdateDanmakuDensity(danmakus);
            IsDanmakuLoading = false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 被新一轮初始化 / 退出取代：不清理 UI 状态，新一轮自己会写.
            logger.LogInformation("弹幕初始化被取消（换集/重载/退出）");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to initialize danmaku.");
            IsDanmakuLoading = false;
            IsDanmakuControlVisible = false;
            ClearDanmakuDensity();
        }
        finally
        {
            // 性能探针：弹幕初始化收尾（失败也算，探针关闭时为空操作）.
            Services.PerfProbe.EndLoadSegment(Services.PerfProbe.LoadDanmakuProbeName, danmakuWatch);
            cts.Dispose();
            if (ReferenceEquals(_danmakuInitCts, cts))
            {
                _danmakuInitCts = null;
            }
        }

        async Task GetDanmakuAsync(int index, string aid, string cid)
        {
            // 失败预算：同一轮里失败请求到上限就不再发新分片（空响应通常是服务端整体拒绝，逐段补发只是刷日志）.
            const int MaxFailedAttempts = 6;
            const int MaxAttemptsPerSegment = 2;

            if (Volatile.Read(ref failedAttempts) >= MaxFailedAttempts)
            {
                Interlocked.Increment(ref skippedSegments);
                return;
            }

            await semaphore.WaitAsync(token);
            try
            {
                for (var attempt = 1; attempt <= MaxAttemptsPerSegment; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        // 优先走「原始 DmSegMobileReply → Rust 解码」；原生不可用 / 请求或解码失败
                        // 返回 null，回退到 BiliKernel 原有的 gRPC 分段接口.
                        IReadOnlyList<DanmakuInformation>? danmaku = null;
                        if (NativeDanmakuEngine.IsProtobufDecoderUsable)
                        {
                            var cookie = this.Get<IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
                            danmaku = await DanmakuSegmentNativeLoader.TryGetAsync(aid, cid, index, cookie, token);
                        }

                        if (danmaku is null)
                        {
                            danmaku = await this.Get<IDanmakuService>().GetSegmentDanmakusWithGrpcAsync(aid, cid, index);
                        }

                        if (danmaku?.Count > 0)
                        {
                            lock (danmakuLock)
                            {
                                danmakus.AddRange(danmaku);
                            }
                        }

                        // 成功（含空列表）：本分片不再请求.
                        return;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failedAttempts);
                        firstError ??= ex;
                        if (attempt >= MaxAttemptsPerSegment || Volatile.Read(ref failedAttempts) >= MaxFailedAttempts)
                        {
                            // 本分片放弃（重试上限或失败预算用尽），不重复请求同一分片.
                            return;
                        }

                        // 退避重试：300ms、再 600ms（token 取消时立刻退出）.
                        await Task.Delay(300 * attempt, token);
                    }
                }
            }
            finally
            {
                semaphore.Release();
            }
        }
    }

    [RelayCommand]
    private async Task ReloadDanmakuAsync()
    {
        if (Player is null || Window is null || Window.IsClosed || !Player.IsPlaybackInitialized || Danmaku is null)
        {
            return;
        }

        Danmaku.ClearAll();
        await InitializeDanmakuAsync();
    }
}
