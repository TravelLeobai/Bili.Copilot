// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 调整 mpv 画面区域：mpv 是播放器窗口的子窗口，直播面板展开时把它的宽度让出来，
/// 这样画面会整体缩到左边而不是被面板遮住。
/// <para>
/// t107：另外负责把 mpv 子窗口设成「点击穿透」（<c>WS_EX_TRANSPARENT</c>）。
/// mpv 拿到 <c>wid</c> 后自己建一个 <c>class=mpv</c> 的普通子窗口，而 XAML 岛（DesktopChildSiteBridge）
/// 建得比它早、在 z 序里比它低，所以视频一起来鼠标就全落在 mpv 上，XAML 侧的播放器交互面板
/// （左键播放/暂停、双击全屏、右键菜单、滚轮、拖拽）一个都收不到。
/// </para>
/// <para>
/// <b>代价（写死在这里，别当它没发生）</b>：设了穿透之后 mpv 收不到任何鼠标事件，
/// 它自带的 <c>--input-default-bindings</c>（左键 cycle-pause、右键菜单、滚轮调音量等）全部失效；
/// 播放器交互从此只走 XAML 面板。键盘（空格/方向键）不受影响 —— 那是窗口级输入，不走子窗口命中。
/// </para>
/// </summary>
internal static class MpvSurfaceService
{
    /// <summary>
    /// 直播面板展开时占掉的宽度（面板 360 + 收起条与间距）.
    /// </summary>
    public const int LivePanelWidth = 378;

    /// <summary>
    /// <c>WS_EX_TRANSPARENT</c>：窗口不参与命中测试，鼠标消息直接交给下层窗口.
    /// <para>
    /// 注意别和 <c>WM_NCHITTEST</c> 返回 <c>HTTRANSPARENT</c> 混为一谈：后者只在**同一线程**的窗口链上
    /// 往下递，mpv 的子窗口属于 mpv 自己的线程，答 HTTRANSPARENT 递不到 XAML 岛，必须用扩展样式。
    /// </para>
    /// </summary>
    private const nint WsExTransparent = 0x00000020;

    private const int SwpNoZOrder = 0x0004;
    private const int SwpNoActivate = 0x0010;
    private const int SwpNoMove = 0x0002;

    /// <summary>
    /// 按「右侧 + 底部」让位重新摆放 mpv 画面：窄窗时面板改成压在下面，画面缩到上半部分.
    /// </summary>
    /// <param name="playerWindow">播放器窗口句柄.</param>
    /// <param name="rightInsetDips">右侧让位（DIP）.</param>
    /// <param name="bottomInsetDips">底部让位（DIP）.</param>
    /// <param name="rasterizationScale">DPI 缩放.</param>
    public static void ApplyInset(IntPtr playerWindow, double rightInsetDips, double bottomInsetDips, double rasterizationScale = 1d)
    {
        if (playerWindow == IntPtr.Zero)
        {
            return;
        }

        var mpv = FindChildByClass(playerWindow, "mpv");
        if (mpv == IntPtr.Zero || !GetClientRect(playerWindow, out var rect))
        {
            return;
        }

        // 顺手保证穿透：布局/面板展开/全屏切换都会走到这里，client 换代重建出新窗口后
        // 第一次布局就会重新设上（幂等，已设过不再发 SetWindowLongPtr）.
        EnsureClickThroughOnWindow(mpv);

        var scale = rasterizationScale <= 0 ? 1d : rasterizationScale;
        var rightPx = (int)Math.Round(Math.Max(0, rightInsetDips) * scale);
        var bottomPx = (int)Math.Round(Math.Max(0, bottomInsetDips) * scale);
        var width = Math.Max(1, rect.Right - rect.Left - rightPx);
        var height = Math.Max(1, rect.Bottom - rect.Top - bottomPx);
        _ = SetWindowPos(mpv, IntPtr.Zero, 0, 0, width, height, SwpNoZOrder | SwpNoActivate | SwpNoMove);
    }

    /// <summary>
    /// 让播放器窗口里的 mpv 画面子窗口不参与命中测试，鼠标消息穿透到下面的 XAML 岛.
    /// <para>
    /// 幂等，可以随便多调：已经设过就直接返回（<c>SetWindowLongPtr</c> 会给窗口所属线程发
    /// <c>WM_STYLECHANGING</c>，没必要反复发）。找不到 mpv 子窗口时什么也不做
    /// （网页播放器、mpv 还没建出窗口、窗口已销毁都属于这种情况）.
    /// </para>
    /// </summary>
    /// <param name="playerWindow">播放器窗口句柄.</param>
    /// <returns>本次调用后 mpv 子窗口是否处于穿透状态（找不到窗口时为 false）.</returns>
    public static bool EnsureClickThrough(IntPtr playerWindow)
    {
        if (playerWindow == IntPtr.Zero)
        {
            return false;
        }

        var mpv = FindChildByClass(playerWindow, "mpv");
        return mpv != IntPtr.Zero && EnsureClickThroughOnWindow(mpv);
    }

    private static bool EnsureClickThroughOnWindow(IntPtr mpv)
    {
        var handle = new HWND(mpv);
        var exStyle = PInvoke.GetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        if ((exStyle & WsExTransparent) != 0)
        {
            // 已经设过：这是热路径（每次布局都调），别刷日志.
            return true;
        }

        var updated = PInvoke.SetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, exStyle | WsExTransparent);
        if ((updated & WsExTransparent) == 0)
        {
            // 失败也记一条：真机上如果穿透没生效，右键/左键问题会原样回来，这条是唯一的线索.
            Serilog.Log.Warning(
                "mpv 子窗口设点击穿透失败：hwnd={Hwnd:X} exStyle={Old:X} -> {New:X}",
                mpv.ToInt64(),
                (long)exStyle,
                (long)updated);
            return false;
        }

        Serilog.Log.Debug(
            "mpv 子窗口已设点击穿透（t107）：hwnd={Hwnd:X} exStyle={Old:X} -> {New:X}",
            mpv.ToInt64(),
            (long)exStyle,
            (long)updated);
        return true;
    }

    /// <summary>
    /// 按右侧让出的宽度重新摆放 mpv 画面.
    /// </summary>
    /// <param name="playerWindow">播放器窗口句柄.</param>
    /// <param name="rightInsetDips">右侧需要让出的 DIP，0 表示铺满.</param>
    /// <param name="rasterizationScale">DPI 缩放（1.0 = 100%）.</param>
    public static void ApplyRightInset(IntPtr playerWindow, double rightInsetDips, double rasterizationScale = 1d)
        => ApplyInset(playerWindow, rightInsetDips, 0, rasterizationScale);

    /// <summary>
    /// 找出播放器窗口里的 mpv 画面子窗口.
    /// <para>
    /// 原来取「第一个类名为 mpv 的子窗口」就返回。但 client 重建的那一瞬间可能同时存在两个 mpv core，
    /// 各自有一个 mpv 子窗口（t60 记录的「两 core 窗口归属未定义」），第一个未必是当前这一路，
    /// 可能是即将被回收的旧 core 的窗口——那样 SetWindowPos 会把画面摆到错误的窗口上。
    /// 这里枚举全部匹配项，优先取「可见且客户区非零」的**最后一个**（子窗口按 z 序枚举，新 core 的窗口在后），
    /// 一个可见的都没有时再退回最后一个匹配项，并把「同时存在多个」这件事记进日志，便于真机复核。
    /// </para>
    /// </summary>
    private static IntPtr FindChildByClass(IntPtr parent, string className)
    {
        var lastAny = IntPtr.Zero;
        var lastVisible = IntPtr.Zero;
        var count = 0;
        _ = EnumChildWindows(
            parent,
            (handle, _) =>
            {
                var buffer = new StringBuilder(64);
                _ = GetClassName(handle, buffer, buffer.Capacity);
                if (string.Equals(buffer.ToString(), className, StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                    lastAny = handle;
                    if (IsWindowVisible(handle) && GetClientRect(handle, out var rect) && rect.Right > 0 && rect.Bottom > 0)
                    {
                        lastVisible = handle;
                    }
                }

                return true;
            },
            IntPtr.Zero);

        if (count > 1)
        {
            Serilog.Log.Debug(
                "mpv 子窗口归属：窗口 {Parent:X} 下同时有 {Count} 个 mpv 子窗口，取 {Chosen}（visible={HasVisible}）",
                parent.ToInt64(),
                count,
                (lastVisible != IntPtr.Zero ? lastVisible : lastAny).ToInt64(),
                lastVisible != IntPtr.Zero);
        }

        return lastVisible != IntPtr.Zero ? lastVisible : lastAny;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int count);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int width, int height, int flags);
}
