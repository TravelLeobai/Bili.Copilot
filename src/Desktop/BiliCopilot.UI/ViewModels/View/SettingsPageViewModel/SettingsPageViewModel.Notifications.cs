// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services.Notifications;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Windows.System;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 设置页面视图模型：通知与「关闭应用后后台通知」部分.
/// <para>
/// 单独拆成 partial 文件，是因为这块跟设置页其它内容几乎不共享状态（只读 <c>_isInitialized</c>），
/// 拆开之后「通知后台任务」这条改动线可以在不碰主文件的情况下整体审查，
/// 也不会和空降助手（<c>SettingsPageViewModel.Sponsor.cs</c>）的改动互相搅在一起.
/// </para>
/// </summary>
public sealed partial class SettingsPageViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackgroundNotificationToggleEnabled))]
    [NotifyPropertyChangedFor(nameof(IsBackgroundNotificationDetailEnabled))]
    public partial bool IsBackgroundNotificationEnabled { get; set; }

    /// <summary>
    /// 检查间隔下拉框下标（0=30 分钟 / 1=1 小时 / 2=2 小时 / 3=4 小时）.
    /// </summary>
    [ObservableProperty]
    public partial int BackgroundNotificationIntervalIndex { get; set; }

    /// <summary>
    /// 省电模式时是否暂停后台检查.
    /// </summary>
    [ObservableProperty]
    public partial bool PauseBackgroundNotificationOnBatterySaver { get; set; }

    /// <summary>
    /// 系统通知/后台权限状态文案.
    /// </summary>
    [ObservableProperty]
    public partial string NotificationSystemStatusText { get; set; }

    /// <summary>
    /// 后台通知开关是否可点：总开关与视频动态开关都开着才有意义.
    /// </summary>
    public bool IsBackgroundNotificationToggleEnabled
        => IsNotificationEnabled && IsVideoMomentNotificationEnabled;

    /// <summary>
    /// 间隔/省电这两个细项是否可点.
    /// </summary>
    public bool IsBackgroundNotificationDetailEnabled
        => IsNotificationEnabled && IsVideoMomentNotificationEnabled && IsBackgroundNotificationEnabled;

    /// <summary>
    /// 初始化时读一次通知相关设置（由主文件的 <c>InitializeAsync</c> 调用）.
    /// </summary>
    private void LoadNotificationSettings()
    {
        // 后台通知三项存在 AppStateStore（与基线同一个文件）：后台任务进程要能直接读，
        // 走 SettingsToolkit/LocalSettings 的话那个进程里没有 DI 容器，根本读不出来.
        IsBackgroundNotificationEnabled = NotificationLocalSettings.ReadIsBackgroundNotificationEnabled();
        BackgroundNotificationIntervalIndex = NotificationPolicy.GetIntervalIndex(NotificationLocalSettings.ReadIntervalMinutes());
        PauseBackgroundNotificationOnBatterySaver = NotificationLocalSettings.ReadPauseOnBatterySaver();
        RefreshNotificationSystemStatus();
    }

    partial void OnIsNotificationEnabledChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.IsNotificationEnabled, value);
        if (_isInitialized)
        {
            this.Get<NotificationViewModel>().SetPollingEnabledCommand.Execute(value);
            _ = SyncBackgroundNotificationAndRefreshStatusAsync();
        }
    }

    partial void OnIsVideoMomentNotificationEnabledChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.IsVideoMomentNotificationEnabled, value);
        if (_isInitialized)
        {
            _ = SyncBackgroundNotificationAndRefreshStatusAsync();
        }
    }

    partial void OnIsBackgroundNotificationEnabledChanged(bool value)
    {
        NotificationLocalSettings.WriteIsBackgroundNotificationEnabled(value);
        if (_isInitialized)
        {
            _ = SyncBackgroundNotificationAndRefreshStatusAsync();
        }
    }

    partial void OnBackgroundNotificationIntervalIndexChanged(int value)
    {
        NotificationLocalSettings.WriteIntervalMinutes(NotificationPolicy.GetIntervalByIndex(value));
        if (_isInitialized)
        {
            _ = SyncBackgroundNotificationAndRefreshStatusAsync();
        }
    }

    partial void OnPauseBackgroundNotificationOnBatterySaverChanged(bool value)
    {
        NotificationLocalSettings.WritePauseOnBatterySaver(value);
        if (_isInitialized)
        {
            RefreshNotificationSystemStatus();
        }
    }

    /// <summary>
    /// 重算「系统通知与后台权限」那一行文案.
    /// </summary>
    [RelayCommand]
    private void RefreshNotificationSystemStatus()
    {
        var snapshot = BackgroundNotificationRegistrar.QuerySystemStatus();
        var lastWake = NotificationLocalSettings.ReadLastBackgroundWakeUtc();
        var health = NotificationPolicy.EvaluateSystemHealth(new NotificationSystemPolicyInput(
            IsNotificationEnabled: IsNotificationEnabled,
            IsVideoMomentNotificationEnabled: IsVideoMomentNotificationEnabled,
            IsBackgroundNotificationEnabled: IsBackgroundNotificationEnabled,
            PauseOnBatterySaver: PauseBackgroundNotificationOnBatterySaver,
            IntervalMinutes: NotificationPolicy.GetIntervalByIndex(BackgroundNotificationIntervalIndex),
            IsWindowsNotificationsAllowed: snapshot.NotificationSetting == Microsoft.Windows.AppNotifications.AppNotificationSetting.Enabled,
            IsWindowsBackgroundKnown: snapshot.IsBackgroundAccessKnown,
            IsWindowsBackgroundDenied: snapshot.BackgroundAccess is Windows.ApplicationModel.Background.BackgroundAccessStatus.DeniedByUser
                or Windows.ApplicationModel.Background.BackgroundAccessStatus.DeniedBySystemPolicy,
            IsWindowsBackgroundAlwaysAllowed: snapshot.BackgroundAccess == Windows.ApplicationModel.Background.BackgroundAccessStatus.AlwaysAllowed,
            IsEnergySaverOn: snapshot.EnergySaverStatus == Windows.System.Power.EnergySaverStatus.On));

        var status = health switch
        {
            NotificationSystemHealth.DisabledByApp => "已在应用内关闭通知，不会在后台唤醒",
            NotificationSystemHealth.ForegroundOnly => "仅在应用运行时检查；关闭应用后的后台检查已关闭",
            NotificationSystemHealth.DeniedBySystemNotifications => "Windows 已禁用本应用通知，请点右侧「通知设置」重新开启",
            NotificationSystemHealth.DeniedBySystemBackground => "Windows 已限制本应用后台运行，请点右侧「后台权限」改为「始终」或「电源优化」",
            NotificationSystemHealth.PausedByBatterySaver => "系统处于省电模式，后台检查已暂停，恢复供电或关闭省电后继续",
            NotificationSystemHealth.ReadyAlwaysAllowed => "系统通知与后台权限正常（始终允许后台运行）",
            NotificationSystemHealth.ReadySystemManaged => "系统通知与后台权限正常（由 Windows 电源策略调度）",
            _ => "未能读取系统后台权限状态，可在系统设置中核对",
        };

        // 上一次唤醒时间是「后台到底有没有被系统叫起来」的唯一现场证据：
        // 缺了它，用户反馈「没收到通知」时只能猜是任务没跑，还是跑了没发.
        var wakeNote = lastWake is null
            ? "尚未有后台唤醒记录"
            : $"上次后台唤醒：{lastWake.Value.ToLocalTime():MM-dd HH:mm}";
        var registeredNote = snapshot.IsTaskRegistered ? "任务已注册" : "任务未注册";
        NotificationSystemStatusText = $"{status}{Environment.NewLine}{registeredNote} · {wakeNote}";
    }

    /// <summary>
    /// 打开系统「通知」设置页.
    /// </summary>
    /// <returns>任务.</returns>
    [RelayCommand]
    private async Task OpenSystemNotificationSettingsAsync()
        => _ = await Launcher.LaunchUriAsync(new Uri("ms-settings:notifications"));

    /// <summary>
    /// 打开系统「后台应用权限」设置页（打不开就退回电源与睡眠）.
    /// </summary>
    /// <returns>任务.</returns>
    [RelayCommand]
    private async Task OpenSystemBackgroundSettingsAsync()
    {
        var opened = await Launcher.LaunchUriAsync(new Uri("ms-settings:appsfeatures-app"));
        if (!opened)
        {
            _ = await Launcher.LaunchUriAsync(new Uri("ms-settings:powersleep"));
        }
    }

    private async Task SyncBackgroundNotificationAndRefreshStatusAsync()
    {
        await this.Get<NotificationViewModel>().SyncScheduleCommand.ExecuteAsync(default);
        RefreshNotificationSystemStatus();
    }
}