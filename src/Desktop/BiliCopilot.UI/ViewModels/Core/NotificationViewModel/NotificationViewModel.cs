// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Notifications;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Moment;
using Richasy.WinUIKernel.Share.ViewModels;
using Windows.UI.Notifications;
using Windows.UI.StartScreen;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 通知视图模型.
/// </summary>
public sealed partial class NotificationViewModel : ViewModelBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NotificationViewModel"/> class.
    /// </summary>
    public NotificationViewModel(
        IMomentDiscoveryService momentService,
        ILogger<NotificationViewModel> logger)
    {
        _momentService = momentService;
        _logger = logger;
    }

    [RelayCommand]
    private async Task TryStartAsync()
    {
        var isNotifyEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsNotificationEnabled, true);
        var isVideoNotifyEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsVideoMomentNotificationEnabled, true);

        // 启动时把系统里的后台任务注册与当前设置对齐一次（幂等：间隔没变就原样保留）.
        // 之所以放在这里而不是设置页：用户可能刚刚在系统设置里禁掉了后台权限，
        // 只有真的跑一次 RequestAccessAsync 才能把状态刷成「被拒」.
        _ = BackgroundNotificationRegistrar.SyncRegistrationAsync(isSignedIn: true);

        if (!isNotifyEnabled || !isVideoNotifyEnabled)
        {
            _timer?.Stop();
            return;
        }

        EnsureForegroundTimer();
        if (!_timer!.IsEnabled)
        {
            _timer.Start();
        }

        // 开播提醒要勤一点：关注的主播一开播就该收到，15 分钟太晚.
        if (_liveTimer is null)
        {
            _liveTimer = new DispatcherTimer();
            _liveTimer.Interval = TimeSpan.FromMinutes(3);
            _liveTimer.Tick += OnLiveTimerTick;
        }

        if (!_liveTimer.IsEnabled)
        {
            _liveTimer.Start();
        }

        // 合集更新不用那么急，十分钟看一眼就够了.
        if (_seasonTimer is null)
        {
            _seasonTimer = new DispatcherTimer();
            _seasonTimer.Interval = TimeSpan.FromMinutes(10);
            _seasonTimer.Tick += OnSeasonTimerTick;
        }

        if (!_seasonTimer.IsEnabled)
        {
            _seasonTimer.Start();
        }

        await InitializeCommand.ExecuteAsync(default);
        TrySendVideoMomentNotificationsCommand.Execute(default);
        TrySendLiveStartNotificationsCommand.Execute(default);
        TrySendReplyNotificationsCommand.Execute(default);
        TrySendSeasonUpdateNotificationsCommand.Execute(default);
    }

    [RelayCommand]
    private async Task InitializeAsync()
    {
        var entry = (await Package.Current.GetAppListEntriesAsync()).First();
        _isTileSupport = StartScreenManager.GetDefault().SupportsAppListEntry(entry);

        if (_isTileSupport)
        {
            TileUpdateManager.CreateTileUpdaterForApplication().EnableNotificationQueue(true);
        }
    }

    /// <summary>
    /// 开关变化后同步前台轮询（设置页两个老开关走这里）.
    /// </summary>
    /// <param name="isEnabled">总开关是否打开.</param>
    [RelayCommand]
    private void SetPollingEnabled(bool isEnabled)
    {
        var videoEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsVideoMomentNotificationEnabled, true);
        ApplyPollingState(isEnabled && videoEnabled);
        _ = BackgroundNotificationRegistrar.SyncRegistrationAsync(isSignedIn: true);
    }

    /// <summary>
    /// 间隔/后台开关变化后重新对齐：前台定时器间隔 + 系统后台任务注册.
    /// </summary>
    /// <returns>任务.</returns>
    [RelayCommand]
    private async Task SyncScheduleAsync()
    {
        var isNotifyEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsNotificationEnabled, true);
        var isVideoNotifyEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsVideoMomentNotificationEnabled, true);

        var interval = TimeSpan.FromMinutes(NotificationLocalSettings.ReadIntervalMinutes());
        if (_timer is not null && _timer.Interval != interval)
        {
            _timer.Interval = interval;
        }

        ApplyPollingState(isNotifyEnabled && isVideoNotifyEnabled);
        _ = await BackgroundNotificationRegistrar.SyncRegistrationAsync(isSignedIn: true);
    }

    private void ApplyPollingState(bool shouldPoll)
    {
        EnsureForegroundTimer();
        if (shouldPoll)
        {
            if (!_timer!.IsEnabled)
            {
                _timer.Start();
            }
        }
        else if (_timer is { IsEnabled: true })
        {
            _timer.Stop();
        }
    }

    private void EnsureForegroundTimer()
    {
        var interval = TimeSpan.FromMinutes(NotificationLocalSettings.ReadIntervalMinutes());
        if (_timer is null)
        {
            _timer = new DispatcherTimer
            {
                Interval = interval,
            };
            _timer.Tick += OnTimerTick;
        }
        else if (_timer.Interval != interval)
        {
            _timer.Interval = interval;
        }
    }

    private void OnTimerTick(object? sender, object e)
        => TrySendVideoMomentNotificationsCommand.Execute(default);

    private void OnLiveTimerTick(object? sender, object e)
    {
        TrySendLiveStartNotificationsCommand.Execute(default);
        TrySendReplyNotificationsCommand.Execute(default);
    }

    private void OnSeasonTimerTick(object? sender, object e)
        => TrySendSeasonUpdateNotificationsCommand.Execute(default);
}



