<#
.SYNOPSIS
    MSIX 候选包安装/原地升级验证脚本（t64 升级契约）。默认只做预检，-WhatIf 可全程演练。

.DESCRIPTION
    升级契约：
      - 包身份不变（Richasy.BiliCopilot.Dev / CN=Richasy），同身份才能原地升级并保留数据。
      - Add-AppxPackage -ForceUpdateFromAnyVersion：允许版本号高于或低于已装版本（降级回滚同路）。
      - 用户数据在 %LOCALAPPDATA%\Packages\<PackageFamilyName>\LocalState，升级/降级都不触碰。
      - loose-layout 开发包（register-app.ps1 注册的目录包）与 MSIX 是两种安装形态：
        直接 Add 会因 InstallLocation 冲突失败。必须先 Remove-AppxPackage -PreserveApplicationData
        （保留 LocalState），再装 MSIX。本脚本检测到 loose 形态时默认停下，
        显式传 -AllowLooseTransition 才执行「保留数据卸载 -> 安装」。
      - 依赖：Microsoft.WindowsAppRuntime.2 >= 清单 MinVersion（当前候选为 2.7.0.0）。
        缺失时可用 -DependencyPath 传入框架 msix（如 dist/release/..._Test/Dependencies/x64/*.msix）。
      - 证书信任：签名证书必须在 Root 或 TrustedPeople（用户或机器存储）。
        未信任时本脚本停下并给出导入命令 —— 导入自签名证书是敏感操作，需用户明确授权，
        本脚本绝不自动导入，也不调用 scripts/Install.ps1（它会往 LocalMachine\Root 写）。

    回滚（写进报告，供验证窗口使用）：
      1. MSIX -> 旧 MSIX：Add-AppxPackage -Path <旧.msix> -ForceUpdateFromAnyVersion -ForceApplicationShutdown
         （旧候选在 dist/release/ 与历史 dist/<sha12>/msix/；LocalState 不动）。
      2. MSIX -> 开发 loose 包：Remove-AppxPackage <PFN> -PreserveApplicationData，
         然后 pwsh -File tools/register-app.ps1（重新注册 _build/deploy 目录）。
      3. 任何一步失败：LocalState 仍在原路径，数据不丢；把报告 json 交给 captain。

    两个已知坑（2026-12-12 查证）：
      - Remove-AppxPackage -PreserveApplicationData 只对「开发模式部署」的包有效，
        否则报 0x80073CFA。register-app.ps1 注册的 loose 包是开发模式，能用；
        若换成签名正式包，这一步会失败，必须改走「先装旧 MSIX」的回滚路径。
      - Add-AppxPackage 有时会打印 FAILED 却已经把文件铺好：判定装没装成要看
        Get-AppxPackage 的 Status，不看 cmdlet 的报错 —— 本脚本第 6 步就是按 Status 判的。

    注意：当前已注册的 dev 包含真实用户登录态。本脚本只在被明确授权执行时动它；
    t64 阶段只交付脚本，不执行安装。

.PARAMETER MsixPath
    候选 .msix 路径。

.PARAMETER DependencyPath
    可选，框架依赖 msix 路径数组（本机缺 WindowsAppRuntime.2 时用）。

.PARAMETER AllowLooseTransition
    允许从 loose-layout 开发包过渡到 MSIX（保留数据卸载后安装）。

.PARAMETER ReportPath
    验证报告 json 输出路径（默认 msix 同目录 install-report.json）。

.EXAMPLE
    pwsh -NoProfile -File tools\install-msix.ps1 -MsixPath dist\<sha12>\msix\BiliCopilot.UI_1.15.0.0_x64.msix -WhatIf
    pwsh -NoProfile -File tools\install-msix.ps1 -MsixPath ... -AllowLooseTransition
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$MsixPath,
    [string[]]$DependencyPath = @(),
    [switch]$AllowLooseTransition,
    [string]$ReportPath = '',
    # 只跑预检：把「证书未信任」「loose→MSIX 需要过渡」这类会拦下安装的前置，
    # 降级成「记录 + 打印计划动作」，然后**绝不**调用 Add-/Remove-AppxPackage。
    # 用途：在没有授权导证书的窗口里验证这条脚本的判断链本身是否走通。
    [switch]$PreflightOnly
)

$ErrorActionPreference = 'Stop'
if ($PreflightOnly) { $WhatIfPreference = $true }
$MsixPath = (Resolve-Path $MsixPath).Path
if (-not $ReportPath) { $ReportPath = Join-Path (Split-Path $MsixPath -Parent) 'install-report.json' }
$report = [ordered]@{
    schemaVersion = 1
    startedAt = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    msix = $MsixPath
    preState = $null
    actions = [System.Collections.Generic.List[string]]::new()
    plannedActions = [System.Collections.Generic.List[string]]::new()
    prerequisites = [System.Collections.Generic.List[string]]::new()
    postState = $null
    result = 'pending'
    blockers = [System.Collections.Generic.List[string]]::new()
    mode = $(if ($PreflightOnly) { 'preflight-only' } else { 'apply-or-whatif' })
}
# 报告文件本身不是系统变更：-WhatIf / -PreflightOnly 下也要写出来，否则「预检被拦」这条证据不会落盘。
function Save-Report { $report | ConvertTo-Json -Depth 8 | Set-Content $ReportPath -Encoding utf8 -WhatIf:$false }
function Stop-Blocked([string]$why) {
    if ($PreflightOnly) {
        # 预检模式：不中断，只记一条前置条件（脚本随后照样不安装）。
        $report.prerequisites.Add($why)
        Write-Warning $why
        return
    }
    $report.blockers.Add($why); $report.result = 'blocked'; Save-Report
    throw "预检未通过：$why（报告：$ReportPath）"
}

try {
    # ---------- 1. 读包内清单 ----------
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($MsixPath)
    try {
        $reader = New-Object System.IO.StreamReader($zip.GetEntry('AppxManifest.xml').Open())
        [xml]$appx = $reader.ReadToEnd(); $reader.Close()
    }
    finally { $zip.Dispose() }
    $ns = New-Object System.Xml.XmlNamespaceManager($appx.NameTable)
    $ns.AddNamespace('a', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
    $id = $appx.SelectSingleNode('//a:Identity', $ns)
    $pkgName = $id.Name; $pkgVersion = $id.Version; $pkgPublisher = $id.Publisher
    $depNode = $appx.SelectSingleNode("//a:PackageDependency[@Name='Microsoft.WindowsAppRuntime.2']", $ns)
    $depMin = if ($depNode) { $depNode.MinVersion } else { $null }
    Write-Host "候选包：$pkgName $pkgVersion ($pkgPublisher)，依赖 WindowsAppRuntime.2 >= $depMin"

    # ---------- 2. 签名与信任 ----------
    $sig = Get-AuthenticodeSignature $MsixPath
    if ($sig.Status -eq 'HashMismatch' -or -not $sig.SignerCertificate) { Stop-Blocked 'msix 签名无效或缺失' }
    $thumb = $sig.SignerCertificate.Thumbprint
    $trusted = $false
    foreach ($store in 'Cert:\CurrentUser\Root', 'Cert:\LocalMachine\Root', 'Cert:\CurrentUser\TrustedPeople', 'Cert:\LocalMachine\TrustedPeople') {
        if (Test-Path (Join-Path $store $thumb)) { $trusted = $true; break }
    }
    if (-not $trusted) {
        Stop-Blocked ("签名证书 $thumb 未被信任。需用户授权后执行：Import-Certificate -FilePath <候选.cer> -CertStoreLocation Cert:\CurrentUser\Root（或 LocalMachine\Root，需管理员）。本脚本不自动导入。")
    }

    # ---------- 3. 依赖框架 ----------
    if ($depMin) {
        $fw = Get-AppxPackage -Name 'Microsoft.WindowsAppRuntime.2' |
            Where-Object { $_.Architecture -eq 'X64' -and [version]$_.Version -ge [version]$depMin } |
            Sort-Object Version -Descending | Select-Object -First 1
        if (-not $fw) {
            $missing = "本机缺少 Microsoft.WindowsAppRuntime.2 >= $depMin (x64)。"
            if ($DependencyPath.Count -gt 0) {
                foreach ($dp in $DependencyPath) { if (-not (Test-Path $dp)) { Stop-Blocked "DependencyPath 不存在：$dp" } }
                $report.actions.Add("将随安装提供依赖：$($DependencyPath -join ', ')")
            }
            else { Stop-Blocked "$missing 用 -DependencyPath 传入框架 msix，或先安装 WindowsAppRuntime 2.7。" }
        }
        else { Write-Host "依赖满足：WindowsAppRuntime.2 $($fw.Version)" }
    }

    # ---------- 4. 现状快照 ----------
    $cur = Get-AppxPackage -Name $pkgName | Select-Object -First 1
    if ($cur) {
        $pfn = $cur.PackageFamilyName
        $localState = Join-Path $env:LOCALAPPDATA "Packages\$pfn\LocalState"
        $report.preState = [ordered]@{
            packageFullName = $cur.PackageFullName
            version = $cur.Version
            installLocation = $cur.InstallLocation
            signatureKind = $cur.SignatureKind
            status = $cur.Status
            packageFamilyName = $pfn
            localStatePath = $localState
            localStateExists = (Test-Path $localState)
            isLooseLayout = ($cur.InstallLocation -notmatch '\\WindowsApps\\')
        }
        Write-Host "已装：$($cur.PackageFullName) @ $($cur.InstallLocation)"
        if ($report.preState.isLooseLayout) {
            if (-not $AllowLooseTransition) {
                Stop-Blocked '当前是 loose-layout 开发包（register-app.ps1 注册）。过渡到 MSIX 需先保留数据卸载；确认后加 -AllowLooseTransition 重跑。'
            }
            $report.plannedActions.Add("Remove-AppxPackage -PreserveApplicationData：$($cur.PackageFullName)（卸载 loose 包、保留 LocalState）")
            if ($PSCmdlet.ShouldProcess($cur.PackageFullName, 'Remove-AppxPackage -PreserveApplicationData（保留 LocalState）')) {
                Remove-AppxPackage -Package $cur.PackageFullName -PreserveApplicationData
                $report.actions.Add("Remove-AppxPackage -PreserveApplicationData: $($cur.PackageFullName)")
            }
        }
        elseif ([version]$pkgVersion -le [version]$cur.Version) {
            $report.prerequisites.Add("候选版本 $pkgVersion 不高于已装 $($cur.Version)：走 ForceUpdateFromAnyVersion 等于重装/降级（数据保留，但不算升级验证）。")
        }
    }
    else { Write-Host '未安装同名包：全新安装。' }

    # ---------- 5. 安装/升级 ----------
    $addArgs = @{ Path = $MsixPath; ForceUpdateFromAnyVersion = $true; ForceApplicationShutdown = $true }
    if ($DependencyPath.Count -gt 0) { $addArgs.DependencyPath = $DependencyPath }
    $report.plannedActions.Add("Add-AppxPackage -ForceUpdateFromAnyVersion -ForceApplicationShutdown：$MsixPath")
    if ($PSCmdlet.ShouldProcess($MsixPath, 'Add-AppxPackage -ForceUpdateFromAnyVersion -ForceApplicationShutdown')) {
        Add-AppxPackage @addArgs
        $report.actions.Add("Add-AppxPackage -ForceUpdateFromAnyVersion -ForceApplicationShutdown: $MsixPath")
    }

    # ---------- 6. 事后验证 ----------
    if (-not $WhatIfPreference) {
        $new = Get-AppxPackage -Name $pkgName | Select-Object -First 1
        if (-not $new) { Stop-Blocked '安装后 Get-AppxPackage 找不到包' }
        if ($new.Version -ne $pkgVersion) { Stop-Blocked "安装后版本 $($new.Version) 与候选 $pkgVersion 不符" }
        if ($new.Status -ne 'Ok') { Stop-Blocked "安装后状态 $($new.Status)" }
        $pfn2 = $new.PackageFamilyName
        $report.postState = [ordered]@{
            packageFullName = $new.PackageFullName
            version = $new.Version
            installLocation = $new.InstallLocation
            status = $new.Status
            packageFamilyName = $pfn2
            localStatePath = (Join-Path $env:LOCALAPPDATA "Packages\$pfn2\LocalState")
            localStateExists = (Test-Path (Join-Path $env:LOCALAPPDATA "Packages\$pfn2\LocalState"))
        }
        if ($report.preState -and $report.preState.localStateExists -and -not $report.postState.localStateExists) {
            Stop-Blocked '升级后 LocalState 丢失（不应发生）——立即停止后续操作并上报'
        }
        $report.result = 'ok'
        Write-Host "安装成功：$($new.PackageFullName)，LocalState 保留=$($report.postState.localStateExists)"
    }
    else {
        $report.result = $(if ($PreflightOnly) { 'preflight' } else { 'whatif' })
        Write-Host $(if ($PreflightOnly) { 'PreflightOnly：未执行任何安装/卸载。计划动作：' } else { 'WhatIf：未执行任何安装/卸载。' })
        foreach ($a in $report.plannedActions) { Write-Host "  - $a" }
        if ($report.prerequisites.Count -gt 0) {
            Write-Host '  装之前必须满足：'
            foreach ($p in $report.prerequisites) { Write-Host "  ! $p" }
        }
    }
    $report.rollback = @(
        "回滚到旧 MSIX：Add-AppxPackage -Path <旧.msix> -ForceUpdateFromAnyVersion -ForceApplicationShutdown",
        "回滚到开发 loose 包：Remove-AppxPackage $($report.postState.packageFullName ?? '<PackageFullName>') -PreserveApplicationData；然后 pwsh -File tools/register-app.ps1",
        'LocalState 路径不变，用户数据（含登录态）不受升级/回滚影响'
    )
    Save-Report
    exit 0
}
catch {
    if ($report.result -eq 'pending') { $report.result = 'error'; $report.blockers.Add(($_ | Out-String)) }
    Save-Report
    throw
}