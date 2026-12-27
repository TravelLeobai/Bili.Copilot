// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Danmaku;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel.Core;
using Richasy.MpvKernel.Core.Enums;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.Toolkits;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型.
/// </summary>
public sealed partial class PlayerViewModel
{
    [RelayCommand]
    private void Back()
    {
        UseIntegrationOperation = false;
        Window?.Close();
    }

    [RelayCommand]
    private void ToggleTopMost()
    {
        IsTopMost = !IsTopMost;
        Window?.SetTopMost(IsTopMost);
    }

    [RelayCommand]
    private async Task IncreaseVolumeAsync()
    {
        if (Player is null)
        {
            return;
        }

        var newVolume = Math.Min(MaxVolume, Player.Volume + 5);
        IsVolumeChanging = true;
        LastVolumeChangingTime = DateTimeOffset.Now;
        CurrentVolume = newVolume;

        if (Math.Abs(newVolume - Player.Volume) >= 1)
        {
            await ApplyVolumeAsync(newVolume);
        }
    }

    [RelayCommand]
    private async Task DecreaseVolumeAsync()
    {
        if (Player is null)
        {
            return;
        }

        var newVolume = Math.Max(0, Player.Volume - 5);
        IsVolumeChanging = true;
        LastVolumeChangingTime = DateTimeOffset.Now;
        CurrentVolume = newVolume;

        if (Math.Abs(newVolume - Player.Volume) >= 1)
        {
            await ApplyVolumeAsync(newVolume);
        }
    }

    [RelayCommand]
    private async Task IncreaseSpeedAsync()
    {
        if (Player is null)
        {
            return;
        }

        var newSpeed = Math.Abs(Player.PlaybackRate - 0.1) < 0.01 ? 0.25 : Math.Min(3, Player.PlaybackRate + 0.25);
        if (Math.Abs(newSpeed - Player.PlaybackRate) > 0.01)
        {
            IsSpeedChanging = true;
            LastSpeedChangingTime = DateTimeOffset.Now;
            await ApplySpeedAsync(newSpeed);
        }
    }

    [RelayCommand]
    private async Task DecreaseSpeedAsync()
    {
        if (Player is null)
        {
            return;
        }

        var newSpeed = Math.Max(0.1, Player.PlaybackRate - 0.25);
        if (Math.Abs(newSpeed - Player.PlaybackRate) > 0.01)
        {
            IsSpeedChanging = true;
            LastSpeedChangingTime = DateTimeOffset.Now;
            await ApplySpeedAsync(newSpeed);
        }
    }

    [RelayCommand]
    private async Task BackToDefaultModeAsync()
    {
        if (Player is null)
        {
            return;
        }

        if ((IsConnecting || Player.IsLoading) && Window is not null)
        {
            var presenterKind = Window.GetWindow().Presenter.Kind;
            if (presenterKind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen)
            {
                Window.ExitFullScreen();
            }
            else if (presenterKind == Microsoft.UI.Windowing.AppWindowPresenterKind.CompactOverlay)
            {
                Window.ExitCompactOverlay();
            }
        }

        if (IsExtraPanelVisible)
        {
            IsExtraPanelVisible = false;
            return;
        }

        if (Player.IsFullScreen)
        {
            await ApplyFullScreenAsync(false);
        }
        else if (Player.IsCompactOverlay)
        {
            await ApplyCompactOverlayAsync(false);
        }
    }

    [RelayCommand]
    private Task SkipBackwardAsync()
    {
        var backwardSeconds = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.StepBackwardSecond, 10d);
        IsProgressChanging = true;
        LastProgressChangingTime = DateTimeOffset.Now;
        return ChangePositionAsync(Math.Max(Player.Position - backwardSeconds, 0));
    }

    [RelayCommand]
    private Task SkipForwardAsync()
    {
        var forwardSeconds = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.StepForwardSecond, 30d);
        IsProgressChanging = true;
        LastProgressChangingTime = DateTimeOffset.Now;
        return ChangePositionAsync(Math.Min(Player.Position + forwardSeconds, Player.Duration - 1));
    }

    /// <summary>
    /// 改变当前播放位置.
    /// </summary>
    /// <returns><see cref="Task"/>.</returns>
    public async Task ChangePositionAsync(double position)
    {
        if (Player is null)
        {
            logger.LogWarning("跳转失败：播放器还没就绪");
            return;
        }

        if (position < 0)
        {
            logger.LogWarning("跳转被拒：目标时间是负数 {Target:F1}s", position);
            return;
        }

        // 片段结束时间常常正好卡在视频时长上，直接拒绝会让整段跳过失效；夹到片尾前 0.3 秒.
        var duration = Player.Duration;
        if (duration > 0 && position > duration - 0.3)
        {
            var clamped = Math.Max(0, duration - 0.3);
            PushAdSkipLog($"目标 {FormatSkipStamp(position)} 超出时长，夹到 {FormatSkipStamp(clamped)}");
            logger.LogInformation(
                "跳转目标 {Target:F1}s 超出或贴住时长 {Duration:F1}s，夹到 {Clamped:F1}s",
                position,
                duration,
                clamped);
            position = clamped;
        }

        if (Math.Abs(Player.Position - position) < 2)
        {
            logger.LogInformation(
                "跳转被忽略：目标 {Target:F1}s 与当前位置 {Position:F1}s 差不到 2 秒",
                position,
                Player.Position);
            return;
        }

        logger.LogInformation(
            "跳转到 {Target:F1}s（当前位置 {Position:F1}s，时长 {Duration:F1}s，引擎 {Engine}）",
            position,
            Player.Position,
            Player.Duration,
            UseWebEngine ? "web" : "mpv");

        try
        {
            await ApplySeekAsync(position);
            PushAdSkipLog($"已跳转到 {FormatSkipStamp(position)}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "跳转执行失败：目标 {Target:F1}s", position);
            PushAdSkipLog($"跳转失败：目标 {FormatSkipStamp(position)}");
        }
    }

    /// <summary>
    /// 改变音量.
    /// </summary>
    /// <returns><see cref="Task"/>.</returns>
    public async Task ChangeVolumeAsync(double volume)
    {
        if (Player is null || volume < 0)
        {
            return;
        }

        IsVolumeChanging = true;
        LastVolumeChangingTime = DateTimeOffset.Now;
        CurrentVolume = volume;

        if (Math.Abs(Player.Volume - volume) >= 1)
        {
            await ApplyVolumeAsync(volume);
        }
    }

    [RelayCommand]
    private async Task PlayPauseAsync()
    {
        if (Player is null || Player.PlaybackState == MpvPlayerState.Idle)
        {
            return;
        }

        if (Player.PlaybackState == MpvPlayerState.Playing)
        {
            await ApplyPauseAsync();
        }
        else if (Player.IsStopped || IsPlayerAtEnd())
        {
            // 播完后 mpv 不一定是 Stopped：实测停在 44/44 秒时状态是 Paused，
            // 于是落进 Resume 分支——在片尾 Resume 等于什么都不做，画面就停在最后一帧。
            // 这里把"已经到片尾"也当成结束，整条链路重新加载后从头播.
            logger.LogInformation("播放已结束（位置 {Position:F1}/{Duration:F1}），重新加载媒体后从头播放", Player.Position, Player.Duration);
            await ReloadAtAsync(0);
        }
        else
        {
            await ApplyResumeAsync();
        }
    }

    [RelayCommand]
    private async Task RetryPlaybackAsync()
    {
        var engine = Player?.IsWebEngine == true ? "web" : "mpv";
        logger.LogInformation("错误页：重试（当前引擎={Engine}，原错误={Error}）", engine, ErrorMessage);
        ErrorMessage = default;

        // 网页回落失败（高画质 DASH 源浏览器放不出来 → NotSupportedError）之后，
        // 「重试」必须是重新给 mpv 一次机会，而不是在同一条放不出来的网页源上再点一次：
        // 摘掉网页宿主、清回落标志，下面走完整重载（重新解析源 + 重建 mpv 播放器）.
        if (Player is { IsWebEngine: true })
        {
            Window?.SetVideoHost(null);
            try
            {
                await Player.DisposeAsync();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "错误页重试：释放网页播放器失败（继续重载）");
            }

            Player = null;
        }

        _forceWebFallback = false;
        _mpvInitFailed = false;
        _mpvDeviceLost = false;
        _deviceRecoverAttempts = 0;

        await ReloadAtAsync(0);
    }

    [RelayCommand]
    private async Task ToggleFullScreenAsync()
    {
        if (Player is null)
        {
            return;
        }

        IsExtraPanelVisible = false;
        await ApplyFullScreenAsync(!Player.IsFullScreen);
    }

    [RelayCommand]
    private async Task ToggleCompactOverlayAsync()
    {
        if (Player is null)
        {
            return;
        }

        IsExtraPanelVisible = false;
        await ApplyCompactOverlayAsync(!Player.IsCompactOverlay);
    }

    [RelayCommand]
    private async Task PlayNextAsync()
    {
        await ApplyPauseAsync();
        await TryInvokeClientAsync(c => c.StopAsync(), nameof(MpvClient.StopAsync));
        await Task.Delay(500);
        if (IsConnecting || (DateTimeOffset.Now - _lastPlayNextOrPrevTime) < TimeSpan.FromSeconds(1))
        {
            return;
        }

        _lastPlayNextOrPrevTime = DateTimeOffset.Now;
        await Connector!.PlayNextAsync();
    }

    [RelayCommand]
    private async Task PlayPreviousAsync()
    {
        await ApplyPauseAsync();
        await TryInvokeClientAsync(c => c.StopAsync(), nameof(MpvClient.StopAsync));
        await Task.Delay(500);
        if (IsConnecting || (DateTimeOffset.Now - _lastPlayNextOrPrevTime) < TimeSpan.FromSeconds(1))
        {
            return;
        }

        _lastPlayNextOrPrevTime = DateTimeOffset.Now;
        await Connector!.PlayPreviousAsync();
    }

    [RelayCommand]
    private async Task TripleSpeedAsync()
    {
        if (Player is null || !Player.IsPlaying)
        {
            return;
        }

        _lastSpeed = Player.PlaybackRate;
        IsHoldingSpeedChanging = true;
        await ApplySpeedAsync(SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.TempPlaybackRate, 3d));
        LastSpeedChangingTime = DateTimeOffset.Now;
        IsSpeedChanging = true;
        _tripleTimer!.Start();
    }

    [RelayCommand]
    private async Task RestoreSpeedAsync()
    {
        if (Player is null)
        {
            return;
        }

        IsHoldingSpeedChanging = false;
        _tripleTimer!.Stop();
        if (Math.Abs(_lastSpeed - Player.PlaybackRate) > 0.01)
        {
            await ApplySpeedAsync(_lastSpeed);
        }
    }

    [RelayCommand]
    private async Task ResetSubtitlePositionAsync()
    {
        if (Client != null && Player != null)
        {
            SubtitlePosition = IsVerticalScreen ? _verticalSubtitlePosition : _horizontalSubtitlePosition;

            // 这条就是 t14 崩溃栈里那条（MpvClient.SetSubtitlePositionAsync 在线程池里 set_option）：
            // 必须走收口，client 释放后一律短路.
            await TryInvokeClientAsync(c => c.SetSubtitlePositionAsync(Convert.ToInt32(SubtitlePosition)), nameof(MpvClient.SetSubtitlePositionAsync));
        }
    }

    [RelayCommand]
    private async Task ChangeSubtitlePositionAsync(double position)
    {
        if (Client != null && Player != null && Math.Abs(SubtitlePosition - position) >= 1)
        {
            if (IsVerticalScreen)
            {
                _verticalSubtitlePosition = position;
            }
            else
            {
                _horizontalSubtitlePosition = position;
            }

            SubtitlePosition = position;
            await TryInvokeClientAsync(c => c.SetSubtitlePositionAsync(Convert.ToInt32(position)), nameof(MpvClient.SetSubtitlePositionAsync));
        }
    }

    [RelayCommand]
    private async Task ReloadFontsAsync()
    {
        if (Fonts.Count > 0)
        {
            return;
        }

        var fonts = await this.Get<IFontToolkit>().GetFontsAsync();
        foreach (var item in fonts)
        {
            Fonts.Add(item);
        }

        var defaultFont = BiliCopilot.UI.Services.UiFontService.LatinFamily;
        var localFont = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.SubtitleFontFamily, defaultFont);
        if (!Fonts.Select(p => p.LocalName).Contains(localFont))
        {
            localFont = Fonts.Select(p => p.LocalName)
                .FirstOrDefault(name => name.Equals(defaultFont, StringComparison.OrdinalIgnoreCase))
                ?? Fonts.FirstOrDefault()?.LocalName
                ?? defaultFont;
        }

        ChangeSubtitleFontFamilyCommand.Execute(localFont);
    }

    [RelayCommand]
    private async Task ChangeSubtitleFontSizeAsync(double fontSize)
    {
        if (Client != null && Player != null && Math.Abs(SubtitleFontSize - fontSize) >= 1)
        {
            SubtitleFontSize = fontSize;
            SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.SubtitleFontSize, fontSize);
            await TryInvokeClientAsync(c => c.SetSubtitleFontSizeAsync(Convert.ToInt32(fontSize)), nameof(MpvClient.SetSubtitleFontSizeAsync));

            // 光学尺寸跟字号走：字号变了要按新字号重选字幕字体的光学面（小字 micro / 大字 display）.
            await ApplySubtitleFontFamilyAsync(SubtitleFontFamily, fontSize);
        }
    }

    [RelayCommand]
    private async Task ChangeSubtitleFontFamilyAsync(string font)
    {
        if (Client != null && Player != null && !string.IsNullOrEmpty(font) && SubtitleFontFamily != font && Window?.IsClosed == false)
        {
            SubtitleFontFamily = font;
            SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.SubtitleFontFamily, font);
            await ApplySubtitleFontFamilyAsync(font, SubtitleFontSize);
        }
    }

    /// <summary>
    /// 按字幕字号把字幕字体选成对应光学尺寸的族名再交给播放器（如 Segoe UI Variable Display）；
    /// 没有 opsz 轴的字体/命名实例不存在时原样传族名，由 mpv 的字体回退兜底.
    /// </summary>
    private async Task ApplySubtitleFontFamilyAsync(string font, double fontSize)
    {
        var optical = OpticalSizeFont.ResolveFamilyChain(font, fontSize);
        var opsz = OpticalSizeFont.ResolveOpsz(font, fontSize);
        logger.LogInformation(
            "字幕字体：设置={Font} 字号={Size} → 传给播放器={Optical} opsz={Opsz}",
            font,
            fontSize,
            optical,
            opsz.HasValue ? opsz.Value.ToString("0.##") : "无(原样)");
        await TryInvokeClientAsync(c => c.SetSubtitleFontFamilyAsync(optical), nameof(MpvClient.SetSubtitleFontFamilyAsync));
    }

    [RelayCommand]
    private async Task SwitchToPreviousChapterAsync()
    {
        if (Player is null || Player.PlaybackState == MpvPlayerState.Idle)
        {
            return;
        }

        var lastSelectedChapter = Chapters.LastOrDefault(p => p.IsPlayed && !p.IsPlaying);
        if (lastSelectedChapter is null)
        {
            return;
        }

        await ApplySeekAsync(lastSelectedChapter.Position);
    }

    [RelayCommand]
    private async Task SwitchToNextChapterAsync()
    {
        if (Player is null || Player.PlaybackState == MpvPlayerState.Idle)
        {
            return;
        }

        var nextSelectedChapter = Chapters.FirstOrDefault(p => !p.IsPlayed && !p.IsPlaying);
        if (nextSelectedChapter is null)
        {
            return;
        }

        await ApplySeekAsync(nextSelectedChapter.Position);
    }

    [RelayCommand]
    private async Task SendKeyAsync(string key)
    {
        if (Player is null)
        {
            return;
        }

        try
        {
            await TryInvokeClientAsync(c => c.SendKeyPressAsync(key), nameof(MpvClient.SendKeyPressAsync));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, $"Failed to send key: {key}");
        }
    }

    [RelayCommand]
    private async Task ToggleStatsOverlayAsync()
    {
        if (Player is null)
        {
            return;
        }

        try
        {
            await TryInvokeClientAsync(c => c.ToggleStatsOverlayAsync(), nameof(MpvClient.ToggleStatsOverlayAsync));
            IsStatsOverlayShown = !IsStatsOverlayShown;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to toggle stats overlay.");
        }
    }

    [RelayCommand]
    private async Task SetSubtitleDelaySecondsAsync(double seconds)
    {
        if (Player is null)
        {
            return;
        }

        try
        {
            await TryInvokeClientAsync(c => c.SetSubtitleDelaySecondsAsync(seconds), nameof(MpvClient.SetSubtitleDelaySecondsAsync));
            SubtitleDelaySeconds = seconds;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Set subtitle delay failed");
        }
    }

    [RelayCommand]
    private async Task ToggleSubtitleEnabledAsync()
    {
        if (IsSubtitleEnabled)
        {
            var selected = Subtitles.FirstOrDefault(p => p.IsSelected);
            if (selected != null)
            {
                Subtitles.FirstOrDefault(p => p.IsSelected)?.SelectCommand.Execute(default);
            }
        }
        else
        {
            await TryInvokeClientAsync(c => c.SetSubtitleTrackAsync(default), nameof(MpvClient.SetSubtitleTrackAsync));
        }
    }

    [RelayCommand]
    private void HideNextTip()
        => RequestHideNextTip?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task TogglePanscanAsync()
    {
        var v = UsingPanscan ? 0 : 1;
        UsingPanscan = !UsingPanscan;
        try
        {
            await TryInvokeClientAsync(c => c.SetPanscanAsync(v), nameof(MpvClient.SetPanscanAsync));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Set panscan failed");
        }
    }

    [RelayCommand]
    private async Task ToggleMuteStateAsync()
    {
        if (Player is null || Client is null)
        {
            return;
        }

        IsMute = !IsMute;
        await TryInvokeClientAsync(c => c.SetMuteAsync(IsMute), nameof(MpvClient.SetMuteAsync));
    }

    [RelayCommand]
    private async Task CopyPlayUrlAsync()
    {
        if (_sourceResolver is null)
        {
            return;
        }

        var source = await _sourceResolver!.GetSourceAsync();
        if (!string.IsNullOrEmpty(source.Url))
        {
            var dp = new DataPackage();
            dp.SetText(source.Url);
            Clipboard.SetContent(dp);
            Window?.ShowTip(ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.Copied), InfoType.Success);
        }
    }

    [RelayCommand]
    private async Task TakeScreenshotAsync()
    {
        if (Player?.IsPlaybackInitialized != true)
        {
            return;
        }

        try
        {
            var fileName = DateTimeOffset.Now.ToString("yyyy-MM-dd-HH-mm-ss") + ".png";
            var customScreenshotFolderPath = SettingsToolkit.ReadLocalSetting(SettingNames.CustomScreenshotFolderPath, string.Empty);
            if (string.IsNullOrEmpty(customScreenshotFolderPath) || !Directory.Exists(customScreenshotFolderPath))
            {
                customScreenshotFolderPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Bili screenshots");
            }

            if (!Directory.Exists(customScreenshotFolderPath))
            {
                Directory.CreateDirectory(customScreenshotFolderPath);
            }

            var path = Path.Combine(customScreenshotFolderPath, fileName);
            await TryInvokeClientAsync(c => c.TakeScreenshotAsync(path), nameof(MpvClient.TakeScreenshotAsync));
            if (File.Exists(path))
            {
                var action = SettingsToolkit.ReadLocalSetting(SettingNames.ScreenshotAction, ScreenshotAction.Open);
                if (action == ScreenshotAction.None)
                {
                    return;
                }

                var file = await StorageFile.GetFileFromPathAsync(path);
                if (action == ScreenshotAction.Copy)
                {
                    var dp = new DataPackage();
                    dp.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
                    Clipboard.SetContent(dp);
                    Window?.ShowTip(ResourceToolkit.GetLocalizedString(StringNames.Copied), InfoType.Success);
                }
                else if (action == ScreenshotAction.Open)
                {
                    await Launcher.LaunchFileAsync(file).AsTask();
                }
            }
        }
        catch (Exception)
        {

            throw;
        }
    }

    [RelayCommand]
    private async Task SendDanmakuAsync()
    {
        if (Player is null || IsConnecting || IsDanmakuLoading)
        {
            return;
        }

        try
        {
            if (IsLive)
            {
                // 直播：弹一个输入框，直接把弹幕发进直播间（点播那条链路保持不动）.
                var input = new TextBox
                {
                    PlaceholderText = "发送直播弹幕…",
                    MaxLength = 30,
                    AcceptsReturn = false,
                };
                var liveDialog = new ContentDialog
                {
                    Title = "发送弹幕",
                    Content = input,
                    PrimaryButtonText = "发送",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = Window!.XamlRoot,
                };
                if (await liveDialog.ShowAsync() == ContentDialogResult.Primary)
                {
                    var text = input.Text?.Trim();
                    if (!string.IsNullOrEmpty(text))
                    {
                        LiveDanmakuInput = text;
                        await SendLiveDanmakuAsync();
                    }
                }

                return;
            }

            await ApplyPauseAsync();
            var dialog = new DanmakuSendDialog(DanmakuSend, () => IsPopupVisible = true)
            {
                XamlRoot = Window!.XamlRoot,
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                var input = dialog.GetInputText();
                if (!string.IsNullOrEmpty(input))
                {
                    await DanmakuSend.SendDanmakuAsync(input, Convert.ToInt32(Player.Position));
                    Danmaku.AddDanmaku(input);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Send danmaku failed");
            Window.ShowTip(ex.Message, InfoType.Error);
        }

        IsPopupVisible = false;
        await ApplyResumeAsync();
    }

    [RelayCommand]
    private async Task ChangeAnime4KModeAsync(Anime4KMode mode)
    {
        if (Player is null)
        {
            return;
        }

        try
        {
            Anime4KMode = mode;
            PersistEnhancement(SettingNames.Anime4KMode, mode);
            await ApplyShadersAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Set Anime4K mode failed");
        }
    }

    [RelayCommand]
    private async Task ChangeArtCNNModeAsync(ArtCNNMode mode)
    {
        if (Player is null)
        {
            return;
        }

        try
        {
            ArtCNNMode = mode;
            PersistEnhancement(SettingNames.ArtCNNMode, mode);
            await ApplyShadersAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Set ArtCNN mode failed");
        }
    }

    [RelayCommand]
    private async Task ChangeNnedi3ModeAsync(Nnedi3Mode mode)
    {
        if (Player is null)
        {
            return;
        }

        try
        {
            Nnedi3Mode = mode;
            PersistEnhancement(SettingNames.Nnedi3Mode, mode);
            await ApplyShadersAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Set NNEDI3 mode failed");
        }
    }

    [RelayCommand]
    private async Task ChangeRavuModeAsync(RavuMode mode)
    {
        if (Player is null)
        {
            return;
        }

        try
        {
            RavuMode = mode;
            PersistEnhancement(SettingNames.RavuMode, mode);
            await ApplyShadersAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Set RAVU mode failed");
        }
    }

    [RelayCommand]
    private async Task ChangeFrameInterpolationPreScaleAsync(int height)
    {
        FrameInterpolationPreScale = height;
        PersistEnhancement(SettingNames.FrameInterpolationPreScale, height);

        if (FrameInterpolation == FrameInterpolationMode.Rife)
        {
            await ApplyFrameInterpolationAsync(FrameInterpolation);
        }
    }

    [RelayCommand]
    private async Task ChangeFrameInterpolationGpuAsync(int gpuId)
    {
        FrameInterpolationGpu = gpuId;
        PersistEnhancement(SettingNames.FrameInterpolationGpu, gpuId);

        if (FrameInterpolation == FrameInterpolationMode.Rife)
        {
            await ApplyFrameInterpolationAsync(FrameInterpolation);
        }
    }

    [RelayCommand]
    private async Task ChangeFrameInterpolationModelAsync(FrameInterpolationModel model)
    {
        model = NormalizeFrameInterpolationModel(model);
        FrameInterpolationModel = model;
        PersistEnhancement(SettingNames.FrameInterpolationModel, model);
        // 菜单里显式选模型时清掉遗留的自定义 ONNX 路径，否则自定义路径会盖过菜单选择.
        SettingsToolkit.WriteLocalSetting(SettingNames.FrameInterpolationOnnxModel, string.Empty);

        // 换模型只在 RIFE 档下才需要重挂滤镜（内置补帧与模型无关）.
        if (FrameInterpolation == FrameInterpolationMode.Rife)
        {
            await ApplyFrameInterpolationAsync(FrameInterpolation);
        }
    }

    [RelayCommand]
    private async Task ChangeFrameInterpolationFactorAsync(FrameInterpolationFactor factor)
    {
        // 60 帧上限：24/25 帧源才允许 3x，30 帧源只有 2x，源已是高帧率时没有档位可选.
        var sourceFps = Services.VideoFrameRateProbe.ReadSourceFps();
        var clamped = Services.FrameInterpolationLimits.Clamp(sourceFps, factor);
        if (clamped is null)
        {
            Window?.ShowTip($"源视频 {sourceFps:0.##} fps 已经是高帧率，不提供补帧", InfoType.Information);
            return;
        }

        if (clamped != factor)
        {
            Window?.ShowTip($"{sourceFps:0.##} fps 源只支持 {clamped.Value}，已按该档位执行", InfoType.Information);
            factor = clamped.Value;
        }

        FrameInterpolationFactor = factor;
        PersistEnhancement(SettingNames.FrameInterpolationFactor, factor);
        Interlocked.Exchange(ref _rifeResizeRecoverAttempts, 0);

        // 倍数只对 RIFE 有意义；当前不是 RIFE 时只记状态，等切到 RIFE 再下发.
        if (FrameInterpolation == FrameInterpolationMode.Rife)
        {
            await ApplyFrameInterpolationAsync(FrameInterpolation);
        }
    }

    [RelayCommand]
    private async Task ChangeFrameInterpolationModeAsync(FrameInterpolationMode mode)
    {
        FrameInterpolation = mode;
        PersistEnhancement(SettingNames.FrameInterpolation, mode);
        Interlocked.Exchange(ref _rifeResizeRecoverAttempts, 0);
        await ApplyFrameInterpolationAsync(mode, persistApplied: true);
    }

    private int _frameInterpolationApplyVersion;

    /// <summary>
    /// 应用补帧模式.
    /// <para>
    /// 具体怎么落由 <see cref="Services.FrameInterpolationService"/> 决定（生成一段 Lua 交给 mpv 加载）：
    /// mpv 的内核封装没有通用的 set property，只有 LoadScriptAsync，所以走脚本这条路.
    /// </para>
    /// <para>
    /// RIFE 依赖 VapourSynth，本机没装时服务会降级成 mpv 内置补帧并把实际生效的模式返回回来，
    /// 这里再按返回值纠正 UI 状态，避免「菜单上勾着 RIFE 其实跑的是内置补帧」.
    /// </para>
    /// </summary>
    /// <param name="mode">目标模式.</param>
    /// <param name="persistApplied">是否将本次结果持久化写入本地设置.</param>
    /// <returns>任务.</returns>
    private async Task ApplyFrameInterpolationAsync(FrameInterpolationMode mode, bool persistApplied = false)
    {
        var applyVersion = Interlocked.Increment(ref _frameInterpolationApplyVersion);
        if (mode != FrameInterpolationMode.Rife)
        {
            _pendingRifeFirstFrame = false;
        }

        if (Client is null)
        {
            // 客户端还没建好（初始化早期）：只记状态，等 Reapply 时真正下发.
            logger.LogInformation("帧插值：客户端未就绪，仅记录状态 {Mode}", mode);
            return;
        }

        // 源已经是 60 帧及以上时自动关闭帧插值；不覆盖 SettingNames.FrameInterpolation，
        // 等切回低于 60 帧的视频时自动恢复用户之前的设置。
        if (mode != FrameInterpolationMode.Off)
        {
            var detectedFps = Services.VideoFrameRateProbe.ReadSourceFps();
            if (Services.FrameInterpolationLimits.ShouldHideMenu(detectedFps))
            {
                Window?.ShowTip($"源视频 {detectedFps:0.##} fps 已达高帧率，已自动关闭帧插值（低于 60 帧时自动恢复）", InfoType.Information);
                _lastInterpolationSignature = null;
                await Services.FrameInterpolationService.ApplyAsync(
                    Client,
                    FrameInterpolationMode.Off,
                    FrameInterpolationFactor,
                    FrameInterpolationModel,
                    FrameInterpolationGpu,
                    FrameInterpolationPreScale,
                    logger);
                FrameInterpolation = FrameInterpolationMode.Off;
                await RestoreVsrAfterRifeAsync("高帧率自动关闭补帧");
                return;
            }
        }

        // 媒体还没真正起播（首次加载/重载后源打不开或尚未出帧）时不挂 RIFE：
        // 空链/死链上初始化 vf_rife 的 D3D12/D3D11 共享纹理，几秒后容易 Device lost.
        if (mode == FrameInterpolationMode.Rife
            && Player is not null
            && _firstFrameLoggedGeneration != _mediaGeneration
            && _firstPositionLoggedGeneration != _mediaGeneration)
        {
            _pendingRifeFirstFrame = true;
            logger.LogInformation("帧插值：媒体尚未起播，暂缓挂载 RIFE（gen={Gen}）", _mediaGeneration);
            return;
        }

        // 同一次播放里，「初始化恢复」和「媒体载入后重挂」会各调一次：参数没变就别重挂.
        // 每次重挂都是重建一遍滤镜链 + 重载模型，表现就是「一换片先卡几秒」.
        var signature = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{mode}|{FrameInterpolationFactor}|{FrameInterpolationModel}|{FrameInterpolationGpu}|{FrameInterpolationPreScale}|{_snapshot?.Video?.Identifier.Id}");
        if (signature == _lastInterpolationSignature
            && !Services.FrameInterpolationService.RuntimeState.StartsWith("滤镜被判死", StringComparison.Ordinal))
        {
            logger.LogDebug("帧插值：参数未变，跳过重复挂载（{Signature}）", signature);
            return;
        }

        if (persistApplied)
        {
            Interlocked.Exchange(ref _rifeResizeRecoverAttempts, 0);
        }

        try
        {
            // RIFE 运行期间先移除 VSR：否则 VSR 在链首时 RIFE 按放大后的帧建会话，
            // 重排链又会触发 vf_rife 输入尺寸变化而永久 passthrough（详见 FilterOrder 注释）.
            if (mode == FrameInterpolationMode.Rife)
            {
                await SuppressVsrForRifeAsync("RIFE 挂载/重挂");
            }

            if (applyVersion != Volatile.Read(ref _frameInterpolationApplyVersion))
            {
                logger.LogInformation("帧插值：应用 {Mode} 的结果已过期（有更新的应用），忽略", mode);
                return;
            }

            var applied = await Services.FrameInterpolationService.ApplyAsync(Client, mode, FrameInterpolationFactor, FrameInterpolationModel, FrameInterpolationGpu, FrameInterpolationPreScale, logger);
            if (applyVersion != Volatile.Read(ref _frameInterpolationApplyVersion))
            {
                logger.LogInformation("帧插值：应用 {Mode} 完成时已过期（有更新的应用），忽略", mode);
                return;
            }

            FrameInterpolation = applied;
            if (persistApplied || applied != mode)
            {
                PersistEnhancement(SettingNames.FrameInterpolation, applied);
            }

            if (applied == mode)
            {
                // 只有真挂上才记账：失败时不写签名，否则下次点同一个档位会被
                // 「参数未变」直接跳过 —— 那就是按了没反应的假开关.
                _lastInterpolationSignature = signature;
                RecordSessionLog(
                    SessionCategoryFilter,
                    mode == FrameInterpolationMode.Off
                        ? "帧插值已关闭"
                        : $"帧插值已开启：{mode}（{FrameInterpolationFactor} / {FrameInterpolationModel}）");
            }
            else
            {
                _lastInterpolationSignature = null;
                var tip = mode == FrameInterpolationMode.Rife
                    ? "RIFE 没挂上（" + Services.FrameInterpolationService.RuntimeState + "），已退回关闭"
                    : "补帧链路不可用，已退回关闭";
                logger.LogWarning("帧插值：{Mode} 未生效，实际 {Applied}（{State}）", mode, applied, Services.FrameInterpolationService.RuntimeState);
                RecordSessionLog(SessionCategoryFilter, tip, Services.FrameInterpolationService.RuntimeState, isWarning: true);
                Window?.ShowTip(tip, InfoType.Warning);
            }

            if (applied != FrameInterpolationMode.Rife)
            {
                await RestoreVsrAfterRifeAsync("补帧关闭/回退");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "帧插值：应用 {Mode} 失败", mode);
            FrameInterpolation = FrameInterpolationMode.Off;
            await RestoreVsrAfterRifeAsync("补帧应用失败");
        }
    }

    [RelayCommand]
    private async Task ChangeNvidiaVsrModeAsync(VsrScale scale)
    {
        // 用户手动改档位 = 新的开始：把「本场已重挂过」的额度还回去.
        _vsrRemountAttempts = 0;
        await ApplyVsrAsync(scale);
    }

    private async Task ApplyVsrAsync(VsrScale scale)
    {
        if (Player is null || Client is null)
        {
            // 客户端刚建好、Player 还没挂上时会走到这里（RestorePlaybackEnhancements 阶段）：
            // 这时不能假装挂了 —— 标志保持 false，等载入完成后的 Reapply 真正挂一次.
            logger.LogInformation(
                "超分滤镜：跳过挂载（Player={HasPlayer} Client={HasClient}），标志保持 live={Live} applied={Applied}",
                Player is not null,
                Client is not null,
                _vsrFilterLive,
                _appliedVsrScale);
            return;
        }

        VsrScale = scale;
        PersistEnhancement(SettingNames.NvidiaVsrScale, scale);

        // RIFE 运行期间不挂 VSR：VSR 在 RIFE 前会把输入放大 2~4 倍导致推理暴涨，
        // 在 RIFE 后又因 BGRA 输入被 bypass；只记住偏好，等补帧关闭后恢复.
        if (scale != VsrScale.None && FrameInterpolation == FrameInterpolationMode.Rife)
        {
            _vsrSuppressedForRife = true;
            _vsrFilterLive = false;
            _appliedVsrScale = VsrScale.None;
            logger.LogInformation(
                "超分滤镜：RIFE 补帧进行中，暂不挂载 @NVvsr（{Scale}）；关闭补帧后自动恢复",
                scale);
            return;
        }

        if (scale != VsrScale.None && !HasNvidiaGpu)
        {
            VsrScale = VsrScale.None;
            SettingsToolkit.WriteLocalSetting(SettingNames.NvidiaVsrScale, VsrScale.None);
            Window?.ShowTip("当前设备没有检测到 NVIDIA 显卡，无法开启超分辨率", InfoType.Warning);
            return;
        }

        // 本场已经因为超分丢过 ≥2 次设备：直接不再挂，断掉「重建 surface → 重挂 → 再丢」的循环.
        if (scale != VsrScale.None && _vsrSuspendedForSession)
        {
            logger.LogInformation(
                "超分滤镜：本场已因设备丢失暂停超分（累计 {Count} 次设备丢失），跳过挂载；重开视频即可恢复",
                _vsrDeviceLostCount);
            return;
        }

        // 同一个档位已经挂在链上：别再来一遍 vf remove+add。每次增删滤镜都要重建输出链，
        // d3d11vpp 在这个窗口期最容易把 D3D11 设备搞成 DEVICE_REMOVED，用户看到的就是「超分忽然不生效」.
        // （换档位不走这里：那时 _appliedVsrScale != scale，该重放就重放.）
        if (scale != VsrScale.None && _vsrFilterLive && _appliedVsrScale == scale)
        {
            logger.LogInformation(
                "超分滤镜：{Scale} 已在生效（命中守卫 applied={Applied} live={Live}），跳过重复挂载",
                scale,
                _appliedVsrScale,
                _vsrFilterLive);
            return;
        }

        var wasPlaying = Player.IsPlaying && Player.IsPlaybackInitialized;
        try
        {
            if (wasPlaying)
            {
                await ApplyPauseAsync();
            }

            var scaleNumber = scale switch
            {
                VsrScale.x1_5 => 1.5,
                VsrScale.x2_0 => 2.0,
                VsrScale.x3_0 => 3.0,
                VsrScale.x4_0 => 4.0,
                _ => 1.0,
            };

            // 关超分时，滤镜本来就不在链上（新 client、或上一次就没挂上）：
            // 再发一次 remove 只会让 mpv 打一条 `Option vf-remove: item label @NVvsr not found`，
            // 对结果没有影响，纯噪音. 只有确实挂着时才移除.
            var previous = _appliedVsrScale;
            if (scale == VsrScale.None && !_vsrFilterLive)
            {
                _appliedVsrScale = VsrScale.None;
                logger.LogInformation("超分滤镜：当前本就没挂（applied={Previous}），跳过 vf-remove，不产生 mpv warn", previous);
            }
            else
            {
                // 只切换滤镜和超分，不在播放期间重建 GPU 上下文，否则播放窗口会白屏.
                // 走收口：client 已换代时这条 vf 增删直接短路，不去碰已释放的句柄.
                var vsrApplied = await TryInvokeClientAsync(
                    c => c.SetNvidiaVsrAsync(scale != VsrScale.None, scaleNumber),
                    nameof(MpvClient.SetNvidiaVsrAsync));

                // 这两个标志就是「滤镜在不在链上」的唯一依据，必须等上面这步真的返回了才置位：
                // 置早了，VSR 现场挂了也会被当成「已生效」，下一次载入就跳过重放（用户开了超分看不到效果）.
                // 同时记下挂上的时刻，供「首挂失败 vs 运行中被判死」的判定用.
                _appliedVsrScale = vsrApplied ? scale : VsrScale.None;
                _vsrFilterLive = vsrApplied && scale != VsrScale.None;
                _vsrMountedTick = _vsrFilterLive ? Environment.TickCount64 : 0;
                if (!vsrApplied)
                {
                    logger.LogWarning("超分滤镜：这次 vf 增删没有下发（client 已释放或调用失败），状态保持未挂载");
                }

                if (scale == VsrScale.None)
                {
                    logger.LogInformation("超分滤镜：已移除（原来挂着 {Previous}），applied 归 None", previous);
                    if (previous != VsrScale.None)
                    {
                        RecordSessionLog(SessionCategoryFilter, $"RTX VSR 已移除（原档位 {previous}）");
                    }
                }
                else
                {
                    logger.LogInformation(
                        "超分滤镜：已挂上 @NVvsr {Scale}（applied={Applied}，live={Live}，本场重挂次数={Remount}）",
                        scale,
                        _appliedVsrScale,
                        _vsrFilterLive,
                        _vsrRemountAttempts);
                    RecordSessionLog(
                        SessionCategoryFilter,
                        vsrApplied ? $"RTX VSR 已挂载：{scale}" : $"RTX VSR 挂载失败：{scale}",
                        isWarning: !vsrApplied);
                }
            }

            // 超分要吃得下 D3D11 硬件帧才工作：gpu-api 必须是 d3d11、hwdec 必须是 d3d11va.
            // 【重要】这里不再在播放中下发——播放中改 gpu-api/hwdec 会让 mpv 重配输出/解码链，
            // 把刚挂上的 NVvsr 连同 GPU 上下文一起掀掉（log-2026-12-01 09:14:20.090 钉住 → 09:14:20.358
            // Device lost 只隔 268ms；09:14:32.162 → 09:14:32.581 隔 419ms），随后就是
            // 「设备丢失 → 重建 surface → 重挂 → 再钉 → 再丢」的 ~6 秒循环.
            // 正确做法：创建 client 时（Methods.cs 创建分支）就按 VSR 档位预置好，运行期一律不动.
            if (scale != VsrScale.None)
            {
                if (_vsrDecodePinnedGeneration == _clientGeneration)
                {
                    logger.LogInformation(
                        "超分：解码链已在创建期预置（hwdec=d3d11va，gen={Gen}），运行期不再改 gpu-api/hwdec",
                        _clientGeneration);
                }
                else if (Player is null || !Player.IsPlaybackInitialized)
                {
                    // 只有「刚建好、还没 Load 媒体」这一个窗口允许补一次；补完同样登记，之后不再动.
                    await TryInvokeClientAsync(c => c.SetGpuApiAsync(GpuApiType.D3D11), nameof(MpvClient.SetGpuApiAsync));
                    await TryInvokeClientAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.D3D11va), nameof(MpvClient.SetHardwareDecodeAsync));
                    _vsrDecodePinnedGeneration = _clientGeneration;
                    logger.LogInformation("超分：创建期未预置，趁「还没开始播放」补设一次 hwdec=d3d11va（gen={Gen}）", _clientGeneration);
                }
                else
                {
                    // 播放中：宁可这一次超分喂不进帧，也不能重配解码链把设备掀掉.
                    logger.LogWarning(
                        "超分：播放中不修改 gpu-api/hwdec（会重配输出链导致设备丢失）；当前解码链未为超分预置，本次挂载可能失败，重开视频即可生效");
                }
            }

            if (scale == VsrScale.None)
            {
                await RestoreDecodeSettingsAsync();
            }

            if (wasPlaying)
            {
                await ApplyResumeAsync();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Set Nvidia VSR scale failed");
            await RecoverPlaybackEnhancementsAsync();
        }
    }

    private async Task RestoreDecodeSettingsAsync()
    {
        if (Client is null)
        {
            return;
        }

        // 播放中不重配解码链：和「超分钉 gpu-api/hwdec」是同一个雷区——改 gpu-api/hwdec
        // 会让 mpv 重建输出/解码链，正在跑的画面与滤镜会被一起掀掉（设备丢失）。
        // 关超分时要「回到正常解码」这件事推迟到下一次进视频（创建期本来就会按 decodeType 重设），
        // 这里只记一行，说明为什么这一次没动.
        if (Player is { IsPlaybackInitialized: true } && !_mpvDeviceLost)
        {
            logger.LogInformation(
                "解码链恢复：当前正在播放，跳过运行期重配（避免重建输出链导致设备丢失）；下次进视频时按 decodeType={Decode} 生效",
                SettingsToolkit.ReadLocalSetting(SettingNames.PreferDecode, PreferDecodeType.Auto));
            return;
        }

        // 解码档位两连发（上下文 + 硬件解码）统一走收口：client 若已换代，两条都直接短路，
        // 不会出现「前一条下去、后一条撞空句柄」这种半截状态.
        var decodeType = SettingsToolkit.ReadLocalSetting(SettingNames.PreferDecode, PreferDecodeType.Auto);
        if (decodeType == PreferDecodeType.Auto)
        {
            await TryInvokeClientAsync(c => c.SetGpuContextAsync(GpuContextType.Auto), nameof(MpvClient.SetGpuContextAsync));
            await TryInvokeClientAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.Auto), nameof(MpvClient.SetHardwareDecodeAsync));
        }
        else if (decodeType == PreferDecodeType.D3D11)
        {
            await TryInvokeClientAsync(c => c.SetGpuContextAsync(GpuContextType.D3D11), nameof(MpvClient.SetGpuContextAsync));
            await TryInvokeClientAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.D3D11va), nameof(MpvClient.SetHardwareDecodeAsync));
        }
        else if (decodeType == PreferDecodeType.D3D12)
        {
            await TryInvokeClientAsync(c => c.SetGpuContextAsync(GpuContextType.D3D11), nameof(MpvClient.SetGpuContextAsync));
            await TryInvokeClientAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.D3D12vaCopy), nameof(MpvClient.SetHardwareDecodeAsync));
        }
        else if (decodeType == PreferDecodeType.NVDEC)
        {
            await TryInvokeClientAsync(c => c.SetGpuContextAsync(GpuContextType.D3D11), nameof(MpvClient.SetGpuContextAsync));
            await TryInvokeClientAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.Nvdec), nameof(MpvClient.SetHardwareDecodeAsync));
        }
        else if (decodeType == PreferDecodeType.Vulkan)
        {
            await TryInvokeClientAsync(c => c.SetGpuContextAsync(GpuContextType.WindowsVulkan), nameof(MpvClient.SetGpuContextAsync));
            await TryInvokeClientAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.Vulkan), nameof(MpvClient.SetHardwareDecodeAsync));
        }
        else if (decodeType == PreferDecodeType.Software)
        {
            await TryInvokeClientAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.None), nameof(MpvClient.SetHardwareDecodeAsync));
        }
    }

    internal async Task RecoverPlaybackEnhancementsAsync()
    {
        if (Client is null)
        {
            return;
        }

        var hasEnhancement = VsrScale != VsrScale.None
            || Anime4KMode != Anime4KMode.None
            || ArtCNNMode != ArtCNNMode.None
            || RavuMode != RavuMode.None
            || Nnedi3Mode != Nnedi3Mode.None;
        if (!hasEnhancement)
        {
            return;
        }

        try
        {
            // 只清当前会话，不动已保存的偏好，否则一次设备丢失就把用户的设置永久抹掉.
            Anime4KMode = Anime4KMode.None;
            ArtCNNMode = ArtCNNMode.None;
            RavuMode = RavuMode.None;
            Nnedi3Mode = Nnedi3Mode.None;
            VsrScale = VsrScale.None;
            IsEnhancementRecovered = true;
            CheckClearShaderEnabled();

            // 回退超分时，两个标志必须跟着复位：
            // 不复位的话 _vsrFilterLive 还留着 true、_appliedVsrScale 还是旧档位，
            // 下一次载入时 Methods.cs 的守卫会误判「已生效」直接跳过重放，
            // 用户开了超分却永远看不到超分（VoInitFailed 之后每集都这样）.
            var previouslyLive = _vsrFilterLive;
            var previousScale = _appliedVsrScale;
            _vsrFilterLive = false;
            _appliedVsrScale = VsrScale.None;

            if (previouslyLive)
            {
                await TryInvokeClientAsync(c => c.SetNvidiaVsrAsync(false), nameof(MpvClient.SetNvidiaVsrAsync));
                logger.LogWarning("超分滤镜：回退时已移除 @NVvsr（原档位 {Previous}），两个标志已复位", previousScale);
            }
            else
            {
                // 没挂过就别发 remove：mpv 会打 `Option vf-remove: item label @NVvsr not found`，纯噪音.
                logger.LogWarning("超分滤镜：回退时本就没挂（applied={Previous}），跳过 vf-remove，只复位标志", previousScale);
            }

            await TryInvokeClientAsync(c => c.SetShadersAsync([]), nameof(MpvClient.SetShadersAsync));
            await TryInvokeClientAsync(c => c.SetVideoOutputAsync(VideoOutputType.GpuNext), nameof(MpvClient.SetVideoOutputAsync));
            await RestoreDecodeSettingsAsync();
            logger.LogWarning("本次播放已临时回退着色器与超分辨率（设备异常），保存的偏好仍然保留");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Recover playback enhancements failed");
        }
    }

    /// <summary>
    /// 写播放增强设置；关闭「记住」时只清当前状态，不落盘.
    /// </summary>
    private void PersistEnhancement(BiliCopilot.UI.Models.Constants.SettingNames key, object value)
    {
        if (!SettingsToolkit.ReadLocalSetting(SettingNames.RememberPlaybackEnhancements, true))
        {
            return;
        }

        // 存字符串而不是枚举：SharedSettingsToolkit 内部走 JsonSerializer，裁剪构建里枚举可能写失败.
        SettingsToolkit.WriteLocalSetting(key, value.ToString() ?? string.Empty);
    }

    /// <summary>
    /// 读取播放增强设置（按字符串存，读不到就回落默认值）.
    /// </summary>
    /// <summary>
    /// 读取按字符串存的整数设置（gpu_id / 预处理高度这类）.
    /// </summary>
    private static int ReadEnhancementInt(SettingNames key, int defaultValue)
    {
        try
        {
            var raw = SettingsToolkit.ReadLocalSetting(key, string.Empty);
            return int.TryParse(raw, out var value) ? value : defaultValue;
        }
        catch (InvalidCastException)
        {
            try
            {
                return SettingsToolkit.ReadLocalSetting(key, defaultValue);
            }
            catch
            {
                return defaultValue;
            }
        }
    }

    private static T ReadEnhancement<T>(SettingNames key, T defaultValue)
        where T : struct, Enum
    {
        try
        {
            var raw = SettingsToolkit.ReadLocalSetting(key, string.Empty);
            return !string.IsNullOrEmpty(raw) && Enum.TryParse<T>(raw, true, out var value) ? value : defaultValue;
        }
        catch (InvalidCastException)
        {
            try
            {
                return SettingsToolkit.ReadLocalSetting(key, defaultValue);
            }
            catch
            {
                return defaultValue;
            }
        }
    }

    /// <summary>旧设置兼容：把旧的 Lite/Fast/Quality 归一到新的 FP16 显式档位.</summary>
    private static FrameInterpolationModel NormalizeFrameInterpolationModel(FrameInterpolationModel model)
        => model switch
        {
            FrameInterpolationModel.Lite or FrameInterpolationModel.Fast => FrameInterpolationModel.LiteFp16,
            FrameInterpolationModel.Quality => FrameInterpolationModel.QualityFp16,
            _ => model,
        };

    [RelayCommand]
    private async Task ClearShadersAsync()
    {
        if (Player is null)
        {
            return;
        }

        try
        {
            Anime4KMode = Anime4KMode.None;
            ArtCNNMode = ArtCNNMode.None;
            Nnedi3Mode = Nnedi3Mode.None;
            RavuMode = RavuMode.None;
            SettingsToolkit.WriteLocalSetting(SettingNames.Anime4KMode, Anime4KMode.None);
            SettingsToolkit.WriteLocalSetting(SettingNames.ArtCNNMode, ArtCNNMode.None);
            SettingsToolkit.WriteLocalSetting(SettingNames.Nnedi3Mode, Nnedi3Mode.None);
            SettingsToolkit.WriteLocalSetting(SettingNames.RavuMode, RavuMode.None);
            await ApplyShadersAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Clear shaders failed");
        }
    }

    private async Task ApplyShadersAsync()
    {
        if (Client is null || Player is null)
        {
            return;
        }

        var wasPlaying = Player.IsPlaying && Player.IsPlaybackInitialized;
        try
        {
            if (wasPlaying)
            {
                await ApplyPauseAsync();
            }

            await TryInvokeClientAsync(c => c.SetShadersAsync(GetCombinedShaders()), nameof(MpvClient.SetShadersAsync));
            CheckClearShaderEnabled();

            if (wasPlaying)
            {
                await ApplyResumeAsync();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Apply shaders failed");
            await RecoverPlaybackEnhancementsAsync();
        }
    }
}
