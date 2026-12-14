// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 弹幕播放时钟：用「最近一次真实播放位置 + 高精度单调时钟」推导当前时间.
/// <para>
/// 为什么需要它：mpv 的位置属性是**事件式**推送的（约 20~60 次/秒，且原来被截成整秒），
/// 弹幕库拿到时间才决定位置。直接用事件值当每帧时间，240Hz 屏上就是「一秒跳一格」或
/// 「每帧走固定步长」。这里把位置锚在真实播放时间上，两帧之间用 <see cref="System.Diagnostics.Stopwatch"/>
/// 外推，新位置到达时重新锚定（漂移在下一条事件就被拉回）.
/// </para>
/// <para>
/// 计时只依赖 <see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>（单调、不受系统时钟调整影响），
/// 不读 mpv 属性、不起定时器、不忙等；每帧只做两次乘加.
/// </para>
/// </summary>
internal sealed class DanmakuPlaybackClock
{
    private long _anchorTicks;
    private double _anchorMs;
    private double _rate = 1d;
    private bool _paused;
    private bool _hasAnchor;

    /// <summary>Gets 是否已经收到过位置（没锚点时 <see cref="Now"/> 返回 NaN，调用方应忽略）.</summary>
    public bool HasAnchor => _hasAnchor;

    /// <summary>Gets 最近一次锚点的位置（毫秒）.</summary>
    public double AnchorMs => _anchorMs;

    /// <summary>
    /// 用一条真实播放位置重新锚定.
    /// </summary>
    /// <param name="positionMs">播放位置（毫秒）.</param>
    /// <param name="playbackRate">当前播放倍速（1 表示常速）.</param>
    /// <returns>本次锚定是否视为一次「跳变」（Seek/换集），调用方据此重置渲染窗口.</returns>
    public bool Anchor(double positionMs, double playbackRate = 1d)
    {
        var jump = _hasAnchor
            && (!_paused || Math.Abs(positionMs - ExpectedMs()) > 400d);
        _anchorMs = Math.Max(0d, positionMs);
        _anchorTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _rate = playbackRate > 0.01 && double.IsFinite(playbackRate) ? playbackRate : 1d;
        _hasAnchor = true;
        return jump;
    }

    /// <summary>暂停：之后 <see cref="Now"/> 恒定等于锚点，不随时间漂移.</summary>
    public void Pause()
    {
        if (_paused)
        {
            return;
        }

        _anchorMs = Now();
        _anchorTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _paused = true;
    }

    /// <summary>恢复：从当前（冻结的）位置重新起算，不产生跳变.</summary>
    public void Resume()
    {
        if (!_paused)
        {
            return;
        }

        _anchorTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _paused = false;
    }

    /// <summary>清空时钟（换视频/关闭弹幕）.</summary>
    public void Reset()
    {
        _hasAnchor = false;
        _anchorMs = 0d;
        _paused = false;
    }

    /// <summary>
    /// 当前推导出的播放位置（毫秒）；还没锚定时是 <see cref="double.NaN"/>.
    /// </summary>
    /// <returns>毫秒.</returns>
    public double Now()
    {
        if (!_hasAnchor)
        {
            return double.NaN;
        }

        if (_paused)
        {
            return _anchorMs;
        }

        var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _anchorTicks) * 1000d
            / System.Diagnostics.Stopwatch.Frequency;
        return _anchorMs + (elapsedMs * _rate);
    }

    /// <summary>按当前速率外推到此刻（锚定前判断用）.</summary>
    private double ExpectedMs()
    {
        if (_paused)
        {
            return _anchorMs;
        }

        var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _anchorTicks) * 1000d
            / System.Diagnostics.Stopwatch.Frequency;
        return _anchorMs + (elapsedMs * _rate);
    }
}
