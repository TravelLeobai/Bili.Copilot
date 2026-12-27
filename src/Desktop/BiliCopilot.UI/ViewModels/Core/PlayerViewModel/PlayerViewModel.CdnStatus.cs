// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;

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