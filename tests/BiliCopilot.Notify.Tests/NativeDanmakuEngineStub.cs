// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// Notify.Tests 以 link 方式编译生产源码 <c>DanmakuJumpDetector.cs</c>，它会调用
/// <c>NativeDanmakuEngine.TryParseJumpTime</c>（t151 起把跳转时间解析下沉到了 Rust 引擎）。
/// 真引擎依赖 Win2D / 原生库，这个纯逻辑测试工程里放一个永远「没命中」的桩：
/// 让被测代码走托管的三条正则兜底，正是这个测试原先覆盖的语义.
/// </summary>
internal static class NativeDanmakuEngine
{
    /// <summary>
    /// 桩：返回 false，表示原生引擎没有解析出来（测试里始终走托管正则）.
    /// </summary>
    /// <param name="text">弹幕文本.</param>
    /// <param name="allowBare">是否允许裸时间戳.</param>
    /// <param name="seconds">解析出的秒数.</param>
    /// <returns>始终为 false.</returns>
    public static bool TryParseJumpTime(string text, bool allowBare, out double seconds)
    {
        _ = text;
        _ = allowBare;
        seconds = 0;
        return false;
    }
}
