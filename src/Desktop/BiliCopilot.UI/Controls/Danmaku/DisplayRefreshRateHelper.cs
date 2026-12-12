// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.InteropServices;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 读「窗口所在那块显示器」当前的刷新率.
/// <para>
/// 为什么要它：Win2D 的 <c>CanvasAnimatedControl</c> 默认按 1/60 秒一步推进画布时钟
/// （<c>TargetElapsedTime</c>），在 120/144Hz 屏上每帧要等两三次屏幕刷新才挪一格，看起来就是
/// 「一跳一跳」。把步长设成显示器周期，弹幕才会按屏幕帧平滑移动——这是上游 ea18e16 的做法；
/// 本仓的弹幕内核走 NuGet 包（<c>Danmaku.Legacy</c> 0.0.1-preview6），包内 <c>SetRefreshRate</c>
/// 把读数卡在 <c>fps &lt;= 120</c>，144Hz 屏上会静默不生效，所以改由面板直接设置画布步长。
/// </para>
/// <para>
/// 只读系统显示设置，不改变任何显示器状态；拿不到就回落到 60Hz（= 改动前的行为）.
/// </para>
/// </summary>
internal static unsafe partial class DisplayRefreshRateHelper
{
    /// <summary>MONITOR_DEFAULTTONEAREST：窗口跨屏时取最近的那块，而不是主屏.</summary>
    private const uint MonitorDefaultToNearest = 2;

    /// <summary>ENUM_CURRENT_SETTINGS：读显示器<i>当前</i>模式，不是它支持的模式列表.</summary>
    private const uint EnumCurrentSettings = uint.MaxValue;

    private const int DefaultRefreshRate = 60;

    /// <summary>刷新率的合理区间：低于 24 或高于 480 的读数一定是异常值.</summary>
    private const int MinRefreshRate = 24;

    private const int MaxRefreshRate = 480;

    /// <summary>
    /// 读窗口所在显示器的刷新率.
    /// </summary>
    /// <param name="hwnd">窗口句柄；传 0 时返回默认 60.</param>
    /// <returns>刷新率（Hz），读数异常时回落 60.</returns>
    internal static int GetRefreshRate(nint hwnd)
    {
        if (hwnd == 0)
        {
            return DefaultRefreshRate;
        }

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == 0)
        {
            return DefaultRefreshRate;
        }

        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        if (!GetMonitorInfoW(monitor, &info))
        {
            return DefaultRefreshRate;
        }

        var mode = new DisplayMode { Size = (ushort)sizeof(DisplayMode) };
        if (!EnumDisplaySettingsW(info.DeviceName, EnumCurrentSettings, &mode)
            || mode.DisplayFrequency <= 1)
        {
            return DefaultRefreshRate;
        }

        return (int)Math.Clamp(mode.DisplayFrequency, MinRefreshRate, MaxRefreshRate);
    }

    // 下面两个都是定长原生结构。只投影用到的字段，其余字节留给系统填；因为系统会校验 cbSize/dmSize
    // 必须等于真结构大小，所以用 Explicit 布局把大小和偏移钉死，而不是照抄字段顺序让编译器排。
    //
    // MONITORINFOEXW = MONITORINFO(40) + szDevice[32]:
    //   cbSize(4) + rcMonitor(16) + rcWork(16) + dwFlags(4) = 40，设备名从 +40 起，整结构 104.
    // 实测：cbSize 给 100 时 GetMonitorInfoW 返回 FALSE/ERROR_INVALID_PARAMETER(87)，给 104 才拿到
    // "\\.\DISPLAY4" 这种设备名。
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    private struct MonitorInfo
    {
        [FieldOffset(0)]
        internal uint Size;

        [FieldOffset(40)]
        internal fixed char DeviceName[32];
    }

    // DEVMODEW（V1 起字段位置不变）：dmSize 在 +68，dmDisplayFrequency 在 +184，整结构 220.
    // 实测：驱动回报的 dmSize 可能只有 188（老 V1 版本），但 dmDisplayFrequency 的偏移在两者里相同.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)]
        internal ushort Size;

        [FieldOffset(184)]
        internal uint DisplayFrequency;
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint MonitorFromWindow(nint hwnd, uint flags);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint monitor, MonitorInfo* info);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumDisplaySettingsW(char* deviceName, uint modeNumber, DisplayMode* mode);
}
