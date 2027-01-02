// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Models;

/// <summary>
/// 累计实际播放时间，忽略暂停、缓冲和跳转产生的进度变化.
/// </summary>
public sealed class PlaybackWatchTracker
{
    private double? _position;
    private TimeSpan _timestamp;
    private bool _wasPlaying;
    private double _watchedSeconds;
    private double _watchedContentSeconds;

    /// <summary>
    /// 当前媒体累计实际观看墙钟秒数（忽略暂停、缓冲、跳转带来的进度变化）.
    /// </summary>
    public double WatchedSeconds => _watchedSeconds;

    /// <summary>
    /// 当前媒体累计播放过的内容时长（按视频时间轴推进量累计，倍速观看时仍可正确算出完成度）.
    /// </summary>
    public double WatchedContentSeconds => _watchedContentSeconds;

    /// <summary>
    /// 本次实际开始观看的媒体时间位置（秒）.
    /// </summary>
    public double? WatchedStartSeconds { get; private set; }

    /// <summary>
    /// 本次最后一个实际播放到的媒体时间位置（秒）.
    /// </summary>
    public double? WatchedEndSeconds { get; private set; }

    /// <summary>
    /// 记录一次播放状态，返回是否已实际观看超过一分钟.
    /// </summary>
    public bool Observe(double position, TimeSpan timestamp, bool isPlaying, double rate)
    {
        var elapsed = (timestamp - _timestamp).TotalSeconds;
        var delta = position - (_position ?? position);
        if (_wasPlaying && isPlaying && elapsed > 0 && elapsed < 5 && rate > 0
            && delta > 0 && delta <= Math.Max(2, elapsed * rate * 1.5))
        {
            var wallPlayed = Math.Min(elapsed, delta / rate);
            _watchedSeconds += wallPlayed;
            _watchedContentSeconds += Math.Min(delta, elapsed * rate);
            WatchedStartSeconds ??= Math.Max(0d, _position ?? position);
            WatchedEndSeconds = Math.Max(0d, position);
        }

        _position = position;
        _timestamp = timestamp;
        _wasPlaying = isPlaying;
        return _watchedSeconds > 60;
    }
}
