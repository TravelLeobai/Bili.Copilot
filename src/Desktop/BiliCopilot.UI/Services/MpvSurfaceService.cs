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
internal static partial class MpvSurfaceService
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
        // 第一次布局就会重新设上（幂等，已设过不再发 SetWindowLongPtr）。
        // 这里刻意用「所有 mpv 子窗口」，而不是上面选中的那一个：换代瞬间可能有两个窗口同时活着.
        _ = EnsureClickThrough(playerWindow);

        var scale = rasterizationScale <= 0 ? 1d : rasterizationScale;
        var rightPx = (int)Math.Round(Math.Max(0, rightInsetDips) * scale);
        var bottomPx = (int)Math.Round(Math.Max(0, bottomInsetDips) * scale);
        var width = Math.Max(1, rect.Right - rect.Left - rightPx);
        var height = Math.Max(1, rect.Bottom - rect.Top - bottomPx);
        _ = SetWindowPos(mpv, IntPtr.Zero, 0, 0, width, height, SwpNoZOrder | SwpNoActivate | SwpNoMove);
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
    /// 让播放器窗口里**所有** mpv 画面子窗口不参与命中测试，鼠标消息穿透到下面的 XAML 岛.
    /// <para>
    /// 为什么是「所有」：client 换代/重建的瞬间会同时存在两个 mpv core、各有一个 <c>class=mpv</c> 窗口
    /// （t60 记录过）。只设当前选中的那一个，另一个仍然铺在上面吃鼠标，症状就是「设置了等于没设置」。
    /// </para>
    /// <para>
    /// 幂等：逐个先读 exStyle，已带 <c>WS_EX_TRANSPARENT</c> 的直接跳过。
    /// </para>
    /// </summary>
    /// <param name="playerWindow">播放器窗口句柄.</param>
    /// <returns>是否所有找到的 mpv 子窗口都处于穿透状态（一个都没找到时为 false）.</returns>
    public static bool EnsureClickThrough(IntPtr playerWindow)
    {
        if (playerWindow == IntPtr.Zero)
        {
            return false;
        }

        var children = FindChildrenByClass(playerWindow, "mpv");
        if (children.Count == 0)
        {
            return false;
        }

        var all = true;
        foreach (var child in children)
        {
            all &= EnsureClickThroughOnWindow(child);
        }

        return all;
    }

    /// <summary>
    /// 给单个 mpv 子窗口设穿透，并**读回校验**。
    /// <para>
    /// 这里踩过一个坑（t107 真机日志 <c>exStyle=4 -&gt; 4</c>）：<c>SetWindowLongPtr</c> 返回的是**改之前**的值，
    /// 不是改之后的值。旧写法拿返回值当「改后样式」判断，于是写入成功也会被判成失败、记一条误导性的
    /// <c>[WRN] 设点击穿透失败</c>。现在一律写入后重新 <c>GetWindowLongPtr</c> 读回，并把
    /// 改前/改后/返回值/GetLastError/类名/IsWindow 一起打进日志 —— 下一轮不用再猜。
    /// </para>
    /// </summary>
    private static bool EnsureClickThroughOnWindow(IntPtr mpv)
    {
        if (mpv == IntPtr.Zero)
        {
            return false;
        }

        var live = IsWindow(mpv);
        var className = ReadClassName(mpv);
        if (!live)
        {
            Serilog.Log.Warning(
                "mpv 子窗口设点击穿透跳过：hwnd={Hwnd:X} 已不是有效窗口（class={Class}，多半是换代后被销毁的旧 core）",
                mpv.ToInt64(),
                className);
            return false;
        }

        var handle = new HWND(mpv);
        var before = PInvoke.GetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        if ((before & WsExTransparent) != 0)
        {
            // 已经设过：这是热路径（每次布局都调），别刷日志.
            return true;
        }

        Marshal.SetLastPInvokeError(0);
        var previous = PInvoke.SetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, before | WsExTransparent);
        var lastError = Marshal.GetLastWin32Error();

        // 关键：读回校验。SetWindowLongPtr 的返回值是「改之前」的值，不能拿来判断成败.
        var after = PInvoke.GetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        if ((after & WsExTransparent) != 0)
        {
            Serilog.Log.Information(
                "mpv 子窗口已设点击穿透：hwnd={Hwnd:X} class={Class} exStyle {Before:X} -> {After:X}（SetWindowLongPtr 返回旧值 {Previous:X}，GetLastError={LastError}）",
                mpv.ToInt64(),
                className,
                (long)before,
                (long)after,
                (long)previous,
                lastError);
            return true;
        }

        Serilog.Log.Warning(
            "mpv 子窗口设点击穿透未生效：hwnd={Hwnd:X} class={Class} IsWindow={Live} exStyle {Before:X} -> {After:X}（SetWindowLongPtr 返回 {Previous:X}，GetLastError={LastError}，目标位=0x20）",
            mpv.ToInt64(),
            className,
            live,
            (long)before,
            (long)after,
            (long)previous,
            lastError);
        return false;
    }

    private static string ReadClassName(IntPtr hwnd)
    {
        var buffer = new StringBuilder(64);
        _ = GetClassName(hwnd, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private static List<IntPtr> FindChildrenByClass(IntPtr parent, string className)
    {
        var result = new List<IntPtr>(2);

        // 回调委托必须用局部变量显式持有，并在 P/Invoke 返回后再 GC.KeepAlive：
        // EnumChildWindows 在**本次同步调用内**回调这个委托，若委托只以临时 lambda 形式出现，
        // 后面没有任何人引用它 —— 托管对象在调用进行中就可能被回收，native 侧回调到已回收的 thunk
        // 就是访问冲突（回调生命周期，t126）.
        EnumChildProc callback = (handle, _) =>
        {
            if (string.Equals(ReadClassName(handle), className, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(handle);
            }

            return true;
        };

        _ = EnumChildWindows(parent, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return result;
    }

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

        // 同 FindChildrenByClass：委托用局部变量显式持有 + 调用后 GC.KeepAlive，保证同步回调期间不被回收.
        EnumChildProc callback = (handle, _) =>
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
        };

        _ = EnumChildWindows(parent, callback, IntPtr.Zero);
        GC.KeepAlive(callback);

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

    // t126：这里保留 [DllImport]（不是漏迁）。[LibraryImport] 不支持「托管委托直接作回调参数」
    // （EnumChildWindows 的 EnumChildProc）和 StringBuilder 输出串（GetClassName，需手改 char* + 固定缓冲）；
    // 按 SYSLIB1054 的判据，这两种签名留在 [DllImport] 并在此说明原因.
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc callback, IntPtr lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int count);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(IntPtr hWnd, out Rect rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int width, int height, int flags);
}
