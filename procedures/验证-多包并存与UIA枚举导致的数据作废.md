# 验证 · 多包并存 / UIA 枚举导致的数据作废

## 触发条件

对一个打包 WinUI 3 应用做真机验收（启动、播放、崩溃、句柄/内存趋势）时，**同一台机器上同时注册着两个以上同族包**，或**用 UIA 自动化驱动界面**。典型症状：

- 启动后 `Get-Process` 出现**两个** `BiliCopilot.UI`，其中一个 `MainWindowHandle=0`、内存只剩 30–50 MB、窗口标题空；
- `Add-AppxPackage -Register` 报 `IOException`（把 worktree 的 bin 目录改成另一个 Identity 去注册时）；
- 崩溃转储（`%LOCALAPPDATA%\CrashDumps`）在**没有崩溃**的情况下凭空多出一条；
- 数据「这次是泄漏、上次不是」，同样的脚本两次结论相反。

## 首选姿势

### 1. 开跑前清场（必做，30 秒）

```powershell
Get-Process -Name BiliCopilot.UI -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 3
Get-Process -Name BiliCopilot.UI -ErrorAction SilentlyContinue   # 必须为空
Get-AppxPackage -Name "Richasy.BiliCopilot*" | Select Name,Version,Status
```
只留**一个**身份在跑。多包并存时用 AUMID 启动**无法保证**测的是哪个进程 —— 这不是理论风险，实测出现过「双进程 + 一个 hwnd=0」，整轮数据作废。

### 2. 注册一个隔离身份时，用「已经注册成功过的部署目录」当布局

不要拿 worktree 的 `bin` 直接改 Identity 去注册：`Identity/@Name` 一变，**`resources.pri` 的资源映射权威也跟着变**，原样复制会失败（`IOException`）或启动即退。

```powershell
# 从当前注册着的部署目录复制一份当布局
robocopy "src\_build\deploy\Debug" "E:\build-temp-dsh\t108-layout" /MIR /NFL /NDL /NJH /NJS /NP
# 只覆盖本次要测的 dll（和 pdb）
Copy-Item <worktree-bin>\BiliCopilot.UI.dll "E:\build-temp-dsh\t108-layout\" -Force
# Manifest 只改 Identity 的 Name 和 Version —— Publisher / TargetDeviceFamily / PackageDependency 一个字都别动
Add-AppxPackage -Register "E:\build-temp-dsh\t108-layout\AppxManifest.xml"
Get-AppxPackage <新名字> | Select Version,Status      # 回读确认，再启动
```

### 3. UIA 枚举必须收敛

```powershell
$cond = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, 'TextBox')
$el = [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Descendants, $cond)
```
优先 `FindFirst` + 属性条件；要遍历就用 TreeWalker **限深**（5–7 层），遇 `NavigationViewItem` / `ItemsRepeater` / `ListViewItem` 不再下钻，每个元素级 `try/catch` 吞 `RPC_E_SERVERFAULT`。

## 反面清单（都试过）

- **「无新 dmp = 有崩溃」**：错。UIA 自动化本身可能产出 dmp；反过来 7 轮干净也不代表修好了。判据改成「**无 WER 1000（排除已知 UIA 签名）且进程存活**」，并且排除掉的明细要单独落文件，别默默吞掉。
- **外部写 WinRT `LocalSettings` 去"预置"应用开关**：错。产品若读的是 `LocalState\app-state.json`（跨进程文件存储），写 `LocalSettings` 是另一个容器，必然无效——会得出「开关坏了」的假结论。**先确认你写的和产品读的是不是同一处。**
- **外部 PowerShell 读 `BackgroundTaskRegistration.AllTasks`**：恒为 0。那是包内 WinRT API、按调用方包身份枚举。改用产品自己写的日志判注册态（`registered` / `kept` / `unregistered`）。
- **把 csproj 当独立项目构建**：本项目必须先建 sln，否则 resw 生成的 `StringNames` 不在，`CS0246` 连锁成十几个 `WMC0001 Unknown type 'XxxConverter'` + `WMC9999`，看起来像 XAML 编译器崩了。

## 验证方式

1. 清场后 `Get-Process` 为空、`Get-AppxPackage` 里目标身份 `Status=Ok` 且版本是你刚注册的；
2. 启动后 `Get-Process` **只有 1 个**、`MainWindowHandle ≠ 0`；
3. 连续 3 轮同样操作，每轮记录进程数 / `MainWindowHandle` / `WorkingSet` / 新增 dmp 时间戳 / WER 偏移——**两轮结论不一致就先怀疑环境，不要先怀疑产品**。
