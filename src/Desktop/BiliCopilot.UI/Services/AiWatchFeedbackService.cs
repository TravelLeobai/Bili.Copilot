// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using Richasy.BiliKernel.Models.Media;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 把“实际观看时长 / 视频总时长”的完成度反馈回传给 AI 兴趣/过滤服务.
/// 高完成度作为正面样本强化同类推荐；低完成度作为负面样本，供 AI 在置信度阈值内过滤同类内容.
/// </summary>
internal static class AiWatchFeedbackService
{
    private static readonly Lock StateLock = new();
    private static readonly Dictionary<string, (long Ticks, double Ratio)> Recent = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsEnabled
        => SettingsToolkit.ReadLocalSetting(SettingNames.AiWatchFeedbackEnabled, true)
            && AiInterestAnalyzer.IsConfigured
            && (AiInterestAnalyzer.IsEnabled || AiVideoFilterService.IsEnabled);

    public static double HighRatio
        => Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.AiWatchFeedbackHighRatio, 0.8d), 0.5d, 1d);

    public static double LowRatio
    {
        get
        {
            var high = HighRatio;
            return Math.Clamp(
                SettingsToolkit.ReadLocalSetting(SettingNames.AiWatchFeedbackLowRatio, 0.2d),
                0.05d,
                Math.Max(0.05d, high - 0.05d));
        }
    }

    public static int MinSeconds
        => Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.AiWatchFeedbackMinSeconds, 20), 0, 300);

    /// <summary>
    /// 在播放结束、切换媒体或关闭播放器时调用；内部异步回传，不阻塞播放器收尾.
    /// </summary>
    /// <param name="video">视频信息（优先使用已加载完整标题/作者/简介的详情对象）.</param>
    /// <param name="watchedSeconds">实际观看的墙钟秒数（用于最少观看秒数门槛）.</param>
    /// <param name="durationSeconds">视频总时长（秒）.</param>
    /// <param name="reason">触发时机.</param>
    /// <param name="contentWatchedSeconds">按视频时间轴累计的内容秒数（用于倍速下的完成度比例；小于 0 时退回 watchedSeconds）.</param>
    public static void Evaluate(
        VideoInformation? video,
        double watchedSeconds,
        double durationSeconds,
        string reason,
        double contentWatchedSeconds = -1)
    {
        if (!IsEnabled || video?.Identifier is null || string.IsNullOrWhiteSpace(video.Identifier.Id)
            || watchedSeconds <= 0 || durationSeconds <= 0)
        {
            return;
        }

        var minSeconds = MinSeconds;
        if (watchedSeconds < minSeconds)
        {
            return;
        }

        var effectiveContentSeconds = contentWatchedSeconds >= 0 ? contentWatchedSeconds : watchedSeconds;
        var ratio = Math.Clamp(effectiveContentSeconds / durationSeconds, 0d, 1d);
        var high = HighRatio;
        var low = LowRatio;
        bool interested;
        if (ratio >= high)
        {
            interested = true;
        }
        else if (ratio <= low)
        {
            interested = false;
        }
        else
        {
            return;
        }

        var id = video.Identifier.Id;
        var now = DateTime.UtcNow.Ticks;
        lock (StateLock)
        {
            // 同一条视频短时间重复触发（结束页 + 关闭窗口、换清晰度重载）只回传一次.
            if (Recent.TryGetValue(id, out var last)
                && now - last.Ticks < TimeSpan.FromMinutes(15).Ticks
                && Math.Abs(last.Ratio - ratio) < 0.25d)
            {
                return;
            }

            Recent[id] = (now, ratio);
            if (Recent.Count > 300)
            {
                foreach (var stale in Recent.OrderBy(static p => p.Value.Ticks).Take(80).Select(static p => p.Key).ToList())
                {
                    Recent.Remove(stale);
                }
            }
        }

        var reportedWatched = Math.Min(effectiveContentSeconds, durationSeconds);
        Serilog.Log.Information(
            "观看完成度反馈：{Kind} id={Id} title={Title} wall={Wall:F0}s content={Content:F0}s duration={Duration:F0}s ratio={Ratio:P0} trigger={Reason}",
            interested ? "正面" : "负面",
            id,
            video.Identifier.Title,
            watchedSeconds,
            reportedWatched,
            durationSeconds,
            ratio,
            reason);

        _ = AiInterestRecommendationService.SubmitWatchFeedbackAsync(video, reportedWatched, durationSeconds, interested);
    }
}
