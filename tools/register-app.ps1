<#
.SYNOPSIS
  重新注册开发版（loose layout）应用，可顺带抬版本号.

.DESCRIPTION
  ⚠ 不要再用 `-creplace 'Version="x.y.z.w"'` 那种全局替换：
  那个正则会连 TargetDeviceFamily 的 MinVersion（应为 10.0.x）和
  PackageDependency（WindowsAppRuntime，应为 2.x）一起改写，
  改坏的 manifest 会让包进入 "Modified, NeedsRemediation"，启动报 0x80073CFC，
  而且「修复」也会失败（Register 0x80070057：manifest 不在包根/依赖不满足）。

  这里只改 Identity 那一行的 Version，别的 Version 一律不碰.

  ⚠ 另一个反复踩过的坑（2026-12-08）：包是「loose layout」注册在**构建输出目录**上。
  那个目录每构建一次就被改写，Windows 一比对文件哈希就认为包被篡改，
  状态变成 "Modified, NeedsRemediation"，之后**任何启动都失败（AppModel-Runtime 事件 6 /
  0x80073CFC）**，看起来就像「应用打不开了」。

  所以现在默认先把构建产物复制到一个**稳定的部署目录**（`src\_build\deploy\<配置>`），
  再从那里注册。这样重建只动构建目录，不会碰已注册的包。想恢复旧行为用 `-InPlace`.
#>
param(
    [string]$BinDir = (Join-Path $PSScriptRoot '..\src\_build\x64\Debug\BiliCopilot.UI\bin'),
    [string]$NewVersion = '',
    [string]$DeployDir = '',
    [switch]$InPlace,
    [switch]$NoRegister
)

$manifest = Join-Path $BinDir 'AppxManifest.xml'
if (-not (Test-Path $manifest)) { throw "找不到 $manifest，先构建一次" }

# 默认从稳定副本注册；-InPlace 时仍用构建目录（调试用，重建后需要重跑本脚本）
if (-not $InPlace) {
    if (-not $DeployDir) {
        $flavor = if ($BinDir -match '\\Debug\\') { 'Debug' } else { 'Release' }
        $DeployDir = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..\src\_build')).Path "deploy\$flavor"
    }
    if (-not (Test-Path $DeployDir)) { New-Item -ItemType Directory -Path $DeployDir -Force | Out-Null }
    Write-Host "复制到部署目录：$DeployDir"
    # /MIR 保证删掉构建目录里已不存在的旧文件（否则旧的 xbf/dll 会让包内容对不上）
    $null = robocopy $BinDir $DeployDir /MIR /NFL /NDL /NJH /NJS /NP
    if ($LASTEXITCODE -ge 8) { throw "robocopy 失败，退出码 $LASTEXITCODE" }
    $BinDir = $DeployDir
    $manifest = Join-Path $BinDir 'AppxManifest.xml'
    $global:LASTEXITCODE = 0
}

# 原生 DLL 指纹（t110 补）：注册出去的那份必须就是 cargo 现在编出来的那份。
# 为什么加这条：曾经 deploy/bin 里躺着 12-07 的旧 dll、target\release 已经是新构建，
# 「Rust 区间加速」静默回退到 C#，而注册包 Status 一直是 Ok —— 光看「文件在不在」抓不到。
$nativeName = 'bilicopilot_native.dll'
$builtNative = Join-Path (Split-Path -Parent $PSScriptRoot) "src\Native\BiliCopilot.Native\target\release\$nativeName"
$deployedNative = Join-Path $BinDir $nativeName
if (-not (Test-Path $deployedNative)) {
    throw "注册目录缺 $nativeName（$BinDir）：Rust 区间运算会静默回退 C#。先跑 pwsh -File tools\build-native.ps1，再重跑本脚本。"
}
if (Test-Path $builtNative) {
    $deployedHash = (Get-FileHash $deployedNative -Algorithm SHA256).Hash
    $builtHash = (Get-FileHash $builtNative -Algorithm SHA256).Hash
    if ($deployedHash -ne $builtHash) {
        throw ("注册目录的 $nativeName 陈旧：注册目录=$deployedHash（{0} B），target\release=$builtHash（{1} B）。先跑 pwsh -File tools\build-native.ps1（它会把新产物写进 bin），再重跑本脚本。" -f (Get-Item $deployedNative).Length, (Get-Item $builtNative).Length)
    }
    Write-Host ("原生 DLL 指纹一致：{0}（{1} B）" -f $deployedHash.Substring(0, 12), (Get-Item $deployedNative).Length)
}
else {
    Write-Warning "主检出没有 $builtNative，只确认了 $nativeName 存在，未比对指纹。"
}

$text = Get-Content $manifest -Raw
if ($NewVersion) {
    $pattern = '(<Identity\s+[^>]*?Version=")[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+(")'
    if ($text -notmatch $pattern) { throw '没找到 Identity 的 Version 属性' }
    $text = [regex]::Replace($text, $pattern, "`${1}$NewVersion`${2}")
    Set-Content $manifest -Value $text -Encoding utf8 -NoNewline
    Write-Host "Identity 版本 -> $NewVersion"
}

# 只校验 Identity 与依赖是否正确，防止历史事故复发
$identity = [regex]::Match($text, '<Identity\s+[^>]*Version="([^"]+)"').Groups[1].Value
$dep = [regex]::Match($text, '<PackageDependency Name="Microsoft.WindowsAppRuntime.2" MinVersion="([^"]+)"').Groups[1].Value
$tdf = [regex]::Matches($text, '<TargetDeviceFamily Name="[^"]+" MinVersion="([^"]+)"') | ForEach-Object { $_.Groups[1].Value }
Write-Host "Identity=$identity  WinAppRuntime>=$dep  TargetDeviceFamily>=$($tdf -join ',')"
if ($dep -and $dep -notmatch '^[0-9]+\.[0-9]+\.') { Write-Warning "PackageDependency 版本可疑：$dep" }
if ($tdf | Where-Object { $_ -notmatch '^10\.0\.' }) { Write-Warning 'TargetDeviceFamily MinVersion 应当是 10.0.x' }

Get-Process 'BiliCopilot*' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2

if (-not $NoRegister) {
    Get-AppxPackage -Name 'Richasy.BiliCopilot.Dev' -ErrorAction SilentlyContinue |
        ForEach-Object { Remove-AppxPackage -Package $_.PackageFullName -PreserveApplicationData -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 1
    Add-AppxPackage -Register $manifest -ForceUpdateFromAnyVersion
    Get-AppxPackage -Name 'Richasy.BiliCopilot*' | Format-List Name, Version, Status
}
