// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Core;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.MpvKernel.Core;
using Richasy.MpvKernel.Core.Enums;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型：网页播放引擎相关逻辑.
/// </summary>
public sealed partial class PlayerViewModel
{
    private WebVideoPlayer? _webPlayer;
    private bool _forceWebFallback;
    private bool _mpvInitFailed;
    private bool _isFallbackInProgress;

    /// <summary>
    /// 是否使用网页播放器.
    /// </summary>
    internal bool IsWebEngine
        => SettingsToolkit.ReadLocalSetting(SettingNames.PlayerEngine, PlayerEngineType.Mpv) == PlayerEngineType.Web;

    /// <summary>
    /// 实际是否走网页播放器（含 mpv 失败后的自动回落）.
    /// </summary>
    internal bool UseWebEngine => IsWebEngine || _forceWebFallback;

    /// <summary>
    /// 播放失败后回落到网页播放器（Shaka）。
    /// </summary>
    /// <param name="resumePosition">要续播的位置，小于 1 秒视为从头.</param>
    internal async Task<bool> TryFallbackToWebEngineAsync(double resumePosition = 0)
    {
        if (IsWebEngine || _forceWebFallback || _isFallbackInProgress)
        {
            return false;
        }

        if (!SettingsToolkit.ReadLocalSetting(SettingNames.PlayerAutoFallback, true))
        {
            return false;
        }

        if (Window is null || Window.IsClosed || _sourceResolver is null)
        {
            return false;
        }

        _isFallbackInProgress = true;
        try
        {
            _webPlayer ??= CreateWebPlayer();
            Window.SetVideoHost(_webPlayer);

            var source = await _sourceResolver.GetSourceAsync();
            var videoUrl = source?.Url;
            var audioUrl = source?.Options?.AudioTracks?.FirstOrDefault();
            if (string.IsNullOrEmpty(videoUrl) && string.IsNullOrEmpty(audioUrl))
            {
                logger.LogWarning("回落到网页播放器失败：没有可用的音视频地址");
                return false;
            }

            _webPlayer.CookieString = this.Get<IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;

            // 回落前必须把 mpv 实例停掉并释放：它还占着音频设备，
            // 只换 PlayerSurface 的话网页播放器有画面但没声音（实测就是这个症状）.
            if (Player is not null)
            {
                Player.PropertyChanged -= OnPlayerPropertyChanged;
                if (Client is not null)
                {
                    await TryInvokeClientAsync(c => c.PauseAsync(), nameof(MpvClient.PauseAsync));
                    await TryInvokeClientAsync(c => c.StopAsync(), nameof(MpvClient.StopAsync));
                }

                // t94：`Player.DisposeAsync()` 内部就是 mpv_destroy。t81 真机两次崩溃（21:37 / 21:42）
                // 都发生在「播放失败 → 这里回落网页播放器」这条路上：错误回调里放的 seek/replay
                // 还在线程池里跑，句柄已经被销毁 → 原生 c0000005。所以先关闸再等在飞的调用返回。
                BumpClientGeneration("回落网页播放器");
                if (!await QuiesceKernelAsync("回落网页播放器"))
                {
                    // 排不空就别拆：拆了就是拿进程赌。放弃这次回落（用户看到错误页），保住进程.
                    logger.LogError("回落到网页播放器前 mpv 排空超时：放弃本次回落，保留 mpv 实例（避免撞悬空句柄）");
                    Player.PropertyChanged += OnPlayerPropertyChanged;
                    ErrorMessage = "播放器卡住了，已停止释放流程；请重开播放窗口";
                    return false;
                }

                try
                {
                    await Player.DisposeAsync();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "回落网页播放器时释放 mpv 实例失败");
                }

                Player = null;
                await Task.Delay(200);
            }

            Player = new PlayerSurface(_webPlayer);
            Player.PropertyChanged += OnPlayerPropertyChanged;
            _forceWebFallback = true;

            var volume = BiliCopilot.UI.Services.Media.PlayerVolumeDefaults.Read();
            var rate = NormalizePlaybackRate(SettingsToolkit.ReadLocalSetting(SettingNames.PlayerSpeed, 1d));
            Player.UpdateWebVolume(volume);
            Player.UpdateWebRate(rate);

            await _webPlayer.LoadAsync(videoUrl, audioUrl);
            await _webPlayer.SetVolumeAsync(volume);
            await _webPlayer.SetRateAsync(rate);

            if (resumePosition > 1)
            {
                await _webPlayer.SeekAsync(resumePosition);
            }

            logger.LogInformation("mpv 播放失败，已回落到网页播放器，位置 {Position:F1} 秒", resumePosition);
            return true;
        }
        catch (ObjectDisposedException ex)
        {
            logger.LogWarning(ex, "回落到网页播放器时 WebView2 已关闭，跳过本次回落");
            _forceWebFallback = false;
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "回落到网页播放器失败");
            _forceWebFallback = false;
            return false;
        }
        finally
        {
            _isFallbackInProgress = false;
        }
    }

    /// <summary>
    /// 用网页播放器初始化播放界面.
    /// </summary>
    internal async Task InitializeWebEngineAsync()
    {
        if (Window is null || Window.IsClosed)
        {
            return;
        }

        _webPlayer ??= CreateWebPlayer();
        Window.SetVideoHost(_webPlayer);

        if (Player is null || !Player.IsWebEngine)
        {
            Player = new PlayerSurface(_webPlayer);
            Player.PropertyChanged += OnPlayerPropertyChanged;
        }

        await _webPlayer.LoadAsync(null, null);
    }

    /// <summary>
    /// 用网页播放器载入当前媒体的音视频地址.
    /// </summary>
    internal async Task LoadWebMediaAsync()
    {
        if (_webPlayer is null || _sourceResolver is null)
        {
            return;
        }

        var source = await _sourceResolver.GetSourceAsync();
        var videoUrl = source?.Url;
        var audioUrl = source?.Options?.AudioTracks?.FirstOrDefault();
        if (string.IsNullOrEmpty(videoUrl) && string.IsNullOrEmpty(audioUrl))
        {
            ErrorMessage = "没有拿到可用的播放地址.";
            return;
        }

        _webPlayer.CookieString = this.Get<IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
        Player?.ResetWebPlayback();
        var volume = BiliCopilot.UI.Services.Media.PlayerVolumeDefaults.Read();
        var speed = NormalizePlaybackRate(SettingsToolkit.ReadLocalSetting(SettingNames.PlayerSpeed, 1d));
        Player?.UpdateWebVolume(volume);
        Player?.UpdateWebRate(speed);
        await _webPlayer.LoadAsync(videoUrl, audioUrl);
        await _webPlayer.SetVolumeAsync(volume);
        await _webPlayer.SetRateAsync(speed);
    }

    /// <summary>
    /// 停止网页播放.
    /// </summary>
    internal void StopWebPlayback()
    {
        if (_webPlayer is null)
        {
            return;
        }

        _ = _webPlayer.PauseAsync();
        Player?.UpdateWebState(MpvPlayerState.Idle);
    }

    private WebVideoPlayer CreateWebPlayer()
    {
        var player = new WebVideoPlayer();
        player.PositionChanged += OnWebPositionChanged;
        player.MediaLoaded += OnWebMediaLoaded;
        player.MediaEnded += OnWebMediaEnded;
        player.PlaybackStateChanged += OnWebPlaybackStateChanged;
        player.PlaybackFailed += OnWebPlaybackFailed;
        player.EngineReady += OnWebEngineReady;
        return player;
    }

    private void OnWebPositionChanged(object? sender, double position)
    {
        Player?.UpdateWebPosition(position);
    }

    private void OnWebMediaLoaded(object? sender, double duration)
    {
        Player?.UpdateWebDuration(duration);
        Player?.UpdateWebState(MpvPlayerState.Playing);
    }

    private void OnWebMediaEnded(object? sender, EventArgs e)
    {
        Player?.UpdateWebState(MpvPlayerState.End);
        IsEnd = true;
    }

    private void OnWebPlaybackStateChanged(object? sender, string state)
    {
        var mapped = state switch
        {
            "playing" => MpvPlayerState.Playing,
            "paused" => MpvPlayerState.Paused,
            "buffering" => MpvPlayerState.Buffering,
            "end" => MpvPlayerState.End,
            _ => Player?.PlaybackState ?? MpvPlayerState.Idle,
        };

        Player?.UpdateWebState(mapped);
    }

    private void OnWebEngineReady(object? sender, string info)
        => logger.LogInformation("网页播放器就绪：{Info}", info);

    private void OnWebPlaybackFailed(object? sender, string message)
    {
        ErrorMessage = message;
    }

    private async Task ApplyVolumeAsync(double volume)
    {
        if (Player is null)
        {
            return;
        }

        if (UseWebEngine && _webPlayer is not null)
        {
            Player?.UpdateWebVolume(volume);
            await _webPlayer.SetVolumeAsync(volume);
            return;
        }

        await TryInvokeClientAsync(c => c.SetVolumeAsync(volume), nameof(MpvClient.SetVolumeAsync));
    }

    private async Task ApplySpeedAsync(double speed)
    {
        // 入口拒绝非有限/非正值（异常回到 1.0），保留合法用户倍速.
        speed = NormalizePlaybackRate(speed);
        if (Player is null)
        {
            return;
        }

        if (UseWebEngine && _webPlayer is not null)
        {
            Player?.UpdateWebRate(speed);
            await _webPlayer.SetRateAsync(speed);
            return;
        }

        await TryInvokeClientAsync(c => c.SetSpeedAsync(speed), nameof(MpvClient.SetSpeedAsync));
    }

    private async Task ApplySeekAsync(double position)
    {
        if (Player is null)
        {
            return;
        }

        if (UseWebEngine && _webPlayer is not null)
        {
            await _webPlayer.SeekAsync(position);
            return;
        }

        await TryInvokeClientAsync(c => c.SetCurrentPositionAsync(position), nameof(MpvClient.SetCurrentPositionAsync));
    }

    private async Task ApplyPauseAsync()
    {
        // 重建期间 Player 会被短暂置空：这时候按播放/暂停不能直接摸 Client，
        // 否则就是在没有视频输出的 client 上操作，实测崩在原生层.
        if (Player is null)
        {
            return;
        }

        if (UseWebEngine && _webPlayer is not null)
        {
            await _webPlayer.PauseAsync();
            return;
        }

        await TryInvokeClientAsync(c => c.PauseAsync(), nameof(MpvClient.PauseAsync));
    }

    private async Task ApplyResumeAsync()
    {
        if (Player is null)
        {
            return;
        }

        if (UseWebEngine && _webPlayer is not null)
        {
            await _webPlayer.ResumeAsync();
            return;
        }

        await TryInvokeClientAsync(c => c.ResumeAsync(), nameof(MpvClient.ResumeAsync));
    }

    private async Task ApplyFullScreenAsync(bool isFullScreen)
    {
        if (UseWebEngine)
        {
            Player?.UpdateWebFullScreen(isFullScreen);
            if (isFullScreen)
            {
                Window?.EnterFullScreen();
            }
            else
            {
                Window?.ExitFullScreen();
            }

            return;
        }

        await TryInvokeClientAsync(c => c.SetFullScreenStateAsync(isFullScreen), nameof(MpvClient.SetFullScreenStateAsync));
    }

    private async Task ApplyCompactOverlayAsync(bool isCompactOverlay)
    {
        if (UseWebEngine)
        {
            Player?.UpdateWebCompactOverlay(isCompactOverlay);
            if (isCompactOverlay)
            {
                Window?.EnterCompactOverlay();
            }
            else
            {
                Window?.ExitCompactOverlay();
            }

            return;
        }

        await TryInvokeClientAsync(c => c.SetCompactOverlayStateAsync(isCompactOverlay), nameof(MpvClient.SetCompactOverlayStateAsync));
    }
}

