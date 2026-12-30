param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\src\Desktop\BiliCopilot.UI\Assets\pantone-colors.json'),
    [int]$TierCount = 8
)

$ErrorActionPreference = 'Stop'

function ConvertFrom-Hex([string]$hex) {
    $clean = $hex.Trim().TrimStart('#')
    if ($clean.Length -ne 6) {
        throw "Invalid hex color: $hex"
    }
    return @{
        R = [Convert]::ToInt32($clean.Substring(0, 2), 16)
        G = [Convert]::ToInt32($clean.Substring(2, 2), 16)
        B = [Convert]::ToInt32($clean.Substring(4, 2), 16)
    }
}

function Clamp-Double([double]$v, [double]$min, [double]$max) {
    if ($v -lt $min) { return $min }
    if ($v -gt $max) { return $max }
    return $v
}

function ConvertTo-Hex($r, $g, $b) {
    $ri = [int](Clamp-Double ([Math]::Round($r)) 0 255)
    $gi = [int](Clamp-Double ([Math]::Round($g)) 0 255)
    $bi = [int](Clamp-Double ([Math]::Round($b)) 0 255)
    return ('#{0:X2}{1:X2}{2:X2}' -f $ri, $gi, $bi)
}

function ConvertTo-Hsl($rgb) {
    $r = $rgb.R / 255.0
    $g = $rgb.G / 255.0
    $b = $rgb.B / 255.0
    $max = [Math]::Max($r, [Math]::Max($g, $b))
    $min = [Math]::Min($r, [Math]::Min($g, $b))
    $l = ($max + $min) / 2.0
    $h = 0.0
    $s = 0.0
    $d = $max - $min
    if ($d -gt 0.0001) {
        $s = if ($l -gt 0.5) { $d / (2.0 - $max - $min) } else { $d / ($max + $min) }
        if ($max -eq $r) {
            $h = (($g - $b) / $d) + $(if ($g -lt $b) { 6.0 } else { 0.0 })
        } elseif ($max -eq $g) {
            $h = (($b - $r) / $d) + 2.0
        } else {
            $h = (($r - $g) / $d) + 4.0
        }
        $h /= 6.0
    }
    return @{ H = $h; S = $s; L = $l }
}

function HueToRgb($p, $q, $t) {
    if ($t -lt 0) { $t += 1 }
    if ($t -gt 1) { $t -= 1 }
    if ($t -lt 1.0 / 6.0) { return $p + ($q - $p) * 6.0 * $t }
    if ($t -lt 0.5) { return $q }
    if ($t -lt 2.0 / 3.0) { return $p + ($q - $p) * (2.0 / 3.0 - $t) * 6.0 }
    return $p
}

function ConvertFrom-Hsl([double]$h, [double]$s, [double]$l) {
    $s = Clamp-Double $s 0.0 1.0
    $l = Clamp-Double $l 0.0 1.0
    if ($s -le 0.0001) {
        $v = $l * 255.0
        return ConvertTo-Hex $v $v $v
    }
    $q = if ($l -lt 0.5) { $l * (1.0 + $s) } else { $l + $s - $l * $s }
    $p = 2.0 * $l - $q
    $r = (HueToRgb $p $q ($h + 1.0 / 3.0)) * 255.0
    $g = (HueToRgb $p $q $h) * 255.0
    $b = (HueToRgb $p $q ($h - 1.0 / 3.0)) * 255.0
    return ConvertTo-Hex $r $g $b
}

function Build-MedalTheme([string]$hex) {
    $hsl = ConvertTo-Hsl (ConvertFrom-Hex $hex)
    $h = $hsl.H
    $s = $hsl.S

    # For very neutral/low-saturation colors (e.g. Ultimate Gray / Cloud Dancer), keep saturation calm.
    $bgSatLight = [Math]::Min($s, 0.45)
    $bdSatLight = [Math]::Min($s, 0.55)
    $fgSatLight = [Math]::Min($s * 1.1, 0.72)

    $bgSatDark = [Math]::Min($s, 0.42)
    $bdSatDark = [Math]::Min($s, 0.52)
    $fgSatDark = [Math]::Min($s * 0.95, 0.72)

    return [ordered]@{
        light = [ordered]@{
            bg     = ConvertFrom-Hsl $h $bgSatLight 0.93
            border = ConvertFrom-Hsl $h $bdSatLight 0.68
            name   = ConvertFrom-Hsl $h $fgSatLight 0.30
            level  = ConvertFrom-Hsl $h $fgSatLight 0.19
        }
        dark = [ordered]@{
            bg     = ConvertFrom-Hsl $h $bgSatDark 0.19
            border = ConvertFrom-Hsl $h $bdSatDark 0.44
            name   = ConvertFrom-Hsl $h $fgSatDark 0.78
            level  = ConvertFrom-Hsl $h $fgSatDark 0.90
        }
    }
}

$apiUrl = 'https://en.wikipedia.org/w/api.php?action=query&prop=revisions&rvprop=content&titles=Pantone&rvslots=main&format=json'
$response = Invoke-RestMethod -Uri $apiUrl -Headers @{ 'User-Agent' = 'BiliCopilotPantoneUpdater/1.0 (https://github.com/TravelLeobai/Bili.Copilot)' } -TimeoutSec 20
$page = $response.query.pages.PSObject.Properties.Value | Select-Object -First 1
$wikitext = $page.revisions[0].slots.main.'*'
if ([string]::IsNullOrWhiteSpace($wikitext)) {
    throw 'Empty Wikipedia wikitext response.'
}

$pattern = "\{\{color swatch\|(#[0-9A-Fa-f]{6})\|'''(\d{4})'''([^}]*)"
$matches = [regex]::Matches($wikitext, $pattern, [System.Text.RegularExpressions.RegexOptions]::Singleline)
$entries = New-Object System.Collections.Generic.List[object]

foreach ($m in $matches) {
    $hex = $m.Groups[1].Value.ToUpperInvariant()
    $year = [int]$m.Groups[2].Value
    $raw = $m.Groups[3].Value

    # Cut off right before <ref> so {{cite ...}} templates never leak into the name.
    $refIdx = $raw.IndexOf('<ref', [System.StringComparison]::OrdinalIgnoreCase)
    $clean = if ($refIdx -ge 0) { $raw.Substring(0, $refIdx) } else { $raw }
    $codeMatch = [regex]::Match($clean, 'Pantone\s+([\d]+-[\d]+)', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    $code = if ($codeMatch.Success) { $codeMatch.Groups[1].Value } else { '' }

    # Remove <small>...</small> and convert <br/> to separators.
    $namePart = [regex]::Replace($clean, '<small>.*?</small>', '', [System.Text.RegularExpressions.RegexOptions]::Singleline)
    $namePart = [regex]::Replace($namePart, '<br\s*/?>', ' ')
    $namePart = [regex]::Replace($namePart, '\[\[[^\]|]+\|([^\]]+)\]\]', '$1')
    $namePart = [regex]::Replace($namePart, '\[\[([^\]]+)\]\]', '$1')
    $namePart = [regex]::Replace($namePart, '<[^>]+>', '')
    $namePart = ($namePart -replace "'''|''", '' -replace '\|.*$', '' -replace '\s+', ' ').Trim()

    if ($year -ge 2000 -and -not [string]::IsNullOrWhiteSpace($namePart)) {
        $theme = Build-MedalTheme $hex
        $entries.Add([ordered]@{
            year   = $year
            name   = $namePart
            code   = $code
            hex    = $hex
            light  = $theme.light
            dark   = $theme.dark
        })
    }
}

if ($entries.Count -lt $TierCount) {
    throw "Parsed only $($entries.Count) Pantone colors (expected at least $TierCount). Aborting without overwriting."
}

# Take the most recent N colors (sorted oldest -> newest so higher tiers reflect newer iconic hues).
$recent = $entries |
    Sort-Object { $_.year }, { $_.name } |
    Select-Object -Last $TierCount

$tierMaxLevels = @(4, 8, 12, 16, 20, 24, 28, 999)
$tiers = New-Object System.Collections.Generic.List[object]
for ($i = 0; $i -lt $recent.Count; $i++) {
    $entry = $recent[$i]
    $tiers.Add([ordered]@{
        maxLevel = $tierMaxLevels[$i]
        year     = $entry.year
        name     = $entry.name
        code     = $entry.code
        hex      = $entry.hex
        light    = $entry.light
        dark     = $entry.dark
    })
}

$output = [ordered]@{
    source    = 'https://en.wikipedia.org/wiki/Pantone#Color_of_the_Year'
    updatedAt = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    tiers     = $tiers
}

$resolvedOutput = [System.IO.Path]::GetFullPath($OutputPath)
$parentDir = [System.IO.Path]::GetDirectoryName($resolvedOutput)
if (-not (Test-Path $parentDir)) {
    New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
}

$json = $output | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText($resolvedOutput, $json, [System.Text.UTF8Encoding]::new($false))
Write-Host "Updated $resolvedOutput with $($tiers.Count) Pantone Color of the Year tiers:"
foreach ($t in $tiers) {
    Write-Host ("  <=Lv{0,-3} {1} {2} ({3}) {4}" -f $t.maxLevel, $t.year, $t.name, $t.code, $t.hex)
}
