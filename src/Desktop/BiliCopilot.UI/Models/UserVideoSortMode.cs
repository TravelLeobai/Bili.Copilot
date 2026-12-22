// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Models;

/// <summary>
/// 用户空间视频页排序方式.
/// </summary>
public enum UserVideoSortMode
{
    /// <summary>
    /// 按发布时间倒序（原有动态 feed 逻辑）.
    /// </summary>
    Time,

    /// <summary>
    /// 按播放量（热度）排序.
    /// </summary>
    Hot,
}
