<#
.SYNOPSIS
    把不在 git 里的原生资产同步进隔离 worktree（t64/t83 发布管线 bootstrap）。

.DESCRIPTION
    Assets/libmpv、Assets/ffmpeg、Assets/vapoursynth 三组都在 .gitignore 里，
    新 git worktree 检出后没有它们，直接构建会 MSB3030/EnsureLibMpvExists 缺文件。
    本脚本从主工作区把三组 robocopy 到 worktree 对应 Assets 目录，幂等可重复跑。
    libmpv 的历史备份 dll（*.bak-* / *.rife-*）不同步（它们也不该进发布包）。

    用法（任何干净 worktree 一次构建绿的前置）：
      pwsh -NoProfile -File tools\sync-worktree-assets.ps1 -WorktreePath E:\build-temp-dsh\wt-xxx
    tools/build-release.ps1 内部也调用本脚本。

.PARAMETER WorktreePath
    目标 worktree 根目录（含 src\Desktop\BiliCopilot.UI\Assets）。

.PARAMETER SourceRepo
    资产来源主工作区（默认本脚本所在仓库）。

.PARAMETER Groups
    要同步的资产组（默认 libmpv,ffmpeg,vapoursynth）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$WorktreePath,
    [string]$SourceRepo = '',
    [string[]]$Groups = @('libmpv', 'ffmpeg', 'vapoursynth')
)

$ErrorActionPreference = 'Stop'
if (-not $SourceRepo) { $SourceRepo = Split-Path -Parent $PSScriptRoot }
$WorktreePath = (Resolve-Path $WorktreePath).Path
$srcAssets = Join-Path $SourceRepo 'src\Desktop\BiliCopilot.UI\Assets'
$wtAssets = Join-Path $WorktreePath 'src\Desktop\BiliCopilot.UI\Assets'
if (-not (Test-Path $wtAssets)) { throw "$WorktreePath 不是本仓库的 worktree（缺 $wtAssets）" }

foreach ($dir in $Groups) {
    $s = Join-Path $srcAssets $dir
    if (-not (Test-Path $s)) { throw "主工作区缺少资产目录 $s（libmpv 先跑 tools/deploy-libmpv-assets.ps1；vapoursynth 先跑 tools/fetch-vapoursynth.ps1）" }
    $d = Join-Path $wtAssets $dir
    $rcArgs = @($s, $d, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/NP')
    if ($dir -eq 'libmpv') { $rcArgs += @('/XF', 'libmpv-2.dll.bak-*', 'libmpv-2.dll.rife-*') }
    & robocopy @rcArgs | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy $dir 失败 exit=$LASTEXITCODE" }
    $global:LASTEXITCODE = 0
    Write-Host "已同步 $dir -> $d"
}

$mpv = Join-Path $wtAssets 'libmpv\x64\libmpv-2.dll'
if ((Test-Path $wtAssets) -and -not (Test-Path $mpv)) {
    Write-Warning "x64 libmpv-2.dll 仍缺失：$mpv（x64 构建会失败）"
}
Write-Host '资产同步完成。'
exit 0