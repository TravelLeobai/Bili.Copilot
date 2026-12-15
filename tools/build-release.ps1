<#
.SYNOPSIS
    Release 发布流水线（t64）：快照构建 + dotnet publish + 原生依赖收集 -> dist/<sha12>/。

.DESCRIPTION
    流程（fail-closed：任何一步失败都不产出可安装候选，只留日志与 FAILED.txt）：
      1. 在独立 git worktree 里按指定提交（默认 HEAD）检出快照再构建。
         共享检出里其他波次正在改业务代码（2026-12-12 实测：同一命令十分钟内
         报错从 CS1574 变 CS0169），直接在主检出构建会把别人改到一半的代码打进包。
      2. 不在 git 里的原生资产（libmpv / ffmpeg / vapoursynth）由 tools/sync-worktree-assets.ps1
         从主检出 Assets 复制进 worktree（该脚本也可单独用于任何干净 worktree 的构建前置）；
         libmpv 的历史备份 dll（*.bak-* / *.rife-*）不进 worktree 也不进包。
         PRI249 限定符噪声（vapoursynth 的 RIFE-2.x / cpython-313 目录名）口径：
         不改目录名（内嵌 Python/插件运行时依赖路径）、不加 NoWarn 掩盖、备份 dll 打包排除。
      3. tools/build-native.ps1 编 Rust cdylib（bilicopilot_native.dll）。
      4. dotnet build Bili.Copilot.sln -c Release -p:Platform=x64（与团队验证命令一致）。
      5. dotnet publish UI 工程，走项目自带 win-x64.pubxml（SelfContained、非单文件）。
         必须传 -p:SolutionDir=<worktree>\src\：工程级构建里 SolutionDir 为空，
         UI.Models 的 resw AdditionalFiles 失效 -> ResourceGenerator 不生成 StringNames -> CS0246。
         publish 前必须先有完整 build（XAML MarkupCompilePass2 依赖 build 产出的 LocalAssembly）。
      6. 收集 publish 漏掉的文件：
         - Assets\libmpv\x64\models\*.onnx（csproj 的 None glob 不递归子目录，RIFE 模型必漏）
         - Assets\Logo\*（manifest 视觉资产，build/publish 都不带）
         - bilicopilot_native.dll（cargo 产物，不是工程项）
         - AppxManifest.xml / resources.pri / Reactor.pri（publish 若没带则从 build bin 补）
         - bin 里其余缺失文件按相对路径补齐（排除垃圾与 XML 文档）
      7. 校验：manifest 引用的文件都在（Logo 允许 scale-/targetsize- 限定变体）、
         libmpv-2.dll 含 vf_rife 标记、自包含运行时（coreclr.dll）在。
      8. 写 manifest.json：源码 SHA、依赖版本、逐文件 sha256。status=ok 是唯一可打包标记。

    本脚本不安装、不注册、不碰已注册的 dev 包（里面有真实用户登录态）。

.PARAMETER SourceRef
    要构建的提交（默认 HEAD）。worktree 以 detached 方式钉在该提交。

.PARAMETER Platform
    目前只支持 x64：arm64/x86 的 libmpv 资产缺失，EnsureLibMpvExists 会直接报错。

.PARAMETER DotnetPath
    .NET 11 SDK 的 dotnet.exe（默认 D:\dotnet\dotnet.exe）。

.PARAMETER DistRoot
    产物根目录（默认 <repo>\dist）。

.PARAMETER WorktreeRoot
    worktree 存放目录（默认 E:\build-temp-dsh，团队既有约定）。

.EXAMPLE
    pwsh -NoProfile -File tools\build-release.ps1
    pwsh -NoProfile -File tools\build-release.ps1 -SourceRef 874b6e9
#>
[CmdletBinding()]
param(
    [string]$SourceRef = 'HEAD',
    [ValidateSet('x64')][string]$Platform = 'x64',
    [string]$Configuration = 'Release',
    [string]$DotnetPath = 'D:\dotnet\dotnet.exe',
    [string]$DistRoot = '',
    [string]$WorktreeRoot = 'E:\build-temp-dsh',
    [string]$RustupHome = '',
    # 显式指定要打进包里的 bilicopilot_native.dll（不给就在 worktree 里 cargo 现编）。
    # 用途：Rust 构建跨目录不逐字节可复现（同尺寸、哈希不同），要「包里的 dll 与主检出产物
    # target\release 逐字节相同」时，就用 -NativeArtifact 指过去，并在报告里留两边的哈希。
    [string]$NativeArtifact = '',
    # P2：把发布产物编成 ReadyToRun（crossgen2 预编译，启动少做 JIT）。
    # 只在 CoreCLR 路径有意义：csproj 里若写了 <PublishAot>true</PublishAot>，R2R 会被忽略（两者是
    # 互斥的编译模型），所以这里检测到 PublishAot 就直接报错，而不是产出一个「以为有 R2R」的包。
    # t171：Release 发布默认启用 R2R（见 docs/perf/t146-r2r-ab.md）。安静窗口 3 轮 A/B（verify-d 实测）：
    #   appMs 中位 4414→2209（−50%，显著，判据 2205>1119）；wallMs 5527→2815（−49%，显著）；
    #   工作集/私有内存不显著；代价是 payload +102.7 MB（+16.3%）、MSIX +35 MB（+11.5%）、publish +~5 分钟。
    # 回退：-NoReadyToRun（等价于 -ReadyToRun:$false），manifest 的 publishReadyToRun 会记 False。
    [switch]$ReadyToRun = $true,
    [switch]$NoReadyToRun
)

$ErrorActionPreference = 'Stop'
# t171：-NoReadyToRun 是「关掉默认打开的 R2R」的回退开关（写成 -ReadyToRun:$false 也行）。
if ($NoReadyToRun) { $ReadyToRun = $false }
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $DistRoot) { $DistRoot = Join-Path $repoRoot 'dist' }
$rid = "win-$Platform"

# R2R 与 NativeAOT 是互斥的编译模型：一旦工程写成 PublishAot=true，publish 产物里没有 IL，
# PublishReadyToRun 会被忽略（不报错，但等于没开）。要评估 R2R 就得先确认工程里没开 AOT。
$uiCsprojPath = Join-Path $repoRoot 'src\Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj'
# 注释里就写着 <PublishAot>true</PublishAot> 的示例文本，必须先把 XML 注释剥掉再匹配。
$uiCsprojText = (Get-Content $uiCsprojPath -Raw) -replace '(?s)<!--.*?-->', ''
$csprojPublishAot = [bool]($uiCsprojText -match '<PublishAot>\s*true\s*</PublishAot>')
if ($ReadyToRun -and $csprojPublishAot) {
    throw '工程写了 <PublishAot>true</PublishAot>：R2R 与 NativeAOT 互斥，PublishReadyToRun 会被忽略。先关 AOT 再评估 R2R。'
}

# 垃圾文件模式：历史备份 dll、PRI 备份、XML 文档（运行不需要）。
$junkPatterns = @(
    'libmpv-2.dll.bak-*', 'libmpv-2.dll.rife-*',
    'resources.pri.old*', 'resources.pri.bak*', 'resources.pri.prelock*',
    '*.old2', '*.appxrecipe'
)
function Test-Junk([string]$name) {
    foreach ($p in $junkPatterns) { if ($name -like $p) { return $true } }
    return $false
}

# 发布必带清单（结构化）：group 便于按模块核对，note 写清「为什么它必须在包里」。
# 缺了非 optional 的项直接 fail —— 这是「构建失败不产出可安装候选」的一部分。
$requiredFiles = @(
    @{ path = 'BiliCopilot.UI.exe'; group = 'app'; note = '主程序（Windows.FullTrustApplication）' }
    @{ path = 'BiliCopilot.UI.dll'; group = 'app'; note = '业务程序集' }
    @{ path = 'BiliCopilot.UI.deps.json'; group = 'app'; note = '依赖图' }
    @{ path = 'BiliCopilot.UI.runtimeconfig.json'; group = 'app'; note = '运行时配置（含 runtime-async 开关）' }
    @{ path = 'AppxManifest.xml'; group = 'package'; note = 'MakeAppx 必需，publish 不输出、由 build bin 补' }
    @{ path = 'resources.pri'; group = 'package'; note = 'MRT 资源索引' }
    @{ path = 'Reactor.pri'; group = 'package'; note = 'Reactor 控件资源索引' }
    @{ path = 'coreclr.dll'; group = 'runtime'; note = '自包含 .NET 运行时' }
    @{ path = 'hostfxr.dll'; group = 'runtime'; note = 'host 解析' }
    @{ path = 'hostpolicy.dll'; group = 'runtime'; note = 'host 策略' }
    @{ path = 'System.Private.CoreLib.dll'; group = 'runtime'; note = 'BCL' }
    @{ path = 'Microsoft.Windows.ApplicationModel.Background.UniversalBGTask.dll'; group = 'winsdk'; note = 'WindowsAppSDKBackgroundTask=true 的 COM 适配器' }
    @{ path = 'Assets/libmpv/x64/libmpv-2.dll'; group = 'player'; note = 'RIFE 定制版 libmpv（vf_rife）' }
    @{ path = 'Assets/libmpv/x64/onnxruntime.dll'; group = 'player'; note = 'libmpv 内置 ONNX 运行时' }
    @{ path = 'Assets/libmpv/x64/DirectML.dll'; group = 'player'; note = 'RIFE DirectML EP' }
    @{ path = 'Assets/libmpv/x64/models/rife.onnx'; group = 'player'; note = 'RIFE 模型（csproj glob 不递归子目录，脚本补收）' }
    @{ path = 'Assets/libmpv/x64/models/rife_lite.onnx'; group = 'player'; note = 'RIFE 轻量模型' }
    # 帧插值（VapourSynth / core.rife）真正加载的那份模型：只保留 plugins\models 这一份，
    # 与 vapoursynth\models 逐字节相同但插件只认插件目录（实测见 §6f 排除理由）。
    @{ path = 'vapoursynth/Lib/site-packages/vapoursynth/plugins/models/rife-v4.25-lite_ensembleFalse/flownet.bin'; group = 'player'; note = 'core.rife v4.25-lite 权重（plugins\models 是插件实际读取的位置）' }
    @{ path = 'vapoursynth/Lib/site-packages/vapoursynth/plugins/models/rife-v4.4_ensembleFalse_fastTrue/flownet.bin'; group = 'player'; note = 'core.rife v4.4-fast 权重' }
    @{ path = 'Assets/libmpv/x64/libwhisper.dll'; group = 'player'; note = '字幕/语音模型后端' }
    @{ path = 'onnxruntime.dll'; group = 'ai'; note = 'Richasy.WinUIKernel.AI contentFiles 资产' }
    @{ path = 'DirectML.dll'; group = 'ai'; note = 'AI 推理 DirectML EP' }
    @{ path = 'bilicopilot_native.dll'; group = 'native'; note = 'Rust cdylib（tools/build-native.ps1 产物，非工程项）' }
    @{ path = 'Assets/ffmpeg/x64/ffmpeg.exe'; group = 'tools'; note = '转码/截图' }
    @{ path = 'Assets/bbdown/x64/BBDown.exe'; group = 'tools'; note = '下载后端' }
    @{ path = 'Assets/visor/x64/BiliCopilot.Visor.exe'; group = 'tools'; note = '独立 AOT 进程' }
    @{ path = 'Assets/basic-mpv.conf'; group = 'player'; note = 'mpv 基础配置' }
)
$requiredDirs = @(
    @{ dir = 'Assets/Anime4K'; pattern = '*.glsl'; min = 30; note = 'Anime4K 着色器（超分/降噪）' }
    @{ dir = 'Assets/ArtCNN'; pattern = '*.glsl'; min = 8; note = 'ArtCNN 着色器' }
    @{ dir = 'Assets/nnedi3'; pattern = '*.glsl'; min = 10; note = 'nnedi3 着色器' }
    @{ dir = 'Assets/igv'; pattern = '*.glsl'; min = 7; note = 'FSRCNNX / SSim 着色器' }
    @{ dir = 'Assets/Ravu'; pattern = '*.hook'; min = 6; note = 'RAVU 着色器 hook' }
    @{ dir = 'Assets/Logo'; pattern = '*.png'; min = 45; note = '清单视觉资产（build/publish 都不输出）' }
    @{ dir = 'Assets/WebPlayer'; pattern = '*'; min = 2; note = 'Web 播放页 + shaka' }
    @{ dir = 'vapoursynth'; pattern = '*'; min = 1; optional = $true; note = '帧插值便携运行时（tools/fetch-vapoursynth.ps1 可选资产，存在才复制）' }
)

function Invoke-Logged {
    param([string]$Label, [string]$LogPath, [scriptblock]$Body)
    Write-Host "==> $Label"
    & $Body 2>&1 | Tee-Object -FilePath $LogPath | ForEach-Object { Write-Host "    $_" }
    if ($LASTEXITCODE -ne 0) { throw "$Label 失败（exit=$LASTEXITCODE），日志：$LogPath" }
}

$sha = $null; $distDir = $null; $payload = $null
try {
    # ---------- 0. 源码快照定位 ----------
    $sha = (git -C $repoRoot rev-parse "$SourceRef^{commit}").Trim()
    if ($LASTEXITCODE -ne 0 -or $sha -notmatch '^[0-9a-f]{40}$') { throw "无法解析 SourceRef=$SourceRef" }
    $sha12 = $sha.Substring(0, 12)
    $dirty = [bool](git -C $repoRoot status --porcelain --untracked-files=no)
    $distDir = Join-Path $DistRoot $sha12
    $payload = Join-Path $distDir 'payload'
    $logDir = Join-Path $distDir 'logs'
    New-Item -ItemType Directory -Force -Path $distDir, $logDir | Out-Null
    Remove-Item (Join-Path $distDir 'FAILED.txt') -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $distDir 'manifest.json') -ErrorAction SilentlyContinue
    if (Test-Path $payload) { Remove-Item $payload -Recurse -Force }
    Write-Host "源码快照 $sha（主检出 tracked 改动: $dirty；worktree 只构建已提交内容）"

    # ---------- 1. worktree ----------
    $wt = Join-Path $WorktreeRoot "wt-release-$sha12"
    if (Test-Path $wt) {
        $wtHead = (git -C $wt rev-parse HEAD).Trim()
        if ($wtHead -ne $sha) { throw "worktree $wt 已存在但 HEAD=$wtHead 与目标 $sha 不符；请先 git worktree remove 它" }
        Write-Host "复用 worktree $wt"
    }
    else {
        New-Item -ItemType Directory -Force -Path $WorktreeRoot | Out-Null
        Invoke-Logged 'git worktree add' (Join-Path $logDir 'worktree.log') {
            git -C $repoRoot worktree add --detach $wt $sha
        }
    }

    # ---------- 2. 不在 git 里的原生资产（libmpv / ffmpeg / vapoursynth） ----------
    Invoke-Logged 'sync-worktree-assets' (Join-Path $logDir 'assets.log') {
        & (Join-Path $PSScriptRoot 'sync-worktree-assets.ps1') -WorktreePath $wt -SourceRepo $repoRoot
    }

    # 目标提交的 csproj 才是权威：PublishAot 开着的话 R2R 不生效（上面的检查读的是主检出）。
    $wtCsproj = (Get-Content (Join-Path $wt 'src\Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj') -Raw) -replace '(?s)<!--.*?-->', ''
    $csprojPublishAot = [bool]($wtCsproj -match '<PublishAot>\s*true\s*</PublishAot>')
    if ($ReadyToRun -and $csprojPublishAot) {
        throw "目标提交 $($sha.Substring(0,12)) 的 csproj 写了 <PublishAot>true</PublishAot>：R2R 与 NativeAOT 互斥，PublishReadyToRun 会被忽略。"
    }
    $wtAssets = Join-Path $wt 'src\Desktop\BiliCopilot.UI\Assets'
    $srcAssets = Join-Path $repoRoot 'src\Desktop\BiliCopilot.UI\Assets'
    $libmpv = Join-Path $wtAssets "libmpv\$Platform\libmpv-2.dll"
    if (-not (Test-Path $libmpv)) { throw "worktree 缺少 $libmpv" }

    # ---------- 3. Rust 原生库 ----------
    # RUSTUP_HOME 只透传调用方显式给的值：脚本自己不猜盘符（t101 评审第 1 条）。
    if ($NativeArtifact) {
        # 用调用方指定的产物：要求 crate 源码干净（worktree 是目标提交的干净检出，
        # 主检出的 src/Native 也必须无未提交改动），这样「指定的 dll」就是这份源码编出来的。
        $nativeDll = (Resolve-Path $NativeArtifact).Path
        if (-not (Test-Path $nativeDll)) { throw "-NativeArtifact 不存在：$NativeArtifact" }
        $crateDirty = git -C $repoRoot status --porcelain -- src/Native/
        if ($crateDirty) { throw "-NativeArtifact 模式下主检出 src/Native 有未提交改动，产物与提交不对应：`n$crateDirty" }
        Write-Host "==> 原生库使用指定产物（不重编 cargo）：$nativeDll"
        Write-Host ("    主检出 crate 干净；worktree 检出 = {0}" -f $sha)
    }
    else {
        $nativeArgs = @{ Configuration = $Configuration }
        if ($RustupHome) { $nativeArgs['RustupHome'] = $RustupHome }
        Invoke-Logged 'build-native (cargo)' (Join-Path $logDir 'native.log') {
            & (Join-Path $wt 'tools\build-native.ps1') @nativeArgs
        }
        $nativeDll = Join-Path $wt "src\Native\BiliCopilot.Native\target\release\bilicopilot_native.dll"
        if (-not (Test-Path $nativeDll)) { throw "cargo 产物缺失：$nativeDll" }
    }

    # 工具链身份由 build-native.ps1 落盘（cargo 路径/来源、cargo·rustc 版本、target triple、
    # dll 大小与 sha256）。发布脚本不再自己探测工具链 —— 两处探测正是「一边改了另一边没改」的来源。
    # -NativeArtifact 模式没有 worktree 构建，身份取主检出那份；主检出也没有就如实记 n/a
    # （仍然核对 artifact 的尺寸与哈希，见 6g）。
    $nativeIdentityPath = Join-Path $wt 'src\Native\BiliCopilot.Native\target\native-build.json'
    if (-not (Test-Path $nativeIdentityPath) -and $NativeArtifact) {
        $nativeIdentityPath = Join-Path $repoRoot 'src\Native\BiliCopilot.Native\target\native-build.json'
        if (Test-Path $nativeIdentityPath) { Write-Host "==> 工具链身份取自主检出：$nativeIdentityPath" }
    }
    if (-not (Test-Path $nativeIdentityPath)) {
        if ($NativeArtifact) {
            Write-Warning '没有 native-build.json（主检出也没跑过 build-native.ps1）：工具链身份记为 n/a，只核对产物尺寸/哈希。'
            $nativeIdentity = [pscustomobject]@{ cargoVersion = 'n/a（-NativeArtifact 模式）'; source = 'artifact' }
        }
        else { throw "缺少工具链身份文件（build-native.ps1 未产出）：$nativeIdentityPath" }
    }
    else { $nativeIdentity = Get-Content $nativeIdentityPath -Raw | ConvertFrom-Json }
    if (-not $nativeIdentity.cargoVersion) { throw "工具链身份文件缺少 cargoVersion：$nativeIdentityPath" }

    # ---------- 4. 解决方案构建 ----------
    $srcDir = Join-Path $wt 'src'
    Push-Location $srcDir
    try {
        Invoke-Logged "dotnet build sln ($Configuration|$Platform)" (Join-Path $logDir 'build.log') {
            & $DotnetPath build Bili.Copilot.sln -c $Configuration -p:Platform=$Platform -m:1 -nodeReuse:false
        }

        # ---------- 5. publish ----------
        # SolutionDir 必须显式传（见 .DESCRIPTION 第 5 条）；PublishDir 指到主检出 dist。
        # R2R 显式传 true/false：csproj 里是 False，靠命令行覆写才生效（全局属性）。
        $publishArgs = @('publish', 'Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj', '-c', $Configuration, "-p:Platform=$Platform", "-p:SolutionDir=$srcDir\", "-p:PublishDir=$payload\", "-p:PublishReadyToRun=$($ReadyToRun.IsPresent.ToString().ToLowerInvariant())", '-m:1', '-nodeReuse:false')
        Invoke-Logged 'dotnet publish UI' (Join-Path $logDir 'publish.log') {
            & $DotnetPath @publishArgs
        }
    }
    finally { Pop-Location }

    $bin = Join-Path $srcDir "_build\$Platform\$Configuration\BiliCopilot.UI\bin"
    if (-not (Test-Path (Join-Path $payload 'BiliCopilot.UI.exe'))) { throw "publish 输出缺少主程序 exe" }

    # ---------- 6. 收集 ----------
    $collected = [System.Collections.Generic.List[object]]::new()
    function Copy-IntoPayload {
        param([string]$Source, [string]$RelPath, [string]$Reason)
        $dst = Join-Path $payload $RelPath
        if (Test-Path $dst) { return }
        if (-not (Test-Path $Source)) { throw "收集失败：$RelPath 缺少来源（$Reason）：$Source" }
        New-Item -ItemType Directory -Force -Path (Split-Path $dst -Parent) | Out-Null
        Copy-Item $Source $dst -Force
        $collected.Add([pscustomobject]@{ path = $RelPath; source = $Source; reason = $Reason })
    }

    # 6a. bin 兜底：publish 没带的文件按相对路径补（排除垃圾与 XML 文档）。
    Get-ChildItem $bin -Recurse -File | ForEach-Object {
        $rel = $_.FullName.Substring($bin.Length + 1)
        if (Test-Junk $_.Name) { return }
        if ($_.Extension -eq '.xml' -and $_.Name -ne 'AppxManifest.xml') { return }
        Copy-IntoPayload $_.FullName $rel 'publish 未携带，从 build bin 补齐'
    }
    # 6b. RIFE 模型（csproj glob 不递归，必漏）。
    foreach ($m in 'rife.onnx', 'rife_lite.onnx') {
        Copy-IntoPayload (Join-Path $wtAssets "libmpv\$Platform\models\$m") "Assets\libmpv\$Platform\models\$m" 'RIFE 模型：csproj None glob 不递归子目录'
    }
    foreach ($m in 'rife_fp16.onnx', 'rife_lite_fp16.onnx') {
        $optModel = Join-Path $wtAssets "libmpv\$Platform\models\$m"
        if (Test-Path $optModel) {
            Copy-IntoPayload $optModel "Assets\libmpv\$Platform\models\$m" 'RIFE Mixed-FP16 优化模型（可选随包）'
        }
    }
    # 6c. Logo（manifest 视觉资产，build/publish 都不带）。
    Get-ChildItem (Join-Path $srcAssets 'Logo') -File | ForEach-Object {
        Copy-IntoPayload $_.FullName "Assets\Logo\$($_.Name)" 'manifest 视觉资产，构建不输出'
    }
    # 6d. Rust 原生库。
    Copy-IntoPayload $nativeDll 'bilicopilot_native.dll' 'cargo cdylib，非工程项'

    # 6e. 垃圾清扫（publish 可能把 bin 的备份 dll 带进来）。
    $excluded = [System.Collections.Generic.List[string]]::new()
    Get-ChildItem $payload -Recurse -File | Where-Object { Test-Junk $_.Name } | ForEach-Object {
        $excluded.Add($_.FullName.Substring($payload.Length + 1))
        Remove-Item $_.FullName -Force
    }

    # 6f. 体积排除（t83 安全裁剪）。每条都必须有「实测依据 + 保留了什么」，并在 manifest.json 留痕。
    #     只删运行期用不到的东西；删过的路径由 make-msix 的 forbidden 前缀反向兜住，防止规则被改坏后悄悄回流。
    $payloadExcludes = @(
        @{
            glob   = 'vapoursynth\wheel\*.whl'
            reason = 'VapourSynth 便携包的 pip 安装轮子，运行期用的是已解包的 Lib\site-packages\vapoursynth。实测 2026-12-13：把 wheel\ 改名后 python.exe 里 import vapoursynth + core.rife.RIFE 仍 OK（frames=10）。代价：包内无法离线重装 VapourSynth（只有 tools/fetch-vapoursynth.ps1 用这个 whl，运行不用）。'
        }
        @{
            glob   = 'vapoursynth\Lib\site-packages\vapoursynth\models\**\*'
            reason = '与 vapoursynth\Lib\site-packages\vapoursynth\plugins\models\** 逐文件 SHA256 相同（flownet.bin 11276252 B、flownet.param 两份一致）。实测：只留 plugins\models → RIFE OK；只留 vapoursynth\models → RIFE FAIL「failed to load model」。因此**保留 plugins\models**（vs-rife 按插件所在目录找 models），删掉这份重复的。'
        }
    )
    $sizeExcluded = [System.Collections.Generic.List[object]]::new()
    foreach ($rule in $payloadExcludes) {
        $absGlob = Join-Path $payload $rule.glob
        foreach ($f in (Get-ChildItem $absGlob -File -ErrorAction SilentlyContinue)) {
            $rel = $f.FullName.Substring($payload.Length + 1)
            $sizeExcluded.Add([pscustomobject]@{ path = $rel.Replace('\', '/'); bytes = $f.Length; reason = $rule.reason })
            Remove-Item $f.FullName -Force
        }
    }
    $excludedBytes = ($sizeExcluded | Measure-Object -Property bytes -Sum).Sum
    if (-not $excludedBytes) { $excludedBytes = 0 }
    Write-Host ("    体积排除：{0} 个文件 / {1:N1} MB" -f $sizeExcluded.Count, ($excludedBytes / 1MB))

    # 6g. 原生 DLL 指纹断言（t110 补，教训来自「包里发的还是 12-07 的旧 dll」）。
    #     bin 里可能同时躺着多份不同年代的同名 dll（Debug bin 陈旧、Release bin 新、deploy 更旧），
    #     光看「文件存在」永远不会红。这里比 SHA256：
    #       ① payload 里那份 == 本次 cargo 在 worktree 里编出来的那份（硬断言）；
    #       ② payload 里那份 == 主检出 src\Native\...\target\release 的产物（硬断言，存在时）。
    $payloadNative = Join-Path $payload 'bilicopilot_native.dll'
    if (-not (Test-Path $payloadNative)) { throw 'payload 缺 bilicopilot_native.dll（Rust 区间加速会静默回退 C#）' }
    $payloadNativeHash = (Get-FileHash $payloadNative -Algorithm SHA256).Hash
    $builtNativeHash = (Get-FileHash $nativeDll -Algorithm SHA256).Hash
    if ($payloadNativeHash -ne $builtNativeHash) {
        throw ("payload 的 bilicopilot_native.dll 不是本次 cargo 产物：payload=$payloadNativeHash（{0} B），构建=$builtNativeHash（{1} B，{2}）" -f (Get-Item $payloadNative).Length, (Get-Item $nativeDll).Length, $nativeDll)
    }
    $mainNative = Join-Path $repoRoot "src\Native\BiliCopilot.Native\target\release\bilicopilot_native.dll"
    # 与主检出比尺寸的前提：主检出 HEAD == 本次构建的 $sha，且 src/Native 无未提交改动。
    # 否则主检出那份产物本来就不是这份源码编的（别的任务在改 Rust / 主检出已推进），
    # 尺寸不同是必然的，不能当陈旧件报错（t146 实测：主检出带未提交的 jump_time.rs = 254976 B，
    # worktree 按 6356054 编出 251392 B）。此时只保留「payload == 本次构建」这一半硬断言。
    $mainHead = (git -C $repoRoot rev-parse HEAD 2>$null | Out-String).Trim()
    $mainNativeDirty = (git -C $repoRoot status --porcelain -- src/Native/ 2>$null | Out-String).Trim()
    $mainComparable = ($mainHead -eq $sha) -and (-not $mainNativeDirty)
    $mainNativeHash = $null
    if (Test-Path $mainNative) {
        $mainNativeHash = (Get-FileHash $mainNative -Algorithm SHA256).Hash
        if ($mainNativeHash -ne $payloadNativeHash) {
            if (-not $mainComparable) {
                Write-Warning ("跳过「payload vs 主检出产物」比对：主检出 HEAD={0}（本次构建 {1}），src/Native 未提交改动={2}。payload={3}，主检出={4}" -f $mainHead.Substring(0, [Math]::Min(12, $mainHead.Length)), $sha.Substring(0, 12), ([bool]$mainNativeDirty), $payloadNativeHash.Substring(0, 12), $mainNativeHash.Substring(0, 12))
            }
            elseif ((Get-Item $mainNative).Length -ne (Get-Item $payloadNative).Length) {
                # 同源、干净、却尺寸不同 = 真的打了别的构建，直接失败。
                throw ("payload 的 bilicopilot_native.dll 与主检出产物尺寸不同：payload={0} B / {1}，主检出={2} B / {3}（{4}）。这是陈旧件，先跑 tools\build-native.ps1" -f (Get-Item $payloadNative).Length, $payloadNativeHash, (Get-Item $mainNative).Length, $mainNativeHash, $mainNative)
            }
            else {
                # 同尺寸不同哈希 = 跨目录构建（Rust 把构建路径嵌进产物），不是陈旧件。
                Write-Warning ("payload 的 bilicopilot_native.dll 与主检出产物同尺寸（{0} B）但哈希不同：payload={1}，主检出={2}。属跨目录构建的路径嵌入差异，不是陈旧件；要逐字节相同请用 -NativeArtifact 指主检出产物。" -f (Get-Item $payloadNative).Length, $payloadNativeHash.Substring(0, 12), $mainNativeHash.Substring(0, 12))
            }
        }
    }
    else {
        Write-Warning "主检出没有 $mainNative，跳过「payload vs 主检出产物」这一半比对（只有本次构建自校验）。"
    }
    Write-Host ("    原生 DLL 指纹：{0} B / {1}（本次构建产物；与主检出比对={2}）" -f (Get-Item $payloadNative).Length, $payloadNativeHash.Substring(0, 12), $(if ($mainComparable) { '已比对' } else { '跳过-主检出不对应' }))

    # ---------- 7. 校验 ----------
    $warnings = [System.Collections.Generic.List[string]]::new()
    [xml]$appx = Get-Content (Join-Path $payload 'AppxManifest.xml') -Raw
    $ns = New-Object System.Xml.XmlNamespaceManager($appx.NameTable)
    $ns.AddNamespace('a', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
    $ns.AddNamespace('uap', 'http://schemas.microsoft.com/appx/manifest/uap/windows10')
    $ns.AddNamespace('com', 'http://schemas.microsoft.com/appx/manifest/com/windows10')

    function Test-PayloadFile([string]$rel) {
        $p = Join-Path $payload $rel
        if (Test-Path $p) { return $true }
        # MRT 限定变体：base.scale-*.png / base.targetsize-* / base.altform-*
        $dir = Split-Path $p -Parent; $base = [System.IO.Path]::GetFileNameWithoutExtension($p)
        if (Test-Path $dir) {
            $hit = Get-ChildItem $dir -File | Where-Object { $_.Name -like "$base.scale-*" -or $_.Name -like "$base.targetsize-*" -or $_.Name -like "$base.altform-*" }
            if ($hit) { return $true }
        }
        return $false
    }

    $refs = [System.Collections.Generic.List[string]]::new()
    $refs.Add($appx.SelectSingleNode('//a:Application/@Executable', $ns).Value)
    foreach ($n in $appx.SelectNodes('//a:Properties/a:Logo', $ns)) { $refs.Add($n.InnerText) }
    foreach ($n in $appx.SelectNodes('//uap:VisualElements/@*', $ns)) {
        if ($n.Name -match 'Logo$|Image$') { $refs.Add($n.Value) }
    }
    foreach ($n in $appx.SelectNodes('//uap:DefaultTile/@*', $ns)) {
        if ($n.Name -match 'Logo$') { $refs.Add($n.Value) }
    }
    foreach ($n in $appx.SelectNodes('//uap:SplashScreen/@Image', $ns)) { $refs.Add($n.Value) }
    foreach ($n in $appx.SelectNodes('//a:InProcessServer/a:Path', $ns)) { $refs.Add($n.InnerText) }
    foreach ($r in ($refs | Sort-Object -Unique)) {
        if (-not (Test-PayloadFile $r)) { throw "manifest 引用的文件不在 payload：$r" }
    }
    # com:ExeServer 路径是源模板遗留问题（指向不存在的子目录），MakeAppx 不校验它；
    # 只记录警告，不在发布脚本里擅自改激活路径。
    foreach ($n in $appx.SelectNodes('//com:ExeServer/@Executable', $ns)) {
        if (-not (Test-PayloadFile $n.Value)) {
            $warnings.Add("com:ExeServer Executable=$($n.Value) 在包内不存在（源 Package.appxmanifest 模板遗留；影响 toast/后台 COM 激活，需业务侧修源模板）")
        }
    }

    $mpv = Join-Path $payload "Assets\libmpv\$Platform\libmpv-2.dll"
    $bytes = [System.IO.File]::ReadAllBytes($mpv)
    $marker = [System.Text.Encoding]::ASCII.GetBytes('RIFE frame interpolation (DirectML)')
    $found = $false
    for ($i = 0; $i -le $bytes.Length - $marker.Length; $i++) {
        $ok = $true
        for ($j = 0; $j -lt $marker.Length; $j++) { if ($bytes[$i + $j] -ne $marker[$j]) { $ok = $false; break } }
        if ($ok) { $found = $true; break }
    }
    if (-not $found) { throw 'libmpv-2.dll 缺少 vf_rife 标记（不是 RIFE 定制版）' }
    # 必带清单逐项核对，同时产出结构化 inventory（写进 manifest.json，供发布报告/审计用）。
    $collectedPaths = @($collected | ForEach-Object { ($_.path -replace '\\', '/') })
    $inventory = [System.Collections.Generic.List[object]]::new()
    foreach ($r in $requiredFiles) {
        $present = Test-PayloadFile $r.path
        $src = if (-not $present) { 'missing' }
        elseif ($collectedPaths -contains $r.path) { 'collected' }
        else { 'publish' }
        $inventory.Add([pscustomobject]@{ kind = 'file'; path = $r.path; group = $r.group; present = $present; source = $src; note = $r.note })
        if (-not $present) { throw "payload 缺少必带文件：$($r.path)（$($r.group)：$($r.note)）" }
    }
    foreach ($d in $requiredDirs) {
        $dirPath = Join-Path $payload $d.dir
        $count = 0
        if (Test-Path $dirPath) {
            $count = @(Get-ChildItem $dirPath -File -Recurse | Where-Object { $_.Name -like $d.pattern }).Count
        }
        $ok = $count -ge $d.min
        # optional 一起写进清单：make-msix.ps1 读这份清单断言 MSIX 内容时，
        # 可选资产（vapoursynth）缺了只记警告、必带项缺了直接失败 —— 两边口径一致。
        $inventory.Add([pscustomobject]@{ kind = 'dir'; path = $d.dir; group = 'assets'; present = $ok; source = $(if (Test-Path $dirPath) { 'publish' } else { 'missing' }); count = $count; min = $d.min; optional = [bool]$d.optional; note = $d.note })
        if (-not $ok) {
            if ($d.optional) { $warnings.Add("可选资产缺少：$($d.dir)（需要时跑 tools/fetch-vapoursynth.ps1）") }
            else { throw "payload 缺少必带着色器/资产：$($d.dir)（$($d.pattern) 只有 $count 个，要求 ≥ $($d.min)）" }
        }
    }

    # ---------- 8. manifest.json ----------
    $packages = @{}
    [xml]$pkgProps = Get-Content (Join-Path $repoRoot 'src\Directory.Packages.props') -Raw
    foreach ($n in $pkgProps.SelectNodes('//PackageVersion')) { $packages[$n.Include] = $n.Version }
    $nativeAssets = @{}
    foreach ($f in Get-ChildItem (Join-Path $payload "Assets\libmpv\$Platform") -File) {
        $vi = $f.VersionInfo
        $nativeAssets[$f.Name] = [pscustomobject]@{
            size = $f.Length; sha256 = (Get-FileHash $f.FullName -Algorithm SHA256).Hash.ToLower()
            fileVersion = $vi.FileVersion; productVersion = $vi.ProductVersion
        }
    }
    $files = [System.Collections.Generic.List[object]]::new()
    $totalBytes = [long]0
    foreach ($f in (Get-ChildItem $payload -Recurse -File | Sort-Object FullName)) {
        $totalBytes += $f.Length
        $files.Add([pscustomobject]@{
            path = $f.FullName.Substring($payload.Length + 1).Replace('\', '/')
            size = $f.Length
            sha256 = (Get-FileHash $f.FullName -Algorithm SHA256).Hash.ToLower()
        })
    }
    # 工具链字段全部来自 build-native.ps1 的落盘身份（t101）：发布脚本不再探测第二次，
    # 也就不会出现「build-native 用 D 盘工具链、manifest 记了另一套」的错位。
    $cargoVer = $nativeIdentity.cargoVersion
    $rustcVer = $nativeIdentity.rustcVersion
    $toolchain = [ordered]@{
        cargoPath = $nativeIdentity.cargoPath
        cargoSource = $nativeIdentity.cargoSource
        cargoVersion = $nativeIdentity.cargoVersion
        rustcPath = $nativeIdentity.rustcPath
        rustcVersion = $nativeIdentity.rustcVersion
        targetTriple = $nativeIdentity.targetTriple
        cargoProfile = $nativeIdentity.cargoProfile
        rustupHome = $nativeIdentity.rustupHome
        rustupHomeSource = $nativeIdentity.rustupHomeSource
        cargoHome = $nativeIdentity.cargoHome
        nativeDllBytes = $nativeIdentity.dllBytes
        nativeDllSha256 = $nativeIdentity.dllSha256
        identityFile = 'src/Native/BiliCopilot.Native/target/native-build.json'
    }
    # payload 里那份 dll 的实际指纹必须和 cargo 产物一致（防「编了一份、装进包的是另一份」）。
    $payloadNative = Join-Path $payload 'bilicopilot_native.dll'
    if (-not (Test-Path $payloadNative)) { throw 'payload 缺少 bilicopilot_native.dll（Rust 加速会静默失效）' }
    $payloadNativeSha = (Get-FileHash $payloadNative -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($payloadNativeSha -ne $nativeIdentity.dllSha256) {
        throw "payload 里的 bilicopilot_native.dll 与 cargo 产物指纹不一致（payload=$payloadNativeSha / cargo=$($nativeIdentity.dllSha256)）"
    }
    $manifest = [ordered]@{
        schemaVersion = 1
        status = 'ok'
        builtAt = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        sourceSha = $sha
        sourceRef = $SourceRef
        mainCheckoutDirty = $dirty
        worktree = $wt
        platform = $Platform
        runtimeIdentifier = $rid
        configuration = $Configuration
        selfContained = $true
        publishSingleFile = $false
        publishReadyToRun = [bool]$ReadyToRun
        csprojPublishAot = $csprojPublishAot
        dotnetSdk = (& $DotnetPath --version).Trim()
        rustc = $rustcVer
        cargo = $cargoVer
        toolchain = $toolchain
        packageVersions = $packages
        nativeAssets = $nativeAssets
        collected = $collected
        requiredInventory = $inventory
        excludedJunk = $excluded
        excludedForSize = $sizeExcluded
        excludedForSizeBytes = $excludedBytes
        nativeDll = [ordered]@{
            path = 'bilicopilot_native.dll'
            bytes = (Get-Item $payloadNative).Length
            payloadSha256 = $payloadNativeHash
            worktreeBuildSha256 = $builtNativeHash
            mainCheckoutSha256 = $mainNativeHash
            mainCheckoutPath = $mainNative
        }
        warnings = $warnings
        fileCount = $files.Count
        totalBytes = $totalBytes
        files = $files
    }
    $manifest | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $distDir 'manifest.json') -Encoding utf8
    Write-Host ''
    Write-Host "完成：$distDir"
    Write-Host "  payload $($files.Count) 个文件，$([math]::Round($totalBytes / 1MB, 1)) MB"
    Write-Host "  收集补齐 $($collected.Count) 项；排除垃圾 $($excluded.Count) 项；警告 $($warnings.Count) 条"
    foreach ($w in $warnings) { Write-Warning $w }
    Write-Host "  下一步：pwsh -NoProfile -File tools\make-msix.ps1 -DistDir `"$distDir`" -NewVersion <四段版本>"
    exit 0
}
catch {
    $msg = $_ | Out-String
    Write-Host "构建失败：$msg" -ForegroundColor Red
    if ($distDir) {
        Set-Content (Join-Path $distDir 'FAILED.txt') -Value $msg -Encoding utf8
        if ($payload -and (Test-Path $payload)) { Remove-Item $payload -Recurse -Force -ErrorAction SilentlyContinue }
        Remove-Item (Join-Path $distDir 'manifest.json') -ErrorAction SilentlyContinue
        # 同一个 SHA 重跑失败时，上一轮的 msix/ 会留在原地被误当成「这次」的候选：
        # 改名挪开（不删，留证据），并在 FAILED.txt 里点名，make-msix 也不会再认它（没有 manifest.json）。
        $staleMsix = Join-Path $distDir 'msix'
        if (Test-Path $staleMsix) {
            $staleTarget = Join-Path $distDir ("msix-stale-" + (Get-Date).ToString('yyyyMMddHHmmss'))
            Move-Item $staleMsix $staleTarget -Force -ErrorAction SilentlyContinue
            Add-Content (Join-Path $distDir 'FAILED.txt') -Value "上一轮的 MSIX 候选已改名到 $staleTarget（本次构建失败，禁止当候选用）" -Encoding utf8
        }
    }
    exit 1
}