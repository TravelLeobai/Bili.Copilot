# 动态页崩溃复现器（t37 专用）
#
# 用途：反复「启动 → 点『动态』→ 等 N 秒 → 查进程还在不在」，用来判定
#   「detached ItemsRepeater 收到集合变更」这条 0xc0000005 到底有没有被堵住。
#
# 与 smoke-test.ps1 的分工：
#   smoke-test.ps1 = 构建/注册/两次启动/UIA 总检（不点动态页）
#   本脚本         = 只做崩溃复现循环，每轮记录 PID / 等待时长 / 存活结果 / 崩溃现场目录
#
# 注意：
#   * 本脚本**不构建**、不注册包、不改 Settings / LocalState，只在最后关掉自己启动的实例。
#   * 每轮开始会清掉上一轮残留的 BiliCopilot.UI（会打印杀了哪个 PID，便于事后对账）。
#   * 崩溃时保留 tools\smoke-results\<时间戳>-runN\ 整个目录（含事件日志片段 + 进程快照）。
#
# 用法：
#   pwsh -File tools\smoke-moment-5x.ps1                # 5 轮，每轮等 3 秒
#   pwsh -File tools\smoke-moment-5x.ps1 -Runs 3 -WaitSeconds 5
#
# 退出码：
#   0  全部轮次进程存活（默认 = 连续 5 次不崩）
#   1  有轮次崩溃（崩溃率见汇总表）
#   7  环境问题（窗口没起来 / UIA 找不到「动态」）

param(
    [int]$Runs = 5,
    [int]$WaitSeconds = 3,
    [int]$LaunchTimeoutSeconds = 60,
    [int]$NavTimeoutSeconds = 25,
    [string]$NavName = "动态"
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

if (-not ("NativeClick" -as [type])) {
    Add-Type -Namespace "" -Name "NativeClick" -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
'@
}

$repo = Split-Path -Parent $PSScriptRoot
$aumid = "Richasy.BiliCopilot.Dev_g7ew4fxhv1f46!App"
$procName = "BiliCopilot.UI"

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$root = Join-Path $repo "tools\smoke-results\$stamp-moment-5x"
New-Item -ItemType Directory -Path $root -Force | Out-Null
$csv = Join-Path $root "runs.csv"

function Write-Cell([string]$text, [string]$color = "Gray") {
    Write-Host $text -ForegroundColor $color
}

function Get-AppWindow([int]$processId) {
    $e = [System.Windows.Automation.AutomationElement]::RootElement
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $processId)
    foreach ($w in $e.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)) {
        if ($w.Current.BoundingRectangle.Width -gt 800) { return $w }
    }

    return $null
}

function Invoke-Elem($elem) {
    if ($null -eq $elem) { return $false }
    try {
        $pats = $elem.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }
        if ($pats -match 'SelectionItemPattern') { ($elem.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select(); return $true }
        if ($pats -match 'InvokePattern') { ($elem.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke(); return $true }
        if ($pats -match 'TogglePattern') { ($elem.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)).Toggle(); return $true }
    } catch { }

    # 兜底：WinUI 的 NavigationView 项对 SelectionItemPattern 经常「支持但不生效」
    # （microsoft-ui-xaml 里就有专门修 top navview item invoke pattern 的提交）。
    # 这里退回到「拿 BoundingRectangle 中心真点一下」——它不是 UIA 模式，不受那个 bug 影响.
    return (Click-ElementCenter $elem)
}

function Click-ElementCenter($elem) {
    try {
        $r = $elem.Current.BoundingRectangle
        if ($r.Width -le 0 -or $r.Height -le 0) { return $false }
        $x = [int]($r.X + $r.Width / 2)
        $y = [int]($r.Y + $r.Height / 2)
        if (-not [NativeClick]::SetCursorPos($x, $y)) { return $false }
        Start-Sleep -Milliseconds 120
        [NativeClick]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)   # LEFTDOWN
        Start-Sleep -Milliseconds 60
        [NativeClick]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)   # LEFTUP
        return $true
    } catch { }

    return $false
}

function Select-Nav($win, [string]$name) {
    # 导航项是 NavigationView 的 ListItem，两件事会让「试一次就点中」变成假失败：
    #   * 窗口刚出现时外壳还没把导航项建出来（UIA 树里只有标题栏/搜索框）；
    #   * ListItem 走 SelectionItemPattern（页面没实现 InvokePattern 时正常）。
    # 所以这里带重试预算，而不是试一次就当环境问题.
    $deadline = (Get-Date).AddSeconds($NavTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $all = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        $fallback = $null
        foreach ($e in $all) {
            try {
                if ($e.Current.Name -ne $name) { continue }
                if (Invoke-Elem $e) { return $true }
                if ($null -eq $fallback) { $fallback = $e }
            } catch { }
        }

        if ($null -ne $fallback -and (Invoke-Elem $fallback)) { return $true }
        Start-Sleep -Milliseconds 500
    }

    return $false
}

function Get-CrashEvidence([datetime]$since, [string]$dir) {
    # 只看本轮时间窗内的崩溃事件；拿不到就写「无事件日志」而不是「没崩」.
    $hits = @()
    try {
        $hits = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $since } -ErrorAction Stop |
            Where-Object { $_.Message -match 'BiliCopilot' -and ($_.ProviderName -match 'Application Error|\.NET Runtime|Windows Error Reporting') }
    } catch {
        "事件日志不可读：$($_.Exception.Message)" | Out-File (Join-Path $dir "eventlog-error.txt") -Encoding utf8
    }

    if ($hits -and $hits.Count -gt 0) {
        $hits | ForEach-Object { "[{0}] {1}`r`n{2}`r`n---" -f $_.TimeCreated, $_.ProviderName, $_.Message } |
            Out-File (Join-Path $dir "eventlog.txt") -Encoding utf8
    }

    return @($hits).Count
}

$rows = @()
$failures = 0
$envProblems = 0

for ($i = 1; $i -le $Runs; $i++) {
    $runStart = Get-Date
    $runDir = Join-Path $root ("run{0}" -f $i)
    New-Item -ItemType Directory -Path $runDir -Force | Out-Null

    # 1) 清掉上一轮残留（只杀自己这一族进程名，并打印 PID 便于对账）
    $leftover = Get-Process -Name $procName -ErrorAction SilentlyContinue
    if ($leftover) {
        foreach ($p in $leftover) {
            Write-Cell ("  run#{0}: 清残留进程 PID={1}" -f $i, $p.Id) "DarkYellow"
            "killed leftover PID=$($p.Id) at $((Get-Date).ToString('O'))" | Out-File (Join-Path $runDir "cleanup.txt") -Append -Encoding utf8
            try { $p.Kill() } catch { }
        }

        Start-Sleep -Seconds 2
    }

    # 2) 启动
    Start-Process "explorer.exe" -ArgumentList "shell:AppsFolder\$aumid" | Out-Null

    $proc = $null
    $deadline = (Get-Date).AddSeconds($LaunchTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $proc = Get-Process -Name $procName -ErrorAction SilentlyContinue |
            Sort-Object StartTime -Descending | Select-Object -First 1
        if ($proc) { break }
    }

    if (-not $proc) {
        Write-Cell ("  run#{0}: 启动失败（等不到进程）" -f $i) "Red"
        $rows += [pscustomobject]@{ run = $i; time = $runStart.ToString('HH:mm:ss'); pid = '-'; waited = '0s'; result = '启动失败'; dir = $runDir }
        $envProblems++
        continue
    }

    $appPid = $proc.Id

    # 3) 等窗口 + 点「动态」
    $win = $null
    $deadline = (Get-Date).AddSeconds($LaunchTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $win = Get-AppWindow $appPid
        if ($win) { break }
    }

    $navOk = $false
    if ($win) { $navOk = Select-Nav $win $NavName }

    if (-not $navOk) {
        Write-Cell ("  run#{0}: UIA 没点到「{1}」（窗口={2}）" -f $i, $NavName, [bool]$win) "Red"
        $rows += [pscustomobject]@{ run = $i; time = $runStart.ToString('HH:mm:ss'); pid = $appPid; waited = '0s'; result = "未点到$NavName"; dir = $runDir }
        $envProblems++
        try { (Get-Process -Id $appPid).Kill() } catch { }
        Start-Sleep -Seconds 2
        continue
    }

    # 4) 关键等待窗口（t36：渲染完成后约 1.5s 崩，这里等够）
    $waitStart = Get-Date
    Start-Sleep -Seconds $WaitSeconds
    $waited = [int]((Get-Date) - $waitStart).TotalSeconds

    # 5) 判存活
    $alive = $null -ne (Get-Process -Id $appPid -ErrorAction SilentlyContinue)
    $crashEvents = Get-CrashEvidence $runStart $runDir

    if ($crashEvents -gt 0) {
        # 事件日志里出现本轮时间窗内的崩溃 ⇒ 就是崩了。进程「还在」不作数：
        # WER / AppX 可能已经把实例拉起来，或者 Get-Process 撞上还没回收的句柄。
        $resultText = "崩溃(事件$crashEvents)"
        $failures++
    } elseif ($alive) {
        $resultText = "存活"
    } else {
        $resultText = "进程消失"
        $failures++
        try {
            (Get-Process -Name $procName -ErrorAction SilentlyContinue) | Select-Object Id, StartTime |
                Format-Table | Out-File (Join-Path $runDir "processes.txt") -Encoding utf8
        } catch { }
    }

    $color = if ($alive) { "Green" } else { "Red" }
    Write-Cell ("  run#{0}  时间={1}  PID={2}  等了={3}s  结果={4}" -f $i, $runStart.ToString('HH:mm:ss'), $appPid, $waited, $resultText) $color

    $rows += [pscustomobject]@{
        run    = $i
        time   = $runStart.ToString('HH:mm:ss')
        pid    = $appPid
        waited = "$($waited)s"
        result = $resultText
        dir    = $runDir
    }

    # 6) 收尾：关掉本轮实例（只关自己启的 PID）
    if ($alive) {
        try { (Get-Process -Id $appPid).Kill() } catch { }
        Start-Sleep -Seconds 2
    }
}

$rows | Export-Csv -Path $csv -NoTypeInformation -Encoding utf8

$summary = @()
$summary += "# 动态页崩溃复现（t37）"
$summary += ""
$summary += "- 开始时间：$stamp"
$summary += "- 轮次：$Runs，每次点击「$NavName」后等 ${WaitSeconds}s"
$summary += "- 崩溃轮次：$failures / $Runs；环境问题：$envProblems"
$summary += "- CSV：runs.csv"
$summary += ""
$summary += "| run# | 时间 | PID | 我等了多久 | 结果 | 现场目录 |"
$summary += "|---|---|---|---|---|---|"
foreach ($r in $rows) {
    $summary += "| $($r.run) | $($r.time) | $($r.pid) | $($r.waited) | $($r.result) | $(Split-Path -Leaf $r.dir) |"
}

$summary | Out-File (Join-Path $root "summary.md") -Encoding utf8

Write-Host ""
$rows | Format-Table -AutoSize
Write-Host ("结果目录：{0}" -f $root) -ForegroundColor Cyan
Write-Host ("崩溃 {0} / {1}；环境问题 {2}" -f $failures, $Runs, $envProblems) -ForegroundColor $(if ($failures -eq 0 -and $envProblems -eq 0) { "Green" } else { "Red" })

if ($envProblems -gt 0) { exit 7 }

exit $(if ($failures -eq 0) { 0 } else { 1 })
