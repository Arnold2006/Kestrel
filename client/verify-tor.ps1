param([string]$TorDir)
$ErrorActionPreference = "Stop"
if (-not $TorDir) { $TorDir = Join-Path $PSScriptRoot "Kestrel.App\Tor" }
$checksumFile = Join-Path $PSScriptRoot "tor-checksums.sha256"
if (-not (Test-Path -LiteralPath $checksumFile)) { throw "Tor checksum file not found: $checksumFile" }

$meta = @{}
$entries = @{}
foreach ($line in Get-Content -LiteralPath $checksumFile) {
    $text = $line.Trim()
    if ($text -eq "") { continue }
    if ($text -match '^#\s*([A-Za-z0-9-]+):\s*(.+)$') {
        $meta[$matches[1]] = $matches[2].Trim()
        continue
    }
    if ($text.StartsWith("#")) { continue }
    if ($text -notmatch '^([0-9a-fA-F]{64})\s+\*?(\S+)$') {
        throw "Bad line in Tor checksum file: $line"
    }
    $entries[$matches[2]] = $matches[1].ToLowerInvariant()
}

$version = $meta["Bundle-Version"]
if (-not $version) { throw "Tor checksum file is missing Bundle-Version." }
$required = @("tor.exe", "geoip", "geoip6")
$missingEntries = @($required | Where-Object { -not $entries.ContainsKey($_) })
if ($entries.Count -ne $required.Count -or $missingEntries.Count -ne 0) {
    throw "Tor checksum file must list tor.exe, geoip and geoip6."
}

$paths = @{}
foreach ($name in $required) {
    $path = Join-Path $TorDir $name
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Bundled Tor file not found: $path"
    }
    $paths[$name] = $path
}

foreach ($name in $required) {
    $actual = (Get-FileHash -LiteralPath $paths[$name] -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $entries[$name]) {
        throw "Checksum mismatch for $($paths[$name]). Expected $($entries[$name]), got $actual."
    }
}

Write-Host "Tor checksum check passed: tor.exe, geoip and geoip6 match Tor expert bundle $version."
