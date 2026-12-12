<#
.SYNOPSIS
    构建 Rust 原生层（bilicopilot_native.dll）并落到应用输出目录。

.DESCRIPTION
    去开发机特征（t64 发布工程 / t101 评审三条之二）——原版硬编码本机 Rust 工具链
    （cargo 写死 %USERPROFILE%\.cargo\bin，RUSTUP_HOME 写死 D:\rust\rustup），换机器、
    或目标 bin 目录还没被 dotnet build 建出来时，就静默不生效。现在：

      1. cargo 查找顺序（都不写死盘符）：
         -CargoPath → $env:CARGO → $env:CARGO_HOME\bin\cargo.exe →
         rustup 默认位置 %USERPROFILE%\.cargo\bin\cargo.exe → PATH 里的 cargo（where.exe）→
         明确报错并给可执行的修复建议。
      2. RUSTUP_HOME 查找顺序（同样不写死盘符）：
         -RustupHome → $env:RUSTUP_HOME → 用户级环境变量 → 机器级环境变量 →
         若 %USERPROFILE%\.rustup 存在则不干预（rustup 默认位置）→ 都没有就不设，
         交给 cargo 自己判断；cargo 起不来时把 stderr 原样抛出并提示设 RUSTUP_HOME。
         为什么不能只在代码里删掉 D:\ 了事：rustup 的 cargo 是代理，找不到工具链根时
         会去下载新通道（实测本机 C 盘满 → os error 112），所以必须有可覆盖的入口。
      3. Debug 走 cargo 的 dev profile（`--profile dev`，产物在 target\debug）。
         旧版传 `--debug` —— cargo 不认这个参数（1.100.1 实测只有 -r/--release 与
         --profile），`-Configuration Debug` 因此必失败；这也是「Debug 参数处理」的一条。
      4. 目标输出目录不存在就创建（Debug/Release 各一份），不再依赖 dotnet build 先跑。
      5. 构建失败 / 产物缺失 / 产物 0 字节 → 非零退出（fail-closed）。
      6. 工具链身份落盘：src\Native\BiliCopilot.Native\target\native-build.json 记
         cargo 路径与来源、cargo/rustc 版本、target triple、dll 大小与 sha256、复制目标、
         RUSTUP_HOME/CARGO_HOME —— build-release.ps1 直接读它写 manifest.json，
         不再各自探测工具链（两处探测正是「一边改了另一边没改」的来源）。

    -DeployCopy 会把 dll 额外复制进 src\_build\deploy\<Configuration>（register-app.ps1 注册的
    loose 开发包目录）。默认关：往已注册的开发包目录写文件会让包状态变成 Modified，
    需要重新 register；发布链路不依赖这个开关，MSIX 的 payload 由 build-release.ps1 归集。

.PARAMETER Configuration
    Release（默认）或 Debug。只影响 cargo profile 与目标输出目录。

.PARAMETER CargoPath
    显式指定 cargo.exe。不传则按上面的查找顺序找。

.PARAMETER RustupHome
    显式指定 rustup 工具链根（含 toolchains 目录）。不传则按环境变量链找。

.PARAMETER DeployCopy
    额外复制进 src\_build\deploy\<Configuration>（默认关，见上）。

.EXAMPLE
    pwsh -NoProfile -File tools\build-native.ps1
    pwsh -NoProfile -File tools\build-native.ps1 -Configuration Debug
    pwsh -NoProfile -File tools\build-native.ps1 -RustupHome D:\rust\rustup
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release',
    [string]$CargoPath = '',
    [string]$RustupHome = '',
    [switch]$DeployCopy
)

$ErrorActionPreference = 'Stop'

function Write-Step([string]$msg) { Write-Host "==> $msg" }

try {
    $root = Split-Path -Parent $PSScriptRoot
    $crate = Join-Path $root 'src\Native\BiliCopilot.Native'
    if (-not (Test-Path (Join-Path $crate 'Cargo.toml'))) { throw "找不到 Rust 工程：$crate" }

    # ---------- 1. 找 cargo（不猜盘符） ----------
    $cargo = $null
    $cargoSource = $null
    $userCargo = Join-Path $env:USERPROFILE '.cargo\bin\cargo.exe'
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
    elseif (Test-Path $userCargo) {
        # rustup 的默认安装位置（CARGO_HOME 未设时就是 %USERPROFILE%\.cargo）。
        # 本机 PATH 里没有 .cargo\bin（where.exe 找不到），所以这条不能省。
        $cargo = $userCargo; $cargoSource = 'rustup 默认位置'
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

    # ---------- 2. RUSTUP_HOME（同样不猜盘符） ----------
    $resolvedRustup = $RustupHome
    $rustupSource = if ($RustupHome) { '-RustupHome' } else { $null }
    if (-not $resolvedRustup -and $env:RUSTUP_HOME) { $resolvedRustup = $env:RUSTUP_HOME; $rustupSource = '$env:RUSTUP_HOME' }
    if (-not $resolvedRustup) {
        $u = [Environment]::GetEnvironmentVariable('RUSTUP_HOME', 'User')
        if ($u) { $resolvedRustup = $u; $rustupSource = '用户级环境变量' }
    }
    if (-not $resolvedRustup) {
        $m = [Environment]::GetEnvironmentVariable('RUSTUP_HOME', 'Machine')
        if ($m) { $resolvedRustup = $m; $rustupSource = '机器级环境变量' }
    }
    if (-not $resolvedRustup -and (Test-Path (Join-Path $env:USERPROFILE '.rustup'))) {
        # rustup 默认位置：不设，代理自己会找到，没必要覆盖。
        $rustupSource = 'rustup 默认位置（%USERPROFILE%\.rustup，不覆盖）'
    }

    if ($resolvedRustup) {
        if (-not (Test-Path $resolvedRustup)) { throw "-RustupHome/环境变量指向的 RUSTUP_HOME 不存在：$resolvedRustup" }
        $env:RUSTUP_HOME = $resolvedRustup
        Write-Step "RUSTUP_HOME=$env:RUSTUP_HOME（来源 $rustupSource）"
    }
    else {
        Write-Step "RUSTUP_HOME 未解析到（$rustupSource），交给 cargo 自己判断"
    }

    # 注意：不要用 `| Select-Object -First 1` 截版本号——它会提前关管道，把子进程
    # 掐掉，$LASTEXITCODE 于是非零，看起来像「cargo 坏了」。
    $cargoVerRaw = & $cargo --version 2>&1
    if ($LASTEXITCODE -ne 0) {
        $detail = ($cargoVerRaw | Out-String).Trim()
        throw @"
cargo 起不来（$cargo）：$detail

这是工具链根没找到的典型症状：rustup 的 cargo 是代理，找不到 RUSTUP_HOME 时会去下载新通道
（本机 C 盘满时报 os error 112）。修复任选其一：
  - 设环境变量 RUSTUP_HOME 指向 rustup 工具链根（含 toolchains\ 目录），再重跑；
  - 传 -RustupHome <工具链根>；
  - 用 -CargoPath 指向工具链里真正的 cargo.exe。
"@
    }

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

    # ---------- 3. 构建（Debug 走 dev profile：cargo 没有 --debug 参数） ----------
    $cargoProfile = if ($Configuration -eq 'Debug') { 'dev' } else { 'release' }
    $artifactDir = if ($Configuration -eq 'Debug') { 'debug' } else { 'release' }
    Push-Location $crate
    try {
        Write-Step "cargo build --profile $cargoProfile（$Configuration）"
        & $cargo build "--profile" $cargoProfile
        if ($LASTEXITCODE -ne 0) { throw "cargo build 失败（退出码 $LASTEXITCODE）" }
    }
    finally { Pop-Location }

    $dll = Join-Path $crate "target\$artifactDir\bilicopilot_native.dll"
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
    $copiedTo = @()
    foreach ($t in $targets) {
        if (-not (Test-Path $t)) {
            New-Item -ItemType Directory -Force -Path $t | Out-Null
            Write-Host "已创建目录 -> $t"
        }

        Copy-Item $dll (Join-Path $t 'bilicopilot_native.dll') -Force
        if (-not (Test-Path (Join-Path $t 'bilicopilot_native.dll'))) { throw "复制后仍找不到 dll：$t" }
        $copiedTo += $t
        Write-Host "已复制 -> $t"
    }

    # ---------- 5. 工具链身份落盘（build-release.ps1 读这份，不再自己探测） ----------
    $identity = [ordered]@{
        schemaVersion = 1
        configuration = $Configuration
        cargoProfile = $cargoProfile
        cargoPath = $cargo
        cargoSource = $cargoSource
        cargoVersion = $cargoVer
        rustcPath = $rustc
        rustcVersion = $rustcVer
        targetTriple = $triple
        rustupHome = $(if ($env:RUSTUP_HOME) { $env:RUSTUP_HOME } else { $null })
        rustupHomeSource = $rustupSource
        cargoHome = $(if ($env:CARGO_HOME) { $env:CARGO_HOME } else { $null })
        dll = $dll
        dllBytes = $dllInfo.Length
        dllSha256 = (Get-FileHash $dll -Algorithm SHA256).Hash.ToLowerInvariant()
        copiedTo = $copiedTo
        builtAt = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    }
    $identityPath = Join-Path $crate 'target\native-build.json'
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $identityPath) | Out-Null
    $identity | ConvertTo-Json -Depth 4 | Set-Content -Path $identityPath -Encoding utf8
    Write-Step "工具链身份 -> $identityPath"

    Write-Host "OK: $([math]::Round($dllInfo.Length / 1KB)) KB / $cargoVer / $triple"
    exit 0
}
catch {
    Write-Host "构建失败：$($_ | Out-String)" -ForegroundColor Red
    exit 1
}
