// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Richasy.BiliKernel.Bili.Moment;
using Richasy.BiliKernel.Models.Media;
using Richasy.BiliKernel.Models.Moment;
using System.Text.Json;

namespace BiliCopilot.UI.Services.Notifications;

/// <summary>
/// 一次通知检查的结果（全部字段都为日志/状态展示服务，不含异常对象）.
/// </summary>
/// <param name="Completed">是否真的走完（拿不到锁、被取消时为 <c>false</c>）.</param>
/// <param name="NotifiedCount">实际弹出几条.</param>
/// <param name="SeenCount">写回基线后的条数.</param>
/// <param name="WasColdSeed">本次是否只建基线.</param>
/// <param name="Reason">原因标记（写日志用）.</param>
/// <param name="LatestMoments">本轮拉到的原始动态（前台用来刷磁贴）.</param>
internal readonly record struct VideoMomentCheckOutcome(
    bool Completed,
    int NotifiedCount,
    int SeenCount,
    bool WasColdSeed,
    string Reason,
    IReadOnlyList<MomentInformation> LatestMoments);

/// <summary>
/// 视频动态通知的**执行引擎**：互斥 → 拉动态 → 交给策略选 → 弹通知 → 写基线.
/// <para>
/// 前台轮询和（将来的）后台任务共用同一份实现，差别只在 <c>ensureManagerRegistered</c>：
/// 前台进程的 <see cref="AppNotificationManager"/> 在 <c>App</c> 构造里就注册过了，
/// 独立的后台进程没有那段启动逻辑，得自己补一次.
/// </para>
/// <para>
/// 去重跨进程互斥用**命名 Mutex**而不是写 LocalSettings 里的「上次检查时间戳」：
/// 时间戳方案只能事后发现「刚刚查过」，两个进程仍会同时发请求、同时读到同一条「新」动态，
/// 于是同一条通知弹两遍；Mutex 是在发请求之前就把并发挡掉的，代价只是一次内核对象等待.
/// 拿不到锁就当作「这一轮让别人做」，不排队、不重试.
/// </para>
/// </summary>
internal static class VideoMomentNotificationEngine
{
    private static readonly TimeSpan MutexTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ToastSpacing = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// 跑一次检查.
    /// </summary>
    /// <param name="momentService">动态服务（前台由容器注入；后台任务不用，见类注释）.</param>
    /// <param name="ensureManagerRegistered">是否自己补一次 <c>AppNotificationManager.Default.Register()</c>.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>检查结果.</returns>
    public static Task<VideoMomentCheckOutcome> CheckAndNotifyAsync(
        IMomentDiscoveryService momentService,
        bool ensureManagerRegistered,
        CancellationToken cancellationToken)
        => RunAsync(
            async token =>
            {
                var response = await momentService.GetVideoMomentsAsync(default, default, token).ConfigureAwait(false);
                var moments = response?.Moments ?? [];
                return (ConvertCandidates(moments), moments);
            },
            ensureManagerRegistered,
            cancellationToken);

    public static Task<VideoMomentCheckOutcome> CheckAndNotifyAsync(
        Func<CancellationToken, Task<IReadOnlyList<VideoMomentCandidate>>> fetchCandidates,
        bool ensureManagerRegistered,
        CancellationToken cancellationToken)
        => RunAsync(
            async token => (await fetchCandidates(token).ConfigureAwait(false), []),
            ensureManagerRegistered,
            cancellationToken);

    private static async Task<VideoMomentCheckOutcome> RunAsync(
        Func<CancellationToken, Task<(IReadOnlyList<VideoMomentCandidate> Candidates, IReadOnlyList<MomentInformation> Latest)>> fetch,
        bool ensureManagerRegistered,
        CancellationToken cancellationToken)
    {
        using var mutex = new Mutex(initiallyOwned: false, name: NotificationIdentity.NotifyMutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(MutexTimeout);
            }
            catch (AbandonedMutexException)
            {
                // 上一个持有者（多半是后台任务进程）还没释放就退了：锁归我们，照常干活.
                acquired = true;
            }

            if (!acquired)
            {
                return new VideoMomentCheckOutcome(false, 0, 0, false, "mutex-busy", []);
            }

            using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            fetchCts.CancelAfter(FetchTimeout);

            var (candidates, latestMoments) = await fetch(fetchCts.Token).ConfigureAwait(false);
            if (candidates.Count == 0)
            {
                return new VideoMomentCheckOutcome(true, 0, 0, false, "no-moments", latestMoments);
            }

            var seenIds = NotificationLocalSettings.ReadSeenMomentIds();
            var selection = NotificationPolicy.SelectNotifications(candidates, seenIds);

            if (selection.IsColdSeed)
            {
                NotificationLocalSettings.WriteSeenMomentIds(selection.NextSeenIds);
                return new VideoMomentCheckOutcome(true, 0, selection.NextSeenIds.Count, true, "cold-seed", latestMoments);
            }

            var notified = 0;
            if (selection.ToNotify.Count > 0)
            {
                if (ensureManagerRegistered)
                {
                    EnsureAppNotificationManagerRegistered();
                }

                foreach (var item in selection.ToNotify)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TryShowToast(item))
                    {
                        notified++;
                        if (notified < selection.ToNotify.Count)
                        {
                            await Task.Delay(ToastSpacing, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }

            NotificationLocalSettings.WriteSeenMomentIds(selection.NextSeenIds);
            return new VideoMomentCheckOutcome(
                true,
                notified,
                selection.NextSeenIds.Count,
                false,
                notified > 0 ? "notified" : "up-to-date",
                latestMoments);
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch
                {
                    // 退出路径上释放失败无所谓，AbandonedMutex 会兜住下一个持有者.
                }
            }
        }
    }

    /// <summary>
    /// 把 BiliKernel 的动态摊平成候选（只保留能跳转、有 Id 的那两类）.
    /// </summary>
    private static IReadOnlyList<VideoMomentCandidate> ConvertCandidates(IReadOnlyList<MomentInformation> moments)
    {
        var list = new List<VideoMomentCandidate>(moments.Count);
        foreach (var moment in moments)
        {
            if (string.IsNullOrWhiteSpace(moment.Id))
            {
                continue;
            }

            string title;
            string? cover;
            string pageType;
            string arguments;

            if (moment.Data is VideoInformation vinfo)
            {
                title = vinfo.Identifier.Title ?? string.Empty;
                cover = vinfo.Identifier.Cover?.Uri?.ToString();
                pageType = "video";
                arguments = JsonSerializer.Serialize(vinfo.Identifier, GlobalSerializeContext.Default.MediaIdentifier);
            }
            else if (moment.Data is EpisodeInformation einfo)
            {
                title = einfo.Identifier.Title ?? string.Empty;
                cover = einfo.Identifier.Cover?.Uri?.ToString();
                pageType = "episode";
                var hasEpid = !string.IsNullOrWhiteSpace(einfo.Identifier.Id) && einfo.Identifier.Id != "0";
                arguments = hasEpid
                    ? JsonSerializer.Serialize(new MediaIdentifier(einfo.Identifier.Id, default, default), GlobalSerializeContext.Default.MediaIdentifier)
                    : string.Empty;
            }
            else
            {
                continue;
            }

            list.Add(new VideoMomentCandidate(
                moment.Id,
                title,
                moment.User?.Name ?? string.Empty,
                cover,
                moment.User?.Avatar?.Uri?.ToString(),
                pageType,
                arguments));
        }

        return list;
    }

    private static void EnsureAppNotificationManagerRegistered()
    {
        try
        {
            AppNotificationManager.Default.Register();
        }
        catch
        {
            // 已经注册过或当前环境不可用；真出错时 Show 会自己抛，不用在这里吞掉语义.
        }
    }

    private static bool TryShowToast(VideoMomentCandidate item)
    {
        try
        {
            var builder = new AppNotificationBuilder()
                .AddArgument("page", item.PageType)
                .AddArgument("args", item.Arguments)
                .AddText(item.Title)
                .AddText(item.Publisher);

            if (Uri.TryCreate(item.AvatarUri, UriKind.Absolute, out var avatarUri))
            {
                builder.SetAppLogoOverride(avatarUri, AppNotificationImageCrop.Circle);
            }

            if (Uri.TryCreate(item.CoverUri, UriKind.Absolute, out var coverUri))
            {
                builder.SetHeroImage(coverUri);
            }

            AppNotificationManager.Default.Show(builder.BuildNotification());
            return true;
        }
        catch
        {
            // 单条弹不出来（图挂了、通知通道被系统关掉）不该让整轮失败：剩下的继续.
            return false;
        }
    }
}