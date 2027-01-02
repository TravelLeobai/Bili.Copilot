// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 每日 AI 用户画像定时任务：到设定时间后检查是否有新信号，有则重新生成，
/// 没有则保留原画像；完成后按设置发送系统通知，并用本地日期保证每天只跑一次.
/// </summary>
internal static class AiDailyProfileScheduler
{
    private const string LastRunDateKey = "AiDailyProfile.LastRunDate";

    private static DispatcherTimer? _timer;
    private static bool _running;

    public static void Start()
    {
        if (_timer is not null)
        {
            return;
        }

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(1),
        };
        _timer.Tick += async (_, _) => await RunIfDueAsync().ConfigureAwait(true);
        _timer.Start();
        Serilog.Log.Information(
            "每日 AI 画像定时任务已启动：enabled={Enabled} time={Time}",
            SettingsToolkit.ReadLocalSetting(SettingNames.AiDailyProfileEnabled, true),
            SettingsToolkit.ReadLocalSetting(SettingNames.AiDailyProfileTime, "23:00"));
        _ = RunIfDueAsync();
    }

    /// <summary>
    /// 检查是否到点并执行一次（也可以由测试或手动触发调用）.
    /// </summary>
    public static async Task RunIfDueAsync()
    {
        if (_running)
        {
            return;
        }

        try
        {
            if (!SettingsToolkit.ReadLocalSetting(SettingNames.AiDailyProfileEnabled, true)
                || !AiInterestAnalyzer.IsConfigured)
            {
                return;
            }

            var configured = SettingsToolkit.ReadLocalSetting(SettingNames.AiDailyProfileTime, "23:00");
            if (!TryParseTime(configured, out var scheduled))
            {
                scheduled = new TimeOnly(23, 0);
            }

            var now = DateTimeOffset.Now;
            if (TimeOnly.FromDateTime(now.DateTime) < scheduled)
            {
                return;
            }

            var today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (string.Equals(AppStateStore.GetString(LastRunDateKey), today, StringComparison.Ordinal))
            {
                return;
            }

            _running = true;
            try
            {
                var snapshot = AiUserProfileService.GetSnapshot();
                var fingerprint = AiUserProfileService.GetCurrentSignalFingerprint();
                var hasNewSignals = snapshot.GeneratedAtUnix <= 0
                    || !string.Equals(fingerprint, snapshot.SourceFingerprint, StringComparison.Ordinal);

                bool success;
                string message;
                AiUserProfileService.UserProfileSnapshot updated;
                if (hasNewSignals)
                {
                    (success, message, updated) = await AiUserProfileService.GenerateAsync().ConfigureAwait(true);
                }
                else
                {
                    success = true;
                    message = "今日没有新的观看信号，画像保持不变。";
                    updated = snapshot;
                }

                // 无论成功失败都记下今天，避免失败时每分钟重试直至把接口打满；用户可手动重试.
                AppStateStore.Set(LastRunDateKey, today);
                Serilog.Log.Information(
                    "每日 AI 画像任务完成：success={Success} hasNew={HasNew} traits={Traits} message={Message}",
                    success,
                    hasNewSignals,
                    updated.Traits.Count,
                    message);

                if (SettingsToolkit.ReadLocalSetting(SettingNames.AiDailyProfileNotify, true))
                {
                    ShowNotification(success, hasNewSignals, updated.Summary, message);
                }
            }
            finally
            {
                _running = false;
            }
        }
        catch (Exception ex)
        {
            _running = false;
            Serilog.Log.Warning(ex, "每日 AI 画像任务异常");
        }
    }

    private static bool TryParseTime(string? value, out TimeOnly time)
    {
        var text = (value ?? string.Empty).Trim();
        return TimeOnly.TryParseExact(text, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time)
            || TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }

    private static void ShowNotification(bool success, bool hasNewSignals, string summary, string message)
    {
        try
        {
            var title = success
                ? (hasNewSignals ? "AI 用户画像已更新" : "AI 用户画像已是最新")
                : "AI 用户画像生成失败";
            var body = success
                ? (hasNewSignals
                    ? (string.IsNullOrWhiteSpace(summary) ? "已依据新信号生成今日画像。" : Trim(summary, 120))
                    : "今日没有新的观看信号，画像保持不变。")
                : Trim(message, 120);

            var builder = new AppNotificationBuilder()
                .AddArgument("page", "profile")
                .AddText(title)
                .AddText(body);
            AppNotificationManager.Default.Show(builder.BuildNotification());
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "发送每日画像通知失败");
        }
    }

    private static string Trim(string? value, int limit)
    {
        var text = (value ?? string.Empty).ReplaceLineEndings(" ").Trim();
        return text.Length <= limit ? text : text[..limit];
    }
}
