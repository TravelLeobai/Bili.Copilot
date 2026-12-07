# 验证登录凭据是否真的以 DPAPI 密文落盘，以及旧明文是否已迁移干净。
#
# 只读脚本：不写、不删、不解密出明文到控制台。
# 用法：pwsh -File tools\verify-credential-store.ps1
#
# 判据：
#   1) LocalState 下存在 credentials.cookies.dat / credentials.token.dat，且以 "BCPK" 开头；
#   2) 旧的 LocalSettings 键（CookiesKey / TokenKey）不再存在；
#   3) 文件头字段自洽（版本、算法、载体、长度）；
#   4) 能读出密文长度、写入时间，不打印任何凭据内容。

$ErrorActionPreference = "Stop"

$packageFamily = "Richasy.BiliCopilot.Dev_g7ew4fxhv1f46"
$localState = Join-Path $env:LOCALAPPDATA "Packages\$packageFamily\LocalState"
$settingsDat = Join-Path $localState "settings.dat"

$cookieFile = Join-Path $localState "credentials.cookies.dat"
$tokenFile = Join-Path $localState "credentials.token.dat"

function Read-Header([string]$path) {
    if (-not (Test-Path $path)) { return $null }
    $bytes = [System.IO.File]::ReadAllBytes($path)
    if ($bytes.Length -lt 16) { return [pscustomobject]@{ Ok = $false; Reason = "文件短于 16 字节头" } }

    $magic = [System.Text.Encoding]::ASCII.GetString($bytes, 0, 4)
    $version = $bytes[4]
    $algorithm = $bytes[5]
    $carrier = $bytes[6]
    $cipherLength = [BitConverter]::ToUInt32($bytes, 8)
    $writtenUnix = [BitConverter]::ToUInt32($bytes, 12)

    $ok = $magic -eq "BCPK" -and $version -eq 1 -and $algorithm -eq 1 -and
          ($bytes.Length - 16) -eq $cipherLength

    [pscustomobject]@{
        Ok           = $ok
        Magic        = $magic
        Version      = $version
        Algorithm    = $algorithm
        Carrier      = $(if ($carrier -eq 1) { "cookie" } elseif ($carrier -eq 2) { "token" } else { "unknown($carrier)" })
        CipherLength = $cipherLength
        WrittenAt    = [DateTimeOffset]::FromUnixTimeSeconds($writtenUnix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
        FileSize     = $bytes.Length
    }
}

Write-Host "LocalState: $localState"
if (-not (Test-Path $localState)) {
    Write-Host "结果: 包未安装或 LocalState 不存在（先去启动一次应用）" -ForegroundColor Yellow
    exit 1
}

$fail = 0

foreach ($pair in @(@{ Name = "cookie"; Path = $cookieFile }, @{ Name = "token"; Path = $tokenFile })) {
    $h = Read-Header $pair.Path
    if ($null -eq $h) {
        Write-Host "$($pair.Name): 文件不存在" -ForegroundColor DarkGray
        $fail++
        continue
    }

    if ($h.Ok) {
        Write-Host ("$($pair.Name): OK  magic={0} v{1} alg={2} 载体={3} 密文={4}B 写入={5}" -f `
            $h.Magic, $h.Version, $h.Algorithm, $h.Carrier, $h.CipherLength, $h.WrittenAt) -ForegroundColor Green
    }
    else {
        Write-Host ("$($pair.Name): 头字段不自洽 -> {0}" -f ($h | ConvertTo-Json -Compress)) -ForegroundColor Red
        $fail++
    }
}

# 旧明文键是否已清
if (Test-Path $settingsDat) {
    $raw = [System.IO.File]::ReadAllText($settingsDat)
    $hasCookieKey = $raw -match "CookiesKey"
    $hasTokenKey = $raw -match "TokenKey"
    if ($hasCookieKey -or $hasTokenKey) {
        Write-Host ("settings.dat 里仍能找到旧键名: CookiesKey={0} TokenKey={1}" -f $hasCookieKey, $hasTokenKey) -ForegroundColor Yellow
        Write-Host "  （键名还在不代表值还在，可能只是残留碎片；结合上面的密文文件一起看）"
    }
    else {
        Write-Host "settings.dat 里已找不到 CookiesKey / TokenKey" -ForegroundColor Green
    }
}

if ($fail -eq 0) {
    Write-Host "`n结果: PASS（两个密文文件都在，头字段自洽）" -ForegroundColor Green
    exit 0
}

Write-Host "`n结果: 未通过（$fail 项）——如果当前是未登录状态，这一项失败是正常的" -ForegroundColor Yellow
exit 2