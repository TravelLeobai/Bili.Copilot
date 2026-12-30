// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.AI;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Favorites;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.Pages;
using BiliCopilot.UI.ViewModels.Core;
using CommunityToolkit.Mvvm.Input;
using Humanizer;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel;
using Richasy.MpvKernel.Core.Enums;
using Richasy.WinUIKernel.AI.ViewModels;
using Richasy.WinUIKernel.Share;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.Toolkits;
using Windows.Storage;
using Windows.System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 设置页面视图模型.
/// </summary>
public sealed partial class SettingsPageViewModel : AISettingsViewModelBase
{
    /// <summary>
    /// 「自动优选」这一项不对应具体主机，选中它等于开启自动优选.
    /// </summary>
    public const string AutoCdnServerOption = "自动优选（跟随测速）";

    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (_isInitialized)
        {
            LoadCdnSettings();
            await LoadCacheSizeAsync();
            return;
        }

        ScrollAccelerate = SettingsToolkit.ReadLocalSetting(SettingNames.ScrollAccelerate, true);
        AppTheme = SettingsToolkit.ReadLocalSetting(SettingNames.AppTheme, ElementTheme.Default);
        CheckTheme();
        LogLevel = SettingsToolkit.ReadLocalSetting(SettingNames.MpvLogLevel, MpvLogLevel.Warn);
        AppLogLevel = SettingsToolkit.ReadLocalSetting(SettingNames.AppLogLevel, Models.Constants.AppLogLevel.Information);
        HideMainWindowOnPlay = SettingsToolkit.ReadLocalSetting(SettingNames.HideMainWindowOnPlay, true);
        IsAcrylicBackdropEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.EnableAcrylicBackdrop, true);
        IsSponsorBlockEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.EnableSponsorBlock, true);
        MomentVideoLayoutPreset = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.MomentVideoLayoutPreset, 0), 0, 4);
        MomentVideoOpenedMarkStyleCollection = Enum.GetValues<MomentVideoOpenedMarkStyle>().ToList();
        MomentVideoOpenedMarkStyle = SettingsToolkit.ReadLocalSetting(
            SettingNames.MomentVideoOpenedMarkStyle,
            Models.Constants.MomentVideoOpenedMarkStyle.AccentBorder);
        MomentDetailAutoLoop = SettingsToolkit.ReadLocalSetting(SettingNames.MomentDetailAutoLoop, false);
        IsAutoPlayNextRecommendVideo = SettingsToolkit.ReadLocalSetting(SettingNames.AutoPlayNextRecommendVideo, false);
        PlayNextWithoutTip = SettingsToolkit.ReadLocalSetting(SettingNames.PlayNextWithoutTip, false);
        EndWithPlaylist = SettingsToolkit.ReadLocalSetting(SettingNames.EndWithPlaylist, true);
        GlobalPlayerSpeed = SettingsToolkit.ReadLocalSetting(SettingNames.IsPlayerSpeedShare, true);
        DanmakuJumpEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuJumpEnabled, true);
        DanmakuJumpAutoSkip = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuJumpAutoSkip, false);
        DanmakuJumpAllowBareTimestamp = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuJumpAllowBareTimestamp, true);
        DanmakuJumpMinDeltaSeconds = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuJumpMinDeltaSeconds, 3d), 1d, 300d);
        DanmakuJumpPromptDurationSeconds = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuJumpPromptDurationSeconds, 12d), 3d, 30d);
        // 这行之前漏了：值只在 OnBlockLowLevelUsersChanged 里写回，启动时从不读，
        // 于是每次重启都回落到 false —— 用户看到的就是「开关留不住」.
        BlockLowLevelUsers = SettingsToolkit.ReadLocalSetting(SettingNames.BlockLowLevelUsers, false)
            || SettingsToolkit.ReadLocalSetting(SettingNames.LiveDanmakuLevelFilter, false);
        HideWhenCloseWindow = SettingsToolkit.ReadLocalSetting(SettingNames.HideWhenCloseWindow, false);
        IsNotificationEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.IsNotificationEnabled, true);
        IsVideoMomentNotificationEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.IsVideoMomentNotificationEnabled, true);
        LoadNotificationSettings();
        IsLiveStartNotificationEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.IsLiveStartNotificationEnabled, true);
        IsReplyNotificationEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.IsReplyNotificationEnabled, true);
        IsSeasonUpdateNotificationEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.IsSeasonUpdateNotificationEnabled, true);
        PlaybackAudioPreference = QualityUnlockService.AudioPreference;
        NoP2P = SettingsToolkit.ReadLocalSetting(SettingNames.PlayWithoutP2P, false);
        PreferWebEngine = SettingsToolkit.ReadLocalSetting(SettingNames.PlayerEngine, PlayerEngineType.Mpv) == PlayerEngineType.Web;
        RememberPlaybackEnhancements = SettingsToolkit.ReadLocalSetting(SettingNames.RememberPlaybackEnhancements, true);
        LoadFrameInterpolationSettings();
        LoadDanmakuAndSubtitleSettings();
        SponsorManualMode = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockManualMode, false);
        SponsorMinDuration = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockMinDuration, 3d);
        SponsorIncludeSelfPromo = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockIncludeSelfPromo, true);
        SponsorIncludeIntro = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockIncludeIntro, false);
        SponsorIncludeOutro = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockIncludeOutro, false);
        LoadSponsorSettings();
        AdCloudEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AdCloudEnabled, false);
        AdCloudUrl = SettingsToolkit.ReadLocalSetting(SettingNames.AdCloudUrl, string.Empty);
        AiAdEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdEnabled, false);
        AiInterestEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiInterestEnabled, true);
        AiInterestMaxLength = Services.AiInterestAnalyzer.MaximumLength;
        AiAdEndpoint = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdEndpoint, string.Empty);
        AiAdKey = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdKey, string.Empty);
        AiAdModel = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdModel, string.Empty);
        AiAdPrompt = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdPrompt, Services.AiAdAnalyzer.DefaultPrompt);
        AiAutoSave = SettingsToolkit.ReadLocalSetting(SettingNames.AiAutoSave, true);
        LoadAiFilterSettings();
        AiTestStatusText = string.Empty;
        AudioAdEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AudioAdEnabled, false);
        DashScopeKey = SettingsToolkit.ReadLocalSetting(SettingNames.DashScopeKey, string.Empty);
        DashScopeModel = SettingsToolkit.ReadLocalSetting(SettingNames.DashScopeModel, "paraformer-v2");
        QualityUnlockEnabled = Services.QualityUnlockService.IsEnabled;
        UnlockQualityPreferenceCollection = [.. Enum.GetValues<UnlockQualityPreference>()];
        UnlockQualityPreference = Services.QualityUnlockService.Preference;
        QualityUnlockServer = Services.QualityUnlockService.Server;
        QualityUnlockHomePage = Services.QualityUnlockService.HomePage;
        QualityUnlockShareToBackup = SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockShareToBackup, true);
        QualityUnlockAllowBackupSource = SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockAllowBackupSource, false);
        QualityUnlockStatusText = Services.QualityUnlockService.LastSync == DateTimeOffset.UnixEpoch
            ? "尚未同步"
            : $"上次同步：{Services.QualityUnlockService.LastSync:MM-dd HH:mm}";
        QualityUnlockHistorySummaryText = $"已记录 {Services.QualityUnlockHistoryService.Count} 条画质解锁历史（含成功与失败原因）";
        AutoFallbackToWeb = SettingsToolkit.ReadLocalSetting(SettingNames.PlayerAutoFallback, true);
        ProxyEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.ProxyEnabled, false);
        ProxyServer = SettingsToolkit.ReadLocalSetting(SettingNames.ProxyServer, "https://bili.nepnep.moe");
        ProxyServerHk = SettingsToolkit.ReadLocalSetting(SettingNames.ProxyServerHk, string.Empty);
        ProxyServerTw = SettingsToolkit.ReadLocalSetting(SettingNames.ProxyServerTw, string.Empty);
        ProxyServerCn = SettingsToolkit.ReadLocalSetting(SettingNames.ProxyServerCn, string.Empty);
        PrefetchProxyEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.PrefetchProxyEnabled, false);
        PrefetchEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.PrefetchEnabled, false);
        PrefetchSeconds = SettingsToolkit.ReadLocalSetting(SettingNames.PrefetchSeconds, 5);
        PrefetchSecondsIndex = PrefetchSeconds switch { 10 => 1, 30 => 2, _ => 0 };
        PrefetchMaxConcurrent = SettingsToolkit.ReadLocalSetting(SettingNames.PrefetchMaxConcurrent, 2);
        PrefetchBudgetMiB = SettingsToolkit.ReadLocalSetting(SettingNames.PrefetchBudgetMiB, 256);
        PrefetchRetentionSeconds = SettingsToolkit.ReadLocalSetting(SettingNames.PrefetchRetentionSeconds, 30);
        PrefetchOnMeteredNetwork = SettingsToolkit.ReadLocalSetting(SettingNames.PrefetchOnMeteredNetwork, false);
        PrefetchPauseDuringPlayback = SettingsToolkit.ReadLocalSetting(SettingNames.PrefetchPauseDuringPlayback, true);
        PrefetchWhenQualityUnlocked = SettingsToolkit.ReadLocalSetting(SettingNames.PrefetchWhenQualityUnlocked, false);
        LoadCdnSettings();
        PlayerDisplayModeCollection = Enum.GetValues<PlayerDisplayMode>().ToList();
        PreferCodecCollection = Enum.GetValues<PreferCodecType>().ToList();
        PreferQualityCollection = Enum.GetValues<PreferQualityType>().ToList();
        PreferDecodeCollection = Enum.GetValues<PreferDecodeType>().ToList();
        MTCBehaviorCollection = Enum.GetValues<MTCBehavior>().ToList();
        DefaultPlayerDisplayMode = SettingsToolkit.ReadPlayerDisplayMode();
        PreferCodec = SettingsToolkit.ReadLocalSetting(SettingNames.PreferCodec, PreferCodecType.H264);
        PreferQuality = SettingsToolkit.ReadLocalSetting(SettingNames.PreferQuality, PreferQualityType.Auto);
        IsPopularNavVisible = this.Get<ISettingsToolkit>().ReadLocalSetting($"Is{typeof(PopularPage).Name}Visible", true);
        IsMomentNavVisible = this.Get<ISettingsToolkit>().ReadLocalSetting($"Is{typeof(MomentPage).Name}Visible", true);
        IsVideoNavVisible = this.Get<ISettingsToolkit>().ReadLocalSetting($"Is{typeof(VideoPartitionPage).Name}Visible", true);
        IsLiveNavVisible = this.Get<ISettingsToolkit>().ReadLocalSetting($"Is{typeof(LivePartitionPage).Name}Visible", true);
        IsSearchHomeNavVisible = this.Get<ISettingsToolkit>().ReadLocalSetting($"Is{typeof(SearchHomePage).Name}Visible", true);
        IsAnimeNavVisible = this.Get<ISettingsToolkit>().ReadLocalSetting($"Is{typeof(AnimePage).Name}Visible", true);
        IsCinemaNavVisible = this.Get<ISettingsToolkit>().ReadLocalSetting($"Is{typeof(CinemaPage).Name}Visible", true);
        IsArticleNavVisible = this.Get<ISettingsToolkit>().ReadLocalSetting($"Is{typeof(ArticlePartitionPage).Name}Visible", true);
        IsTopNavShown = SettingsToolkit.ReadLocalSetting(SettingNames.IsTopNavBarShown, true);
        StepBackwardSecond = SettingsToolkit.ReadLocalSetting(SettingNames.StepBackwardSecond, 10d);
        StepForwardSecond = SettingsToolkit.ReadLocalSetting(SettingNames.StepForwardSecond, 30d);
        PreferAudioChannelLayout = SettingsToolkit.ReadLocalSetting(SettingNames.PreferAudioChannelLayout, Richasy.MpvKernel.Core.Enums.AudioChannelLayoutType.Auto);
        MpvBuiltInProfile = SettingsToolkit.ReadLocalSetting(SettingNames.MpvBuiltInProfile, MpvBuiltInProfile.HighQuality);
        UseIntegrationWhenSinglePlayWindow = SettingsToolkit.ReadLocalSetting(SettingNames.UseIntegrationWhenSinglePlayWindow, true);
        MaxCacheSize = SettingsToolkit.ReadLocalSetting(SettingNames.MaxCacheSize, Services.Mpv.MpvCacheDefaults.ForwardMiB); // 默认 300 MiB
        MaxBackCacheSize = SettingsToolkit.ReadLocalSetting(SettingNames.MaxBackCacheSize, Services.Mpv.MpvCacheDefaults.BackMiB); // 默认 0 MiB
        // 预读秒数与播放器的默认值必须是同一个常量，否则「没改过设置」也会出现界面上看是 300、实际下发 360.
        MaxCacheSeconds = SettingsToolkit.ReadLocalSetting(SettingNames.MaxCacheSeconds, Services.Mpv.MpvCacheDefaults.ReadAheadSeconds);
        CacheAutoMode = SettingsToolkit.ReadLocalSetting(SettingNames.CacheAutoMode, Services.Mpv.MpvCacheDefaults.ForwardAuto);
        CacheSecsLimit = SettingsToolkit.ReadLocalSetting(SettingNames.CacheSecsLimit, Services.Mpv.MpvCacheDefaults.CacheSecondsLimit);
        DemuxerDonateBuffer = SettingsToolkit.ReadLocalSetting(SettingNames.DemuxerDonateBuffer, Services.Mpv.MpvCacheDefaults.DonateBuffer);
        DemuxerSeekableCache = SettingsToolkit.ReadLocalSetting(SettingNames.DemuxerSeekableCache, Services.Mpv.MpvCacheDefaults.SeekableCache);
        HrSeek = SettingsToolkit.ReadLocalSetting(SettingNames.HrSeek, HrSeekType.Default);
        MaxVolume = SettingsToolkit.ReadLocalSetting(SettingNames.MaxVolume, 100d);
        AudioExclusiveEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AudioExclusiveEnabled, false);
        AudioPassthroughFormats = SettingsToolkit.ReadLocalSetting(SettingNames.AudioPassthroughFormats, string.Empty);
        NvidiaRtxHdrEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.NvidiaRtxHdrEnabled, false);
        CacheOnDisk = SettingsToolkit.ReadLocalSetting(SettingNames.CacheOnDisk, false);
        var cacheDir = SettingsToolkit.ReadLocalSetting(SettingNames.CacheDir, string.Empty);
        HasCustomCacheDir = !string.IsNullOrEmpty(cacheDir);
        CacheDirDescription = string.IsNullOrEmpty(cacheDir) ? "--demuxer-cache-dir" : cacheDir;
        TempPlaybackRate = SettingsToolkit.ReadLocalSetting(SettingNames.TempPlaybackRate, 3.0);
        try
        {
            PreferDecode = SettingsToolkit.ReadLocalSetting(SettingNames.PreferDecode, PreferDecodeType.Auto);
        }
        catch (Exception)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.PreferDecode, PreferDecodeType.Auto);
            PreferDecode = PreferDecodeType.Auto;
        }

        MTCBehavior = SettingsToolkit.ReadLocalSetting(SettingNames.MTCBehavior, MTCBehavior.Automatic);
        BottomProgressVisible = SettingsToolkit.ReadLocalSetting(SettingNames.IsBottomProgressBarVisible, true);
        DefaultDownloadPath = SettingsToolkit.ReadLocalSetting(SettingNames.DownloadFolder, string.Empty);
        UseExternalBBDown = SettingsToolkit.ReadLocalSetting(SettingNames.UseExternalBBDown, false);
        OnlyCopyCommandWhenDownload = SettingsToolkit.ReadLocalSetting(SettingNames.OnlyCopyCommandWhenDownload, false);
        WithoutCredentialWhenGenDownloadCommand = SettingsToolkit.ReadLocalSetting(SettingNames.WithoutCredentialWhenGenDownloadCommand, false);
        FilterAISubtitle = SettingsToolkit.ReadLocalSetting(SettingNames.FilterAISubtitle, true);
        IsAIStreamingResponse = SettingsToolkit.ReadLocalSetting(SettingNames.IsAIStreamingResponse, true);
        if (string.IsNullOrEmpty(DefaultDownloadPath))
        {
            DefaultDownloadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Bili Downloads");
        }

        OpenFolderAfterDownload = SettingsToolkit.ReadLocalSetting(SettingNames.OpenFolderAfterDownload, true);
        DownloadWithDanmaku = SettingsToolkit.ReadLocalSetting(SettingNames.DownloadWithDanmaku, false);
        ShowSearchRecommend = SettingsToolkit.ReadLocalSetting(SettingNames.ShowSearchRecommend, false);
        RestoreInvalidFavoriteVideos = SettingsToolkit.ReadLocalSetting(SettingNames.RestoreInvalidFavoriteVideos, InvalidFavoriteRestoreService.DefaultRestoreEnabled);

        ScreenshotAction = SettingsToolkit.ReadLocalSetting(SettingNames.ScreenshotAction, ScreenshotAction.Open);
        var customScreenshotFolderPath = SettingsToolkit.ReadLocalSetting(SettingNames.CustomScreenshotFolderPath, string.Empty);
        if (string.IsNullOrEmpty(customScreenshotFolderPath) || !Directory.Exists(customScreenshotFolderPath))
        {
            ScreenshotFolderPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Bili screenshots");
        }
        else
        {
            ScreenshotFolderPath = customScreenshotFolderPath;
        }

        var copyrightTemplate = ResourceToolkit.GetLocalizedString(StringNames.Copyright);
        Copyright = string.Format(copyrightTemplate, 2024);
        PackageVersion = this.Get<IAppToolkit>().GetPackageVersion();
        CheckMpvConfigVisible();
        LoadCustomLibmpvSettings();
        await LoadCacheSizeAsync();

        if (GpuDevices.Count == 0)
        {
            GpuDevices.Add("Auto");
            foreach (var name in AppToolkit.GetGpuNames())
            {
                GpuDevices.Add(name);
            }

            // 描述名大小写/首尾空白在驱动之间不统一：按 Ordinal 比会让一个有效名字被重置成 Auto，
            // 用户看到下拉框「自己跳回去了」，播放器那边也就拿不到要钉的卡.
            var localD3D11Name = SettingsToolkit.ReadLocalSetting(SettingNames.D3D11AdapterName, "Auto")?.Trim();
            D3D11AdapterName = GpuDevices.FirstOrDefault(item => string.Equals(item, localD3D11Name, StringComparison.OrdinalIgnoreCase)) ?? "Auto";
            var localVulkanName = SettingsToolkit.ReadLocalSetting(SettingNames.VulkanDeviceName, "Auto")?.Trim();
            VulkanDeviceName = GpuDevices.FirstOrDefault(item => string.Equals(item, localVulkanName, StringComparison.OrdinalIgnoreCase)) ?? "Auto";
        }

        await InitializeUiFontsAsync();
        SyncDanmakuFontSelection();
        SyncSubtitleFontSelection();
        _isInitialized = true;
        RefreshPrefetchStatus();
    }

    [RelayCommand]
    private async Task OpenMpvConfigInEditorAsync()
    {
        try
        {
            var path = await AppToolkit.EnsureMpvConfigExistAsync();
            var file = await StorageFile.GetFileFromPathAsync(path).AsTask();
            var isSuccess = await Launcher.LaunchFileAsync(file).AsTask();
            if (!isSuccess)
            {
                await AppToolkit.OpenAndSelectFileInExplorerAsync(file.Path, false);
            }

            var isFirstOpen = SettingsToolkit.ReadLocalSetting(SettingNames.FirstOpenMpvEditor, true);
            if (isFirstOpen)
            {
                var dialog = new ContentDialog
                {
                    Title = ResourceToolkit.GetLocalizedString(StringNames.Tip),
                    Content = ResourceToolkit.GetLocalizedString(StringNames.FirstOpenMpvConfigTip),
                    CloseButtonText = ResourceToolkit.GetLocalizedString(StringNames.Confirm),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.Get<IXamlRootProvider>().XamlRoot,
                };

                await dialog.ShowAsync();
                SettingsToolkit.WriteLocalSetting(SettingNames.FirstOpenMpvEditor, false);
            }
        }
        catch (Exception ex)
        {
            this.Get<ILogger<SettingsPageViewModel>>().LogError(ex, "打开MPV配置文件失败");
            this.Get<AppViewModel>().ShowTipCommand.Execute((ex.Message, InfoType.Error));
        }
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        try
        {
            var xamlRoot = this.Get<IXamlRootProvider>()?.XamlRoot
                ?? this.Get<AppViewModel>().ActivatedWindow?.Content?.XamlRoot;
            var confirmed = true;
            if (xamlRoot is not null)
            {
                var dialog = new ContentDialog
                {
                    Title = ResourceToolkit.GetLocalizedString(StringNames.ClearCache),
                    Content = ResourceToolkit.GetLocalizedString(StringNames.ClearCacheTip),
                    PrimaryButtonText = ResourceToolkit.GetLocalizedString(StringNames.Confirm),
                    CloseButtonText = ResourceToolkit.GetLocalizedString(StringNames.Cancel),
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = xamlRoot,
                };
                confirmed = await dialog.ShowAsync() == ContentDialogResult.Primary;
            }

            if (!confirmed)
            {
                return;
            }

            var cacheFolder = await Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalCacheFolder.CreateFolderAsync("ImageExCache", CreationCollisionOption.OpenIfExists);
            var cachePath = cacheFolder.Path;
            await Task.Run(() =>
            {
                if (!Directory.Exists(cachePath))
                {
                    return;
                }

                foreach (var file in Directory.EnumerateFiles(cachePath, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                        // 被当前可见图片占用的文件跳过，不让整个清理过程崩溃.
                    }
                }
            });

            this.Get<IInvalidFavoriteRestoreService>().ClearCache();
            await LoadCacheSizeAsync();
            this.Get<AppViewModel>().ShowTipCommand.Execute(("缓存已清理", InfoType.Success));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "清理图像缓存失败");
            this.Get<AppViewModel>().ShowTipCommand.Execute(($"清理失败：{ex.Message}", InfoType.Error));
        }
    }

    private async Task LoadCacheSizeAsync()
    {
        var cacheFolder = await Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalCacheFolder.CreateFolderAsync("ImageExCache", CreationCollisionOption.OpenIfExists);

        // 原来在 UI 线程上 Directory.GetFiles(AllDirectories) 全量物化 + 逐文件 new FileInfo 统计，
        // 缓存大时进设置页会卡一下。改成后台线程 + FileSystemEnumerable 流式读枚举项里的长度，
        // 不逐文件 stat（上游 0eb4319 的有界扫描机制，见 Services/ImageCacheCleaner）.
        var path = cacheFolder.Path;
        var invalidFavoriteService = this.Get<IInvalidFavoriteRestoreService>();
        var size = await Task.Run(() => Services.ImageCacheCleaner.GetTotalSizeBytes(path) + invalidFavoriteService.GetTempCacheSizeBytes());
        IsTotalImageCacheClearEnabled = size > 0;
        if (size == 0)
        {
            TotalImageCacheSize = ResourceToolkit.GetLocalizedString(StringNames.NoCache);
        }
        else
        {
            TotalImageCacheSize = size.Bits().Humanize();
        }
    }

    private void LoadCustomLibmpvSettings()
    {
        var customLibmpvPath = SettingsToolkit.ReadLocalSetting(SettingNames.CustomLibmpvPath, string.Empty);
        var isValidMpvPath = !string.IsNullOrEmpty(customLibmpvPath) && File.Exists(customLibmpvPath);
        if (!isValidMpvPath && !string.IsNullOrEmpty(customLibmpvPath))
        {
            SettingsToolkit.DeleteLocalSetting(SettingNames.CustomLibmpvPath);
        }

        _initialCustomLibMpvPath = isValidMpvPath ? customLibmpvPath : ResourceToolkit.GetLocalizedString(StringNames.InternalLibMpv);
        CustomLibMpvPath = _initialCustomLibMpvPath;
        CanResetLibMpvPath = isValidMpvPath;
    }

    private void CheckRestartTip()
        => IsRestartTipShown = CustomLibMpvPath != _initialCustomLibMpvPath;

    [RelayCommand]
    private async Task SelectLibMpvFileAsync()
    {
        var file = await this.Get<IFileToolkit>().PickFileAsync(".dll", this.Get<AppViewModel>().ActivatedWindow);
        if (file is not null)
        {
            CustomLibMpvPath = file.Path;
            SettingsToolkit.WriteLocalSetting(SettingNames.CustomLibmpvPath, CustomLibMpvPath);
            CanResetLibMpvPath = true;
        }

        CheckRestartTip();
    }

    [RelayCommand]
    private void ResetLibMpvPath()
    {
        CustomLibMpvPath = ResourceToolkit.GetLocalizedString(StringNames.InternalLibMpv);
        SettingsToolkit.DeleteLocalSetting(SettingNames.CustomLibmpvPath);
        CanResetLibMpvPath = false;
        CheckRestartTip();
    }

    /// <summary>
    /// 把「缓冲与缓存」这一组恢复默认值.
    /// 只动缓冲相关的键：着色器、音量、mpv.conf、播放器其它设置都不碰.
    /// 默认值全部取自 <c>Services.Mpv.MpvCacheDefaults</c>，与播放器下发的默认值同源.
    /// </summary>
    [RelayCommand]
    private void ResetMpvCacheOptions()
    {
        MaxCacheSize = Services.Mpv.MpvCacheDefaults.ForwardMiB;
        MaxBackCacheSize = Services.Mpv.MpvCacheDefaults.BackMiB;
        MaxCacheSeconds = Services.Mpv.MpvCacheDefaults.ReadAheadSeconds;
        CacheAutoMode = Services.Mpv.MpvCacheDefaults.ForwardAuto;
        CacheSecsLimit = Services.Mpv.MpvCacheDefaults.CacheSecondsLimit;
        DemuxerDonateBuffer = Services.Mpv.MpvCacheDefaults.DonateBuffer;
        DemuxerSeekableCache = Services.Mpv.MpvCacheDefaults.SeekableCache;
        CacheOnDisk = Services.Mpv.MpvCacheDefaults.CacheOnDisk;
        ClearCacheFolder();

        // 上面每一项的 OnXxxChanged 只在「值真的变了」时才写设置，
        // 所以这里再把默认值直接落一遍，保证界面上看着是默认、存储里也是默认.
        SettingsToolkit.WriteLocalSetting(SettingNames.MaxCacheSize, MaxCacheSize);
        SettingsToolkit.WriteLocalSetting(SettingNames.MaxBackCacheSize, MaxBackCacheSize);
        SettingsToolkit.WriteLocalSetting(SettingNames.MaxCacheSeconds, MaxCacheSeconds);
        SettingsToolkit.WriteLocalSetting(SettingNames.CacheAutoMode, CacheAutoMode);
        SettingsToolkit.WriteLocalSetting(SettingNames.CacheSecsLimit, CacheSecsLimit);
        SettingsToolkit.WriteLocalSetting(SettingNames.DemuxerDonateBuffer, DemuxerDonateBuffer);
        SettingsToolkit.WriteLocalSetting(SettingNames.DemuxerSeekableCache, DemuxerSeekableCache);
        SettingsToolkit.WriteLocalSetting(SettingNames.CacheOnDisk, CacheOnDisk);
    }

    [RelayCommand]
    private async Task ChooseDownloadFolderAsync()
    {
        var folder = await this.Get<IFileToolkit>().PickFolderAsync(this.Get<AppViewModel>().ActivatedWindow);
        if (folder != null)
        {
            DefaultDownloadPath = folder.Path;
        }
    }

    [RelayCommand]
    private async Task OpenDownloadFolderAsync()
    {
        if (!Directory.Exists(DefaultDownloadPath))
        {
            Directory.CreateDirectory(DefaultDownloadPath);
        }

        await Launcher.LaunchFolderPathAsync(DefaultDownloadPath);
    }

    [RelayCommand]
    private async Task EditVideoSummarizeAsync()
    {
        if (!FileToolkit.IsLocalDataExist("video_summarize.txt", "Prompt"))
        {
            await this.Get<IFileToolkit>().WriteLocalDataAsync("video_summarize.txt", PromptConstants.VideoSummaryPrompt, default, "Prompt");
        }

        await new CustomPromptDialog("video_summarize", ResourceToolkit.GetLocalizedString(StringNames.VideoSummarize))
        { XamlRoot = this.Get<AppViewModel>().ActivatedWindow.Content.XamlRoot }.ShowAsync();
    }

    [RelayCommand]
    private async Task EditVideoEvaluationAsync()
    {
        if (!FileToolkit.IsLocalDataExist("video_evaluation.txt", "Prompt"))
        {
            await this.Get<IFileToolkit>().WriteLocalDataAsync("video_evaluation.txt", PromptConstants.VideoEvaluationPrompt, default, "Prompt");
        }

        await new CustomPromptDialog("video_evaluation", ResourceToolkit.GetLocalizedString(StringNames.VideoEvaluation))
        { XamlRoot = this.Get<AppViewModel>().ActivatedWindow.Content.XamlRoot }.ShowAsync();
    }

    [RelayCommand]
    private async Task EditArticleSummarizeAsync()
    {
        if (!FileToolkit.IsLocalDataExist("article_summarize.txt", "Prompt"))
        {
            await this.Get<IFileToolkit>().WriteLocalDataAsync("article_summarize.txt", PromptConstants.ArticleSummaryPrompt, default, "Prompt");
        }

        await new CustomPromptDialog("article_summarize", ResourceToolkit.GetLocalizedString(StringNames.ArticleSummarize))
        { XamlRoot = this.Get<AppViewModel>().ActivatedWindow.Content.XamlRoot }.ShowAsync();
    }

    [RelayCommand]
    private async Task EditArticleEvaluationAsync()
    {
        if (!FileToolkit.IsLocalDataExist("article_evaluation.txt", "Prompt"))
        {
            await this.Get<IFileToolkit>().WriteLocalDataAsync("article_evaluation.txt", PromptConstants.ArticleEvaluationPrompt, default, "Prompt");
        }

        await new CustomPromptDialog("article_evaluation", ResourceToolkit.GetLocalizedString(StringNames.ArticleEvaluation))
        { XamlRoot = this.Get<AppViewModel>().ActivatedWindow.Content.XamlRoot }.ShowAsync();
    }

    [RelayCommand]
    private async Task PickCacheFolderAsync()
    {
        var folder = await this.Get<IFileToolkit>().PickFolderAsync(this.Get<AppViewModel>().ActivatedWindow);
        if (folder is null || string.IsNullOrWhiteSpace(folder.Path))
        {
            return;
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.CacheDir, folder.Path);
        CacheDirDescription = folder.Path;
        HasCustomCacheDir = true;
    }

    [RelayCommand]
    private void ClearCacheFolder()
    {
        SettingsToolkit.DeleteLocalSetting(SettingNames.CacheDir);
        CacheDirDescription = "--demuxer-cache-dir";
        HasCustomCacheDir = false;
    }

    [RelayCommand]
    private async Task PickScreenshotFolderAsync()
    {
        var folder = await this.Get<IFileToolkit>().PickFolderAsync(this.Get<AppViewModel>().ActivatedWindow);
        if (folder != null)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.CustomScreenshotFolderPath, folder.Path);
            ScreenshotFolderPath = folder.Path;
        }
    }

    private void CheckMpvConfigVisible()
    {
        IsMpvCustomOptionVisible = PreferDecode == PreferDecodeType.Custom;
        if (IsMpvCustomOptionVisible)
        {
            IsMpvExtraSettingExpanded = false;
        }
    }

    private void CheckTheme()
    {
        AppThemeText = AppTheme switch
        {
            ElementTheme.Light => ResourceToolkit.GetLocalizedString(StringNames.LightTheme),
            ElementTheme.Dark => ResourceToolkit.GetLocalizedString(StringNames.DarkTheme),
            _ => ResourceToolkit.GetLocalizedString(StringNames.SystemDefault),
        };
    }

    private void WriteNavVisibleSetting(Type pageType, bool isVisible)
    {
        this.Get<ISettingsToolkit>().WriteLocalSetting($"Is{pageType.Name}Visible", isVisible);
        this.Get<NavigationViewModel>().SetNavItemVisibility(pageType, isVisible);
    }

    private async Task InitializeUiFontsAsync()
    {
        try
        {
            var fonts = await this.Get<IFontToolkit>().GetFontsAsync();
            var names = fonts
                .Select(static p => p.LocalName)
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var latin = UiFontService.LatinFamily;
            var chinese = UiFontService.ChineseFamily;
            if (!names.Contains(latin, StringComparer.OrdinalIgnoreCase))
            {
                names.Insert(0, latin);
            }

            if (!names.Contains(chinese, StringComparer.OrdinalIgnoreCase))
            {
                names.Insert(0, chinese);
            }

            UiFontFamilyOptions = [.. names];
            UiLatinFontIndex = Math.Max(0, names.FindIndex(p => p.Equals(latin, StringComparison.OrdinalIgnoreCase)));
            UiChineseFontIndex = Math.Max(0, names.FindIndex(p => p.Equals(chinese, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "加载系统字体列表失败，界面字体设置使用默认项");
            UiFontFamilyOptions = [UiFontService.DefaultLatinFamily, UiFontService.DefaultChineseFamily];
            UiLatinFontIndex = 0;
            UiChineseFontIndex = 1;
        }
    }

    /// <summary>选一个系统已安装字体作为界面拉丁字族.</summary>
    public void SetUiLatinFont(int index)
    {
        if (UiFontFamilyOptions is null || index < 0 || index >= UiFontFamilyOptions.Length)
        {
            return;
        }

        var name = UiFontFamilyOptions[index];
        SettingsToolkit.WriteLocalSetting(SettingNames.UiLatinFontFamily, name);
        UiLatinFontIndex = index;
        UiFontService.ApplyFromSettings();
    }

    /// <summary>选一个系统已安装字体作为界面中文字体.</summary>
    public void SetUiChineseFont(int index)
    {
        if (UiFontFamilyOptions is null || index < 0 || index >= UiFontFamilyOptions.Length)
        {
            return;
        }

        var name = UiFontFamilyOptions[index];
        SettingsToolkit.WriteLocalSetting(SettingNames.UiChineseFontFamily, name);
        UiChineseFontIndex = index;
        UiFontService.ApplyFromSettings();
    }

    partial void OnAppThemeChanged(ElementTheme value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.AppTheme, value);
        CheckTheme();
        this.Get<AppViewModel>().ChangeThemeCommand.Execute(value);
    }

    partial void OnLogLevelChanged(MpvLogLevel value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.MpvLogLevel, value);

    partial void OnAppLogLevelChanged(Models.Constants.AppLogLevel value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.AppLogLevel, value);

        // 立刻作用到 Serilog 管道：只改 LoggingLevelSwitch，不重建 logger.
        Services.AppLogLevelController.Apply(value);
    }

    partial void OnIsTopNavShownChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.IsTopNavBarShown, value);
        // 立刻同步给导航壳，不用重启.
        this.Get<NavigationViewModel>().IsTopNavBarShown = value;
    }

    partial void OnHideMainWindowOnPlayChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.HideMainWindowOnPlay, value);

    partial void OnDanmakuJumpEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuJumpEnabled, value);

    partial void OnDanmakuJumpAutoSkipChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuJumpAutoSkip, value);

    partial void OnDanmakuJumpAllowBareTimestampChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuJumpAllowBareTimestamp, value);

    partial void OnDanmakuJumpMinDeltaSecondsChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuJumpMinDeltaSeconds, Math.Clamp(double.IsNaN(value) ? 3d : value, 1d, 300d));

    partial void OnDanmakuJumpPromptDurationSecondsChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuJumpPromptDurationSeconds, Math.Clamp(double.IsNaN(value) ? 12d : value, 3d, 30d));

    partial void OnBlockLowLevelUsersChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.BlockLowLevelUsers, value);
        SettingsToolkit.WriteLocalSetting(SettingNames.LiveDanmakuLevelFilter, value);
        LiveDanmakuLevelFilter = value;
    }

    partial void OnStepBackwardSecondChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.StepBackwardSecond, value);

    partial void OnStepForwardSecondChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.StepForwardSecond, value);

    partial void OnMaxCacheSizeChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.MaxCacheSize, value);

    partial void OnMaxCacheSecondsChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.MaxCacheSeconds, value);

    partial void OnMpvBuiltInProfileChanged(MpvBuiltInProfile value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.MpvBuiltInProfile, value);

    partial void OnHrSeekChanged(HrSeekType value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.HrSeek, value);

    partial void OnUseIntegrationWhenSinglePlayWindowChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.UseIntegrationWhenSinglePlayWindow, value);

    partial void OnPreferAudioChannelLayoutChanged(AudioChannelLayoutType value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.PreferAudioChannelLayout, value);

    partial void OnDefaultPlayerDisplayModeChanged(PlayerDisplayMode value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DefaultPlayerDisplayMode, value);

    partial void OnPreferCodecChanged(PreferCodecType value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.PreferCodec, value);

    partial void OnPreferDecodeChanged(PreferDecodeType value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.PreferDecode, value);
        CheckMpvConfigVisible();
    }

    partial void OnGlobalPlayerSpeedChanged(bool value)
    {
        if (!value)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.PlayerSpeed, 1.0d);
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.IsPlayerSpeedShare, value);
    }

    partial void OnIsAutoPlayNextRecommendVideoChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AutoPlayNextRecommendVideo, value);

    partial void OnPreferQualityChanged(PreferQualityType value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.PreferQuality, value);

    partial void OnHideWhenCloseWindowChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.HideWhenCloseWindow, value);

    partial void OnIsLiveStartNotificationEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.IsLiveStartNotificationEnabled, value);

    partial void OnIsReplyNotificationEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.IsReplyNotificationEnabled, value);

    partial void OnIsSeasonUpdateNotificationEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.IsSeasonUpdateNotificationEnabled, value);

    partial void OnBottomProgressVisibleChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.IsBottomProgressBarVisible, value);

    partial void OnNoP2PChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.PlayWithoutP2P, value);

    partial void OnRememberPlaybackEnhancementsChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.RememberPlaybackEnhancements, value);
        if (!value)
        {
            // 关闭记忆时立刻清掉已保存的增强设置，避免下次启动又恢复.
            SettingsToolkit.WriteLocalSetting(SettingNames.Anime4KMode, Anime4KMode.None);
            SettingsToolkit.WriteLocalSetting(SettingNames.ArtCNNMode, ArtCNNMode.None);
            SettingsToolkit.WriteLocalSetting(SettingNames.Nnedi3Mode, Nnedi3Mode.None);
            SettingsToolkit.WriteLocalSetting(SettingNames.RavuMode, RavuMode.None);
            SettingsToolkit.WriteLocalSetting(SettingNames.NvidiaVsrScale, VsrScale.None);
        }
    }

    partial void OnPreferWebEngineChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.PlayerEngine, value ? PlayerEngineType.Web : PlayerEngineType.Mpv);

    partial void OnAutoFallbackToWebChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.PlayerAutoFallback, value);

    partial void OnProxyEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.ProxyEnabled, value);

    partial void OnProxyServerChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.ProxyServer, value);

    partial void OnProxyServerHkChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.ProxyServerHk, value);

    partial void OnProxyServerTwChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.ProxyServerTw, value);

    partial void OnProxyServerCnChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.ProxyServerCn, value);

    partial void OnPrefetchProxyEnabledChanged(bool value)
    {
        // 只写设置：正在播放的那一路继续用已登记的代理地址，
        // 切换在下次取播放地址时生效（中途停代理会让当前播放直接断流）.
        SettingsToolkit.WriteLocalSetting(SettingNames.PrefetchProxyEnabled, value);
        Serilog.Log.Information("媒体字节范围代理开关：{Value}", value);
    }

    partial void OnPrefetchEnabledChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.PrefetchEnabled, value);
        Serilog.Log.Information("主动预取开关：{Value}", value);
        RefreshPrefetchStatus();
    }

    partial void OnPrefetchSecondsIndexChanged(int value)
    {
        PrefetchSeconds = value switch { 1 => 10, 2 => 30, _ => 5 };
        SettingsToolkit.WriteLocalSetting(SettingNames.PrefetchSeconds, PrefetchSeconds);
        Serilog.Log.Information("预取目标秒数：{Seconds}s", PrefetchSeconds);
    }

    partial void OnPrefetchMaxConcurrentChanged(int value)
    {
        var clamped = Math.Clamp(value, 1, 8);
        SettingsToolkit.WriteLocalSetting(SettingNames.PrefetchMaxConcurrent, clamped);
    }

    partial void OnPrefetchBudgetMiBChanged(int value)
    {
        var clamped = Math.Clamp(value, 32, 4096);
        SettingsToolkit.WriteLocalSetting(SettingNames.PrefetchBudgetMiB, clamped);
    }

    partial void OnPrefetchRetentionSecondsChanged(int value)
    {
        var clamped = Math.Clamp(value, 5, 600);
        SettingsToolkit.WriteLocalSetting(SettingNames.PrefetchRetentionSeconds, clamped);
    }

    partial void OnPrefetchOnMeteredNetworkChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.PrefetchOnMeteredNetwork, value);

    partial void OnPrefetchWhenQualityUnlockedChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.PrefetchWhenQualityUnlocked, value);

    partial void OnPrefetchPauseDuringPlaybackChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.PrefetchPauseDuringPlayback, value);

    /// <summary>
    /// 刷新预取统计摘要（诊断用；按一次读一次，不轮询）.
    /// </summary>
    [RelayCommand]
    private void RefreshPrefetchStatus()
    {
        try
        {
            PrefetchStatusText = this.Get<Services.Media.MediaPrefetchScheduler>().GetStatusText();
        }
        catch (Exception ex)
        {
            PrefetchStatusText = "读取预取统计失败：" + ex.Message;
        }
    }

    partial void OnPlaybackAudioPreferenceChanged(int value)
    {
        if (value == AudioTrackSelection.Normalize(value))
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.PlaybackAudioPreference, value);
        }
    }

    private bool _syncingCdn;

    // 初始化和刷新候选列表只投影已保存的选择，不能触发用户操作的回写路径。
    private void LoadCdnSettings()
    {
        _syncingCdn = true;
        try
        {
            ReplaceCdnEnabled = CdnAccelerator.IsEnabled;
            CdnReplaceMode = CdnAccelerator.Mode;
            CdnReplaceModeIndex = (int)CdnReplaceMode;
            CdnServer = CdnAccelerator.ManualHost;
            CdnFilterPort = SettingsToolkit.ReadLocalSetting(SettingNames.CdnFilterPort, true);
            CdnRewriteAkamai = SettingsToolkit.ReadLocalSetting(SettingNames.CdnRewriteAkamai, false);
            CdnStallSwitch = CdnAccelerator.StallRecovery;
            CdnPoolStatusText = CdnPoolService.StatusText;
            RebuildCdnServerList();
        }
        finally
        {
            _syncingCdn = false;
        }
    }

    partial void OnReplaceCdnEnabledChanged(bool value)
    {
        if (!_syncingCdn)
        {
            CdnAccelerator.SetEnabled(value);
            CdnReplaceModeIndex = (int)CdnAccelerator.Mode;
        }
    }

    partial void OnCdnReplaceModeChanged(CdnReplaceMode value)
    {
        if (!_syncingCdn)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.CdnReplaceMode, value);
            CdnAccelerator.RaiseHostChanged();
        }
    }

    partial void OnCdnFilterPortChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.CdnFilterPort, value);

    partial void OnCdnRewriteAkamaiChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.CdnRewriteAkamai, value);

    partial void OnCdnStallSwitchChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.CdnStallSwitch, value);

    partial void OnSponsorManualModeChanged(bool value)
    => SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockManualMode, value);

    partial void OnSponsorMinDurationChanged(double value)
    => SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockMinDuration, value);

    partial void OnSponsorIncludeSelfPromoChanged(bool value)
    => SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockIncludeSelfPromo, value);

    partial void OnSponsorIncludeIntroChanged(bool value)
    => SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockIncludeIntro, value);

    partial void OnSponsorIncludeOutroChanged(bool value)
    => SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockIncludeOutro, value);

    partial void OnAdCloudEnabledChanged(bool value)
    => SettingsToolkit.WriteLocalSetting(SettingNames.AdCloudEnabled, value);

    partial void OnAdCloudUrlChanged(string value)
    => SettingsToolkit.WriteLocalSetting(SettingNames.AdCloudUrl, value);

    partial void OnAiInterestEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiInterestEnabled, value);

    partial void OnAiInterestMaxLengthChanged(int value)
    {
        var limit = Math.Clamp(value, 20, 200);
        if (limit != value)
        {
            AiInterestMaxLength = limit;
            return;
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.AiInterestMaxLength, limit);
    }

    partial void OnAiAdEnabledChanged(bool value)
    => SettingsToolkit.WriteLocalSetting(SettingNames.AiAdEnabled, value);

    partial void OnAiAdEndpointChanged(string value)
    {
        if (AiAutoSave)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.AiAdEndpoint, value);
        }
    }

    partial void OnAiAdKeyChanged(string value)
    {
        if (AiAutoSave)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.AiAdKey, value);
        }
    }

    partial void OnAiAdModelChanged(string value)
    {
        if (AiAutoSave)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.AiAdModel, value);
        }
    }

    partial void OnAiAdPromptChanged(string value)
    {
        if (AiAutoSave)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.AiAdPrompt, value);
        }
    }

    partial void OnAudioAdEnabledChanged(bool value)
    => SettingsToolkit.WriteLocalSetting(SettingNames.AudioAdEnabled, value);

    partial void OnDashScopeKeyChanged(string value)
    {
        if (AiAutoSave)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.DashScopeKey, value);
        }
    }

    partial void OnDashScopeModelChanged(string value)
    {
        if (AiAutoSave)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.DashScopeModel, value);
        }
    }

    [RelayCommand]
    private void ResetAiAdPrompt()
    {
        AiAdPrompt = AiAdAnalyzer.DefaultPrompt;
        AdSkipStatusText = "已恢复默认提示词";
    }

    partial void OnCdnReplaceModeIndexChanged(int value)
    {
        if (value < 0 || value > 3)
        {
            return;
        }

        CdnReplaceMode = (CdnReplaceMode)value;
    }

    partial void OnCdnServerIndexChanged(int value)
    {
        if (CdnServerCollection is null || value < 0 || value >= CdnServerCollection.Count)
        {
            return;
        }

        if (_syncingCdn)
        {
            return;
        }

        if (value > 0)
        {
            CdnServer = CdnServerCollection[value];
            SettingsToolkit.WriteLocalSetting(SettingNames.PlayerCdnServer, CdnServer);
        }

        // 唯一的入口是下拉框。保留上次手选的域名，切回自动时只更新模式。
        SettingsToolkit.WriteLocalSetting(SettingNames.CdnAutoSelect, value == 0);
        CdnAccelerator.RaiseHostChanged();
    }

    [RelayCommand]
    private async Task TestCdnLatencyAsync()
    {
        if (_cdnLatencyTestRunning)
        {
            return;
        }

        _cdnLatencyTestRunning = true;
        CdnLatencyText = "测试中…";
        CdnLatencyItems.Clear();
        try
        {
            // 内置节点始终可用。测试范围和下拉框一致，包含以前保存的手动节点。
            var tasks = CdnServerCollection.Skip(1).ToArray()
                .Select(async host =>
                {
                    var ms = await CdnAccelerator.ProbeTcpLatencyAsync(host);
                    return (host, ms);
                })
                .ToList();

            var results = await Task.WhenAll(tasks);
            foreach (var item in results
                .OrderBy(p => p.ms < 0 ? int.MaxValue : p.ms)
                .Select(p => new Items.CdnLatencyItem(p.host, p.ms)))
            {
                CdnLatencyItems.Add(item);
            }

            var ordered = results.Where(p => p.ms >= 0).OrderBy(p => p.ms).ToList();
            var best = ordered.FirstOrDefault();
            SettingsToolkit.WriteLocalSetting(SettingNames.CdnRankingCache, string.Join(",", ordered.Take(8).Select(p => p.host)));
            CdnLatencyText = best.host is null
                ? $"测试完成，{results.Length} 个节点全部不可用"
                : $"最快 {best.host}（TCP {best.ms} ms），可用 {ordered.Count}/{results.Length}";
            Services.CdnStatusBus.Report(best.host is null
                ? "CDN 延迟测试：全部节点不可用"
                : $"CDN 延迟测试完成，最快 {best.host}（{best.ms}ms）");
            await ShowLatencyDialogAsync("CDN 节点延迟", CdnLatencyText, CdnLatencyItems.ToList());
        }
        catch (Exception ex)
        {
            CdnLatencyText = $"测试失败：{ex.Message}";
            Services.CdnStatusBus.Report(CdnLatencyText);
            this.Get<ILogger<SettingsPageViewModel>>().LogWarning(ex, "CDN 延迟测试失败");
            await ShowLatencyDialogAsync("CDN 节点延迟", CdnLatencyText, Array.Empty<Items.CdnLatencyItem>());
        }
        finally
        {
            _cdnLatencyTestRunning = false;
        }
    }

    // 设置可能在独立窗口或 Reactor 宿主里，不能把测速结果弹到最后激活的播放器上。
    internal WeakReference<SettingsPage>? SettingsHost { get; set; }

    private async Task ShowLatencyDialogAsync(string title, string summary, IReadOnlyList<Items.CdnLatencyItem> items)
    {
        if (_cdnLatencyDialogOpen)
        {
            return;
        }

        if (SettingsHost is null || !SettingsHost.TryGetTarget(out var page)
            || !page.IsLoaded || page.XamlRoot is not { } root)
        {
            // 用户已离开设置页时只更新摘要，避免挡住其它页面。
            return;
        }

        _cdnLatencyDialogOpen = true;
        try
        {
            var panel = new StackPanel { Spacing = 10, Width = 440 };
            panel.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap });
            if (items.Count > 0)
            {
                var list = new StackPanel { Spacing = 6 };
                foreach (var item in items)
                {
                    var row = new Grid { ColumnSpacing = 12 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
                    var host = new TextBlock
                    {
                        Text = item.Host,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var delay = new TextBlock
                    {
                        Text = item.DelayText,
                        Foreground = item.DelayBrush,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Grid.SetColumn(host, 0);
                    Grid.SetColumn(delay, 1);
                    row.Children.Add(host);
                    row.Children.Add(delay);
                    list.Children.Add(row);
                }

                panel.Children.Add(new ScrollViewer
                {
                    Content = list,
                    MaxHeight = 360,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                });
            }

            var dialog = new ContentDialog
            {
                Title = title,
                Content = panel,
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = root,
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            this.Get<ILogger<SettingsPageViewModel>>().LogWarning(ex, "显示节点延迟测试结果对话框失败（{Title}）", title);
        }
        finally
        {
            _cdnLatencyDialogOpen = false;
        }
    }

    partial void OnDefaultDownloadPathChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DownloadFolder, value);

    partial void OnDownloadWithDanmakuChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DownloadWithDanmaku, value);

    partial void OnOpenFolderAfterDownloadChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.OpenFolderAfterDownload, value);

    partial void OnUseExternalBBDownChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.UseExternalBBDown, value);

    partial void OnOnlyCopyCommandWhenDownloadChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.OnlyCopyCommandWhenDownload, value);

    partial void OnWithoutCredentialWhenGenDownloadCommandChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.WithoutCredentialWhenGenDownloadCommand, value);

    partial void OnFilterAISubtitleChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.FilterAISubtitle, value);

    partial void OnEndWithPlaylistChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.EndWithPlaylist, value);

    partial void OnPlayNextWithoutTipChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.PlayNextWithoutTip, value);

    partial void OnIsSponsorBlockEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.EnableSponsorBlock, value);

    partial void OnIsAcrylicBackdropEnabledChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.EnableAcrylicBackdrop, value);
        this.Get<AppViewModel>().ApplyBackdrop(value);
    }


    partial void OnMomentVideoLayoutPresetChanged(int value)
    {
        var safeValue = Math.Clamp(value, 0, 4);
        SettingsToolkit.WriteLocalSetting(SettingNames.MomentVideoLayoutPreset, safeValue);
        App.ApplyMomentVideoLayoutPreset(safeValue);
    }

    partial void OnMomentVideoOpenedMarkStyleChanged(MomentVideoOpenedMarkStyle value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.MomentVideoOpenedMarkStyle, value);
        this.Get<MomentPageViewModel>().SetVideoOpenedMarkStyle(value);
        this.Get<PopularPageViewModel>().SetVideoOpenedMarkStyle(value);
    }

    partial void OnMomentDetailAutoLoopChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.MomentDetailAutoLoop, value);

    partial void OnMTCBehaviorChanged(MTCBehavior value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.MTCBehavior, value);

    partial void OnIsAIStreamingResponseChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.IsAIStreamingResponse, value);

    partial void OnShowSearchRecommendChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.ShowSearchRecommend, value);

    partial void OnRestoreInvalidFavoriteVideosChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.RestoreInvalidFavoriteVideos, value);
        if (!value && _isInitialized)
        {
            this.Get<IInvalidFavoriteRestoreService>().ClearCache();
            _ = LoadCacheSizeAsync();
        }
    }

    partial void OnIsPopularNavVisibleChanged(bool value)
        => WriteNavVisibleSetting(typeof(PopularPage), value);

    partial void OnIsMomentNavVisibleChanged(bool value)
        => WriteNavVisibleSetting(typeof(MomentPage), value);

    partial void OnIsVideoNavVisibleChanged(bool value)
        => WriteNavVisibleSetting(typeof(VideoPartitionPage), value);

    partial void OnIsLiveNavVisibleChanged(bool value)
        => WriteNavVisibleSetting(typeof(LivePartitionPage), value);

    partial void OnIsSearchHomeNavVisibleChanged(bool value)
        => WriteNavVisibleSetting(typeof(SearchHomePage), value);

    partial void OnIsAnimeNavVisibleChanged(bool value)
        => WriteNavVisibleSetting(typeof(AnimePage), value);

    partial void OnIsCinemaNavVisibleChanged(bool value)
        => WriteNavVisibleSetting(typeof(CinemaPage), value);

    partial void OnIsArticleNavVisibleChanged(bool value)
        => WriteNavVisibleSetting(typeof(ArticlePartitionPage), value);

    partial void OnScreenshotActionChanged(ScreenshotAction value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.ScreenshotAction, value);

    partial void OnScreenshotFolderPathChanged(string? value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.CustomScreenshotFolderPath, value ?? string.Empty);

    partial void OnMaxVolumeChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.MaxVolume, value);

    partial void OnAudioExclusiveEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AudioExclusiveEnabled, value);

    partial void OnAudioPassthroughFormatsChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AudioPassthroughFormats, value ?? string.Empty);

    partial void OnNvidiaRtxHdrEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.NvidiaRtxHdrEnabled, value);

    partial void OnMaxBackCacheSizeChanged(double value)
    {
        if (double.IsNaN(value))
        {
            return;
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.MaxBackCacheSize, value);
    }

    partial void OnCacheOnDiskChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.CacheOnDisk, value);

    partial void OnCacheAutoModeChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.CacheAutoMode, value);

    partial void OnCacheSecsLimitChanged(double value)
    {
        if (double.IsNaN(value))
        {
            return;
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.CacheSecsLimit, value);
    }

    partial void OnDemuxerDonateBufferChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DemuxerDonateBuffer, value);

    partial void OnDemuxerSeekableCacheChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DemuxerSeekableCache, value);

    partial void OnScrollAccelerateChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.ScrollAccelerate, value);
        // 通知 Visor 更新滚动加速设置
        _ = this.Get<AppViewModel>().UpdateVisorScrollAccelerateAsync(value);
    }

    partial void OnTempPlaybackRateChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.TempPlaybackRate, value);

    partial void OnD3D11AdapterNameChanged(string value)
    {
        // 初始化阶段会把读出来的值再赋一次：这时候写回等于把「还没校验的名字」固化进设置.
        if (!_isInitialized)
        {
            return;
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.D3D11AdapterName, string.IsNullOrWhiteSpace(value) ? "Auto" : value.Trim());
    }

    partial void OnVulkanDeviceNameChanged(string value)
    {
        if (!_isInitialized)
        {
            return;
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.VulkanDeviceName, string.IsNullOrWhiteSpace(value) ? "Auto" : value.Trim());
    }

    partial void OnQualityUnlockEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockEnabled, value);

    partial void OnUnlockQualityPreferenceChanged(UnlockQualityPreference value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.UnlockQualityPreference, value);

        // 老的布尔开关保留一份镜像，避免回退到旧版时行为突变.
        SettingsToolkit.WriteLocalSetting(
            SettingNames.QualityUnlockAutoMax,
            value == UnlockQualityPreference.AutoHighest);
    }

    partial void OnQualityUnlockServerChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockServer, value ?? string.Empty);

    partial void OnQualityUnlockHomePageChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockHomePage, value ?? string.Empty);

    partial void OnQualityUnlockShareToBackupChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockShareToBackup, value);

    partial void OnQualityUnlockAllowBackupSourceChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockAllowBackupSource, value);

    /// <summary>
    /// 设置页切换 bilihelper 备用源：开启前要求确认已加入 Telegram 群并绑定 B 站 UID.
    /// </summary>
    public void SetQualityUnlockAllowBackupSource(bool enable)
    {
        if (!enable)
        {
            QualityUnlockAllowBackupSource = false;
            return;
        }

        _ = ConfirmEnableQualityUnlockBackupAsync();
    }

    private async Task ConfirmEnableQualityUnlockBackupAsync()
    {
        try
        {
            var xamlRoot = ResolveXamlRoot();
            if (xamlRoot is null)
            {
                // 取不到窗口根时仍不允许静默开启，避免用户在未确认群绑定前就把个人数据送给备用源.
                OnPropertyChanged(nameof(QualityUnlockAllowBackupSource));
                return;
            }

            var dialog = new ContentDialog
            {
                Title = "启用 bilihelper 备用源",
                Content = "请先加入 Telegram 群组 https://t.me/alirdev，按群内机器人提示私聊完成 B 站 UID 绑定，然后再开启备用源。\n\n未绑定 UID 时请求可能失败；开启后仅在 MXD 拿不到可用地址时才会请求 bilihelper.cv。",
                PrimaryButtonText = "我已绑定，启用",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = xamlRoot,
            };
            var confirmed = await dialog.ShowAsync() == ContentDialogResult.Primary;
            QualityUnlockAllowBackupSource = confirmed;
            if (!confirmed)
            {
                OnPropertyChanged(nameof(QualityUnlockAllowBackupSource));
            }
        }
        catch (Exception ex)
        {
            this.Get<ILogger<SettingsPageViewModel>>().LogError(ex, "确认启用 bilihelper 备用源失败");
            QualityUnlockAllowBackupSource = false;
            OnPropertyChanged(nameof(QualityUnlockAllowBackupSource));
        }
    }

    [RelayCommand]
    private async Task SyncQualityUnlockAsync()
    {
        QualityUnlockStatusText = "正在同步…";
        var result = await Services.QualityUnlockService.SyncAsync(this.Get<ILogger<SettingsPageViewModel>>());
        if (result.Success)
        {
            QualityUnlockServer = result.Server!;
            if (!string.IsNullOrEmpty(result.HomePage))
            {
                QualityUnlockHomePage = result.HomePage!;
            }

            QualityUnlockStatusText = $"已同步：{result.Server}（{Services.QualityUnlockService.LastSync:MM-dd HH:mm}）";
        }
        else
        {
            QualityUnlockStatusText = $"同步失败，继续使用当前服务器（{Services.QualityUnlockService.LastSync:MM-dd HH:mm} 尝试过）";
        }
    }

    [RelayCommand]
    private async Task RefreshQualityUnlockQuotaAsync()
        => await Services.QualityUnlockService.RefreshQuotaAsync(this.Get<ILogger<SettingsPageViewModel>>());

    [RelayCommand]
    private async Task ShowQualityUnlockHistoryAsync()
    {
        var xamlRoot = ResolveXamlRoot();
        if (xamlRoot is null)
        {
            return;
        }

        var dialog = Controls.Dialogs.AiBlockedItemsDialogFactory.CreateQualityUnlockHistory(xamlRoot);
        await dialog.ShowAsync();
        QualityUnlockHistorySummaryText = $"已记录 {Services.QualityUnlockHistoryService.Count} 条画质解锁历史（含成功与失败原因）";
    }

    [RelayCommand]
    private async Task ExportQualityUnlockLogsAsync()
    {
        var path = await Services.QualityUnlockHistoryService.ExportReportAsync();
        if (!string.IsNullOrEmpty(path))
        {
            this.Get<AppViewModel>().ShowTipCommand.Execute(($"已导出画质解锁日志：{Path.GetFileName(path)}", InfoType.Success));
        }
        else
        {
            this.Get<AppViewModel>().ShowTipCommand.Execute(("导出画质解锁日志失败", InfoType.Error));
        }
    }

    /// <summary>
    /// 取弹框用的 XamlRoot：主窗口拿不到就退回转发框记下的根.
    /// </summary>
    private Microsoft.UI.Xaml.XamlRoot? ResolveXamlRoot()
    {
        try
        {
            var root = this.Get<IXamlRootProvider>().XamlRoot;
            if (root is not null)
            {
                return root;
            }
        }
        catch (Exception ex)
        {
            this.Get<ILogger<SettingsPageViewModel>>().LogDebug(ex, "取 XamlRoot 失败，改用转发框记下的根");
        }

        return Controls.Dialogs.ForwardDialog.CurrentRoot;
    }

    [RelayCommand]
    private async Task RefreshCdnPoolAsync()
    {
        CdnPoolStatusText = "正在刷新节点池…";
        var logger = this.Get<ILogger<SettingsPageViewModel>>();
        var result = await CdnPoolService.SyncAsync(logger);
        CdnPoolStatusText = result.Success
            ? $"{result.Count} 个节点（{result.Source}）· 上次同步 {CdnPoolService.LastSync:MM-dd HH:mm}"
            : $"{CdnPoolService.StatusText}（刷新失败）";
        Services.CdnStatusBus.Report(result.Success
            ? $"CDN 节点池已刷新：{result.Count} 个（{result.Source}）"
            : "CDN 节点池刷新失败，继续用旧列表");
        RebuildCdnServerList();
    }
    partial void OnAiAutoSaveChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.AiAutoSave, value);

    private void SetAiStatus(string text, bool isError = false, string? logDetail = null)
    {
        if (isError)
        {
            var detail = string.IsNullOrWhiteSpace(logDetail) ? text : logDetail;
            this.Get<ILogger<SettingsPageViewModel>>().LogWarning("空降助手 AI 状态：{Detail}", detail);
            text = $"{text}\n[日志 {DateTime.Now:HH:mm:ss}] {detail}";
        }

        AiTestStatusText = text;
        AdSkipStatusText = text;
    }

    [RelayCommand]
    private async Task SaveAiSettingsAsync()
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.AiAdEndpoint, AiAdEndpoint ?? string.Empty);
        SettingsToolkit.WriteLocalSetting(SettingNames.AiAdKey, AiAdKey ?? string.Empty);
        SettingsToolkit.WriteLocalSetting(SettingNames.AiAdModel, AiAdModel ?? string.Empty);
        SettingsToolkit.WriteLocalSetting(SettingNames.AiAdPrompt, AiAdPrompt ?? string.Empty);
        SettingsToolkit.WriteLocalSetting(SettingNames.DashScopeKey, DashScopeKey ?? string.Empty);
        SettingsToolkit.WriteLocalSetting(SettingNames.DashScopeModel, DashScopeModel ?? string.Empty);
        var savedText = $"已保存（{DateTime.Now:HH:mm:ss}）";

        // 音频分析用的是另一套配置（阿里云 Key + 转写模型），漏填要到播放时才暴露，
        // 所以保存时顺手核一遍.
        var (ok, message) = await AiEndpointTester.TestAudioAnalysisAsync(DashScopeKey, DashScopeModel);
        savedText += ok
            ? $" · 音频分析可用：{message}"
            : $" · 音频分析不可用：{message}";
        SetAiStatus(savedText, !ok, ok ? null : $"音频分析测试失败：{message}");
        _ = Services.AiBalanceService.RefreshAsync();
    }

    [RelayCommand]
    private async Task TestAudioAnalysisAsync()
    {
        SetAiStatus("正在测试音频分析…");
        var (ok, message) = await AiEndpointTester.TestAudioAnalysisAsync(DashScopeKey, DashScopeModel);
        SetAiStatus(
            (ok ? "音频分析可用：" : "音频分析有问题：") + message,
            !ok,
            ok ? null : $"音频分析测试失败：{message}");
    }

    [RelayCommand]
    private async Task TestAiApiAsync()
    {
        SetAiStatus("正在测试接口…");
        var (ok, message) = await AiEndpointTester.TestApiAsync(AiAdEndpoint, AiAdKey);
        SetAiStatus(
            (ok ? "接口正常：" : "接口有问题：") + message,
            !ok,
            ok ? null : $"AI 接口测试失败：{message}");
    }

    [RelayCommand]
    private async Task TestAiModelAsync()
    {
        SetAiStatus("正在测试模型…");
        var (ok, message) = await AiEndpointTester.TestModelAsync(AiAdEndpoint, AiAdKey, AiAdModel);
        SetAiStatus(
            (ok ? "模型正常：" : "模型有问题：") + message,
            !ok,
            ok ? null : $"AI 模型测试失败：{message}");
    }

    [RelayCommand]
    private async Task DetectAiModelsAsync()
    {
        AiModelDetectStatusText = "正在查询可用模型…";
        var (ok, message, models) = await AiEndpointTester.FetchModelsAsync(AiAdEndpoint, AiAdKey);
        AiModelOptions.Clear();
        AiModelPickedIndex = -1;
        if (!ok)
        {
            AiModelDetectStatusText = message;
            SetAiStatus($"获取模型失败：{message}", true, $"获取可用模型失败：{message}");
            return;
        }

        foreach (var model in models)
        {
            AiModelOptions.Add(model);
        }

        AiModelDetectStatusText = models.Count > 0
            ? $"{message}，在下面挑一个，或继续手填"
            : message;
        if (models.Count > 0)
        {
            SetAiStatus($"获取模型：{message}");
        }
        else
        {
            SetAiStatus($"获取模型：{message}", true, $"获取可用模型返回空列表：{message}");
        }

        // 已经填着的模型如果就在列表里，顺手选中，免得用户以为没查出来.
        if (models.Count > 0 && !string.IsNullOrWhiteSpace(AiAdModel))
        {
            var matched = models.FirstOrDefault(p => string.Equals(p, AiAdModel.Trim(), StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                AiModelPicked = matched;
                AiModelPickedIndex = AiModelOptions.IndexOf(matched);
            }
        }
    }

    partial void OnAiModelPickedChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            AiAdModel = value;
        }
    }

    partial void OnAiModelPickedIndexChanged(int value)
    {
        if (value >= 0 && value < AiModelOptions.Count)
        {
            AiModelPicked = AiModelOptions[value];
        }
    }
    /// <summary>
    /// 按当前节点池重建可选的 CDN 服务器列表.
    /// 第一项是「自动优选」，其余来自内置节点 + 抓到的节点池.
    /// </summary>
    public void RebuildCdnServerList()
    {
        var syncing = _syncingCdn;
        _syncingCdn = true;
        try
        {
            CdnServerCollection.Clear();
            CdnServerCollection.Add(AutoCdnServerOption);
            foreach (var host in CdnPoolService.GetCandidates(60).Append(CdnServer).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                CdnServerCollection.Add(host);
            }

            CdnServerIndex = CdnAccelerator.AutoSelect ? 0 : CdnServerCollection.IndexOf(CdnServer);
            OnPropertyChanged(nameof(CdnServerCollection));
        }
        finally
        {
            _syncingCdn = syncing;
        }
    }

    private static int ReadIntSettingSafely(SettingNames key, int defaultValue)
    {
        try
        {
            return SettingsToolkit.ReadLocalSetting(key, defaultValue);
        }
        catch (InvalidCastException)
        {
            // 兼容旧版本把整数设置写成字符串的情况（例如 "720"），读出后回写为 int 避免下次再抛.
            var raw = SettingsToolkit.ReadLocalSetting(key, string.Empty);
            var parsed = int.TryParse(raw, out var value) ? value : defaultValue;
            SettingsToolkit.WriteLocalSetting(key, parsed);
            return parsed;
        }
    }

    private static T ReadEnumSettingSafely<T>(SettingNames key, T defaultValue)
        where T : struct, Enum
    {
        try
        {
            var raw = SettingsToolkit.ReadLocalSetting(key, string.Empty);
            if (!string.IsNullOrEmpty(raw) && Enum.TryParse<T>(raw, true, out var parsed))
            {
                return parsed;
            }
        }
        catch (InvalidCastException)
        {
            try
            {
                var value = SettingsToolkit.ReadLocalSetting(key, defaultValue);
                SettingsToolkit.WriteLocalSetting(key, value.ToString());
                return value;
            }
            catch
            {
            }
        }

        return defaultValue;
    }

    private void LoadFrameInterpolationSettings()
    {
        FrameInterpolationMode = ReadEnumSettingSafely(SettingNames.FrameInterpolation, FrameInterpolationMode.Off);
        var savedFactor = ReadEnumSettingSafely(SettingNames.FrameInterpolationFactor, FrameInterpolationFactor.X2);
        FrameInterpolationFactor = savedFactor == FrameInterpolationFactor.X1_5 ? FrameInterpolationFactor.X2 : savedFactor;
        FrameInterpolationModel = ReadEnumSettingSafely(SettingNames.FrameInterpolationModel, FrameInterpolationModel.LiteFp16);
        FrameInterpolationPreScale = ReadIntSettingSafely(SettingNames.FrameInterpolationPreScale, 0);
        FrameInterpolationGpu = ReadIntSettingSafely(SettingNames.FrameInterpolationGpu, 0);
        FrameInterpolationOnnxModel = SettingsToolkit.ReadLocalSetting(SettingNames.FrameInterpolationOnnxModel, string.Empty);

        FrameInterpolationGpuOptions.Clear();
        var adapters = Services.GpuMonitor.Adapters;
        if (adapters.Count > 0)
        {
            for (var i = 0; i < adapters.Count; i++)
            {
                FrameInterpolationGpuOptions.Add($"GPU {i}: {adapters[i].Name}");
            }
        }
        else
        {
            FrameInterpolationGpuOptions.Add("GPU 0（默认）");
        }
    }

    partial void OnFrameInterpolationModeChanged(FrameInterpolationMode value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.FrameInterpolation, value.ToString());

    partial void OnFrameInterpolationFactorChanged(FrameInterpolationFactor value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.FrameInterpolationFactor, value.ToString());

    partial void OnFrameInterpolationModelChanged(FrameInterpolationModel value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.FrameInterpolationModel, value.ToString());
        // 与播放器右键菜单保持一致：显式选择内置模型时清空自定义 ONNX 路径，避免旧路径覆盖设置.
        SettingsToolkit.WriteLocalSetting(SettingNames.FrameInterpolationOnnxModel, string.Empty);
        FrameInterpolationOnnxModel = string.Empty;
    }

    partial void OnFrameInterpolationPreScaleChanged(int value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.FrameInterpolationPreScale, value.ToString());

    partial void OnFrameInterpolationGpuChanged(int value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.FrameInterpolationGpu, Math.Max(0, value).ToString());

    partial void OnFrameInterpolationOnnxModelChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.FrameInterpolationOnnxModel, value ?? string.Empty);

    private void LoadDanmakuAndSubtitleSettings()
    {
        IsDanmakuEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.IsShowDanmaku, true);
        DanmakuOpacity = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuOpacity, 0.8d);
        DanmakuFontSize = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuFontSize, 1.2d);
        DanmakuSpeed = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuSpeed, 1.2d);
        DanmakuArea = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuArea, 1.0d);
        DanmakuOutlineSize = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuOutlineSize, 1.0d);
        IsRollingDanmakuEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.IsRollingDanmakuEnabled, true);
        IsTopDanmakuEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.IsTopDanmakuEnabled, true);
        IsBottomDanmakuEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.IsBottomDanmakuEnabled, true);
        DanmakuTopToBottom = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuTopToBottom, true);
        DanmakuTopToRolling = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuTopToRolling, true);
        DanmakuMergeSimilar = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuMergeSimilar, false);
        DanmakuSimilarThreshold = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuSimilarThreshold, 0.85d);
        DanmakuMergeBadge = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuMergeBadge, true);
        DanmakuSimilarSameType = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuSimilarSameType, true);
        DanmakuMaxVisibleDensity = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuMaxVisibleDensity, 0d);
        LiveDanmakuLevelFilter = SettingsToolkit.ReadLocalSetting(SettingNames.LiveDanmakuLevelFilter, false);
        LiveDanmakuMedalFilter = SettingsToolkit.ReadLocalSetting(SettingNames.LiveDanmakuMedalFilter, false);
        DanmakuAccountFilterEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuAccountFilterEnabled, true);
        DanmakuSmartMaskEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuSmartMaskEnabled, true);
        DanmakuAccountFilterStatusText = Services.Danmaku.DanmakuAccountFilterService.GetStatusSummary();
        RefreshDanmakuFilterRuleItems();
        DanmakuFontFamily = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuFontFamily, Services.UiFontService.LatinFamily);
        DanmakuVariationWeight = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuVariationWeight, 0d);
        DanmakuVariationWidth = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuVariationWidth, 0d);
        DanmakuStaticWeight = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuStaticWeight, 0);
        SyncDanmakuFontSelection();
        IsSubtitleEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.IsSubtitleEnabled, true);
        SubtitleFontSize = SettingsToolkit.ReadLocalSetting(SettingNames.SubtitleFontSize, 24d);
        SubtitleFontFamily = SettingsToolkit.ReadLocalSetting(SettingNames.SubtitleFontFamily, string.Empty);
        SyncSubtitleFontSelection();
    }

    [RelayCommand]
    private async Task SyncAccountDanmakuFiltersAsync()
    {
        try
        {
            DanmakuAccountFilterStatusText = "正在从账号同步弹幕屏蔽规则…";
            var cookie = this.Get<Richasy.BiliKernel.Bili.Authorization.IBiliCookiesResolver>()?.GetCookieString();
            var (ok, _, _, _, message) = await Services.Danmaku.DanmakuAccountFilterService.SyncAsync(cookie);
            DanmakuAccountFilterStatusText = message;
            RefreshDanmakuFilterRuleItems();
            this.Get<AppViewModel>().ShowTipCommand.Execute((ok ? "已同步账号弹幕屏蔽规则" : message, ok ? InfoType.Success : InfoType.Warning));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "同步账号弹幕屏蔽规则异常");
            DanmakuAccountFilterStatusText = $"同步失败：{ex.Message}";
            this.Get<AppViewModel>().ShowTipCommand.Execute((DanmakuAccountFilterStatusText, InfoType.Error));
        }
    }

    [RelayCommand]
    private void ClearAccountDanmakuFilters()
    {
        Services.Danmaku.DanmakuAccountFilterService.ClearLocalRules();
        DanmakuAccountFilterStatusText = Services.Danmaku.DanmakuAccountFilterService.GetStatusSummary();
        RefreshDanmakuFilterRuleItems();
        this.Get<AppViewModel>().ShowTipCommand.Execute(("已清空本地账号弹幕屏蔽规则", InfoType.Information));
    }

    [RelayCommand]
    private void AddDanmakuFilterRule()
    {
        if (string.IsNullOrWhiteSpace(NewDanmakuFilterText))
        {
            return;
        }

        if (Services.Danmaku.DanmakuAccountFilterService.AddLocalRule(DanmakuFilterRuleTypeIndex, NewDanmakuFilterText))
        {
            NewDanmakuFilterText = string.Empty;
            DanmakuAccountFilterStatusText = Services.Danmaku.DanmakuAccountFilterService.GetStatusSummary();
            RefreshDanmakuFilterRuleItems();
        }
    }

    [RelayCommand]
    private void RemoveDanmakuFilterRule(int index)
    {
        if (Services.Danmaku.DanmakuAccountFilterService.RemoveLocalRule(index))
        {
            DanmakuAccountFilterStatusText = Services.Danmaku.DanmakuAccountFilterService.GetStatusSummary();
            RefreshDanmakuFilterRuleItems();
        }
    }

    private void RefreshDanmakuFilterRuleItems()
    {
        var rules = Services.Danmaku.DanmakuAccountFilterService.GetRules();
        var items = new string[rules.Count];
        for (var i = 0; i < rules.Count; i++)
        {
            var label = rules[i].Type switch
            {
                0 => "关键词",
                1 => "正则",
                2 => "用户哈希",
                _ => "其他",
            };
            items[i] = $"[{label}] {rules[i].Filter}";
        }

        DanmakuFilterRuleDisplayItems = items;
    }

    private void SyncDanmakuFontSelection()
    {
        var options = UiFontFamilyOptions;
        if (options is null || options.Length == 0)
        {
            return;
        }

        var idx = Array.FindIndex(options, f => string.Equals(f, DanmakuFontFamily, StringComparison.OrdinalIgnoreCase));
        DanmakuFontFamilyIndex = idx >= 0 ? idx : 0;
        RefreshDanmakuFontAxes();
    }

    private void RefreshDanmakuFontAxes()
    {
        var hasWeight = Toolkits.DirectWriteOpsz.HasWeightAxis(DanmakuFontFamily);
        var hasWidth = Toolkits.DirectWriteOpsz.GetWidthAxisRange(DanmakuFontFamily).HasValue;
        var staticWeights = Toolkits.DirectWriteOpsz.GetAvailableWeights(DanmakuFontFamily);
        DanmakuHasWeightAxis = hasWeight;
        DanmakuHasWidthAxis = hasWidth;
        DanmakuHasStaticWeightVariants = !hasWeight && staticWeights.Length > 1;
    }

    public void SetDanmakuFontByIndex(int index)
    {
        var options = UiFontFamilyOptions;
        if (options is null || (uint)index >= (uint)options.Length)
        {
            return;
        }

        DanmakuFontFamilyIndex = index;
        DanmakuFontFamily = options[index];
    }

    partial void OnDanmakuFontFamilyChanged(string value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuFontFamily, value ?? string.Empty);
        RefreshDanmakuFontAxes();
    }

    partial void OnDanmakuVariationWeightChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuVariationWeight, value <= 0d ? 0d : Math.Clamp(value, 100d, 900d));

    partial void OnDanmakuVariationWidthChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuVariationWidth, value <= 0d ? 0d : Math.Clamp(value, 50d, 200d));

    partial void OnDanmakuStaticWeightChanged(int value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuStaticWeight, Math.Max(0, value));

    partial void OnIsDanmakuEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.IsShowDanmaku, value);

    partial void OnDanmakuOpacityChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuOpacity, Math.Clamp(value, 0d, 1d));

    partial void OnDanmakuFontSizeChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuFontSize, Math.Clamp(value, 0.5d, 2.5d));

    partial void OnDanmakuSpeedChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuSpeed, Math.Clamp(value, 0.1d, 2d));

    partial void OnDanmakuAreaChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuArea, Math.Clamp(value, 0.05d, 1d));

    partial void OnDanmakuOutlineSizeChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuOutlineSize, Math.Clamp(value, 0.1d, 10d));

    partial void OnIsRollingDanmakuEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.IsRollingDanmakuEnabled, value);

    partial void OnIsTopDanmakuEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.IsTopDanmakuEnabled, value);

    partial void OnIsBottomDanmakuEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.IsBottomDanmakuEnabled, value);

    partial void OnDanmakuTopToBottomChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuTopToBottom, value);

    partial void OnDanmakuTopToRollingChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuTopToRolling, value);

    partial void OnDanmakuMergeSimilarChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuMergeSimilar, value);

    partial void OnDanmakuSimilarThresholdChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuSimilarThreshold, Math.Clamp(value, 0.3d, 1d));

    partial void OnDanmakuMergeBadgeChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuMergeBadge, value);

    partial void OnDanmakuSimilarSameTypeChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuSimilarSameType, value);

    partial void OnDanmakuMaxVisibleDensityChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuMaxVisibleDensity, Math.Clamp(value, 0d, 200d));

    partial void OnLiveDanmakuLevelFilterChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.LiveDanmakuLevelFilter, value);
        SettingsToolkit.WriteLocalSetting(SettingNames.BlockLowLevelUsers, value);
        BlockLowLevelUsers = value;
    }

    partial void OnLiveDanmakuMedalFilterChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.LiveDanmakuMedalFilter, value);

    partial void OnDanmakuAccountFilterEnabledChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuAccountFilterEnabled, value);
        Services.Danmaku.DanmakuAccountFilterService.InvalidateCache();
    }

    partial void OnDanmakuSmartMaskEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuSmartMaskEnabled, value);

    partial void OnIsSubtitleEnabledChanged(bool value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.IsSubtitleEnabled, value);

    partial void OnSubtitleFontSizeChanged(double value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.SubtitleFontSize, Math.Clamp(value, 10d, 64d));

    private void SyncSubtitleFontSelection()
    {
        var baseOptions = UiFontFamilyOptions ?? [];
        var options = new string[baseOptions.Length + 1];
        options[0] = "跟随界面字体";
        if (baseOptions.Length > 0)
        {
            Array.Copy(baseOptions, 0, options, 1, baseOptions.Length);
        }

        SubtitleFontFamilyOptions = options;
        if (string.IsNullOrWhiteSpace(SubtitleFontFamily))
        {
            SubtitleFontFamilyIndex = 0;
            return;
        }

        var idx = Array.FindIndex(baseOptions, f => string.Equals(f, SubtitleFontFamily, StringComparison.OrdinalIgnoreCase));
        SubtitleFontFamilyIndex = idx >= 0 ? idx + 1 : 0;
    }

    public void SetSubtitleFontByIndex(int index)
    {
        var options = SubtitleFontFamilyOptions;
        if (options is null || (uint)index >= (uint)options.Length)
        {
            return;
        }

        SubtitleFontFamilyIndex = index;
        SubtitleFontFamily = index == 0 ? string.Empty : options[index];
    }

    partial void OnSubtitleFontFamilyChanged(string value)
        => SettingsToolkit.WriteLocalSetting(SettingNames.SubtitleFontFamily, value ?? string.Empty);

}






