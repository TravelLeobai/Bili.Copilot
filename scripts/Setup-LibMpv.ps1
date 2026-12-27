[CmdletBinding()]
param(
    [ValidateSet('x64', 'ARM64')]
    [string]$Platform = 'x64',
    [switch]$Standard,
    [switch]$IncludeFFmpeg
)

$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$mpvArchitecture = if ($Platform -eq 'x64') { 'x86_64' } else { 'aarch64' }
$targetDirectory = Join-Path $repositoryRoot "src\Desktop\BiliCopilot.UI\Assets\libmpv\$($Platform.ToLowerInvariant())"
$temporaryDirectory = Join-Path ([System.IO.Path]::GetTempPath()) "BiliCopilot-libmpv-$([guid]::NewGuid().ToString('N'))"

# Restore only manifest-listed files. Verify the entire archive and each file before
# replacing any existing runtime. A broken download must not disable native RIFE.
function Test-RuntimeFiles($Manifest, $Directory) {
    foreach ($entry in $Manifest.files.PSObject.Properties) {
        $path = Join-Path $Directory $entry.Name
        if (!(Test-Path -LiteralPath $path -PathType Leaf) -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.Value) {
            return $false
        }
    }
    return $true
}

function Install-Runtime($ManifestName, $Destination) {
    $manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot $ManifestName) -Raw | ConvertFrom-Json
    if (Test-RuntimeFiles $manifest $Destination) {
        Write-Host "Already verified: $Destination"
        return
    }

    $url = "https://github.com/TravelLeobai/Bili.Copilot/releases/download/$($manifest.tag)/$($manifest.archive)"
    $archive = Join-Path $temporaryDirectory $manifest.archive
    $stage = Join-Path $temporaryDirectory "$ManifestName.stage"
    Write-Host "Downloading $url"
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $archive
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $manifest.sha256) {
        throw "SHA-256 mismatch: $ManifestName"
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $stage
    if (!(Test-RuntimeFiles $manifest $stage)) { throw "Invalid files: $ManifestName" }

    foreach ($entry in $manifest.files.PSObject.Properties) {
        $dest = Join-Path $Destination $entry.Name
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
        Copy-Item -LiteralPath (Join-Path $stage $entry.Name) -Destination $dest -Force
        # PreserveNewest must also replace a newer standard DLL in the build output.
        (Get-Item -LiteralPath $dest).LastWriteTimeUtc = [DateTime]::UtcNow
    }
    if (!(Test-RuntimeFiles $manifest $Destination)) { throw "Failed to install $ManifestName" }
    Write-Host "Installed and verified: $Destination"
}

if ($IncludeFFmpeg -and $Platform -ne 'x64') { throw 'The bundled FFmpeg is x64 only.' }

try {
    New-Item -ItemType Directory -Path $temporaryDirectory | Out-Null
    New-Item -ItemType Directory -Force -Path $targetDirectory | Out-Null

    if ($IncludeFFmpeg) {
        Install-Runtime 'ffmpeg-x64.json' (Join-Path $repositoryRoot 'src\Desktop\BiliCopilot.UI\Assets\ffmpeg\x64')
    }
    if ($Platform -eq 'x64' -and !$Standard) {
        Install-Runtime 'libmpv-rife-x64.json' $targetDirectory
        return
    }

    Write-Host "Querying the latest libmpv release for $Platform..."
    $release = Invoke-RestMethod `
        -Uri 'https://api.github.com/repos/shinchiro/mpv-winbuild-cmake/releases/latest' `
        -Headers @{ 'User-Agent' = 'Bili.Copilot dependency setup' }
    $assetPattern = "mpv-dev-$mpvArchitecture-*-git-*.7z"
    $asset = $release.assets |
        Where-Object { $_.name -like $assetPattern -and $_.name -notlike '*-v3-*' } |
        Select-Object -First 1

    if (-not $asset) {
        throw "Release '$($release.tag_name)' does not contain an asset matching '$assetPattern'."
    }

    $archivePath = Join-Path $temporaryDirectory $asset.name
    Write-Host "Downloading $($asset.name)..."
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $archivePath

    if ($asset.digest -like 'sha256:*') {
        $expectedHash = $asset.digest.Substring(7)
        $actualHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
        if ($actualHash -ne $expectedHash) {
            throw "The libmpv archive checksum is invalid. Expected $expectedHash, received $actualHash."
        }
    }

    # Windows bsdtar cannot read some recent 7z archive properties. 7zr is the
    # official standalone extractor and does not require installing 7-Zip.
    $sevenZipPath = Join-Path $temporaryDirectory '7zr.exe'
    Invoke-WebRequest -Uri 'https://www.7-zip.org/a/7zr.exe' -OutFile $sevenZipPath
    & $sevenZipPath e $archivePath "-o$targetDirectory" 'libmpv-2.dll' -y
    if ($LASTEXITCODE -ne 0) {
        throw "7-Zip failed with exit code $LASTEXITCODE."
    }

    $libraryPath = Join-Path $targetDirectory 'libmpv-2.dll'
    if (-not (Test-Path -LiteralPath $libraryPath -PathType Leaf)) {
        throw "The archive did not contain libmpv-2.dll."
    }

    Write-Host "libmpv is ready: $libraryPath"
}
finally {
    if (Test-Path -LiteralPath $temporaryDirectory) {
        Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force
    }
}
