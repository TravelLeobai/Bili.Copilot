# 把 VapourSynth 便携版 + vs-rife 拉进 Assets\vapoursynth，随程序一起分发。
#
# 用法（在仓库根目录跑）：
#   pwsh -File tools\fetch-vapoursynth.ps1                  # 只拉 VS + python + rife 插件（约 50MB）
#   pwsh -File tools\fetch-vapoursynth.ps1 -WithModels      # 再拉模型（+约 400MB，nihui 整包只取一个）
#
# 产物目录：
#   src\Desktop\BiliCopilot.UI\Assets\vapoursynth\
#     python.exe / python3xx.dll / VapourSynth.dll ...
#     vs-plugins\librife_windows_x86-64.dll
#     models\rife-v4.25-lite\...
#
# 说明：
# - VapourSynth 便携包自带 python 运行库，但 mpv 的 vapoursynth 滤镜还要 python3xx.dll 在 PATH/同目录，
#   所以这里额外解一份「Windows embeddable package」，并把 VapourSynth 便携包盖在上面。
# - 拉完跑一次程序：右键 → 帧插值 → RIFE，若能挂上就说明环境齐了（日志里不会有降级提示）。

[CmdletBinding()]
param(
    [string]$VsTag = 'R82',
    [string]$PythonVersion = '3.13.9',
    [switch]$WithModels,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$repoRoot = Split-Path -Parent $PSScriptRoot
$target = Join-Path $repoRoot 'src\Desktop\BiliCopilot.UI\Assets\vapoursynth'
$temp = Join-Path ([System.IO.Path]::GetTempPath()) ("bili-vs-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))

function Write-Step($text) { Write-Host "==> $text" -ForegroundColor Cyan }

if ((Test-Path $target) -and -not $Force) {
    $existing = Get-ChildItem $target -File -ErrorAction SilentlyContinue
    if ($existing.Count -gt 0) {
        Write-Host "目标目录已有内容：$target（加 -Force 覆盖）" -ForegroundColor Yellow
        exit 0
    }
}

New-Item -ItemType Directory -Force -Path $target, $temp | Out-Null

try {
    # 1) VapourSynth 便携版
    $vsZip = Join-Path $temp "VapourSynth64-Portable-$VsTag.zip"
    $vsUrl = "https://github.com/vapoursynth/vapoursynth/releases/download/$VsTag/VapourSynth64-Portable-$VsTag.zip"
    Write-Step "下载 VapourSynth 便携版 $VsTag"
    Invoke-WebRequest -Uri $vsUrl -OutFile $vsZip -TimeoutSec 300
    Write-Step '解压 VapourSynth'
    Expand-Archive -Path $vsZip -DestinationPath $target -Force

    # 2) Python embeddable（提供 python3xx.dll）
    $pyZip = Join-Path $temp "python-$PythonVersion-embed-amd64.zip"
    $pyUrl = "https://www.python.org/ftp/python/$PythonVersion/python-$PythonVersion-embed-amd64.zip"
    Write-Step "下载 Python embeddable $PythonVersion"
    Invoke-WebRequest -Uri $pyUrl -OutFile $pyZip -TimeoutSec 300
    Write-Step '解压 Python'
    Expand-Archive -Path $pyZip -DestinationPath $target -Force

    # 打开 ._pth 里的 import site（libs 才能被找到）
    Get-ChildItem $target -Filter 'python*._pth' | ForEach-Object {
        $text = Get-Content $_.FullName -Raw
        $text = $text -replace '(?m)^#\s*import site', 'import site'
        Set-Content $_.FullName -Value $text -Encoding ascii
        Write-Host "    修好 $($_.Name)"
    }

    # 2.5) 用嵌入式 Python 把 VapourSynth 的 wheel 装进去
    #      R82 的便携包里只有 wheel\ 和 vs-plugins\，没有现成的 VapourSynth.dll ——
    #      必须 pip install 之后才会在 Lib\site-packages 下生成 vapoursynth 包与 VSScript.dll。
    Write-Step '安装 VapourSynth wheel'
    $wheel = Get-ChildItem (Join-Path $target 'wheel') -Filter 'vapoursynth-*.whl' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $wheel) {
        throw "便携包里没有 wheel\vapoursynth-*.whl，检查 $VsTag 的包结构"
    }

    $pipPyz = Join-Path $target 'pip.pyz'
    Invoke-WebRequest -Uri 'https://bootstrap.pypa.io/pip/pip.pyz' -OutFile $pipPyz -TimeoutSec 300

    $python = Join-Path $target 'python.exe'
    & $python $pipPyz install --no-warn-script-location --disable-pip-version-check $wheel.FullName
    if ($LASTEXITCODE -ne 0) {
        throw "pip install 失败（退出码 $LASTEXITCODE）"
    }

    # wheel 装完的产物：Lib\site-packages\vapoursynth\{libvapoursynth.dll, vsscript.dll, plugins\}
    # mpv 的 vapoursynth 滤镜靠 vsscript.dll 入口，认的就是这个位置.
    $vsDir = Join-Path $target 'Lib\site-packages\vapoursynth'
    if (-not (Test-Path (Join-Path $vsDir 'vsscript.dll'))) {
        throw '装完 wheel 仍找不到 vsscript.dll，检查 python 版本与 wheel 的 cp 标签是否匹配'
    }
    Write-Host "    VapourSynth: $($vsDir.Substring($target.Length + 1))\vsscript.dll"

    # vsscript.dll 的依赖（python3xx.dll、libvapoursynth.dll）必须和它在同一目录才能被 LoadLibrary 找到：
    # Windows 只会搜索「应用程序目录 + PATH」，不会搜索被加载 dll 自己的目录，
    # 实测缺 python313.dll 时 mpv 报 `Failed to load VapourSynth VSScript library ... 0x7e`.
    Copy-Item (Join-Path $target 'python3*.dll') $vsDir -Force -ErrorAction SilentlyContinue

    # 顺带瘦身：pdb 有 30MB，运行用不到.
    Get-ChildItem $vsDir -Filter '*.pdb' -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

    # 3) core.rife 插件
    Write-Step '下载 vs-rife 插件'
    # 插件放两处：VS 的 plugins 目录（wheel 安装体的实际查找路径）+ 便携包约定的 vs-plugins.
    $rifeDll = Join-Path $target 'Lib\site-packages\vapoursynth\plugins\librife_windows_x86-64.dll'
    New-Item -ItemType Directory -Force -Path (Split-Path $rifeDll) | Out-Null
    Invoke-WebRequest -Uri 'https://github.com/styler00dollar/VapourSynth-RIFE-ncnn-Vulkan/releases/latest/download/librife_windows_x86-64.dll' -OutFile $rifeDll -TimeoutSec 300

    # 4) 模型（可选，整包只取一个目录）
    if ($WithModels) {
        Write-Step '下载 RIFE 模型包（约 400MB，仅取 rife-v4.25-lite）'
        $modelZip = Join-Path $temp 'rife-ncnn-vulkan-windows.zip'
        Invoke-WebRequest -Uri 'https://github.com/nihui/rife-ncnn-vulkan/releases/latest/download/rife-ncnn-vulkan-20221029-windows.zip' -OutFile $modelZip -TimeoutSec 1800
        Write-Step '解压模型'
        $modelTemp = Join-Path $temp 'models'
        Expand-Archive -Path $modelZip -DestinationPath $modelTemp -Force
        $picked = Get-ChildItem $modelTemp -Directory -Recurse |
            Where-Object { $_.Name -eq 'rife-v4.25-lite' } |
            Select-Object -First 1
        if (-not $picked) {
            $picked = Get-ChildItem $modelTemp -Directory -Recurse |
                Where-Object { $_.Name -like 'rife-v4*' } |
                Select-Object -First 1
        }

        if ($picked) {
            $dest = Join-Path $target 'models'
            New-Item -ItemType Directory -Force -Path $dest | Out-Null
            Copy-Item $picked.FullName -Destination $dest -Recurse -Force
            Write-Host "    模型：$($picked.Name) → models\"
        } else {
            Write-Warning '模型包里没找到 rife-v4* 目录，跳过'
        }
    }

    # 模型要放两份：VS 的 models\ 与 plugins\models\ —— vs-rife 是按插件所在目录找 models 的，
    # 只放一份时会出现「模型明明在，却报 RIFE: failed to load model」（2026-12-01 实测）.
    $modelsDir = Join-Path $target 'Lib\site-packages\vapoursynth\models'
    $pluginModels = Join-Path $target 'Lib\site-packages\vapoursynth\plugins\models'
    if (Test-Path $modelsDir) {
        New-Item -ItemType Directory -Force -Path $pluginModels | Out-Null
        Copy-Item (Join-Path $modelsDir '*') $pluginModels -Recurse -Force
        Write-Host "    模型已同步到 plugins\models\"
    }

    Write-Step '完成'
    Get-ChildItem $target -File | Select-Object -First 12 | ForEach-Object { Write-Host ("    {0,-40} {1,8:N1} MB" -f $_.Name, ($_.Length / 1MB)) }
    Write-Host ''
    Write-Host '下一步：' -ForegroundColor Green
    Write-Host '  1) 重新构建（Assets\vapoursynth 会被复制到输出目录）'
    if (-not $WithModels) { Write-Host '  2) 模型还没拉：再跑一次加 -WithModels，否则 RIFE 会因找不到模型失败' -ForegroundColor Yellow }
}
finally {
    Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
}