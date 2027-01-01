param(
    [Parameter(Mandatory = $true)][string]$MsiPath,
    [string]$Version = ""
)
$ErrorActionPreference = "Stop"

function Fail([string]$message) {
    throw "Installer check failed: $message"
}

if (-not (Test-Path -LiteralPath $MsiPath)) { Fail "MSI not found: $MsiPath" }
$fullPath = (Resolve-Path -LiteralPath $MsiPath).Path
$installer = New-Object -ComObject WindowsInstaller.Installer
$db = $installer.OpenDatabase($fullPath, 0)

if ($Version) {
    $view = $db.OpenView("SELECT Value FROM Property WHERE Property='ProductVersion'")
    $view.Execute()
    $record = $view.Fetch()
    $actualVersion = ""
    if ($null -ne $record) { $actualVersion = [string]$record.StringData(1) }
    if ($actualVersion -ne $Version) {
        Fail ("the MSI ProductVersion is " + $actualVersion + ", expected " + $Version + ".")
    }
}

$tables = @()
$view = $db.OpenView("SELECT Name FROM _Tables")
$view.Execute()
while ($true) {
    $record = $view.Fetch()
    if ($null -eq $record) { break }
    $tables += [string]$record.StringData(1)
}

# No RemoveFile row at all. The installer uses the File table for app files,
# and a wildcard remove rule could delete a vault if the data folder is set
# to the install folder or a folder below it.
if ($tables -contains "RemoveFile") {
    $view = $db.OpenView("SELECT FileKey, Component_, FileName, DirProperty FROM RemoveFile")
    $view.Execute()
    while ($true) {
        $record = $view.Fetch()
        if ($null -eq $record) { break }
        Fail ("the MSI has a RemoveFile rule (" + [string]$record.StringData(1) + "). The installer must not remove data files.")
    }
}

# The installer installs only the payload under INSTALLFOLDER. It must not
# copy, move or duplicate any file over a user data file.
foreach ($tableName in @("CopyFile", "MoveFile", "DuplicateFile")) {
    if ($tables -contains $tableName) {
        $view = $db.OpenView("SELECT * FROM " + $tableName)
        $view.Execute()
        $record = $view.Fetch()
        if ($null -ne $record) {
            Fail ("the MSI has a " + $tableName + " rule. The installer must not copy or move data files.")
        }
    }
}

# Directory tree, so File and RemoveFolder rows can be traced to DATADIR.
$parentOf = @{}
$dirLongName = @{}
if ($tables -contains "Directory") {
    $view = $db.OpenView("SELECT Directory, Directory_Parent, DefaultDir FROM Directory")
    $view.Execute()
    while ($true) {
        $record = $view.Fetch()
        if ($null -eq $record) { break }
        $dir = [string]$record.StringData(1)
        $parentOf[$dir] = [string]$record.StringData(2)
        $dirLongName[$dir] = [string](($record.StringData(3) -split '\|')[-1])
    }
}

function Test-InDataFolder([string]$directory) {
    $walk = $directory
    $steps = 0
    while (-not [string]::IsNullOrEmpty($walk) -and $steps -lt 64) {
        if ($walk -eq "DATADIR") { return $true }
        if (-not $parentOf.ContainsKey($walk)) { return $false }
        $walk = [string]$parentOf[$walk]
        $steps++
    }
    return $false
}

if ($tables -contains "RemoveFolder") {
    $view = $db.OpenView("SELECT Directory_, Component_ FROM RemoveFolder")
    $view.Execute()
    while ($true) {
        $record = $view.Fetch()
        if ($null -eq $record) { break }
        $dir = [string]$record.StringData(1)
        if ((Test-InDataFolder $dir) -or $dir -eq "DATADIR" -or $dir -eq "DataDir") {
            Fail ("the MSI has a RemoveFolder rule for the data folder (" + $dir + ").")
        }
    }
}

$componentDir = @{}
if ($tables -contains "Component") {
    $view = $db.OpenView("SELECT Component, Directory_ FROM Component")
    $view.Execute()
    while ($true) {
        $record = $view.Fetch()
        if ($null -eq $record) { break }
        $componentDir[[string]$record.StringData(1)] = [string]$record.StringData(2)
    }
}

$fileCount = 0
$torFileDirs = @{}
$view = $db.OpenView("SELECT * FROM File")
$view.Execute()
while ($true) {
    $record = $view.Fetch()
    if ($null -eq $record) { break }
    $fileCount++
    $component = [string]$record.StringData(2)
    $fileName = [string]$record.StringData(3)
    $dir = ""
    if ($componentDir.ContainsKey($component)) { $dir = [string]$componentDir[$component] }
    $lower = $fileName.ToLowerInvariant()
    if ($lower.Contains("kestrel.vault") -or $lower.Contains("kestrel.lock")) {
        Fail ("the MSI installs a file named " + $fileName + ".")
    }
    if ((Test-InDataFolder $dir) -or $dir -eq "DATADIR") {
        Fail ("the MSI installs a file into the data folder (" + $fileName + " in " + $dir + ").")
    }
    $longName = ($fileName -split '\|')[-1].ToLowerInvariant()
    if ($longName -eq "tor.exe" -or $longName -eq "geoip" -or $longName -eq "geoip6") {
        $torFileDirs[$longName] = $dir
    }
}
if ($fileCount -eq 0) { Fail "the MSI has no app files." }

foreach ($torName in @("tor.exe", "geoip", "geoip6")) {
    if (-not $torFileDirs.ContainsKey($torName)) {
        Fail ("the MSI does not install the bundled Tor file " + $torName + ".")
    }
    $torDir = [string]$torFileDirs[$torName]
    $torDirName = ""
    if ($dirLongName.ContainsKey($torDir)) { $torDirName = [string]$dirLongName[$torDir] }
    $parent = ""
    if ($parentOf.ContainsKey($torDir)) { $parent = [string]$parentOf[$torDir] }
    if ($torDirName -ne "Tor" -or $parent -ne "INSTALLFOLDER") {
        Fail ("the bundled Tor file " + $torName + " is not installed in the Tor folder under INSTALLFOLDER.")
    }
}

$found = $false
$view = $db.OpenView("SELECT Component, Directory_, Attributes FROM Component WHERE Component='DataFolder'")
$view.Execute()
while ($true) {
    $record = $view.Fetch()
    if ($null -eq $record) { break }
    $found = $true
    if ([string]$record.StringData(2) -ne "DATADIR") {
        Fail "the DataFolder component is not in DATADIR."
    }
    $attributes = [int]$record.StringData(3)
    if (($attributes -band 16) -eq 0) {
        Fail ("the DataFolder component is not Permanent (Attributes=" + $attributes + "). Uninstall could remove it.")
    }
}
if (-not $found) { Fail "the MSI has no DataFolder component." }

$found = $false
if ($tables -contains "CreateFolder") {
    $view = $db.OpenView("SELECT Directory_, Component_ FROM CreateFolder WHERE Directory_='DATADIR' AND Component_='DataFolder'")
    $view.Execute()
    while ($true) {
        $record = $view.Fetch()
        if ($null -eq $record) { break }
        $found = $true
    }
}
if (-not $found) { Fail "the MSI does not create the base data folder." }

$found = $false
if ($tables -contains "Registry") {
    $view = $db.OpenView("SELECT Name, Value, Component_ FROM Registry WHERE Component_='DataFolder' AND Name='DataDir'")
    $view.Execute()
    while ($true) {
        $record = $view.Fetch()
        if ($null -eq $record) { break }
        $found = $true
        if ([string]$record.StringData(2) -ne "[DATADIR]") {
            Fail "the DataDir registry value does not point to DATADIR."
        }
    }
}
if (-not $found) { Fail "the MSI does not write the DataDir value in the permanent DataFolder component." }

if ($tables -contains "RemoveRegistry") {
    $view = $db.OpenView("SELECT Registry, Root, Key, Name, Component_ FROM RemoveRegistry")
    $view.Execute()
    while ($true) {
        $record = $view.Fetch()
        if ($null -eq $record) { break }
        $key = [string]$record.StringData(3)
        $name = [string]$record.StringData(4)
        if ([string]$record.StringData(5) -eq "DataFolder" -or $name -eq "DataDir" -or $key -like "Software\Kestrel*") {
            Fail "the MSI has a RemoveRegistry rule for the Kestrel data folder setting."
        }
    }
}

if ($tables -contains "CustomAction") {
    $view = $db.OpenView("SELECT Action, Type, Source, Target FROM CustomAction")
    $view.Execute()
    while ($true) {
        $record = $view.Fetch()
        if ($null -eq $record) { break }
        $action = [string]$record.StringData(1)
        $text = ([string]$record.StringData(3) + " " + [string]$record.StringData(4)).ToLowerInvariant()
        if ($text.Contains("kestrel.vault") -or $text.Contains("kestrel.lock") -or $text.Contains("datadir")) {
            Fail ("custom action " + $action + " refers to the data folder or vault.")
        }
    }
}

Write-Host "Installer check passed: DataFolder is permanent; no MSI file or remove rule touches DATADIR or kestrel.vault."
