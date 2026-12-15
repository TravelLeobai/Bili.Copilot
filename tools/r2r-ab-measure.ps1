<#
.SYNOPSIS
  R2R A/B 运行期量测：注册一份 payload 为开发版（loose），连续启动 N 次，记录启动耗时与工作集.

.DESCRIPTION
  量的是「进程被拉起 → 主窗口可交互（StartupTrace 写出 startup-ok.txt）」的墙钟时间与服务期间内存。
  不构建、不改代码、不碰播放器；只是把一个 payload 目录注册成 Richasy.BiliCopilot.Dev 并起停它。

  每次启动都记录：
    - wallMs：从 Start-Process 到检测到 startup-ok.txt（50 ms 轮询，含轮询误差）
    - appMs：startup-ok.txt 里 time= 与启动日志第一条 OnLaunched:enter 的差（应用内时间，不含进程启动）
    - wsMB / privateMB：窗口出现后 SettleSeconds 秒的 WorkingSet64 / PrivateMemorySize64
  第一次（冷）与后续（热）分开记；同名次跨变体对比取中位数。

  必须独占：同一包族只能注册一份，所以本脚本一次只测一个 payload，并先停掉已在跑的 UI。

  用法：
    pwsh -File tools\r2r-ab-measure.ps1 -PayloadDir <dir> -Label r2r -Runs 3 -OutFile E:\temp\r2r-on.json
#>
param(
    [Parameter(Mandatory)][string]$PayloadDir,
    [string]$Label = 'payload',
    [int]$Runs = 3,
    [int]$SettleSeconds = 6,
    [int]$LaunchTimeoutSeconds = 90,
    [string]$OutFile = ''
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$packageName = 'Richasy.BiliCopilot.Dev'
$aumid = 'Richasy.BiliCopilot.Dev_g7ew4fxhv1f46!App'
$payload = (Resolve-Path $PayloadDir).Path
$manifest = Join-Path $payload 'AppxManifest.xml'
if (-not (Test-Path $manifest)) { throw "找不到 $manifest" }
$deploy = Join-Path $repo "src\_build\deploy\ab-$Label"
if (-not (Test-Path $deploy)) { New-Item -ItemType Directory -Path $deploy -Force | Out-Null }

function Stop-Ui {
    Get-Process 'BiliCopilot.UI' -ErrorAction SilentlyContinue | ForEach-Object {
        try { $_.CloseMainWindow() | Out-Null } catch { }
    }
    Start-Sleep -Seconds 1
    Get-Process 'BiliCopilot.UI' -ErrorAction SilentlyContinue | ForEach-Object {
        try { Stop-Process -Id $_.Id -Force } catch { }
    }
    Start-Sleep -Seconds 2
}

# --- 1. 复制到稳定目录（/MIR），清掉上次的 trace，再注册 ---
Write-Host "== 复制 payload → $deploy =="
$null = robocopy $payload $deploy /MIR /NFL /NDL /NJH /NJS /NP
if ($LASTEXITCODE -ge 8) { throw "robocopy 失败 exit=$LASTEXITCODE" }
$global:LASTEXITCODE = 0
$manifest = Join-Path $deploy 'AppxManifest.xml'

# 版本号 +1（只改 Identity 行的 Version，绝不全量替换）
$cur = Get-AppxPackage -Name $packageName -ErrorAction SilentlyContinue | Select-Object -First 1
$curVer = if ($cur) { [version]$cur.Version } else { [version]'1.0.0.0' }
$newVer = [version]("{0}.{1}.{2}.{3}" -f $curVer.Major, $curVer.Minor, $curVer.Build, ($curVer.Revision + 1))
$text = Get-Content $manifest -Raw
$pattern = '(<Identity\s+[^>]*?Version=")[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+(")'
if ($text -notmatch $pattern) { throw '清单里没找到 Identity 的 Version' }
$text = [regex]::Replace($text, $pattern, "`${1}$newVer`${2}")
Set-Content $manifest -Value $text -Encoding utf8 -NoNewline
Write-Host "Identity 版本 -> $newVer"

Stop-Ui
try { Add-AppxPackage -Register $manifest -ForceUpdateFromAnyVersion }
catch {
    Write-Host "注册失败（$($_.Exception.Message)），走保留数据卸载 + 重新注册" -ForegroundColor Yellow
    Get-AppxPackage -Name $packageName | ForEach-Object { Remove-AppxPackage -Package $_.PackageFullName -PreserveApplicationData -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 2
    Add-AppxPackage -Register $manifest
}
Start-Sleep -Seconds 2
$pkg = Get-AppxPackage -Name $packageName | Select-Object -First 1
if (-not $pkg) { throw '注册后找不到包' }
if ($pkg.InstallLocation.TrimEnd('\') -ne $deploy.TrimEnd('\')) {
    throw "注册没指向本 payload：InstallLocation=$($pkg.InstallLocation) 期望=$deploy"
}
$pf = $pkg.PackageFamilyName
Write-Host "注册成功：$($pkg.PackageFullName) @ $($pkg.InstallLocation)"

$traceRoots = @(
    (Join-Path $deploy 'startup-trace'),
    (Join-Path $env:LOCALAPPDATA "Packages\$pf\LocalState\StartupTrace"),
    (Join-Path $env:TEMP 'BiliCopilot.Startup')
)

function Clear-Ok {
    foreach ($r in $traceRoots) { try { Remove-Item (Join-Path $r 'startup-ok.txt') -Force -ErrorAction SilentlyContinue } catch { } }
}

# --- 2. 连续启动 Runs 次 ---
$rows = @()
for ($i = 1; $i -le $Runs; $i++) {
    Stop-Ui
    Clear-Ok
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $launchStart = Get-Date
    Start-Process "shell:AppsFolder\$aumid" | Out-Null
    $marker = $null
    $deadline = (Get-Date).AddSeconds($LaunchTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 50
        foreach ($r in $traceRoots) {
            $m = Join-Path $r 'startup-ok.txt'
            if (Test-Path $m) {
                if ((Get-Item $m).LastWriteTime -ge $launchStart.AddSeconds(-2)) { $marker = $m; break }
            }
        }
        if ($marker) { break }
        $p = Get-Process 'BiliCopilot.UI' -ErrorAction SilentlyContinue
        if (-not $p) { break }
    }
    $sw.Stop()
    if (-not $marker) { Write-Warning "第 $i 次启动未在 $LaunchTimeoutSeconds s 内出现 startup-ok（进程存在=$([bool](Get-Process 'BiliCopilot.UI' -ErrorAction SilentlyContinue))）"; Stop-Ui; continue }
    $proc = Get-Process 'BiliCopilot.UI' -ErrorAction SilentlyContinue | Select-Object -First 1
    $wallMs = $sw.ElapsedMilliseconds
    # 应用内时间：startup-ok.txt 的 time= 与当天日志第一条 OnLaunched:enter
    $appMs = $null
    try {
        # 日志是当天追加的（多次启动都在一个文件里）：取「最后一次 STARTUP-OK」那一行的 pid，
        # 再找同一 pid 的 OnLaunched:enter —— 不能取第一条 OnLaunched（那是今天更早的启动）。
        $log = Join-Path (Split-Path $marker -Parent) ("startup-{0:yyyyMMdd}.log" -f (Get-Date))
        if (Test-Path $log) {
            $lines = Get-Content $log
            $lastOk = $lines | Where-Object { $_ -match 'STARTUP-OK' } | Select-Object -Last 1
            if ($lastOk) {
                $okPid = ([regex]::Match($lastOk, 'pid=(\d+)')).Groups[1].Value
                $entryLine = $lines | Where-Object { $_ -match 'OnLaunched:enter' -and $_ -match "pid=$okPid\b" } | Select-Object -Last 1
                if ($entryLine) {
                    $tOk = [datetime]::Parse($lastOk.Split('|')[0].Trim(), [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind)
                    $t0 = [datetime]::Parse($entryLine.Split('|')[0].Trim(), [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind)
                    $appMs = [math]::Round(($tOk - $t0).TotalMilliseconds)
                }
            }
        }
    }
    catch { }
    Start-Sleep -Seconds $SettleSeconds
    $proc = Get-Process 'BiliCopilot.UI' -ErrorAction SilentlyContinue | Select-Object -First 1
    $row = [pscustomobject]@{
        run       = $i
        kind      = if ($i -eq 1) { 'cold' } else { 'warm' }
        wallMs    = $wallMs
        appMs     = $appMs
        wsMB      = $(if ($proc) { [math]::Round($proc.WorkingSet64 / 1MB, 1) } else { $null })
        privateMB = $(if ($proc) { [math]::Round($proc.PrivateMemorySize64 / 1MB, 1) } else { $null })
        version   = $pkg.Version.ToString()
        label     = $Label
    }
    $rows += $row
    Write-Host ("第 {0} 次（{1}）：wall={2} ms  app={3} ms  WS={4} MB  Private={5} MB" -f $i, $row.kind, $row.wallMs, $row.appMs, $row.wsMB, $row.privateMB)
    Stop-Ui
}

$out = [ordered]@{
    label = $Label
    payload = $payload
    deploy = $deploy
    packageFullName = $pkg.PackageFullName
    runs = $rows
}
if ($OutFile) {
    $out | ConvertTo-Json -Depth 6 | Set-Content $OutFile -Encoding utf8
    Write-Host "已写 $OutFile"
}
$out | ConvertTo-Json -Depth 6
