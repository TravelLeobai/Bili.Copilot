<#
.SYNOPSIS
  把原生 RIFE 需要的二进制资产放进构建输出目录（这些文件不在 git 里）.

.DESCRIPTION
  libmpv-2.dll 必须是带 vf_rife 的 Richasy/mpv fork 构建（client API 2.12）；
  ONNX Runtime / DirectML 必须与 libmpv 同级，vf_rife 优先从同目录加载；
  模型走 vs-mlrt rife/ 11 通道布局.

  放在 src\_build\x64\Debug\BiliCopilot.UI\bin\Assets\libmpv\x64\ 下：
    libmpv-2.dll                     -- 带 vf_rife 的构建
    onnxruntime.dll                  -- 1.24.4 DirectML 版
    onnxruntime_providers_shared.dll
    DirectML.dll                     -- 1.15.4
    ggml*.dll / libwhisper.dll       -- 该构建的硬依赖
    models\rife.onnx                 -- 标准权重（Quality）
    models\rife_lite.onnx            -- lite 权重（Lite/Fast）

.NOTES
  资产来源见 docs/local-assets.md。缺文件时应用会退回旧 dll（无 vf_rife），补帧不可用.
#>
param(
    [string]$LibMpvDir = (Join-Path $PSScriptRoot '..\src\_build\x64\Debug\BiliCopilot.UI\bin\Assets\libmpv\x64'),
    [string]$SourceDir = ''
)

$required = @('libmpv-2.dll','models\rife.onnx','models\rife_lite.onnx')
$optional = @('onnxruntime.dll','onnxruntime_providers_shared.dll','DirectML.dll')

Write-Host "目标目录: $LibMpvDir"
if (-not (Test-Path $LibMpvDir)) { throw "目标目录不存在，先构建一次" }

if ($SourceDir) {
    Copy-Item (Join-Path $SourceDir '*') $LibMpvDir -Recurse -Force
    Write-Host "已从 $SourceDir 拷贝资产"
}

$missing = @()
foreach ($f in $required) { if (-not (Test-Path (Join-Path $LibMpvDir $f))) { $missing += $f } }
$warn = @()
foreach ($f in $optional) { if (-not (Test-Path (Join-Path $LibMpvDir $f))) { $warn += $f } }

if ($warn.Count -gt 0) {
    Write-Host ("可选依赖缺失（会退化成非零拷贝/纯 CPU 推理）: " + ($warn -join ", ")) -ForegroundColor Yellow
}
if ($missing.Count -eq 0) {
    Write-Host "必需资产齐全" -ForegroundColor Green
} else {
    Write-Host "缺以下文件:" -ForegroundColor Yellow
    $missing | ForEach-Object { Write-Host "  - $_" }
    exit 1
}

# 顺带确认 dll 真的带 vf_rife（只读前 8MB 的快速判据会引起误判，这里扫全文件）
$dll = Join-Path $LibMpvDir 'libmpv-2.dll'
$bytes = [System.IO.File]::ReadAllBytes($dll)
$text = [System.Text.Encoding]::ASCII.GetString($bytes)
$hasRife = $text.Contains('RIFE frame interpolation (DirectML)')
Write-Host ("libmpv vf_rife: " + $(if ($hasRife) { '有' } else { '没有（原生补帧不可用）' })) -ForegroundColor $(if ($hasRife) { 'Green' } else { 'Red' })
if (-not $hasRife) { exit 2 }

