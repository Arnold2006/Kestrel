$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$version = "0.9.19"
$wix = Join-Path $env:USERPROFILE ".dotnet\tools\wix.exe"
if (-not (Test-Path $wix)) { throw "WiX tool not found. Run: dotnet tool install --global wix --version 5.*" }

Push-Location $root
try {
    & (Join-Path $root "verify-tor.ps1")

    dotnet test "Kestrel.Core.Tests\Kestrel.Core.Tests.csproj"
    if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

    $publish = Join-Path $root "publish"
    if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
    # Kestrel.App pins RuntimeIdentifier win-x64 and SelfContained true.
    # Do not pass -r here; it would apply to Kestrel.Core and break its lock file.
    dotnet publish "Kestrel.App\Kestrel.App.csproj" -c Release -o "$publish"
    if ($LASTEXITCODE -ne 0) { throw "Publish failed." }
    & (Join-Path $root "verify-tor.ps1") -TorDir (Join-Path $publish "Tor")

    $payload = Join-Path $root "installer\payload"
    if (Test-Path $payload) { Remove-Item $payload -Recurse -Force }
    Copy-Item $publish $payload -Recurse

    $dist = Join-Path $root "dist"
    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    $msi = Join-Path $dist "Kestrel-$version-x64.msi"
    & $wix build "installer\Product.wxs" -arch x64 -ext WixToolset.UI.wixext -o "$msi"
    if ($LASTEXITCODE -ne 0) { throw "MSI build failed." }
    & (Join-Path $root "verify-installer.ps1") -MsiPath $msi -Version $version
    Write-Host "Built $msi"
}
finally {
    Pop-Location
}
