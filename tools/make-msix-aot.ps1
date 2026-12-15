<#
.SYNOPSIS
    NativeAOT publish 产物 → 签名 MSIX（t179，独立身份 Richasy.BiliCopilot.AOT）。

.DESCRIPTION
    make-msix.ps1 吃的是 build-release 的 payload（必带 manifest.json + payload\AppxManifest.xml），
    AOT publish 直出的目录两样都没有、也没有 Assets/Logo。所以这里做「AOT 专用」的最小打包：
      layout = AOT publish 目录（去掉 *.pdb / *.xml）
             + 普通 payload 的 AppxManifest.xml（拿 Identity/依赖/TDF 定义 + 图标声明）
             + 普通 payload 的 Assets\Logo\*（MRT 图标）
             + bilicopilot_native.dll（t180：Rust 原生库，不是工程项，AOT publish 不带；按
               -NativeDll → AOT 输出 → 普通 payload → 主检出 target\release 的顺序找，并进必带条目断言）
    清单只动两处：
      - Identity.Name  → -IdentityName（默认 Richasy.BiliCopilot.AOT）
      - Identity.Version → -NewVersion
      - PackageDependency Microsoft.WindowsAppRuntime.2 MinVersion → 2.7.0.0（跟 make-msix 一致）
      Publisher 必须等于签名证书 Subject（否则签不了，0x8007000B）。
    签名用现有开发证书（CurrentUser\My，默认拇指印 B1F108E7…6830）；绝不新建/导入证书；
    本脚本不安装、不注册。

    产物直接放 -OutDir（默认 <repo>\dist\aot-msix）：
      Richasy.BiliCopilot.AOT_<ver>_x64.msix、同名 .cer、makeappx.log、msix-report.json

.EXAMPLE
    pwsh -NoProfile -File tools\make-msix-aot.ps1 `
      -AotPublishDir 'D:\build-temp-dsh\wt-t176a\src\Desktop\BiliCopilot.UI\bin\Release\net11.0-windows10.0.22621.0\win-x64\publish' `
      -NormalPayloadDir 'dist\2f67bf3a5e0e\payload' -NewVersion 2.7.0.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AotPublishDir,
    [Parameter(Mandatory)][string]$NormalPayloadDir,
    [string]$NewVersion = '2.7.0.0',
    [string]$IdentityName = 'Richasy.BiliCopilot.AOT',
    [string]$OutDir = '',
    [string]$CertThumbprint = 'B1F108E772BF306C1225172A2A3E1AF4F1406830',
    [string]$SdkBin = '',
    # Rust 弹幕/区间原生库。它**不是 csproj 工程项**（build-release 用 Copy-IntoPayload 单独塞进 payload，
    # sync-worktree-assets 只把它拷进 bin），所以 AOT 的 dotnet publish 不会带它 —— t178 就是因此
    # NativeDanmakuEngine.Probe() DllNotFound → Available=false → 静默回退旧弹幕引擎。
    # 不给就走候选查找：AOT 输出 → 普通 payload → 主检出 target\release。
    [string]$NativeDll = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$AotPublishDir = (Resolve-Path $AotPublishDir).Path
$NormalPayloadDir = (Resolve-Path $NormalPayloadDir).Path
if (-not $OutDir) { $OutDir = Join-Path $repoRoot 'dist\aot-msix' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path
$layout = Join-Path $OutDir 'layout'

# ---------- 0. 输入前置 ----------
if ($NewVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw "NewVersion 必须是四段数字：$NewVersion" }
$exe = Join-Path $AotPublishDir 'BiliCopilot.UI.exe'
if (-not (Test-Path $exe)) { throw "AOT publish 目录缺 BiliCopilot.UI.exe：$AotPublishDir" }
if ((Get-Item $exe).Length -lt 20MB) {
    throw "BiliCopilot.UI.exe 只有 $([math]::Round((Get-Item $exe).Length/1MB,1)) MB —— 不像 NativeAOT 产物（AOT exe 约 100+ MB）。是不是指错了目录？"
}
if (-not (Test-Path (Join-Path $AotPublishDir 'resources.pri'))) { throw 'AOT publish 目录缺 resources.pri（XAML 会在启动时挂）' }
$manifestSrc = Join-Path $NormalPayloadDir 'AppxManifest.xml'
if (-not (Test-Path $manifestSrc)) { throw "普通 payload 目录缺 AppxManifest.xml：$NormalPayloadDir" }
$logoDir = Join-Path $NormalPayloadDir 'Assets\Logo'
if (-not (Test-Path $logoDir)) { throw "普通 payload 目录缺 Assets\Logo：$NormalPayloadDir" }

$tmpDrive = (Get-Item $env:TEMP).PSDrive
if ($tmpDrive -and $tmpDrive.Free -lt 1GB) {
    throw ("makeappx/signtool 要在 TEMP（{0}）临时占约 1 GB，当前只剩 {1} GB；把 TEMP/TMP 指到别的盘再跑。" -f $env:TEMP, [math]::Round($tmpDrive.Free / 1GB, 2))
}

# ---------- 1. SDK 工具 ----------
if (-not $SdkBin) {
    $cand = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin\10.*\x64\makeappx.exe' -ErrorAction SilentlyContinue |
        Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
    if (-not $cand) { throw '找不到 makeappx.exe（Windows SDK）' }
    $SdkBin = $cand.Directory.FullName
}
$makeappx = Join-Path $SdkBin 'makeappx.exe'
$signtool = Join-Path $SdkBin 'signtool.exe'
foreach ($t in $makeappx, $signtool) { if (-not (Test-Path $t)) { throw "缺少 SDK 工具：$t" } }

# ---------- 2. 证书 ----------
$cert = Get-Item "Cert:\CurrentUser\My\$CertThumbprint" -ErrorAction SilentlyContinue
if (-not $cert) { throw "CurrentUser\My 找不到证书 $CertThumbprint。本脚本不新建证书。" }
if (-not $cert.HasPrivateKey) { throw "证书 $CertThumbprint 没有私钥，无法签名" }

# ---------- 3. 暂存布局 ----------
if (Test-Path $layout) { Remove-Item $layout -Recurse -Force }
New-Item -ItemType Directory -Force -Path $layout | Out-Null
$nAot = 0; $skippedPdb = 0
Get-ChildItem $AotPublishDir -Recurse -File | ForEach-Object {
    $relPath = $_.FullName.Substring($AotPublishDir.Length + 1)
    if ($_.Extension -in '.pdb', '.xml') { $skippedPdb++; return }
    $dst = Join-Path $layout $relPath
    New-Item -ItemType Directory -Force -Path (Split-Path $dst -Parent) | Out-Null
    Copy-Item $_.FullName $dst -Force
    $nAot++
}
# AppxManifest + Logo：来自普通 payload
Copy-Item $manifestSrc (Join-Path $layout 'AppxManifest.xml') -Force
$nLogo = 0
$logoOut = Join-Path $layout 'Assets\Logo'
New-Item -ItemType Directory -Force -Path $logoOut | Out-Null
Get-ChildItem $logoDir -File | ForEach-Object {
    Copy-Item $_.FullName (Join-Path $logoOut $_.Name) -Force; $nLogo++
}

# ---------- 3b. bilicopilot_native.dll（t180：不是工程项，AOT publish 不带，必须补进来） ----------
$nativeCandidates = @()
if ($NativeDll) { $nativeCandidates += $NativeDll }
$nativeCandidates += (Join-Path $AotPublishDir 'bilicopilot_native.dll')
$nativeCandidates += (Join-Path $NormalPayloadDir 'bilicopilot_native.dll')
$nativeCandidates += (Join-Path $repoRoot 'src\Native\BiliCopilot.Native\target\release\bilicopilot_native.dll')
$nativeExists = $false
foreach ($c in $nativeCandidates) {
    if ($c -and (Test-Path $c)) { $nativeSource = (Resolve-Path $c).Path; $nativeExists = $true; break }
}
if (-not $nativeExists) {
    throw "找不到 bilicopilot_native.dll（试过：$($nativeCandidates -join '; ')）。AOT publish 不产它 —— 用 -NativeDll 指定，或先跑 tools\build-native.ps1。"
}
$nativeWasInAotPublish = Test-Path (Join-Path $AotPublishDir 'bilicopilot_native.dll')
Copy-Item -LiteralPath $nativeSource (Join-Path $layout 'bilicopilot_native.dll') -Force
$nativeFile = Get-Item -LiteralPath (Join-Path $layout 'bilicopilot_native.dll')
$nativeHash = (Get-FileHash -LiteralPath $nativeFile.FullName -Algorithm SHA256).Hash
Write-Host "==> bilicopilot_native.dll ← $nativeSource（$([math]::Round($nativeFile.Length/1KB,1)) KB / $($nativeHash.Substring(0,12))，AOT publish 自带=$nativeWasInAotPublish）"

# ---------- 4. 清单编辑（只改 Identity.Name / Identity.Version / WinAppRuntime MinVersion） ----------
Add-Type -AssemblyName System.Xml.Linq
$manifestPath = Join-Path $layout 'AppxManifest.xml'
$doc = [System.Xml.Linq.XDocument]::Load($manifestPath)
$nsA = [System.Xml.Linq.XNamespace]'http://schemas.microsoft.com/appx/manifest/foundation/windows10'
$identity = $doc.Root.Element($nsA + 'Identity')
if (-not $identity) { throw '清单缺少 Identity' }
$publisher = $identity.Attribute('Publisher').Value
if ($publisher -ne $cert.Subject) { throw "Publisher='$publisher' 与证书 Subject='$($cert.Subject)' 不一致（SignTool 会报 0x8007000B）" }

$changes = [System.Collections.Generic.List[object]]::new()
$oldName = $identity.Attribute('Name').Value
if ($oldName -ne $IdentityName) { $identity.Attribute('Name').Value = $IdentityName; $changes.Add([pscustomobject]@{ field = 'Identity.Name'; old = $oldName; new = $IdentityName }) }
$oldVer = $identity.Attribute('Version').Value
if ($oldVer -ne $NewVersion) { $identity.Attribute('Version').Value = $NewVersion; $changes.Add([pscustomobject]@{ field = 'Identity.Version'; old = $oldVer; new = $NewVersion }) }

$deps = $doc.Root.Element($nsA + 'Dependencies')
$war = $deps.Elements($nsA + 'PackageDependency') | Where-Object { $_.Attribute('Name').Value -eq 'Microsoft.WindowsAppRuntime.2' } | Select-Object -First 1
if (-not $war) { throw '清单缺少 PackageDependency Microsoft.WindowsAppRuntime.2' }
$oldWar = $war.Attribute('MinVersion').Value
if ($oldWar -ne '2.7.0.0') { $war.Attribute('MinVersion').Value = '2.7.0.0'; $changes.Add([pscustomobject]@{ field = 'PackageDependency[WindowsAppRuntime.2].MinVersion'; old = $oldWar; new = '2.7.0.0' }) }
$doc.Save($manifestPath)
$finalVersion = $NewVersion

# ---------- 5. MakeAppx ----------
$msixName = "${IdentityName}_${finalVersion}_x64.msix"
$msixPath = Join-Path $OutDir $msixName
if (Test-Path $msixPath) { Remove-Item $msixPath -Force }
$packLog = Join-Path $OutDir 'makeappx.log'
Write-Host "==> makeappx pack（逐文件日志：$packLog）"
& $makeappx pack /d $layout /p $msixPath /o *> $packLog
if ($LASTEXITCODE -ne 0) {
    Get-Content $packLog -Tail 40 | ForEach-Object { Write-Host "    $_" }
    throw "makeappx pack 失败 exit=$LASTEXITCODE（完整日志：$packLog）"
}

# ---------- 6. SignTool ----------
Write-Host "==> signtool sign (SHA256, $CertThumbprint)"
& $signtool sign /fd SHA256 /sha1 $CertThumbprint $msixPath
if ($LASTEXITCODE -ne 0) { throw "signtool sign 失败 exit=$LASTEXITCODE" }
$sig = Get-AuthenticodeSignature $msixPath
if ($sig.SignerCertificate.Thumbprint -ne $CertThumbprint) { throw '签名证书与预期不符' }

$trusted = $false
foreach ($store in 'Cert:\CurrentUser\Root', 'Cert:\LocalMachine\Root', 'Cert:\CurrentUser\TrustedPeople', 'Cert:\LocalMachine\TrustedPeople') {
    if (Test-Path (Join-Path $store $CertThumbprint)) { $trusted = $true; break }
}
$cerPath = Join-Path $OutDir ("${IdentityName}_${finalVersion}_x64.cer")
[System.IO.File]::WriteAllBytes($cerPath, $cert.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert))

# ---------- 7. 回读验证（读 .msix 条目） ----------
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($msixPath)
try {
    $entries = @($zip.Entries | ForEach-Object { $_.FullName })
    $required = @('AppxManifest.xml', 'BiliCopilot.UI.exe', 'resources.pri', 'Reactor.pri',
                  'Reactor/Hosting/ReactorApplication.xbf', 'Assets/Logo/Square44x44Logo.scale-100.png',
                  'Assets/ffmpeg/x64/ffmpeg.exe', 'Assets/libmpv/x64/libmpv-2.dll',
                  'bilicopilot_native.dll')
    $entryResults = foreach ($r in $required) { [pscustomobject]@{ path = $r; present = ($entries -contains $r) } }
    $pdb = @($entries | Where-Object { $_ -like '*.pdb' })
    $coreclr = @($entries | Where-Object { $_ -in 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll' })
} finally { $zip.Dispose() }
$missing = @($entryResults | Where-Object { -not $_.present })
if ($missing.Count -gt 0 -or $pdb.Count -gt 0) {
    Remove-Item $msixPath -Force -ErrorAction SilentlyContinue
    throw ("AOT MSIX 断言失败（已删包）：缺 {0}；pdb 残留 {1} 个" -f (($missing.path -join ', ')), $pdb.Count)
}

$msixHash = (Get-FileHash $msixPath -Algorithm SHA256).Hash
$msixBytes = (Get-Item $msixPath).Length
$report = [ordered]@{
    schemaVersion = 1
    builtAt = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    identityName = $IdentityName
    version = $finalVersion
    publisher = $publisher
    msix = $msixPath
    msixBytes = $msixBytes
    msixSha256 = $msixHash
    entryCount = $entries.Count
    aotPublishDir = $AotPublishDir
    normalPayloadDir = $NormalPayloadDir
    layoutFiles = @{ fromAot = $nAot; logo = $nLogo; skippedPdbXml = $skippedPdb }
    manifestChanges = $changes
    requiredEntries = $entryResults
    pdbEntries = $pdb.Count
    coreclrEntries = $coreclr.Count
    nativeDll = [ordered]@{
        path = 'bilicopilot_native.dll'
        bytes = $nativeFile.Length
        sha256 = $nativeHash
        source = $nativeSource
        wasInAotPublish = $nativeWasInAotPublish
    }
    certificate = [ordered]@{
        thumbprint = $CertThumbprint
        subject = $cert.Subject
        notAfter = $cert.NotAfter.ToString('yyyy-MM-dd')
        trustedForInstall = $trusted
    }
    publicCert = $cerPath
    installHint = "pwsh -NoProfile -File tools\install-msix.ps1 -MsixPath `"$msixPath`" -AllowLooseTransition"
    warnings = @(
        if (-not $trusted) { '证书未被本机信任（不在 Root/TrustedPeople）。安装前需用户授权导入公钥证书；本脚本不自动导入。' }
    ) | Where-Object { $_ }
}
$report | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $OutDir 'msix-report.json') -Encoding utf8

Write-Host ''
Write-Host "完成：$msixPath"
Write-Host "  版本 $finalVersion / $IdentityName / $publisher；包内 $($entries.Count) 项；$([math]::Round($msixBytes/1MB,1)) MB"
Write-Host "  SHA256 $msixHash"
Write-Host "  layout 来自 AOT $nAot 文件 + Logo $nLogo；跳过 pdb/xml $skippedPdb；pdb 残留 $($pdb.Count)"
foreach ($e in $entryResults) { Write-Host ("    {0,-4} {1}" -f $(if ($e.present) { 'OK' } else { 'MISS' }), $e.path) }
foreach ($c in $changes) { Write-Host "  清单变更 $($c.field): $($c.old) -> $($c.new)" }
exit 0
