# t107 审计：播放器画面右键不弹菜单（hit-test / 护栏 双层）

只读审计（未改任何源码），基线：`bili-copilot-v2` master `8d6337a`，工作区 35 个未提交改动（含 `Services/MpvSurfaceService.cs`，**属于别人在改**）。
证据来源：仓库代码 + `git log/show` + Dev 包 `LocalState\Logger\log-*.txt` 原文 + verify-e 的 `tools/smoke-results/20261212-2305-t53-118/` + 反编译 `E:\build-temp-dsh\decompiled-mpv57\MpvClient.cs` + 我在本机对运行中主壳窗口做的 Win32 层次实测。

## 0. 结论先说（三点，其中前两点与任务前提不一致）

1. **「面板收不到 IsRightButtonPressed」不成立（至少不是恒定的）**：本机日志里有直接的原文反证 —— 面板的右键分支**跑过**（见 §2）。所以把根因写成「mpv 子窗口吃掉 hit-test → 面板收不到右键」会引导出错误的修法。
2. **任务给的修法①（面板设非 null 透明刷）不适用**：面板根 Grid 里本来就有一块铺满的 `Fill="Transparent"` Rectangle（`PlayerInteractivePanel.xaml:517-521`），Transparent 画刷在 XAML 里**参与**命中。这条改了不会有任何效果。
3. **当前"点了没反应"的直接原因是护栏**（`PlayerInteractivePanel.xaml.cs:188-190`），它在三种状态下静默不弹并只写一行 INF；而"视频渲染起来之后点不到面板"是**第二个独立问题**（原生子窗口压在 XAML 岛上面）。修一个不修另一个，功能仍然回不来。

## 1. 谁盖住谁（结构性证据）

- mpv 的窗口**不是本项目创建的**：内核只把 `wid` 交给 mpv —— 反编译 `MpvClient.cs:837-841`：
  ```csharp
  if (options.WindowHandle.HasValue) {
      MpvNode node = new MpvNode(((IntPtr)options.WindowHandle.Value).ToInt64());
      await Task.Run(() => errorCode = MpvNative.SetOption(_handle, "wid", MpvFormat.Int64, ref node));
  }
  ```
  mpv 拿到父 HWND 后自己在里面创建一个 `class="mpv"` 的**普通子窗口**。
- 全仓没有任何地方给这个窗口设过度样式：`grep WS_EX_TRANSPARENT|WS_EX_LAYERED|GWL_EXSTYLE|SetWindowLong` 只有一处命中 —— `PlayerWindow.cs:504` 的 `GetWindowLong(GWL_EXSTYLE)`（读 TOPMOST，只读不写）。`MpvSurfaceService` 只做 `SetWindowPos(..., SWP_NOZORDER)` 改尺寸（`MpvSurfaceService.cs:48`），**不动 z 序**。
- XAML 侧：`PlayerWindow.cs:55-57` 构造时 `new DesktopWindowXamlSource()` + `Initialize(_rootWindow.Id)`，岛屿是同一父 HWND 下的 `Microsoft.UI.Content.DesktopChildSiteBridge` 子窗口。我本机实测（主壳 PID 37076，client 1229×693）：
  ```
  hwnd=24124522 class=Microsoft.UI.Content.DesktopChildSiteBridge  rect=81,26 1229x693  exStyle=0x00200000
  ```
  → 岛屿**铺满客户区**，且它在 mpv 子窗口之前创建；Win32 子窗口 z 序里后建在上 → mpv 压在岛屿之上。
  verify-e 的玩家窗口 dump 与此一致（`20261212-2305-t53-118/SUMMARY-t53-118.md:19`：bridge 与 `mpv` 子窗口 1898×1129 并列，mpv 几乎铺满）。

**结论**：只要 mpv 的子窗口铺开了，「鼠标消息根本到不了 XAML」是肯定的——这层是真的。

## 2. 反证：面板收到过右键（日志原文）

`PlayerInteractivePanel.xaml.cs:180-217`：只有 `OnPointerReleased` 走到 `_isRightButton` 分支，才会打下面这行。
Dev 包 `LocalState\Logger\log-2026-12-12.txt` 原文：

```
2026-12-12 21:27:17.126 [INF] 播放器右键菜单跳过：连接中=true 已初始化=false client已释放=false
2026-12-12 21:27:20.972 [INF] 播放器右键菜单跳过：连接中=true 已初始化=false client已释放=false
```

同一行在历史日志里的分布（`Select-String '播放器右键菜单跳过'`）：
12-01 ×2、12-06 ×1、12-08 ×1、12-09 ×3、12-12 ×2 —— 三种原因都出现过：
`连接中`、`已初始化=false`、`client已释放=true`。

所以：**面板能收到右键**（`_isRightButton` 真的被置过 true），只是被护栏挡下。

而 verify-e 在 23:05–23:10 的 5 点扫描（`20261212-2305-t53-118/SUMMARY-t53-118.md:18`）在日志里**一条都没有** → 那 5 次点击没有到面板。
两个观测拼起来只有一个自洽解释：**输入归属是状态相关的**——视频没起/窗口没铺开时点击落在 XAML（面板收到）；播放起来后 mpv 子窗口铺满，点击落在 mpv 上（面板收不到）。

## 3. 回归定位（对任务前提的更正）

- **护栏的引入点找到了**：`git show 8ae78c7`（2026-11-30 04:45，`fix(player): … 给右键菜单与失效 client 加防崩护栏`）就是加 `canShowMenu` 那段的那次提交（面板 +51/−?，同提交还改了 `MpvLogWatcher.cs`/`PlayerViewModel.cs`）。从这天起，「连接中 / 未初始化 / client 已释放」三种状态下右键都是**静默无反应**（只有 INF 日志）。
- **「mpv 何时开始盖住面板」这个问法本身要更正**：`git log -S IsRightButtonPressed` 只命中 `3039480`（加进面板的那次）；12-01 之后动过玩家窗口/输入相关文件的提交只有 `7397079`（12-01，`PlayerControlBase`→`ReattachAwareControlBase`，**只改 Loaded/Unloaded 语义，不碰命中与层次**）、`e00e42f`（12-12 22:17，属性面板两列）、`dc5c6cc`（12-12 22:52，句柄闸门）。**没有任何一次提交把 mpv 抬上去**——它是「mpv 自己建子窗口 + 建得比岛屿晚」这个固有顺序，一直都在。
- 那 t13/t55 为什么成功过？最可能的解释是**点在了 mpv 还没铺开的时间窗**：t55 自己的素材 `20261212-2044-t55/11-after-click.png` 里播放器进度是 `00:00:00`、视频没起来（同次 20:47 前后日志里也没有「右键菜单跳过」→ 护栏当时是放行的，菜单确实弹出来了）。
  → **这条是推断，还没证死**（见 §5 的实验）。

## 4. 修法：选②，并说明①为什么不适用

**①（面板 Background 改成非 null 透明刷）不成立**：`PlayerInteractivePanel.xaml:517-521` 已经有
```xml
<Grid>
    <Rectangle HorizontalAlignment="Stretch" VerticalAlignment="Stretch" Fill="Transparent" />
```
Transparent 画刷在 XAML 里参与命中，面板自身命中没有问题。真正的问题是「原生子窗口在岛屿上面」，XAML 侧怎么改都收不到消息。

**②（让 mpv 子窗口不参与命中）**：给 mpv 子窗口设 `WS_EX_TRANSPARENT`（`GWL_EXSTYLE |= 0x20`）。
- 落点：`Services/MpvSurfaceService.cs` —— 在 `FindChildByClass` 拿到 hwnd 之后（`:37-41` 之后、`:48` 的 SetWindowPos 之前）顺手幂等设置；幂等判断用 `GetWindowLong(hwnd, GWL_EXSTYLE) & 0x20`。
- 需要重设的时机：client 换代重建会换窗口（t94 的换代路径），所以「每次找到 mpv 子窗口就设一次」最稳；`ApplyInset/ApplyRightInset` 在布局与面板展开时本来就会跑。
- 为什么可行：`WS_EX_TRANSPARENT` 让该子窗口的 `WM_NCHITTEST` 返回 `HTTRANSPARENT`，鼠标消息穿透到同线程的下层窗口（就是 XAML 岛），面板于是能收到 —— 这是内嵌 mpv 的通行做法。
- **影响面（必须写进提交信息）**：
  1. mpv 从此**收不到任何鼠标事件**，它自带的鼠标绑定全部失效（左键 cycle pause、双击全屏之类）。左键/双击/滚轮/拖拽/右键全部改由 XAML 面板接管——面板本来就有这套逻辑（`OnPointerPressed`/`OnPointerMoved`/`OnPointerReleased` + `OnTapTimerTick` 的单击/双击/三击分支）。
  2. 键盘不受影响（WS_EX_TRANSPARENT 只影响命中测试，不夺焦点）。
  3. 不碰 mpv 渲染链路，不碰父子关系，不新增控件层——符合任务边界。
- **回归风险**：改后「点画面播放/暂停」的生效路径从 mpv 绑定换成面板 tap 逻辑，**必须真机确认**（面板 tap 有 `_tapCount`/`_tapTimer` 200ms 与 `IsControlsVisible` 判据，见 `:256-296`）；全屏/紧凑模式切 presenter 会重建窗口但尺寸变化不改 ex-style；client 换代新建 mpv 窗口时别忘了重设。

**另外必须一起处理第二层护栏**（否则真机验收会拿到假阴性）：
`PlayerInteractivePanel.xaml.cs:188-190` 在 `IsConnecting` 为真时静默不弹。本机实测「连接中」窗口是 **10–15 秒**（12-12 21:27 那次：21:27:16 `初始化：创建播放器` → 21:27:30 `初始化：播放器就绪` / `关闭连接中状态`）。
建议：要么把 `IsConnecting` 的判据收窄成「client 已作废才算不安全」，要么给用户一个可见反馈（提示"正在加载"），否则「右键没反应」这个体验本身就是缺陷。

## 5. 未验证 + 一个 3 分钟就能做完的判定实验

**未验证（如实标）**：
- 播放中 mpv 子窗口的 z 序与 `exStyle` 实测值 —— 本轮没能在机器上开出一个播放器窗口（Dev 包被 verify-e 占用中，我不想再造第二个；主壳层次我已实测，播放器窗口只有 verify-e 的 UIA dump）。
- 修法②改后的真机行为（左键是否仍播放/暂停、全屏/紧凑/ESC）——**本轮没有改代码**，故无从验证。
- §3 里「t13/t55 成功是因为 mpv 还没铺开」仍是推断。

**判定实验（谁都能跑，无需改代码）**：
1. 播一个视频，等日志出现 `初始化：播放器就绪` + `重载诊断：播放初始化收尾，关闭连接中状态`（**一定要等**，否则测到的是护栏）。
2. 用下面这段打印玩家窗口的子窗口（顺序即 z 序，后 = 更上面）与 ex-style：
```powershell
Add-Type -TypeDefinition @'
using System; using System.Text; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class Z {
  [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr h, P cb, IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int c);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out R r);
  [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
  public delegate bool P(IntPtr h, IntPtr l);
  public struct R { public int L,T,Ri,B; }
  public static List<string> Dump(IntPtr p) {
    var o = new List<string>();
    EnumChildWindows(p, (h,l) => { var s=new StringBuilder(128); GetClassName(h,s,128); R r; GetWindowRect(h,out r);
      o.Add(string.Format("{0} class={1} rect={2},{3} {4}x{5} ex=0x{6:X8}", h.ToInt64(), s, r.L, r.T, r.Ri-r.L, r.B-r.T, GetWindowLong(h,-20))); return true; }, IntPtr.Zero);
    return o; }
}
'@
$p = Get-Process 'BiliCopilot.UI' | Where-Object { $_.MainWindowHandle -ne 0 }
[Z]::Dump([IntPtr]$p.MainWindowHandle)
```
3. 在 mpv 矩形**内部**右键一次、在**控制条**（岛屿可见区）右键一次，分别看日志有没有「播放器右键菜单跳过」、UIA 有没有 `MenuItem`。
   - mpv 内：无日志、无菜单 → mpv 吃掉（修法②正确）。
   - 两地都有日志 → 命中已通，只剩护栏。
4. 修法②落地后重跑 1–3，并补：左键点画面仍播放/暂停、全屏、紧凑模式、右键后 ESC 关闭。

## 6. 给队长的处置建议

- 本任务（改代码 + 真机验证）**应由 impl 负责实施、verify 负责取证**；我做的是只读定位，`Services/MpvSurfaceService.cs` 现在在工作区里正被别人改着（`git status` 显示 ` M`），我不动它以免覆盖。
- 建议的提交信息骨架（给 impl 用）：方法=给 mpv 子窗口设 `WS_EX_TRANSPARENT`（`MpvSurfaceService`，幂等，换代后重设）；问题=XAML 岛在 z 序上被 mpv 子窗口压住，播放中鼠标消息不达面板，右键菜单/属性面板不可达；与 .NET 11 的关系=无关（纯 Win32 命中测试），无新增分配；已验证收益=待真机（右键在画面与控制器都能弹、左键仍播放/暂停）；回归风险=mpv 鼠标绑定失效、面板 tap 逻辑成为唯一左键路径、换代后需重设。
