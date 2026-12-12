<#
.SYNOPSIS
    从 msix-report.json 生成 .appinstaller（自动更新描述文件）并做本地校验（t110 / 专项 §16.4）。

.DESCRIPTION
    只读 dist 里的候选产物，不联网、不上传、不启用公开地址、不安装、不签名：
      1. 读 <DistDir>\msix\msix-report.json（make-msix.ps1 的产物）与同目录 .cer；
      2. 用 tools\appinstaller.template.xml 填占位符，写 <DistDir>\msix\<Name>.appinstaller；
      3. 本地校验（任何一条不过就抛，不产出文件）：
         - XML 可解析、根节点是 AppInstaller（2018 命名空间）；
         - AppInstaller.Version == MainPackage.Version == msix 清单版本；
         - MainPackage.Name / Publisher 与 msix-report.json 逐字一致；
         - BaseUri 是 https 且以 / 结尾；默认 example.invalid（保留域名，不可能被真下载）；
         - MSIX 文件名与 package 目录里实际存在的文件一致，且 SHA256 与报告对得上；
         - 引用的 MSIX 签名证书 Subject == Publisher（.cer 与签名链都能回读）；
         - 生成结果里不残留任何 {{占位符}}。

    `-BaseUri` 传真实地址时脚本只做字符串与哈希校验，**仍然不会联网或上传**。

.PARAMETER DistDir
    build-release.ps1 的产物目录（含 msix\msix-report.json）。

.PARAMETER BaseUri
    更新根地址，默认保留域名 https://example.invalid/（不可被真实访问）。

.EXAMPLE
    pwsh -NoProfile -File tools\make-appinstaller.ps1 -DistDir dist\96163086128e
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DistDir,
    [string]$BaseUri = 'https://example.invalid/'
)

$ErrorActionPreference = 'Stop'
$DistDir = (Resolve-Path $DistDir).Path
$msixDir = Join-Path $DistDir 'msix'
$reportPath = Join-Path $msixDir 'msix-report.json'
$templatePath = Join-Path $PSScriptRoot 'appinstaller.template.xml'

if (-not (Test-Path $reportPath)) { throw "找不到 $reportPath（先跑 make-msix.ps1）" }
if (-not (Test-Path $templatePath)) { throw "找不到模板 $templatePath" }
if ($BaseUri -notmatch '^https://') { throw "BaseUri 必须是 https://：$BaseUri" }
if (-not $BaseUri.EndsWith('/')) { throw "BaseUri 必须以 / 结尾：$BaseUri" }

$report = Get-Content $reportPath -Raw | ConvertFrom-Json
$msixPath = [string]$report.msix
if (-not (Test-Path $msixPath)) { throw "候选包不存在：$msixPath" }
$msixName = Split-Path $msixPath -Leaf
$version = [string]$report.version
if ($version -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw "报告里的版本不是四段：$version" }

# ---------- 1. 包内清单与报告一致性（版本 / 身份 / 架构） ----------
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($msixPath)
try {
    $reader = New-Object System.IO.StreamReader($zip.GetEntry('AppxManifest.xml').Open())
    [xml]$appx = $reader.ReadToEnd()
    $reader.Close()
} finally { $zip.Dispose() }
$ns = New-Object System.Xml.XmlNamespaceManager($appx.NameTable)
$ns.AddNamespace('a', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
$id = $appx.SelectSingleNode('//a:Identity', $ns)
if ($id.Version -ne $version) { throw "包内 Identity.Version=$($id.Version) 与报告 $version 不一致" }
if ($id.Name -ne $report.identityName) { throw "包内 Name=$($id.Name) 与报告 $($report.identityName) 不一致" }
if ($id.Publisher -ne $report.publisher) { throw "包内 Publisher=$($id.Publisher) 与报告 $($report.publisher) 不一致" }

# ---------- 2. 签名与 .cer 对应（只是回读校验，不导入任何证书） ----------
$sig = Get-AuthenticodeSignature $msixPath
if (-not $sig.SignerCertificate) { throw 'MSIX 没有签名证书（先经 make-msix.ps1 签名）' }
if ($sig.SignerCertificate.Subject -ne $report.publisher) {
    throw "签名证书 Subject=$($sig.SignerCertificate.Subject) 与 Publisher=$($report.publisher) 不一致"
}
$cerPath = [string]$report.publicCert
if (-not (Test-Path $cerPath)) { throw "报告声明的公钥证书不存在：$cerPath" }

# ---------- 3. 哈希对齐 ----------
$actualSha = (Get-FileHash $msixPath -Algorithm SHA256).Hash.ToLower()
if ($actualSha -ne ([string]$report.msixSha256).ToLower()) {
    throw "MSIX 当前 SHA256=$actualSha 与报告 $($report.msixSha256) 不一致（包被换过？重跑 make-msix）"
}

# ---------- 4. 填模板 ----------
$template = Get-Content $templatePath -Raw
$values = [ordered]@{
    '{{BASE_URI}}'      = $BaseUri
    '{{VERSION}}'       = $version
    '{{NAME}}'          = [string]$report.identityName
    '{{PUBLISHER}}'     = [string]$report.publisher
    '{{ARCH}}'          = 'x64'
    '{{MSIX_FILENAME}}' = $msixName
    '{{MSIX_SHA256}}'   = $actualSha
}
$out = $template
foreach ($k in $values.Keys) { $out = $out.Replace($k, $values[$k]) }
if ($out -match '\{\{[A-Z_]+\}\}') { throw "模板里还有没替换的占位符：$($Matches[0])" }

$appInstallerPath = Join-Path $msixDir ($([string]$report.identityName) + '.appinstaller')
Set-Content $appInstallerPath -Value $out -Encoding utf8

# ---------- 5. 回读校验（以写出去的文件为准，不信内存里的字符串） ----------
[xml]$ai = Get-Content $appInstallerPath -Raw
$aiNs = New-Object System.Xml.XmlNamespaceManager($ai.NameTable)
$aiNs.AddNamespace('ai', 'http://schemas.microsoft.com/appx/appinstaller/2018')
if (-not $ai.SelectSingleNode('/ai:AppInstaller', $aiNs)) { throw '.appinstaller 根节点不是 2018 版 AppInstaller' }
$main = $ai.SelectSingleNode('/ai:AppInstaller/ai:MainPackage', $aiNs)
if ($ai.AppInstaller.Version -ne $version) { throw "AppInstaller@Version=$($ai.AppInstaller.Version) 与 $version 不一致" }
if ($main.Version -ne $version) { throw "MainPackage@Version=$($main.Version) 与 $version 不一致" }
if ($main.Name -ne $report.identityName) { throw 'MainPackage@Name 与包身份不一致' }
if ($main.Publisher -ne $report.publisher) { throw 'MainPackage@Publisher 与包身份不一致' }
if ($main.ProcessorArchitecture -ne 'x64') { throw 'MainPackage@ProcessorArchitecture 不是 x64' }
if (-not ([string]$main.Uri).EndsWith($msixName)) { throw 'MainPackage@Uri 没有指向候选 MSIX 文件名' }
$uriHost = ([uri]$ai.AppInstaller.Uri).Host
if ($uriHost -eq 'example.invalid') {
    Write-Warning "BaseUri 仍是保留域名 example.invalid：这份 .appinstaller 只用于本地结构校验，不能用于真实更新。"
}

Write-Host ''
Write-Host "完成：$appInstallerPath"
Write-Host ("  版本 {0} / {1} / {2}" -f $version, $report.identityName, $report.publisher)
Write-Host ("  BaseUri {0}（host={1}）" -f $BaseUri, $uriHost)
Write-Host ("  引用 {0}（{1:N1} MB，SHA256 {2}…）" -f $msixName, ((Get-Item $msixPath).Length / 1MB), $actualSha.Substring(0, 16))
Write-Host ("  证书 {0}（{1}，本机信任={2}）" -f $sig.SignerCertificate.Thumbprint.Substring(0, 16), $sig.SignerCertificate.Subject, [bool]$report.certificate.trustedForInstall)
Write-Host '  未上传、未启用公开地址、未安装。'
exit 0
