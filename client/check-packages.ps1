# Check all client projects for outdated and vulnerable NuGet packages.
# After changing a package version, refresh the lock files with:
#   dotnet restore client\Kestrel.sln --force-evaluate
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$solution = Join-Path $root "Kestrel.sln"
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) { throw "dotnet not found. Install the .NET 10 SDK." }

Push-Location $root
try {
    & $dotnet.Source --version | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "A compatible .NET 10 SDK was not found. Install the .NET 10 SDK." }
    Write-Host "=== Outdated packages ==="
    & $dotnet.Source list $solution package --outdated --include-transitive
    if ($LASTEXITCODE -ne 0) { throw "Outdated package check failed." }
    Write-Host ""
    Write-Host "=== Vulnerable packages ==="
    & $dotnet.Source list $solution package --vulnerable --include-transitive
    if ($LASTEXITCODE -ne 0) { throw "Vulnerability check failed." }
    Write-Host ""
    Write-Host "To refresh lock files after a package change:"
    Write-Host "  dotnet restore client\Kestrel.sln --force-evaluate"
}
finally {
    Pop-Location
}
