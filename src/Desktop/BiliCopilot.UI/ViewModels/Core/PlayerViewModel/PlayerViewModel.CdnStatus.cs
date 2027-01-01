// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using BiliCopilot.UI.Models.Constants;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel.Core.Enums;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 把 CDN 优选的执行状态以弹幕形式显示在播放界面.
/// </summary>
/// <remarks>
/// 订阅走 <see cref="CdnStatusBus.AddListener"/>：总线只持有本实例的<b>弱引用</b>，
/// 所以这里不需要（也没有）退订路径 —— 播放器窗口关掉、VM 被丢弃之后，
/// 下一次广播会把这条弱引用清掉，不再调用、也不再钉住这个 VM.
/// （原来用的是 <c>CdnStatusBus.StatusReported += OnCdnStatusReported</c>：
/// 静态事件的强引用会把每个播放过的 VM 永久留住，并且让一条状态在所有历史 VM 上各跑一遍.
/// PlayerViewModel 是 AddTransient，每开一个播放器窗口就 new 一个，所以这个是实打实的进程级泄漏.）
/// </remarks>
public sealed partial class PlayerViewModel : IStatusListener
{
    private bool _isCdnStatusHooked;
    private (string? Owner, CdnPlayback Routes)? _pendingCdnSwitch;
    private int _bufferingVersion;

    internal bool CanSwitchCdnForRecovery => !_disposed && Player is { IsWebEngine: false } && !IsLive
        && _sourceResolver?.SelectedRoutes is { CanSwitch: true } routes
        && (routes.Unlocked || (CdnAccelerator.IsEnabled && CdnAccelerator.Mode != CdnReplaceMode.None
            && routes.Policy.Mode == CdnAccelerator.Mode));

    internal bool CanSwitchCdn => CanSwitchCdnForRecovery && !IsConnecting;

    internal string CurrentCdnSummary => _sourceResolver?.SelectedRoutes is { } routes
        ? routes.IsMuxed ? $"官方 MP4 音视频 · {CdnRoute.Host(routes.Video.Url)}"
            : $"视频 {CdnRoute.Host(routes.Video.Url)} · 音频 {CdnRoute.Host(routes.Audio.Url)}"
        : "暂无音视频选路结果";

    /// <summary>
    /// 视频轨当前 CDN 行（右键菜单分开显示，不再和音频挤在同一行）.
    /// </summary>
    internal string CurrentVideoCdnSummary => _sourceResolver?.SelectedRoutes is { } routes
        ? routes.IsMuxed
            ? $"视频 PCDN · 官方 MP4 · {CdnRoute.Host(routes.Video.Url)}"
            : $"视频 PCDN · {CdnRoute.Host(routes.Video.Url)}"
        : "视频 PCDN · 暂无选路结果";

    /// <summary>
    /// 音频轨当前 CDN 行.
    /// </summary>
    internal string CurrentAudioCdnSummary => _sourceResolver?.SelectedRoutes is { } routes
        ? routes.IsMuxed
            ? "音频 PCDN · 与视频同源"
            : $"音频 PCDN · {CdnRoute.Host(routes.Audio.Url)}"
        : "音频 PCDN · 暂无选路结果";

    private void LogCdnSelection(CdnPlayback? routes)
    {
        if (routes is null)
        {
            return;
        }

        var source = routes.IsMuxed ? "官方 MP4 回退" : routes.Unlocked ? "画质解锁优先" : routes.FromProxy ? "代理源" : "常规源";
        var mode = routes.Policy.Mode switch
        {
            CdnReplaceMode.All => "替换全部",
            CdnReplaceMode.ProxyOnly => "仅代理",
            CdnReplaceMode.PcdnOnly => "仅 PCDN",
            _ => "不替换",
        };
        var reason = $"{source} · {mode} · {(routes.Policy.Auto ? "自动" : "手动")}";
        if (routes.Unlocked)
        {
            reason += " · 画质解锁优先；打开失败时按备用候选换线";
        }
        RecordSessionLog(SessionCategoryCdn, $"视频轨 · {routes.Video.Summary}", $"{reason}\n{routes.Video.Detail}", isWarning: routes.IsMuxed);
        RecordSessionLog(SessionCategoryCdn, $"音频轨 · {routes.Audio.Summary}", $"{routes.AudioDetail}\n{reason}\n{routes.Audio.Detail}", isWarning: routes.IsMuxed);
        logger.LogInformation("CDN 取源 {Source} 视频轨 {Video} 音频轨 {Audio} {Quality}",
            source, routes.Video.Summary, routes.Audio.Summary, routes.AudioDetail);
    }

    internal async Task SwitchCdnAsync(bool automatic)
    {
        if (!CanSwitchCdnForRecovery || _pendingCdnSwitch is not null || _sourceResolver?.SelectedRoutes is not { } routes
            || (automatic && (_isCdnRotated || (!CdnAccelerator.StallRecovery && !routes.Unlocked))))
        {
            return;
        }

        _isCdnRotated = true;
        _pendingCdnSwitch = (_sourceResolver.ProxyOwnerKey, routes);
        try
        {
            await ReloadAtAsync(Player.Position);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CDN 换线失败");
            RecordSessionLog(SessionCategoryCdn, "CDN 换线失败", isError: true);
        }
        finally
        {
            _pendingCdnSwitch = null;
        }
    }

    private async Task CheckCdnBufferingAsync()
    {
        var version = Interlocked.Increment(ref _bufferingVersion);
        if (Player?.PlaybackState != MpvPlayerState.Buffering || _isCdnRotated || !CanSwitchCdn || !CdnAccelerator.StallRecovery)
        {
            return;
        }

        var generation = _mediaGeneration;
        var position = Player.Position;
        await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
        queue.TryEnqueue(async () =>
        {
            if (!_disposed && version == _bufferingVersion && generation == _mediaGeneration
                && Player?.PlaybackState == MpvPlayerState.Buffering && Math.Abs(Player.Position - position) < 0.5)
            {
                await SwitchCdnAsync(automatic: true);
            }
        });
    }


    /// <inheritdoc/>
    void IStatusListener.OnCdnStatus(string message)
    {
        // 已经销毁的 VM 不再往弹幕里写：广播可能落在 DisposeAsync 之后、GC 之前的那段窗口里.
        if (_disposed || IsLive || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        // 走弹幕通道，播放界面上直接滚一条出来（弹幕控件自己会回 UI 线程处理）.
        Danmaku.AddDanmaku($"【CDN】{message}");
        RecordSessionLog(SessionCategoryCdn, message);
    }

    private void HookCdnStatus()
    {
        if (_isCdnStatusHooked)
        {
            return;
        }

        _isCdnStatusHooked = true;
        CdnStatusBus.AddListener(this);
    }
}