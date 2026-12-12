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

function Get-AppWindow { Get-Process -Name "BiliCopilot.UI" -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } }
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
    Remove-Item $okMarker -Force -ErrorAction SilentlyContinue
    Start-Process $aumid
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 800
        if ((Test-Path $okMarker) -and (Get-AppWindow)) { return $true }
        if (-not (Get-Process -Name "BiliCopilot.UI" -ErrorAction SilentlyContinue)) { return $false }
    }
    return $false
}

function Invoke-Search([string]$kw) {
    $proc = Get-AppWindow | Select-Object -First 1
    if (-not $proc) { return $false }
    $h = $proc.MainWindowHandle
    [T81Native]::SetWindowPos($h, [T81Native]::TopMost, 40, 20, 1500, 950, 0x0040) | Out-Null
    [T81Native]::SetForegroundWindow($h) | Out-Null
    Start-Sleep -Milliseconds 800

    $root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
    $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    $edit = $null
    for ($i = 0; $i -lt $all.Count; $i++) {
        if ($all[$i].Current.ControlType.ProgrammaticName -eq "ControlType.Edit") { $edit = $all[$i]; break }
    }
    if (-not $edit) {
        for ($i = 0; $i -lt $all.Count; $i++) {
            $e = $all[$i]
            if ($e.Current.Name -eq "搜索" -and $e.Current.ControlType.ProgrammaticName -eq "ControlType.ListItem") {
                $r = $e.Current.BoundingRectangle
                [T81Native]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
                break
            }
        }
        Start-Sleep -Seconds 3
        $root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
        $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        for ($i = 0; $i -lt $all.Count; $i++) {
            if ($all[$i].Current.ControlType.ProgrammaticName -eq "ControlType.Edit") { $edit = $all[$i]; break }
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
    $proc = Get-AppWindow | Select-Object -First 1
    if (-not $proc) { return $false }
    $h = $proc.MainWindowHandle
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
    $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    $rect = $null
    for ($i = 0; $i -lt $all.Count; $i++) {
        $e = $all[$i]
        $r = $e.Current.BoundingRectangle
        if ($e.Current.ControlType.ProgrammaticName -eq "ControlType.Text" -and $r.Y -gt 300 -and $r.Y -lt 800 -and $e.Current.Name.Length -gt 8) {
            $rect = $r
            break
        }
    }
    if (-not $rect) { return $false }
    [T81Native]::Click([int]($rect.X + 60), [int]($rect.Y - 70))
    Start-Sleep -Seconds 12
    return [bool](Get-PlayerWindow)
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

# ---------- 同进程：只启动一次 ----------
if (-not (Start-AppFresh)) { Write-Log "应用启动失败" "Red"; exit 8 }
$app = Get-Process -Name "BiliCopilot.UI" | Sort-Object StartTime | Select-Object -First 1
Write-Log ("应用已启动 PID={0}" -f $app.Id) "Green"

"round,opened,closed,wsMB,privateMB,handles,gdi,user,gen,note" | Set-Content -Path $csv -Encoding utf8
$rows = @()

for ($i = 1; $i -le $Rounds; $i++) {
    Write-Log ("== 第 {0}/{1} 轮（{2}）" -f $i, $Rounds, $Keyword) "Cyan"
    $note = ""
    $opened = $false
    $closed = $false

    if (Invoke-Search $Keyword) {
        $opened = Open-FirstResult
        if (-not $opened) { $note = "未打开播放窗口" }
    }
    else { $note = "搜索失败" }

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

$verdict = "PASS"
$reasons = @()
if ($rows.Count -lt $Rounds) { $verdict = "FAIL"; $reasons += "只完成 $($rows.Count)/$Rounds 轮" }
if ($handleRatio -gt 1.3) { $verdict = "FAIL"; $reasons += "句柄末轮/首轮=$handleRatio > 1.3" }
if ($wsRatio -gt 1.3) { $verdict = "FAIL"; $reasons += "WS 末轮/首轮=$wsRatio > 1.3" }
if ($hslope -gt 2) { $verdict = "FAIL"; $reasons += "句柄斜率=$([math]::Round($hslope,2))/轮（疑似单调增长）" }
if ($mslope -gt 2) { $verdict = "FAIL"; $reasons += "WS 斜率=$([math]::Round($mslope,2))MB/轮（疑似单调增长）" }
if ($wer.Count -gt 0) { $verdict = "FAIL"; $reasons += "WER 新增 $($wer.Count) 条" }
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
    verdict       = $verdict
    reasons       = $reasons
    resultDir     = $resultDir
}
$summary | ConvertTo-Json -Depth 4 | Set-Content -Path $summaryPath -Encoding utf8
$sl | Set-Content (Join-Path $resultDir "lifecycle-slice.log") -Encoding utf8
$wer | ForEach-Object { "{0:o} {1} {2}" -f $_.TimeCreated, $_.ProviderName, (($_.Message -split "`n")[0]) } |
    Set-Content (Join-Path $resultDir "wer.txt") -Encoding utf8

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
$trend += ("- create/dispose = {0}/{1}，skipped={2}；被守卫拦下的调用（已换代/不可用）={3}" -f $creates, $disposes, $skippedDispose, $releasedCalls)
$trend += ("- mpv gen：{0} → {1}" -f $first.Gen, $last.Gen)
$trend += ("- WER 新增：{0} 条（明细见 wer.txt）" -f $wer.Count)
$trend | Set-Content -Path $trendPath -Encoding utf8

Write-Log ("结果目录：{0}" -f $resultDir) "Green"
Write-Log ("判定：{0} {1}" -f $verdict, ($reasons -join "；"))
$summary | ConvertTo-Json -Depth 4 | Write-Host

if ($verdict -ne "PASS") { exit 5 }
exit 0
