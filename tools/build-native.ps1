# 构建 Rust 原生层并把它放到应用输出目录。
# 用法：pwsh -File tools\build-native.ps1 [-Configuration Release]
param([string]$Configuration = "Release")

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$crate = Join-Path $root "src\Native\BiliCopilot.Native"

# 本机把 RUSTUP_HOME 放在 D 盘（C 盘只剩几百 MB，工具链装不进去）。
if (-not $env:RUSTUP_HOME) { $env:RUSTUP_HOME = "D:\rust\rustup" }
$cargo = Join-Path $env:USERPROFILE ".cargo\bin\cargo.exe"
if (-not (Test-Path $cargo)) { throw "cargo 不在 $cargo；先跑 rustup 安装。" }

Push-Location $crate
try {
    & $cargo build "--$($Configuration.ToLower())"
    if ($LASTEXITCODE -ne 0) { throw "cargo build 失败（退出码 $LASTEXITCODE）" }
}
finally { Pop-Location }

$profileDir = if ($Configuration -eq "Release") { "release" } else { "debug" }
$dll = Join-Path $crate "target\$profileDir\bilicopilot_native.dll"
if (-not (Test-Path $dll)) { throw "没找到产物 $dll" }

# 落到 Debug / Release 两个输出目录，app 直接 P/Invoke 同目录的 dll。
$targets = @(
    (Join-Path $root "src\_build\x64\Debug\BiliCopilot.UI\bin"),
    (Join-Path $root "src\_build\x64\Release\BiliCopilot.UI\bin")
)
foreach ($t in $targets) {
    if (Test-Path $t) {
        Copy-Item $dll (Join-Path $t "bilicopilot_native.dll") -Force
        Write-Host "已复制 -> $t"
    }
}
Write-Host "OK: $([math]::Round((Get-Item $dll).Length/1KB)) KB"
