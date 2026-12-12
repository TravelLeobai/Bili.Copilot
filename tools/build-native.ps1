<#
.SYNOPSIS
    构建 Rust 原生层（bilicopilot_native.dll）并落到应用输出目录。

.DESCRIPTION
    去开发机特征（t64 发布工程 / t101）——原版把 cargo 写死在
    %USERPROFILE%\.cargo\bin\cargo.exe，并且要求目标 bin 目录已经存在（得先跑一次
    dotnet build），换机器或换顺序就静默不生效：

      1. cargo 查找顺序：-CargoPath 参数 → $env:CARGO → $env:CARGO_HOME\bin\cargo.exe →
         PATH 里的 cargo（where.exe）→ 明确报错（不猜、不写死盘符）。
      2. RUSTUP_HOME 不再默认写 D:\rust\rustup：环境变量已设就用；本机确有
         D:\rust\rustup 才沿用（cargo 能跑就说明工具链没坏，不需要它）；都没有就不设。
      3. 目标输出目录不存在就创建（Debug/Release 各一份），不再依赖构建顺序。
      4. cargo 失败 → 非零退出；并把 cargo 版本、rustc 版本、target triple 打进日志，
         方便和 MSIX 候选 manifest.json 里的 rustc/cargo 字段对上。
      5. 产物缺失/大小为 0 也算失败。

    -DeployCopy 会把 dll 额外复制进 src\_build\deploy\<Configuration>（register-app.ps1 注册的
    loose 开发包目录）。默认关：往已注册的开发包目录写文件会让包状态变成 Modified，
    需要重新 register；发布链路不依赖这个开关，MSIX 的 payload 由 build-release.ps1 归集。

.PARAMETER Configuration
    Release（默认）或 Debug，决定 cargo profile 与目标输出目录。

.PARAMETER CargoPath
    显式指定 cargo.exe。不传则按上面的查找顺序找。

.PARAMETER DeployCopy
    额外复制进 src\_build\deploy\<Configuration>（默认关，见上）。

.EXAMPLE
    pwsh -NoProfile -File tools\build-native.ps1
    pwsh -NoProfile -File tools\build-native.ps1 -Configuration Debug -DeployCopy
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release',
    [string]$CargoPath = '',
    [switch]$DeployCopy
)

$ErrorActionPreference = 'Stop'

function Write-Step([string]$msg) { Write-Host "==> $msg" }

try {
    $root = Split-Path -Parent $PSScriptRoot
    $crate = Join-Path $root 'src\Native\BiliCopilot.Native'
    if (-not (Test-Path (Join-Path $crate 'Cargo.toml'))) { throw "找不到 Rust 工程：$crate" }

    # ---------- 1. 找 cargo ----------
    $cargo = $null
    $cargoSource = $null
    if ($CargoPath) {
        if (-not (Test-Path $CargoPath)) { throw "-CargoPath 指向的 cargo 不存在：$CargoPath" }
        $cargo = (Resolve-Path $CargoPath).Path; $cargoSource = '-CargoPath'
    }
    elseif ($env:CARGO -and (Test-Path $env:CARGO)) {
        $cargo = $env:CARGO; $cargoSource = '$env:CARGO'
    }
    elseif ($env:CARGO_HOME -and (Test-Path (Join-Path $env:CARGO_HOME 'bin\cargo.exe'))) {
        $cargo = Join-Path $env:CARGO_HOME 'bin\cargo.exe'; $cargoSource = '$env:CARGO_HOME'
    }
    elseif (Test-Path (Join-Path $env:USERPROFILE '.cargo\bin\cargo.exe')) {
        # rustup 的默认安装位置（CARGO_HOME 未设时就是 %USERPROFILE%\.cargo）。
        # 本机 PATH 里没有 .cargo\bin（where.exe 找不到），所以这条不能省。
        $cargo = Join-Path $env:USERPROFILE '.cargo\bin\cargo.exe'; $cargoSource = 'rustup 默认位置'
    }
    else {
        $onPath = & where.exe cargo 2>$null
        if ($LASTEXITCODE -eq 0 -and $onPath) {
            $cargo = @($onPath)[0].Trim(); $cargoSource = 'PATH (where.exe)'
        }
    }
    if (-not $cargo) {
        throw '找不到 cargo。装 rustup，或把 cargo 加进 PATH，或用 -CargoPath 指定，或设 $env:CARGO / $env:CARGO_HOME。'
    }

    # rustc 跟着 cargo 走（同一工具链目录）；找不到就只记 n/a，不阻断。
    $rustc = Join-Path (Split-Path -Parent $cargo) 'rustc.exe'
    if (-not (Test-Path $rustc)) { $rustc = $null }

    # ---------- 2. 工具链环境（不猜盘符） ----------
    if (-not $env:RUSTUP_HOME -and (Test-Path 'D:\rust\rustup')) {
        # 本机历史位置：C 盘空间不足，rustup 装在 D 盘。别的机器不受影响。
        $env:RUSTUP_HOME = 'D:\rust\rustup'
        Write-Step "RUSTUP_HOME 未设，沿用本机历史位置 $env:RUSTUP_HOME"
    }

    # 注意：不要用 `| Select-Object -First 1` 截版本号——它会提前关管道，把子进程
    # 掐掉，$LASTEXITCODE 于是非零，看起来像「cargo 坏了」。
    $cargoVerRaw = & $cargo --version 2>&1
    if ($LASTEXITCODE -ne 0) { throw "cargo --version 失败（$cargo）：$($cargoVerRaw | Out-String)" }
    $cargoVer = (($cargoVerRaw | Out-String).Trim() -split "`r?`n")[0]
    $rustcVer = 'n/a'; $triple = 'unknown'
    if ($rustc) {
        $rustcRaw = & $rustc --version 2>&1
        if ($LASTEXITCODE -eq 0) { $rustcVer = (($rustcRaw | Out-String).Trim() -split "`r?`n")[0] }
        $vv = & $rustc -vV 2>&1
        $hostLine = ($vv | Out-String) -split "`r?`n" | Where-Object { $_ -like 'host:*' } | Select-Object -First 1
        if ($hostLine) { $triple = ($hostLine -replace '^host:\s*', '').Trim() }
    }
    Write-Step "cargo=$cargo（来源 $cargoSource）"
    Write-Step "$cargoVer / $rustcVer / target=$triple"

    # ---------- 3. 构建 ----------
    $profile = $Configuration.ToLowerInvariant()
    Push-Location $crate
    try {
        Write-Step "cargo build --$profile"
        & $cargo build "--$profile"
        if ($LASTEXITCODE -ne 0) { throw "cargo build 失败（退出码 $LASTEXITCODE）" }
    }
    finally { Pop-Location }

    $dll = Join-Path $crate "target\$profile\bilicopilot_native.dll"
    if (-not (Test-Path $dll)) { throw "cargo 报告成功但没找到产物：$dll" }
    $dllInfo = Get-Item $dll
    if ($dllInfo.Length -le 0) { throw "产物为 0 字节：$dll" }

    # ---------- 4. 落到输出目录（不存在就建） ----------
    # 两个配置都放一份：app 直接 P/Invoke 同目录的 dll，Debug/Release 谁先构建都能拿到。
    $targets = @(
        (Join-Path $root 'src\_build\x64\Debug\BiliCopilot.UI\bin'),
        (Join-Path $root 'src\_build\x64\Release\BiliCopilot.UI\bin')
    )
    if ($DeployCopy) { $targets += (Join-Path $root "src\_build\deploy\$Configuration") }
    foreach ($t in $targets) {
        if (-not (Test-Path $t)) { New-Item -ItemType Directory -Force -Path $t | Out-Null }
        Copy-Item $dll (Join-Path $t 'bilicopilot_native.dll') -Force
        Write-Host "已复制 -> $t"
    }

    Write-Host "OK: $([math]::Round($dllInfo.Length / 1KB)) KB / $cargoVer / $triple"
    exit 0
}
catch {
    Write-Host "构建失败：$($_ | Out-String)" -ForegroundColor Red
    exit 1
}
