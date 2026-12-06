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
#>
param(
    [string]$BinDir = (Join-Path $PSScriptRoot '..\src\_build\x64\Debug\BiliCopilot.UI\bin'),
    [string]$NewVersion = '',
    [switch]$NoRegister
)

$manifest = Join-Path $BinDir 'AppxManifest.xml'
if (-not (Test-Path $manifest)) { throw "找不到 $manifest，先构建一次" }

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
