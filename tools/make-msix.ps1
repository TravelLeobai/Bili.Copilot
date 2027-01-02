<#
.SYNOPSIS
    从 build-release.ps1 的 payload 打 MSIX 候选包（t64）：结构化清单编辑 + MakeAppx + SignTool。

.DESCRIPTION
    只消费 manifest.json status=ok 的 dist/<sha12>/payload。清单编辑全部走 System.Xml.Linq：
      - Identity.Version：仅在传 -NewVersion 时改（四段数字校验）。
      - TargetDeviceFamily MinVersion：默认「地板」策略 —— 低于 10.0.17763.0 才抬上去；
        已是 10.0.19041.0 的 Windows.Desktop 原样保留（它来自 csproj TargetPlatformMinVersion，
        压回 17763 等于声称支持实际跑不动的老系统）。要字面钉 17763 用
        -PinTargetDeviceFamilyMinVersion。
      - Microsoft.WindowsAppRuntime.2-experimental0 (2.7.1-experimental，MinVersion=2.7.1.0)
        或 Microsoft.WindowsAppRuntime.2 (稳定版，MinVersion=2.7.0.0) PackageDependency：
        按实际生成清单中的依赖名兼容校验（本机运行 2.7.1-experimental 需先安装对应的
        Microsoft.WindowsAppRuntime.2-experimental0.msix）。
      历史教训：全局 -creplace 版本号会把上面这些 MinVersion 一起改掉，装机报 0x80073CFC。
      本脚本编辑前后对所有 Version/MinVersion/MaxVersionTested 属性做快照比对，
      除白名单（Identity.Version + 上面两处 MinVersion）外任何变化都直接失败；
      Identity.Name / Publisher 也不允许变。

    签名用现有开发证书（CurrentUser\My，默认拇指印 B1F108E7...6830，CN=Richasy）。
    Publisher 必须与证书 Subject 完全一致，否则拒打。证书缺失/无私钥时停下报错：
    新建自签名证书需要 captain/用户授权，本脚本绝不自动创建或安装证书。

    产出：msix/BiliCopilot.UI_<ver>_x64.msix、同名 .cer（仅公钥）、msix-report.json。
    本脚本不安装、不注册、不导入证书信任。安装/升级用 tools/install-msix.ps1（另行授权执行）。

.PARAMETER DistDir
    build-release.ps1 的产物目录（含 manifest.json 与 payload）。

.PARAMETER NewVersion
    可选，四段版本号（如 1.15.0.0）。不传则保留构建清单里的版本。

.PARAMETER CertThumbprint
    签名证书拇指印（默认现有开发证书）。

.EXAMPLE
    pwsh -NoProfile -File tools\make-msix.ps1 -DistDir dist\874b6e9abcde -NewVersion 1.15.0.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DistDir,
    [string]$NewVersion,
    [string]$CertThumbprint = 'B1F108E772BF306C1225172A2A3E1AF4F1406830',
    [string]$SdkBin = '',
    [switch]$PinTargetDeviceFamilyMinVersion
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$DistDir = (Resolve-Path $DistDir).Path
$payload = Join-Path $DistDir 'payload'
$outDir = Join-Path $DistDir 'msix'
$layout = Join-Path $outDir 'layout'

# ---------- 0. 前置 ----------
$rel = Get-Content (Join-Path $DistDir 'manifest.json') -Raw | ConvertFrom-Json
if ($rel.status -ne 'ok') { throw "manifest.json status=$($rel.status)，不是可打包候选（构建失败产物禁止打包）" }
if (-not (Test-Path (Join-Path $payload 'AppxManifest.xml'))) { throw 'payload 缺少 AppxManifest.xml' }

# 打包/签名会在 TEMP 上写一份中间文件。实测（本机 C 盘 0 空间）signtool 只回
# "SignerSign() failed (-2147024784 / 0x80070070)"，完全看不出是磁盘问题，
# 而 makeappx 那 2 分钟的打包已经白跑了。这里先探一次，给可读的失败与修法。
$tmpDrive = (Get-Item $env:TEMP).PSDrive
if ($tmpDrive -and $tmpDrive.Free -lt 1GB) {
    $freeGB = [math]::Round($tmpDrive.Free / 1GB, 2)
    throw ("打包/签名要在 TEMP（{0}，{1}: 盘）上临时占约 1 GB，当前只剩 {2} GB。" +
        "把 TEMP/TMP 指到别的盘再跑，例如：`$env:TEMP='E:\build-temp-dsh\tmp'; `$env:TMP=`$env:TEMP") -f $env:TEMP, $tmpDrive.Name, $freeGB
}
if ($NewVersion -and $NewVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw "NewVersion 必须是四段数字：$NewVersion" }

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
if (-not $cert) { throw "CurrentUser\My 找不到证书 $CertThumbprint。如需新自签名证书：停下，报 captain/用户授权后再建，本脚本不自动创建。" }
if (-not $cert.HasPrivateKey) { throw "证书 $CertThumbprint 没有私钥，无法签名" }

# ---------- 3. 暂存布局（硬链接，省磁盘；AppxManifest.xml 用真副本） ----------
if (Test-Path $layout) { Remove-Item $layout -Recurse -Force }
New-Item -ItemType Directory -Force -Path $layout | Out-Null
$linkCount = 0
Get-ChildItem $payload -Recurse -File | ForEach-Object {
    $relPath = $_.FullName.Substring($payload.Length + 1)
    $dst = Join-Path $layout $relPath
    New-Item -ItemType Directory -Force -Path (Split-Path $dst -Parent) | Out-Null
    if ($relPath -eq 'AppxManifest.xml') { Copy-Item $_.FullName $dst -Force }
    else { New-Item -ItemType HardLink -Path $dst -Value $_.FullName | Out-Null; $linkCount++ }
}

# ---------- 4. 结构化清单编辑 ----------
Add-Type -AssemblyName System.Xml.Linq
$manifestPath = Join-Path $layout 'AppxManifest.xml'
$doc = [System.Xml.Linq.XDocument]::Load($manifestPath)
$nsA = [System.Xml.Linq.XNamespace]'http://schemas.microsoft.com/appx/manifest/foundation/windows10'

function Get-VersionSnapshot($d) {
    $list = [System.Collections.Generic.List[string]]::new()
    foreach ($el in $d.Descendants()) {
        foreach ($attr in $el.Attributes()) {
            if ($attr.Name.LocalName -in 'Version', 'MinVersion', 'MaxVersionTested') {
                $list.Add("$($el.Name.LocalName)/$($attr.Name.LocalName)=$($attr.Value)")
            }
        }
    }
    return $list
}
$before = Get-VersionSnapshot $doc
$changes = [System.Collections.Generic.List[object]]::new()

$identity = $doc.Root.Element($nsA + 'Identity')
if (-not $identity) { throw '清单缺少 Identity' }
$identityName = $identity.Attribute('Name').Value
$publisher = $identity.Attribute('Publisher').Value
if ($publisher -ne $cert.Subject) { throw "Publisher='$publisher' 与证书 Subject='$($cert.Subject)' 不一致（SignTool 会报 0x8007000B）" }
$oldVersion = $identity.Attribute('Version').Value
if ($NewVersion -and $NewVersion -ne $oldVersion) {
    $identity.Attribute('Version').Value = $NewVersion
    $changes.Add([pscustomobject]@{ field = 'Identity.Version'; old = $oldVersion; new = $NewVersion })
}
$finalVersion = $identity.Attribute('Version').Value

# TargetDeviceFamily MinVersion 策略：地板，不是一把梭。
# 历史事故：全局 -creplace 把 Universal 的 10.0.17763.0、Desktop 的 10.0.19041.0 和
# WindowsAppRuntime.2 的 2.6.5.0 一起换成同一个四段版本号，装机报 0x80073CFC。
# 现状（2026-12-12 实测 payload\AppxManifest.xml，与源模板逐项核对过）：
#   Windows.Universal MinVersion=10.0.17763.0  ← 源 Package.appxmanifest 模板
#   Windows.Desktop   MinVersion=10.0.19041.0  ← 由 csproj 的 TargetPlatformMinVersion 抬高
# 所以默认只做「抬到 10.0.17763.0 地板」：低于地板才改，Desktop 的 19041 原样保留。
# 把 Desktop 压回 17763 不会让程序在 1809 上跑起来，只会让部署放行、运行期崩，
# 那是换一种事故。确实要字面钉成 17763 的场景，用 -PinTargetDeviceFamilyMinVersion 显式要。
$deps = $doc.Root.Element($nsA + 'Dependencies')
$tdfFloor = [version]'10.0.17763.0'
$tdfPreserved = [System.Collections.Generic.List[object]]::new()
foreach ($tdf in $deps.Elements($nsA + 'TargetDeviceFamily')) {
    $tdfName = $tdf.Attribute('Name').Value
    $old = $tdf.Attribute('MinVersion').Value
    $target = if ($PinTargetDeviceFamilyMinVersion) { $tdfFloor.ToString() } else { $old }
    if (-not $PinTargetDeviceFamilyMinVersion -and [version]$old -lt $tdfFloor) { $target = $tdfFloor.ToString() }
    if ($target -ne $old) {
        $tdf.Attribute('MinVersion').Value = $target
        $changes.Add([pscustomobject]@{ field = "TargetDeviceFamily[$tdfName].MinVersion"; old = $old; new = $target })
    }
    else { $tdfPreserved.Add([pscustomobject]@{ name = $tdfName; minVersion = $old }) }
}
# 兼容稳定版（Microsoft.WindowsAppRuntime.2 / 2.7.0.0）与实验版（Microsoft.WindowsAppRuntime.2-experimental0 / 2.7.1.0）。
# 本机运行 2.7.1-experimental 产物前需先安装 NuGet 包内 tools\MSIX\win10-x64\Microsoft.WindowsAppRuntime.2-experimental0.msix。
$dep = $deps.Elements($nsA + 'PackageDependency') | Where-Object { $_.Attribute('Name').Value -eq 'Microsoft.WindowsAppRuntime.2-experimental0' } | Select-Object -First 1
$expectedDepName = 'Microsoft.WindowsAppRuntime.2-experimental0'
$expectedDepMin = '2.7.1.0'
if (-not $dep) {
    $dep = $deps.Elements($nsA + 'PackageDependency') | Where-Object { $_.Attribute('Name').Value -eq 'Microsoft.WindowsAppRuntime.2' } | Select-Object -First 1
    $expectedDepName = 'Microsoft.WindowsAppRuntime.2'
    $expectedDepMin = '2.7.0.0'
}
if (-not $dep) { throw '清单缺少 Microsoft.WindowsAppRuntime.2-experimental0 或 Microsoft.WindowsAppRuntime.2 PackageDependency' }
$oldDep = $dep.Attribute('MinVersion').Value
if ($oldDep -ne $expectedDepMin) {
    $dep.Attribute('MinVersion').Value = $expectedDepMin
    $changes.Add([pscustomobject]@{ field = "PackageDependency[$expectedDepName].MinVersion"; old = $oldDep; new = $expectedDepMin })
}

# 白名单守卫：除上述字段外，任何版本属性变化都视为事故。
$after = Get-VersionSnapshot $doc
$allowed = @($changes | ForEach-Object { $_.new })
$diff = Compare-Object $before $after
foreach ($d in $diff) {
    $parts = $d.InputObject -split '='
    $val = $parts[-1]
    $elName = ($parts[0] -split '/')[0]
    $elementOk = $elName -in 'Identity', 'TargetDeviceFamily', 'PackageDependency'
    $isWhitelisted = $elementOk -and (
        ($d.SideIndicator -eq '=>' -and $val -in $allowed) -or
        ($d.SideIndicator -eq '<=' -and $val -in @($changes | ForEach-Object { $_.old })))
    if (-not $isWhitelisted) { throw "版本属性出现白名单外变化：$($d.InputObject)（$($d.SideIndicator)）" }
}
if ($doc.Root.Element($nsA + 'Identity').Attribute('Name').Value -ne $identityName) { throw 'Identity.Name 被意外改动' }
if ($doc.Root.Element($nsA + 'Identity').Attribute('Publisher').Value -ne $publisher) { throw 'Publisher 被意外改动' }

# 落地前的硬断言：这三处是 0x80073CFC 事故点，值必须在这里定死。
foreach ($tdf in $deps.Elements($nsA + 'TargetDeviceFamily')) {
    $v = [version]$tdf.Attribute('MinVersion').Value
    if ($v -lt $tdfFloor) { throw "TDF $($tdf.Attribute('Name').Value) MinVersion=$v 低于地板 $tdfFloor" }
}
if ($deps.Elements($nsA + 'PackageDependency') | Where-Object { $_.Attribute('Name').Value -eq $expectedDepName -and $_.Attribute('MinVersion').Value -ne $expectedDepMin }) {
    throw "$expectedDepName MinVersion 未落在 $expectedDepMin"
}
$doc.Save($manifestPath)

# ---------- 5. MakeAppx ----------
# makeappx 对每个文件打一行 "Processing ..."，千级文件会把终端刷爆：全量落 pack.log，
# 只在失败时回显最后 40 行。
$msixPath = Join-Path $outDir "BiliCopilot.UI_${finalVersion}_x64.msix"
if (Test-Path $msixPath) { Remove-Item $msixPath -Force }
$packLog = Join-Path $outDir 'makeappx.log'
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

# ---------- 7. 信任状态（只报告，绝不自动导入） ----------
$trusted = $false
foreach ($store in 'Cert:\CurrentUser\Root', 'Cert:\LocalMachine\Root', 'Cert:\CurrentUser\TrustedPeople', 'Cert:\LocalMachine\TrustedPeople') {
    if (Test-Path (Join-Path $store $CertThumbprint)) { $trusted = $true; break }
}
$cerPath = Join-Path $outDir "BiliCopilot.UI_${finalVersion}_x64.cer"
[System.IO.File]::WriteAllBytes($cerPath, $cert.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert))

# ---------- 8. 回读验证 ----------
# 包里必须真的躺着这些文件：少任何一个都是「装完功能静默失效」
# （bilicopilot_native.dll 少了 = Rust 区间加速不生效；RIFE 模型少了 = 帧插值没模型；
#   ffmpeg / visor / vapoursynth 少了 = 下载、滚动加速、超分静默降级）。
# 这一层直接读 .msix 的 zip 条目，不看 payload 目录，防「拷贝完又漏进包」。
$requiredEntriesBase = @(
    'BiliCopilot.UI.exe'
    'BiliCopilot.UI.dll'
    'AppxManifest.xml'
    'resources.pri'
    'Reactor.pri'
    'coreclr.dll'
    'bilicopilot_native.dll'
    'onnxruntime.dll'
    'DirectML.dll'
    'Assets/libmpv/x64/libmpv-2.dll'
    'Assets/libmpv/x64/onnxruntime.dll'
    'Assets/libmpv/x64/onnxruntime_providers_shared.dll'
    'Assets/libmpv/x64/DirectML.dll'
    'Assets/libmpv/x64/libwhisper.dll'
    'Assets/libmpv/x64/ggml.dll'
    'Assets/libmpv/x64/ggml-base.dll'
    'Assets/libmpv/x64/ggml-cpu.dll'
    'Assets/libmpv/x64/models/rife.onnx'
    'Assets/libmpv/x64/models/rife_lite.onnx'
    'Assets/ffmpeg/x64/ffmpeg.exe'
    'Assets/bbdown/x64/BBDown.exe'
    'Assets/visor/x64/BiliCopilot.Visor.exe'
    'Assets/basic-mpv.conf'
    'Assets/Anime4K/Anime4K_Upscale_CNN_x2_M.glsl'
    'Assets/WebPlayer/index.html'
    'Assets/Logo/Square44x44Logo.scale-100.png'
)
# 前缀/目录类硬底线；manifest 里的目录项会并进来（见下）。
$requiredPrefixesBase = @()

# 清单来源 = 硬底线 ∪ build-release.ps1 写进 manifest.json 的 requiredInventory。
# 为什么并集而不是各写一份：两边各维护一份清单，改了一边忘了另一边，就会出现
# 「build-release 认为必带、make-msix 不检查」的缝（t101 评审第 4 条要的正是全覆盖）。
# 硬底线保留，是为了 manifest 缺字段/被改小的时候不至于把检查悄悄放宽。
$requiredEntries = [System.Collections.Generic.List[string]]::new()
foreach ($e in $requiredEntriesBase) { $requiredEntries.Add($e) }
$requiredPrefixes = [System.Collections.Generic.List[object]]::new()
foreach ($e in $requiredPrefixesBase) { $requiredPrefixes.Add($e) }
$inventorySource = 'hardcoded-floor-only'
if ($rel.requiredInventory) {
    foreach ($i in $rel.requiredInventory) {
        if ($i.kind -eq 'file' -and $i.path -and -not $requiredEntries.Contains([string]$i.path)) {
            $requiredEntries.Add([string]$i.path)
        }
        elseif ($i.kind -eq 'dir' -and $i.path) {
            $prefix = ([string]$i.path).TrimEnd('/') + '/'
            if (-not (@($requiredPrefixes | Where-Object { $_.prefix -eq $prefix }).Count)) {
                $requiredPrefixes.Add([pscustomobject]@{
                        prefix = $prefix
                        note = [string]$i.note
                        min = $(if ($i.min) { [int]$i.min } else { 1 })
                        optional = [bool]$i.optional
                    })
            }
        }
    }
    $inventorySource = "manifest.requiredInventory（$($rel.requiredInventory.Count) 项）+ 硬底线"
}
if (-not (@($requiredEntries) | Where-Object { $_ -eq 'bilicopilot_native.dll' })) {
    # Rust cdylib 是「开发机能跑、装了没有」最典型的一项，硬底线里必须有它。
    $requiredEntries.Add('bilicopilot_native.dll')
}
Write-Host "  MSIX 必备项来源：$inventorySource（文件 $($requiredEntries.Count) 项 / 目录前缀 $($requiredPrefixes.Count) 项）"

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($msixPath)
$entryResults = [System.Collections.Generic.List[object]]::new()
$prefixResults = [System.Collections.Generic.List[object]]::new()
$missing = [System.Collections.Generic.List[string]]::new()
$missingOptional = [System.Collections.Generic.List[string]]::new()
try {
    $entry = $zip.GetEntry('AppxManifest.xml')
    $reader = New-Object System.IO.StreamReader($entry.Open())
    $packed = [System.Xml.Linq.XDocument]::Parse($reader.ReadToEnd())
    $reader.Close()
    $pIdentity = $packed.Root.Element($nsA + 'Identity')
    if ($pIdentity.Attribute('Version').Value -ne $finalVersion) { throw '包内 Identity.Version 与预期不符' }
    $pDep = $packed.Root.Element($nsA + 'Dependencies').Elements($nsA + 'PackageDependency') |
        Where-Object { $_.Attribute('Name').Value -eq $expectedDepName } | Select-Object -First 1
    if (-not $pDep -or $pDep.Attribute('MinVersion').Value -ne $expectedDepMin) { throw "包内 $expectedDepName MinVersion 不是 $expectedDepMin" }
    foreach ($tdf in $packed.Root.Element($nsA + 'Dependencies').Elements($nsA + 'TargetDeviceFamily')) {
        $name = $tdf.Attribute('Name').Value
        $min = [version]$tdf.Attribute('MinVersion').Value
        if ($min -lt $tdfFloor) { throw "包内 TDF $name MinVersion=$min 低于地板 $tdfFloor" }
        $preserved = $tdfPreserved | Where-Object { $_.name -eq $name } | Select-Object -First 1
        if ($preserved -and $preserved.minVersion -ne $tdf.Attribute('MinVersion').Value) {
            throw "包内 TDF $name MinVersion 与编辑前快照（$($preserved.minVersion)）不一致"
        }
    }
    $entryCount = $zip.Entries.Count

    foreach ($p in $requiredEntries) {
        $e = $zip.GetEntry($p)
        $present = [bool]$e
        $entryResults.Add([pscustomobject]@{ path = $p; present = $present; bytes = $(if ($e) { $e.Length } else { 0 }) })
        if (-not $present) { $missing.Add($p) }
    }
    foreach ($r in $requiredPrefixes) {
        $hits = @($zip.Entries | Where-Object { $_.FullName.StartsWith($r.prefix, [System.StringComparison]::Ordinal) -and $_.Length -gt 0 })
        $bytes = ($hits | Measure-Object -Property Length -Sum).Sum
        $min = $(if ($r.min) { [int]$r.min } else { 1 })
        $ok = $hits.Count -ge $min
        $prefixResults.Add([pscustomobject]@{
                prefix = $r.prefix; entries = $hits.Count; min = $min; bytes = [long]$bytes
                present = $ok; optional = [bool]$r.optional; note = $r.note
            })
        if (-not $ok) {
            if ($r.optional) { $missingOptional.Add("$($r.prefix)*（$($r.note)：$($hits.Count)/$min）") }
            else { $missing.Add("$($r.prefix)*（$($r.note)：$($hits.Count)/$min）") }
        }
    }
    # 反向断言（t83 瘦身）：这两条路径必须不在包里。
    # 只加「必须有」不加「必须没有」的话，排除规则哪天被改回去/被绕过，包会悄悄胖回 43 MB 而断言全绿。
    $forbiddenPrefixes = @(
        @{ prefix = 'vapoursynth/'; note = '已移除 VapourSynth 方案，改用原生 vf_rife（ONNX/DirectML）' }
    )
    $forbiddenHits = [System.Collections.Generic.List[object]]::new()
    foreach ($f in $forbiddenPrefixes) {
        $hits = @($zip.Entries | Where-Object { $_.FullName.StartsWith($f.prefix, [System.StringComparison]::Ordinal) })
        if ($hits.Count -gt 0) {
            $bytes = ($hits | Measure-Object -Property Length -Sum).Sum
            $forbiddenHits.Add([pscustomobject]@{ prefix = $f.prefix; entries = $hits.Count; bytes = [long]$bytes; note = $f.note })
        }
    }
    if ($forbiddenHits.Count -gt 0) {
        throw ("MSIX 里出现了应当被排除的路径（瘦身规则失效）：" + (($forbiddenHits | ForEach-Object { "$($_.prefix)* $($_.entries) 项 / $([math]::Round($_.bytes / 1MB, 1)) MB" }) -join '; '))
    }

    if ($missing.Count -gt 0) {
        throw "MSIX 缺以下必备条目（装完会静默失效）：$($missing -join '; ')"
    }
}
catch {
    # 断言失败时，刚才 makeappx 打出来的 .msix 已经落盘了（名字正常、内容缺文件）。
    # 必须删掉它：否则「构建/打包失败」只剩退出码，谁手滑装上去就是缺 dll 的包。
    $err = $_
    try { $zip.Dispose() } catch { }
    if (Test-Path $msixPath) { Remove-Item $msixPath -Force -ErrorAction SilentlyContinue }
    throw $err
}
finally { try { $zip.Dispose() } catch { } }

# ---------- 9. 报告 ----------
# 与已装开发包比版本：开发包是 loose 形态（register-app.ps1），本候选是 MSIX，
# 两种形态不能直接 Add 覆盖（见 install-msix.ps1 的 -AllowLooseTransition）。
$installed = Get-AppxPackage -Name $identityName -ErrorAction SilentlyContinue | Select-Object -First 1
$installedInfo = if ($installed) {
    [ordered]@{ version = $installed.Version; installLocation = $installed.InstallLocation; signatureKind = $installed.SignatureKind }
} else { $null }
$msixHash = (Get-FileHash $msixPath -Algorithm SHA256).Hash.ToLower()
$report = [ordered]@{
    schemaVersion = 1
    createdAt = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    sourceSha = $rel.sourceSha
    distDir = $DistDir
    msix = $msixPath
    msixSha256 = $msixHash
    msixBytes = (Get-Item $msixPath).Length
    entryCount = $entryCount
    identityName = $identityName
    publisher = $publisher
    version = $finalVersion
    manifestChanges = $changes
    requiredEntries = $entryResults
    requiredPrefixes = $prefixResults
    nativeDependencyCheck = [ordered]@{
        inventorySource = $inventorySource
        allPresent = ($missing.Count -eq 0)
        missing = @($missing)
        missingOptional = @($missingOptional)
        forbiddenPathsFound = @($forbiddenHits)
    }
    targetDeviceFamilies = @(
        foreach ($t in $deps.Elements($nsA + 'TargetDeviceFamily')) {
            $tn = $t.Attribute('Name').Value
            [ordered]@{
                name = $tn
                minVersion = $t.Attribute('MinVersion').Value
                maxVersionTested = $t.Attribute('MaxVersionTested').Value
                preserved = [bool]($tdfPreserved | Where-Object { $_.name -eq $tn })
            }
        }
    )
    windowsAppRuntimePackageName = $expectedDepName
    windowsAppRuntimeMinVersion = $expectedDepMin
    layoutHardlinks = $linkCount
    installedPackage = $installedInfo
    certificate = [ordered]@{
        thumbprint = $CertThumbprint
        subject = $cert.Subject
        notAfter = $cert.NotAfter.ToString('yyyy-MM-dd')
        trustedForInstall = $trusted
    }
    publicCert = $cerPath
    installHint = "pwsh -NoProfile -File tools\install-msix.ps1 -MsixPath `"$msixPath`""
    warnings = @(
        if (-not $trusted) { '证书未被本机信任（不在 Root/TrustedPeople）。安装前需用户授权导入公钥证书；本脚本不自动导入。' }
        if ($installed -and [version]$finalVersion -le [version]$installed.Version) { "候选版本 $finalVersion 不高于已装 $identityName $($installed.Version)：走 ForceUpdateFromAnyVersion 等于降级/重装，保留数据但不算升级验证。" }
        $rel.warnings
    ) | Where-Object { $_ }
}
$report | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $outDir 'msix-report.json') -Encoding utf8

Write-Host ''
Write-Host "完成：$msixPath"
Write-Host "  版本 $finalVersion / $identityName / $publisher；包内 $entryCount 项；$([math]::Round((Get-Item $msixPath).Length / 1MB, 1)) MB"
Write-Host "  SHA256 $msixHash"
Write-Host '  必备原生/资产条目（读 .msix 条目本身）：'
foreach ($e in $entryResults) {
    Write-Host ("    {0,-3} {1}" -f $(if ($e.present) { 'OK' } else { 'MISS' }), $e.path)
}
foreach ($p in $prefixResults) {
    $mark = if ($p.present) { 'OK' } elseif ($p.optional) { 'SKIP' } else { 'MISS' }
    Write-Host ("    {0,-4} {1}*（{2} 项 / ≥{3} / {4} MB）" -f $mark, $p.prefix, $p.entries, $p.min, [math]::Round($p.bytes / 1MB, 1))
}
foreach ($c in $changes) { Write-Host "  清单变更 $($c.field): $($c.old) -> $($c.new)" }
foreach ($t in $tdfPreserved) { Write-Host "  清单保留 $($t.name).MinVersion = $($t.minVersion)（地板以上，原样不动）" }
if (-not $trusted) { Write-Warning '证书未被信任：安装需要先授权导入 .cer（见 msix-report.json）。本脚本未做任何安装/信任操作。' }
exit 0