# t81：同进程 30 轮播放器重建 + 内存/句柄趋势
#
# 与 stress-player.ps1 的区别：那个是「每轮冷启动应用」，本脚本要求**同进程**——
# 应用只启动一次，之后每轮只做 搜索 → 打开视频 → 播放 N 秒 → 关闭播放窗口，
# 每轮采样 WorkingSet / PrivateBytes / HandleCount / GDI / USER 对象，
# 结束时做线性回归斜率判定，并检查 WER 新增与「已释放仍下发」类日志。
#
# 用法：
#   pwsh -File tools\t81-rebuild30.ps1 -Rounds 30
#   pwsh -File tools\t81-rebuild30.ps1 -Rounds 2        # 先验证脚本本身
#
# 前置：开跑前不得有 MSBuild / dotnet build 在跑（脚本自己检查，发现就退出码 10）。

param(
    [int]$Rounds = 30,
    [int]$PlaySeconds = 10,
    [string]$Keyword = "黑神话",
    [switch]$KeepApp
)

$ErrorActionPreference = "Stop"

$repo = Split-Path -Parent $PSScriptRoot
$bin = Join-Path $repo "src\_build\x64\Debug\BiliCopilot.UI\bin"
$manifest = Join-Path $bin "AppxManifest.xml"
$okMarker = Join-Path $bin "startup-trace\startup-ok.txt"
$aumid = "shell:AppsFolder\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46!App"
$packageName = "Richasy.BiliCopilot.Dev"

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$resultDir = Join-Path $repo "tools\smoke-results\$stamp-t81"
New-Item -ItemType Directory -Path $resultDir -Force | Out-Null
$csv = Join-Path $resultDir "rounds.csv"
$summaryPath = Join-Path $resultDir "summary.json"
$trendPath = Join-Path $resultDir "trend.md"
$log = Join-Path $resultDir "run.log"

function Write-Log([string]$msg, [string]$color = "Gray") {
    $line = "[{0}] {1}" -f (Get-Date -Format "HH:mm:ss"), $msg
    Write-Host $line -ForegroundColor $color
    Add-Content -Path $log -Value $line -Encoding utf8
}

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
# t106 定案：整树 FindAll(Descendants, TrueCondition) 会踩 WinUI 的 UIA 提供程序空引用
# （Microsoft.UI.Xaml.Controls.dll+0x9DBD），所以 UIA 找元素一律走 uia-safe.ps1 的
# 条件查找 / 限深遍历，不再自己扫全树。
. (Join-Path $PSScriptRoot 'uia-safe.ps1')
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class T81Native
{
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, int d, UIntPtr e);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetGuiResources(IntPtr hProcess, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetProcessHandleCount(IntPtr hProcess, out uint count);
    public static readonly IntPtr TopMost = new IntPtr(-1);
    public static void Click(int x, int y)
    {
        SetCursorPos(x, y);
        System.Threading.Thread.Sleep(180);
        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(100);
        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
    }
}
"@

# ---------- 前置检查：不许抢构建窗口 ----------
$builders = @(Get-Process -Name "MSBuild" -ErrorAction SilentlyContinue)
$dotnetBuild = @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -and $_.CommandLine -match '\bbuild\b' })
if ($builders.Count -gt 0 -or $dotnetBuild.Count -gt 0) {
    Write-Log ("检测到构建进程（MSBuild={0}，dotnet build={1}），按约定不抢构建窗口，退出码 10" -f $builders.Count, $dotnetBuild.Count) "Red"
    exit 10
}

function Get-AppWindow {
    $all = @(Get-Process -Name "BiliCopilot.UI" -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 })
    $main = @($all | Where-Object { $_.MainWindowTitle -eq "哔哩助理" })
    if ($main.Count -gt 0) { return $main }   # 主壳优先：玩家窗口打开后 MainWindowHandle 会指向播放器
    return $all
}
function Get-PlayerWindow { Get-Process -Name "BiliCopilot.UI" -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowTitle -and $_.MainWindowTitle -ne "哔哩助理" } }
function Stop-App {
    Get-Process -Name "*BiliCopilot*" -ErrorAction SilentlyContinue | ForEach-Object { taskkill /F /PID $_.Id 2>&1 | Out-Null }
    Start-Sleep -Seconds 3
}

function Get-Metrics($proc) {
    $count = [uint32]0
    [T81Native]::GetProcessHandleCount($proc.Handle, [ref]$count) | Out-Null
    [pscustomobject]@{
        wsMB      = [math]::Round($proc.WorkingSet64 / 1MB, 1)
        privateMB = [math]::Round($proc.PrivateMemorySize64 / 1MB, 1)
        handles   = [int]$count
        gdi       = [int][T81Native]::GetGuiResources($proc.Handle, 0)
        user      = [int][T81Native]::GetGuiResources($proc.Handle, 1)
    }
}

function Get-LifecycleLog {
    $pf = (Get-AppxPackage -Name $packageName).PackageFamilyName
    $logger = Join-Path $env:LOCALAPPDATA "Packages\$pf\LocalState\Logger"
    Get-ChildItem $logger -Filter "player-lifecycle-*.log" -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
}

function Start-AppFresh {
    # 应用会「恢复上次窗口」：若上次是在播放器窗口里被杀，重启后只会出现播放器窗口、没有主壳，
    # 所有 UIA 步骤都会拿错窗口。这里最多试两次：没主壳就杀掉重来。
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        Remove-Item $okMarker -Force -ErrorAction SilentlyContinue
        Start-Process $aumid
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 800
            if ((Test-Path $okMarker) -and ((Get-ShellHwnd) -ne 0)) { return $true }
            if (-not (Get-Process -Name "BiliCopilot.UI" -ErrorAction SilentlyContinue)) { break }
        }
        Write-Log ("启动第 {0} 次没拿到主壳窗口，杀掉重来" -f $attempt) "Yellow"
        Stop-App
        Start-Sleep -Seconds 2
    }
    return $false
}

function Get-ShellHwnd {
    # 用 UIA 顶层窗口按名字找主壳：进程的 MainWindowHandle 在打开播放器后会指向播放器窗口，
    # 用它会拿错窗口（只有标题栏三个按钮），搜索/开卡片就全落空。
    $p = Get-Process -Name "BiliCopilot.UI" -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $p) { return 0 }
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $p.Id)
    foreach ($w in $root.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)) {
        try { if ($w.Current.Name -eq "哔哩助理") { return [int64]$w.Current.NativeWindowHandle } } catch { }
    }
    return 0
}

function Find-SearchBox([object]$root) {
    # 条件查找优先：AutomationId/AutomationId=TextBox 的 Edit → 任意可见 Edit。
    # （旧写法是整树 FindAll(Descendants, TrueCondition) 再逐个比，正是 t106 里会触发 UIA 空引用的姿势）
    $hit = Find-UiaFirst -Root $root -AutomationId 'TextBox' -ControlTypeName 'Edit'
    if ($hit) { return $hit }
    $hit = Find-UiaFirst -Root $root -ControlTypeName 'Edit'
    if ($hit -and -not $hit.Current.IsOffscreen) { return $hit }
    foreach ($e in (Get-UiaElementsSafe -Root $root -MaxDepth 6 -ControlTypeNames @('Edit'))) {
        try { if (-not $e.Current.IsOffscreen) { return $e } } catch { }
    }
    return $null
}

function Invoke-Search([string]$kw) {
    $hwnd = Get-ShellHwnd
    if ($hwnd -eq 0) { return $false }
    $h = [IntPtr]$hwnd
    [T81Native]::SetWindowPos($h, [T81Native]::TopMost, 40, 20, 1500, 950, 0x0040) | Out-Null
    [T81Native]::SetForegroundWindow($h) | Out-Null
    Start-Sleep -Milliseconds 800

    $root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
    $edit = Find-SearchBox $root
    if (-not $edit) {
        # 点导航栏的「搜索」进搜索页：条件查找，不扫全树。
        $nav = Find-UiaFirst -Root $root -Name '搜索' -ControlTypeName 'ListItem'
        if (-not $nav) { $nav = Find-UiaFirst -Root $root -Name '搜索' -ControlTypeName 'TabItem' }
        if ($nav) {
            try {
                $r = $nav.Current.BoundingRectangle
                [T81Native]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
            }
            catch { }
        }
        $deadline = (Get-Date).AddSeconds(8)
        while (-not $edit -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 150
            $root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
            $edit = Find-SearchBox $root
        }
    }
    if (-not $edit) { return $false }

    $edit.SetFocus()
    Start-Sleep -Milliseconds 300
    $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($kw)
    Start-Sleep -Milliseconds 400
    $edit.SetFocus()
    [T81Native]::keybd_event(0x0D, 0, 0, [UIntPtr]::Zero)
    [T81Native]::keybd_event(0x0D, 2, 0, [UIntPtr]::Zero)
    Start-Sleep -Seconds 7
    return $true
}

function Open-FirstResult {
    $hwnd = Get-ShellHwnd
    if ($hwnd -eq 0) { return $false }
    $root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$hwnd)

    # 条件查找 RootCard（不扫全树）；找不到再退回限深遍历里的可见 Button。
    $card = Find-UiaFirst -Root $root -AutomationId 'RootCard' -ControlTypeName 'Button'
    if ($card) {
        try { if ($card.Current.IsOffscreen -or -not $card.Current.Name) { $card = $null } } catch { $card = $null }
    }
    if (-not $card) {
        foreach ($e in (Get-UiaElementsSafe -Root $root -MaxDepth 8 -ControlTypeNames @('Button'))) {
            try {
                $c = $e.Current
                if (-not $c.IsOffscreen -and $c.Name) { $card = $e; break }
            }
            catch { }
        }
    }
    if ($card) {
        $done = $false
        try { ($card.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke(); $done = $true } catch { }
        if (-not $done) {
            try { $r = $card.Current.BoundingRectangle; [T81Native]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2)) } catch { }
        }
    }
    else {
        $rect = $null
        foreach ($e in (Get-UiaElementsSafe -Root $root -MaxDepth 8 -ControlTypeNames @('Text'))) {
            try {
                $r = $e.Current.BoundingRectangle
                $n = [string]$e.Current.Name
                if ($r.Y -gt 300 -and $r.Y -lt 800 -and $n -and $n.Length -gt 8) { $rect = $r; break }
            }
            catch { }
        }
        if (-not $rect) { return $false }
        [T81Native]::Click([int]($rect.X + 60), [int]($rect.Y - 70))
    }
    Start-Sleep -Seconds 12
    return [bool](Get-PlayerWindow)
}

function Wait-PlayReady([int]$timeoutSec = 20) {
    # 「初始化：播放器就绪」写在应用日志（log-YYYY-MM-DD.txt）里，不在 player-lifecycle 里；
    # 两处任一条出现即认为真的起来了（只判窗口存在会被错误页骗过）
    $appLog = Join-Path (Split-Path $logFile -Parent) ("log-{0}.txt" -f (Get-Date -Format "yyyy-MM-dd"))
    $appStart = if (Test-Path $appLog) { (Get-Content $appLog).Count } else { 0 }
    $lifeStart = (Get-Content $logFile).Count
    $deadline = (Get-Date).AddSeconds($timeoutSec)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $appLog) {
            $hit = Get-Content $appLog | Select-Object -Skip $appStart |
                Select-String -Pattern '初始化：播放器就绪|Load\.MpvInit' | Select-Object -First 1
            if ($hit) { return $true }
        }
        $hit2 = Get-Content $logFile | Select-Object -Skip $lifeStart |
            Select-String -Pattern 'create-player:end' | Select-Object -First 1
        if ($hit2) { return $true }
        if (-not (Get-PlayerWindow)) { return $false }
        Start-Sleep -Milliseconds 300
    }
    return $false
}

function Dump-Candidates {
    $hwnd = Get-ShellHwnd
    if ($hwnd -eq 0) { Write-Log "候选快照：找不到主壳窗口（哔哩助理）" "Red"; return }
    $root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$hwnd)
    # 限深遍历取候选（不扫全树）：只要可见的 Button/Edit/ListItem。
    $all = Get-UiaElementsSafe -Root $root -MaxDepth 8 -ControlTypeNames @('Button', 'Edit', 'ListItem')
    $n = 0
    foreach ($e in $all) {
        try {
            $c = $e.Current
            if ($c.IsOffscreen) { continue }
            $t = $c.ControlType.ProgrammaticName.Replace('ControlType.', '')
            if ($t -ne 'Button' -and $t -ne 'Edit' -and $t -ne 'ListItem') { continue }
            $r = $c.BoundingRectangle
            $nm = $c.Name
            if ($nm -and $nm.Length -gt 40) { $nm = $nm.Substring(0, 40) }
            Write-Log ("  候选 [{0}] '{1}' auto={2} {3},{4},{5}x{6}" -f $t, $nm, $c.AutomationId, [int]$r.X, [int]$r.Y, [int]$r.Width, [int]$r.Height) "Yellow"
            $n++
            if ($n -ge 30) { break }
        }
        catch { }
    }
    if ($n -eq 0) { Write-Log "  候选快照：0 个 Button/Edit/ListItem 可见" "Red" }
}

function Close-PlayerWindow {
    $pw = Get-PlayerWindow | Select-Object -First 1
    if (-not $pw) { return $false }
    [T81Native]::PostMessage($pw.MainWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
    Start-Sleep -Seconds 5
    if (Get-PlayerWindow) {
        $pw2 = Get-PlayerWindow | Select-Object -First 1
        [T81Native]::PostMessage($pw2.MainWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
        Start-Sleep -Seconds 3
    }
    return -not [bool](Get-PlayerWindow)
}

# ---------- 注册（版本递增） ----------
$installed = Get-AppxPackage -Name $packageName -ErrorAction SilentlyContinue
if ($installed) {
    $text = Get-Content $manifest -Raw
    if ($text -match 'Version="(\d+)\.(\d+)\.(\d+)\.(\d+)"') {
        $parts = $installed.Version.ToString().Split(".")
        if ($parts.Count -eq 3) { $parts += "0" }
        $parts[3] = ([int]$parts[3] + 1).ToString()
        $text = [regex]::Replace($text, 'Version="\d+\.\d+\.\d+\.\d+"', ('Version="{0}"' -f ($parts -join ".")), 1)
        Set-Content -Path $manifest -Value $text -Encoding utf8
    }
}
Stop-App
Add-AppxPackage -Register $manifest -ErrorAction SilentlyContinue
$pkg = Get-AppxPackage -Name $packageName
Write-Log ("包版本 = {0}（{1}）" -f $pkg.Version, $pkg.Status)

$lifecycle = Get-LifecycleLog
if (-not $lifecycle) { Write-Log "找不到 player-lifecycle 日志" "Red"; exit 7 }
$logFile = $lifecycle.FullName
$startLine = (Get-Content $logFile).Count
$runStart = Get-Date

# ---------- 用户 UI 状态：备份 + 暂存（跑完必须还原，并比对 sha256） ----------
$appStatePath = Join-Path $env:LOCALAPPDATA ("Packages\{0}\LocalState\app-state.json" -f (Get-AppxPackage -Name $packageName).PackageFamilyName)
$appStateBak = Join-Path $resultDir "app-state.bak.json"
$appStateParked = "$appStatePath.parked"
$script:stateShaBefore = ''
$script:stateShaAfter = ''

function Park-AppState {
    if (-not (Test-Path $appStatePath)) { Write-Log "app-state.json 不存在，跳过备份/暂存" "Yellow"; return }
    [System.IO.File]::WriteAllBytes($appStateBak, [System.IO.File]::ReadAllBytes($appStatePath))   # app-state.json 带 EFS 加密属性；Copy/Copy-Item 会把 EFS 属性带过去、在 E: 上必失败，读写字节才稳
    $script:stateShaBefore = (Get-FileHash $appStatePath -Algorithm SHA256).Hash
    Rename-Item $appStatePath $appStateParked -Force
    Write-Log ("app-state.json 已备份并暂存：sha256={0}" -f $script:stateShaBefore) "Yellow"
}

function Restore-AppState {
    if (Test-Path $appStateParked) {
        if (Test-Path $appStatePath) { Remove-Item $appStatePath -Force -ErrorAction SilentlyContinue }
        Rename-Item $appStateParked $appStatePath -Force
    }
    if (Test-Path $appStatePath) {
        $script:stateShaAfter = (Get-FileHash $appStatePath -Algorithm SHA256).Hash
        if ($script:stateShaBefore -and $script:stateShaAfter -ne $script:stateShaBefore) {
            Write-Log ("!! app-state.json 还原后 sha256 不一致：before={0} after={1}" -f $script:stateShaBefore, $script:stateShaAfter) "Red"
        }
        elseif ($script:stateShaBefore) {
            Write-Log ("app-state.json 还原完成，sha256 一致：{0}" -f $script:stateShaAfter) "Green"
        }
    }
}
# ---------- 同进程：只启动一次 ----------
Park-AppState
if (-not (Start-AppFresh)) { Write-Log "应用启动失败" "Red"; Restore-AppState; exit 8 }
$app = Get-Process -Name "BiliCopilot.UI" | Sort-Object StartTime | Select-Object -First 1
Write-Log ("应用已启动 PID={0}" -f $app.Id) "Green"

"round,opened,closed,wsMB,privateMB,handles,gdi,user,gen,note" | Set-Content -Path $csv -Encoding utf8
$rows = @()

for ($i = 1; $i -le $Rounds; $i++) {
    Write-Log ("== 第 {0}/{1} 轮（{2}）" -f $i, $Rounds, $Keyword) "Cyan"
    $note = ""
    # 开轮前保证有主壳：应用会恢复上次播放器窗口、并把主壳关掉；此时先关播放器，还没有主壳就重启一次
    if ((Get-ShellHwnd) -eq 0) {
        if (Get-PlayerWindow) { [void](Close-PlayerWindow) }
        if ((Get-ShellHwnd) -eq 0) { [void](Start-AppFresh) }
        if ((Get-ShellHwnd) -eq 0) {
            Write-Log "连两次都没有主壳窗口：exit 21，附窗口快照" "Red"
            $pw0 = Get-Process -Name "BiliCopilot.UI" -ErrorAction SilentlyContinue
            if ($pw0) {
                $r0 = [System.Windows.Automation.AutomationElement]::RootElement
                $c0 = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $pw0.Id)
                foreach ($w0 in $r0.FindAll([System.Windows.Automation.TreeScope]::Children, $c0)) { Write-Log ("  窗口 '{0}' hwnd={1} {2}" -f $w0.Current.Name, $w0.Current.NativeWindowHandle, $w0.Current.BoundingRectangle) "Yellow" }
            }
            Restore-AppState
            exit 21
        }
    }
    $opened = $false
    $closed = $false

    if (Invoke-Search $Keyword) {
        $opened = Open-FirstResult
        if ($opened) {
            # 只看窗口存在会被「错误页」骗过：等日志出现「初始化：播放器就绪」才算真的开了播放器
            if (-not (Wait-PlayReady 15)) { $opened = $false; $note = "播放器未就绪（错误页或超时）" }
        }
        else { $note = "未打开播放窗口" }
    }
    else { $note = "搜索失败" }
    if (-not $opened) {
        Write-Log ("第 {0} 轮没打开播放器：快速失败（exit 20），附候选控件快照；不产出结论 CSV" -f $i) "Red"
        Dump-Candidates
        Restore-AppState
        exit 20
    }

    if ($opened) {
        Start-Sleep -Seconds $PlaySeconds
        $closed = Close-PlayerWindow
        if (-not $closed) { $note = "关闭失败" }
    }

    Start-Sleep -Seconds 3
    $proc = Get-Process -Name "BiliCopilot.UI" -ErrorAction SilentlyContinue | Sort-Object StartTime | Select-Object -First 1
    if (-not $proc) { Write-Log "进程不见了（疑似崩溃）" "Red"; break }
    $m = Get-Metrics $proc
    $gens = Get-Content $logFile | Select-Object -Skip $startLine |
        Select-String -Pattern "mpv client 换代：gen=(\d+)" -AllMatches |
        ForEach-Object { [int]$_.Matches[0].Groups[1].Value }
    $gen = if ($gens) { ($gens | Measure-Object -Maximum).Maximum } else { 0 }

    $row = [pscustomobject]@{
        Round = $i; Opened = $opened; Closed = $closed
        WsMB = $m.wsMB; PrivateMB = $m.privateMB; Handles = $m.handles
        Gdi = $m.gdi; User = $m.user; Gen = $gen; Note = $note
    }
    $rows += $row
    ("{0},{1},{2},{3},{4},{5},{6},{7},{8},{9}" -f $i, $opened, $closed, $m.wsMB, $m.privateMB, $m.handles, $m.gdi, $m.user, $gen, $note) |
        Add-Content -Path $csv -Encoding utf8
    Write-Log ("  ws={0}MB priv={1}MB handles={2} gdi={3} user={4} gen={5} {6}" -f $m.wsMB, $m.privateMB, $m.handles, $m.gdi, $m.user, $gen, $note)
}

if (-not $KeepApp) { Stop-App }
Restore-AppState

# ---------- 趋势与判定 ----------
function Get-Slope([double[]]$y) {
    $n = $y.Count
    if ($n -lt 2) { return 0 }
    $sx = 0.0; $sy = 0.0; $sxx = 0.0; $sxy = 0.0
    for ($k = 0; $k -lt $n; $k++) {
        $x = [double]($k + 1)
        $sx += $x; $sy += $y[$k]; $sxx += $x * $x; $sxy += $x * $y[$k]
    }
    $den = $n * $sxx - $sx * $sx
    if ($den -eq 0) { return 0 }
    return ($n * $sxy - $sx * $sy) / $den
}

$sl = Get-Content $logFile | Select-Object -Skip $startLine
$creates = @($sl | Select-String -Pattern "create-player:start").Count
$disposes = @($sl | Select-String -Pattern "dispose:start").Count
$skippedDispose = @($sl | Select-String -Pattern "skipped \(already disposed\)").Count
$releasedCalls = @($sl | Select-String -Pattern "client 不可用或已换代|返回时 client 已换代").Count
$errors = @($sl | Select-String -Pattern ": error |\[ERR\]|\[ERROR\]").Count

$hslope = Get-Slope ([double[]]@($rows | ForEach-Object { $_.Handles }))
$mslope = Get-Slope ([double[]]@($rows | ForEach-Object { $_.WsMB }))
$first = $rows | Select-Object -First 1
$last = $rows | Select-Object -Last 1
$handleRatio = if ($first -and $first.Handles -gt 0) { [math]::Round($last.Handles / [double]$first.Handles, 2) } else { 0 }
$wsRatio = if ($first -and $first.WsMB -gt 0) { [math]::Round($last.WsMB / [double]$first.WsMB, 2) } else { 0 }

$wer = @()
try {
    $wer = @(Get-WinEvent -FilterHashtable @{ LogName = "Application"; StartTime = $runStart } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match "Application Error|Windows Error Reporting|\.NET Runtime" -and $_.Message -match "BiliCopilot" })
}
catch { $wer = @() }

# t106 定案（2026-12-13 受控实验）：外部 UIA 客户端枚举这棵「代码构造」的 UI 时，WinUI 的
# 自动化提供程序会空引用 —— Microsoft.UI.Xaml.Controls.dll / 0xc0000005 / 偏移 0x9dbd。
# 该 AV 发生在 UIA 的跨进程 RPC 里，被 UIAutomationCore/combase 吃掉，进程存活，
# 与本脚本要判的产品行为无关（同构建同实例：不做 UIA → 0 条，做 UIA → 出条）。
# 所以它**不计入**判定；其余 WER（别的模块/别的偏移/托管异常）照旧算 FAIL。
function Test-IsUiaEnumerationCrash([string]$msg) {
    if ($msg -notmatch 'Microsoft\.UI\.Xaml\.Controls\.dll') { return $false }
    if ($msg -notmatch '0xc0000005') { return $false }
    return ($msg -match '错误偏移[:：]\s*0x0*9dbd' -or $msg -match 'offset[:：]\s*0x0*9dbd')
}
$werUia = @($wer | Where-Object { Test-IsUiaEnumerationCrash $_.Message })
$wer = @($wer | Where-Object { -not (Test-IsUiaEnumerationCrash $_.Message) })

$verdict = "PASS"
$reasons = @()
if ($rows.Count -lt $Rounds) { $verdict = "FAIL"; $reasons += "只完成 $($rows.Count)/$Rounds 轮" }
if ($handleRatio -gt 1.3) { $verdict = "FAIL"; $reasons += "句柄末轮/首轮=$handleRatio > 1.3" }
if ($wsRatio -gt 1.3) { $verdict = "FAIL"; $reasons += "WS 末轮/首轮=$wsRatio > 1.3" }
if ($hslope -gt 2) { $verdict = "FAIL"; $reasons += "句柄斜率=$([math]::Round($hslope,2))/轮（疑似单调增长）" }
if ($mslope -gt 2) { $verdict = "FAIL"; $reasons += "WS 斜率=$([math]::Round($mslope,2))MB/轮（疑似单调增长）" }
# t106 定案：判定口径 = 无「非 UIA 枚举签名」的 WER 1000 **且** 进程存活。
# UIA 枚举签名（Controls.dll+0x9dbd）已在上面过滤掉，明细另落 wer-uia-enumeration.txt。
if ($wer.Count -gt 0) { $verdict = "FAIL"; $reasons += "WER 新增 $($wer.Count) 条" }
if (-not (Get-Process -Id $app.Id -ErrorAction SilentlyContinue)) { $verdict = "FAIL"; $reasons += "进程已退出（PID $($app.Id) 不在了）" }
if ($creates -ne $disposes) { $verdict = "FAIL"; $reasons += "create=$creates dispose=$disposes 不配对" }
if ($errors -gt 0) { $verdict = "FAIL"; $reasons += "日志里有 $errors 条 error/ERR 级记录" }

$summary = [ordered]@{
    rounds        = $rows.Count
    requested     = $Rounds
    package       = $pkg.Version.ToString()
    pid           = $app.Id
    first_wsMB    = $first.WsMB
    last_wsMB     = $last.WsMB
    ws_ratio      = $wsRatio
    ws_slope_MB   = [math]::Round($mslope, 2)
    first_handles = $first.Handles
    last_handles  = $last.Handles
    handle_ratio  = $handleRatio
    handle_slope  = [math]::Round($hslope, 2)
    gdi_first     = $first.Gdi
    gdi_last      = $last.Gdi
    user_first    = $first.User
    user_last     = $last.User
    gen_first     = $first.Gen
    gen_last      = $last.Gen
    creates       = $creates
    disposes      = $disposes
    skipped_disp  = $skippedDispose
    releasedCalls = $releasedCalls
    errorLines    = $errors
    wer_new       = $wer.Count
    wer_uia_enum  = $werUia.Count
    verdict       = $verdict
    reasons       = $reasons
    resultDir     = $resultDir
}
$summary | ConvertTo-Json -Depth 4 | Set-Content -Path $summaryPath -Encoding utf8
$sl | Set-Content (Join-Path $resultDir "lifecycle-slice.log") -Encoding utf8
$wer | ForEach-Object { "{0:o} {1} {2}" -f $_.TimeCreated, $_.ProviderName, (($_.Message -split "`n")[0]) } |
    Set-Content (Join-Path $resultDir "wer.txt") -Encoding utf8
# UIA 枚举签名单独落一份：按 t106 定案不是产品缺陷，但留着便于复核
$werUia | ForEach-Object { "{0:o} {1} {2}" -f $_.TimeCreated, $_.ProviderName, (($_.Message -split "`n")[0]) } |
    Set-Content (Join-Path $resultDir "wer-uia-enumeration.txt") -Encoding utf8

$trend = @()
$trend += "# t81 同进程 $($rows.Count) 轮重建趋势"
$trend += ""
$trend += ("包版本 {0}；PID {1}；判定 **{2}**" -f $pkg.Version, $app.Id, $verdict)
if ($reasons.Count -gt 0) { $trend += ("原因：" + ($reasons -join "；")) }
$trend += ""
$trend += "| 轮 | 打开 | 关闭 | WS(MB) | Private(MB) | 句柄 | GDI | USER | gen | 备注 |"
$trend += "|---|---|---|---|---|---|---|---|---|---|"
foreach ($r in $rows) {
    $trend += ("| {0} | {1} | {2} | {3} | {4} | {5} | {6} | {7} | {8} | {9} |" -f $r.Round, $r.Opened, $r.Closed, $r.WsMB, $r.PrivateMB, $r.Handles, $r.Gdi, $r.User, $r.Gen, $r.Note)
}
$trend += ""
$trend += ("- 句柄：首 {0} → 末 {1}（比值 {2}），斜率 {3}/轮" -f $first.Handles, $last.Handles, $handleRatio, [math]::Round($hslope, 2))
$trend += ("- WS：首 {0} MB → 末 {1} MB（比值 {2}），斜率 {3} MB/轮" -f $first.WsMB, $last.WsMB, $wsRatio, [math]::Round($mslope, 2))
$trend += ("- GDI/USER：{0}/{1} → {2}/{3}" -f $first.Gdi, $first.User, $last.Gdi, $last.User)
$trend += ("- UIA 枚举签名（Controls.dll+0x9dbd，按 t106 定案不计入判定）：{0} 条，明细 wer-uia-enumeration.txt" -f $werUia.Count)
$trend += ("- create/dispose = {0}/{1}，skipped={2}；被守卫拦下的调用（已换代/不可用）={3}" -f $creates, $disposes, $skippedDispose, $releasedCalls)
$trend += ("- mpv gen：{0} → {1}" -f $first.Gen, $last.Gen)
$trend += ("- WER 新增：{0} 条（明细见 wer.txt）" -f $wer.Count)
$trend | Set-Content -Path $trendPath -Encoding utf8

Write-Log ("结果目录：{0}" -f $resultDir) "Green"
Write-Log ("判定：{0} {1}" -f $verdict, ($reasons -join "；"))
$summary | ConvertTo-Json -Depth 4 | Write-Host

if ($verdict -ne "PASS") { exit 5 }
exit 0
