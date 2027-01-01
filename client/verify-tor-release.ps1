$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$root = $PSScriptRoot
$checksumFile = Join-Path $root "tor-checksums.sha256"
if (-not (Test-Path -LiteralPath $checksumFile)) { throw "Tor checksum file not found: $checksumFile" }
if (-not (Get-Command gpg -ErrorAction SilentlyContinue)) {
    throw "gpg not found. Install GnuPG to check the official Tor release."
}
$gpg = (Get-Command gpg).Source
$gpgconf = Join-Path (Split-Path $gpg) "gpgconf.exe"
$windowsTar = Join-Path $env:SystemRoot "System32\tar.exe"
if (Test-Path -LiteralPath $windowsTar) {
    $tar = $windowsTar
}
else {
    $tarCmd = Get-Command tar -ErrorAction SilentlyContinue
    if (-not $tarCmd) { throw "tar not found. Install tar to check the official Tor release." }
    $tar = $tarCmd.Source
}

function Invoke-Native {
    param([string]$Exe, [string[]]$Arguments)
    $old = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $lines = @(& $Exe @Arguments 2>&1 | ForEach-Object { $_.ToString() })
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $old
    }
    return @{ Code = $code; Lines = $lines }
}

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
foreach ($key in @("Bundle-Version", "Bundle-File", "Bundle-URL", "Bundle-SHA256", "Signed-Sums-URL", "Signing-Key")) {
    if (-not $meta.ContainsKey($key)) { throw "Tor checksum file is missing $key." }
}
$required = @("tor.exe", "geoip", "geoip6")
$missingEntries = @($required | Where-Object { -not $entries.ContainsKey($_) })
if ($entries.Count -ne $required.Count -or $missingEntries.Count -ne 0) {
    throw "Tor checksum file must list tor.exe, geoip and geoip6."
}

$version = $meta["Bundle-Version"]
$bundleUrl = $meta["Bundle-URL"]
$bundleHash = $meta["Bundle-SHA256"].ToLowerInvariant()
$sumsUrl = $meta["Signed-Sums-URL"]
$signingKey = $meta["Signing-Key"].ToUpperInvariant()
$bundleName = $meta["Bundle-File"]

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("kestrel-tor-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $work | Out-Null
$oldGpgHome = $env:GNUPGHOME
$bundleFile = Join-Path $work $bundleName
$sumsFile = Join-Path $work "sha256sums-signed-build.txt"
$keyFile = Join-Path $work "tor-signing-key.asc"
$extract = Join-Path $work "extracted"

try {
    $gnupg = Join-Path $work "gnupg"
    New-Item -ItemType Directory -Path $gnupg | Out-Null
    $gnupgEnv = $gnupg
    if ($gpg -match '\\usr\\bin\\' -or $gpg -match '/usr/bin/') {
        $full = [System.IO.Path]::GetFullPath($gnupg)
        $gnupgEnv = "/" + $full.Substring(0, 1).ToLowerInvariant() + "/" + $full.Substring(3).Replace("\", "/")
    }
    $env:GNUPGHOME = $gnupgEnv
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

    Write-Host "Downloading Tor expert bundle $version from dist.torproject.org..."
    Invoke-WebRequest -UseBasicParsing -Uri $bundleUrl -OutFile $bundleFile
    Invoke-WebRequest -UseBasicParsing -Uri ($bundleUrl + ".asc") -OutFile ($bundleFile + ".asc")
    Invoke-WebRequest -UseBasicParsing -Uri $sumsUrl -OutFile $sumsFile
    Invoke-WebRequest -UseBasicParsing -Uri ($sumsUrl + ".asc") -OutFile ($sumsFile + ".asc")
    $keyUrl = "https://keys.openpgp.org/vks/v1/by-fingerprint/" + $signingKey
    try {
        Invoke-WebRequest -UseBasicParsing -Uri $keyUrl -OutFile $keyFile
    }
    catch {
        Invoke-WebRequest -UseBasicParsing -Uri ("https://keyserver.ubuntu.com/pks/lookup?op=get&search=0x" + $signingKey) -OutFile $keyFile
    }

    $result = Invoke-Native -Exe $gpg -Arguments @("--batch", "--import", $keyFile)
    if ($result.Code -ne 0) { throw ("Could not import the Tor signing key: " + ($result.Lines -join " ")) }
    $result = Invoke-Native -Exe $gpg -Arguments @("--batch", "--with-colons", "--fingerprint", $signingKey)
    if ($result.Code -ne 0) { throw ("Could not read the Tor signing key: " + ($result.Lines -join " ")) }
    $imported = @()
    foreach ($line in $result.Lines) {
        if ($line -like "fpr:*") { $imported += (($line -split ":")[9]).ToUpperInvariant() }
    }
    if ($imported -notcontains $signingKey) {
        throw "Tor signing key fingerprint does not match tor-checksums.sha256."
    }
    $result = Invoke-Native -Exe $gpg -Arguments @("--batch", "--verify", ($sumsFile + ".asc"), $sumsFile)
    if ($result.Code -ne 0) { throw ("Tor signature check failed for signed checksums: " + ($result.Lines -join " ")) }
    $result = Invoke-Native -Exe $gpg -Arguments @("--batch", "--verify", ($bundleFile + ".asc"), $bundleFile)
    if ($result.Code -ne 0) { throw ("Tor signature check failed for bundle: " + ($result.Lines -join " ")) }

    $actualBundleHash = (Get-FileHash -LiteralPath $bundleFile -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualBundleHash -ne $bundleHash) { throw "Bundle SHA-256 does not match tor-checksums.sha256." }
    $signedLine = Get-Content -LiteralPath $sumsFile | Where-Object { $_ -match ("\s" + [regex]::Escape($bundleName) + "\s*$") } | Select-Object -First 1
    if (-not $signedLine) { throw "Bundle not found in the Tor signed checksum file." }
    $signedHash = (($signedLine.Trim() -split '\s+')[0]).ToLowerInvariant()
    if ($signedHash -ne $bundleHash) { throw "Bundle SHA-256 does not match the Tor signed checksum file." }

    New-Item -ItemType Directory -Path $extract | Out-Null
    $result = Invoke-Native -Exe $tar -Arguments @("-xzf", $bundleFile, "-C", $extract, "tor/tor.exe", "data/geoip", "data/geoip6")
    if ($result.Code -ne 0) { throw ("Could not extract the Tor files from the bundle: " + ($result.Lines -join " ")) }
    $official = @{
        "tor.exe" = Join-Path $extract "tor\tor.exe"
        "geoip" = Join-Path $extract "data\geoip"
        "geoip6" = Join-Path $extract "data\geoip6"
    }
    foreach ($name in $required) {
        $actual = (Get-FileHash -LiteralPath $official[$name] -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $entries[$name]) {
            throw "Official $name SHA-256 does not match tor-checksums.sha256."
        }
    }

    & (Join-Path $root "verify-tor.ps1")
    Write-Host "Official Tor expert bundle $version verified: signed archive matches tor-checksums.sha256 and the local bundled files."
}
finally {
    if (Test-Path -LiteralPath $gpgconf) {
        Invoke-Native -Exe $gpgconf -Arguments @("--kill", "all") | Out-Null
    }
    if ($null -eq $oldGpgHome) { Remove-Item Env:\GNUPGHOME -ErrorAction SilentlyContinue } else { $env:GNUPGHOME = $oldGpgHome }
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
