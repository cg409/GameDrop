<#
.SYNOPSIS
Builds GameDrop and produces the release artifacts.

.DESCRIPTION
Steps:
  1. Reads the product version from Directory.Build.props.
  2. Publishes src\GameDrop.App in Release configuration (net48) to
     artifacts\publish\GameDrop.
  3. Verifies the bundled FitGirl install engine (engine\arc-unpack.exe and
     its licence files), removes debug symbols and copies
     packaging\README.txt and THIRD-PARTY-NOTICES.txt next to the binaries.
  4. Zips the published folder to
     artifacts\portable\GameDrop-<version>-portable.zip.
  5. Compiles installer\GameDrop.iss with Inno Setup 6 (ISCC.exe) when it is
     installed. Without ISCC.exe the installer step is skipped and only the
     portable zip is produced.
  6. Writes artifacts\SHA256SUMS.txt and prints the produced files.

.PARAMETER Configuration
Build configuration, Release by default. Use Release for anything you ship.

.PARAMETER SkipInstaller
Do not look for ISCC.exe and do not compile the installer.

.EXAMPLE
powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',

    [switch]$SkipInstaller
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$projectPath = Join-Path $root 'src\GameDrop.App\GameDrop.App.csproj'
$propsPath = Join-Path $root 'Directory.Build.props'
$readmePath = Join-Path $root 'packaging\README.txt'
$noticesPath = Join-Path $root 'THIRD-PARTY-NOTICES.txt'
$issPath = Join-Path $root 'installer\GameDrop.iss'

function Invoke-Checked {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$Description
    )

    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Description failed with exit code $LASTEXITCODE."
    }
}

function Find-InnoCompiler {
    $command = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($null -ne $command) {
        return $command.Source
    }

    $folders = New-Object System.Collections.Generic.List[string]
    foreach ($kind in @('ProgramFilesX86', 'ProgramFiles', 'LocalApplicationData')) {
        $path = [Environment]::GetFolderPath($kind)
        if (-not [string]::IsNullOrWhiteSpace($path)) {
            $folders.Add($path)
            if ($kind -eq 'LocalApplicationData') {
                $folders.Add((Join-Path $path 'Programs'))
            }
        }
    }

    foreach ($folder in $folders) {
        $candidate = Join-Path $folder 'Inno Setup 6\ISCC.exe'
        if (Test-Path -LiteralPath $candidate) {
            return $candidate
        }
    }

    return $null
}

Push-Location $root
try {
    [xml]$props = Get-Content -LiteralPath $propsPath -Raw
    $propertyGroup = @($props.Project.PropertyGroup)[0]
    $version = [string]$propertyGroup.Version
    if ([string]::IsNullOrWhiteSpace($version)) {
        throw 'Directory.Build.props does not define a Version.'
    }
    if ($version -notmatch '^\d+\.\d+\.\d+$') {
        throw "Version '$version' in Directory.Build.props must be Major.Minor.Patch (three numbers); the installer script appends '.0' for the setup file version."
    }

    Write-Host "GameDrop $version ($Configuration)" -ForegroundColor Cyan

    $dotnet = Get-Command 'dotnet' -ErrorAction SilentlyContinue
    if ($null -eq $dotnet) {
        throw 'The .NET SDK (dotnet) was not found on PATH. Install the .NET SDK and run this script again.'
    }
    if (-not (Test-Path -LiteralPath $readmePath)) {
        throw "Missing $readmePath"
    }
    if (-not (Test-Path -LiteralPath $noticesPath)) {
        throw "Missing $noticesPath"
    }
    if (-not (Test-Path -LiteralPath $issPath)) {
        throw "Missing $issPath"
    }

    $artifactsDir = Join-Path $root 'artifacts'
    $publishDir = Join-Path $artifactsDir 'publish\GameDrop'
    $portableDir = Join-Path $artifactsDir 'portable'
    $installerDir = Join-Path $artifactsDir 'installer'
    $portableZip = Join-Path $portableDir "GameDrop-$version-portable.zip"
    $setupExe = Join-Path $installerDir "GameDrop-Setup-$version.exe"

    foreach ($path in @($publishDir, $portableDir, $installerDir)) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Recurse -Force
        }
    }
    New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
    New-Item -ItemType Directory -Path $portableDir -Force | Out-Null

    Write-Host 'Publishing application...'
    Invoke-Checked -FilePath $dotnet.Source -Arguments @(
        'publish', $projectPath,
        '-c', $Configuration,
        '-o', $publishDir,
        '--nologo',
        '-v', 'minimal'
    ) -Description 'dotnet publish'

    $exePath = Join-Path $publishDir 'GameDrop.exe'
    if (-not (Test-Path -LiteralPath $exePath)) {
        throw "Publishing did not produce $exePath."
    }

    # The FitGirl install engine and its licence files must travel with the
    # binaries; fail the release if any of them is missing from the publish.
    $engineDir = Join-Path $publishDir 'engine'
    foreach ($engineFile in @('arc-unpack.exe', 'LICENSE-MIT.txt', 'LICENSE-APACHE.txt', 'ARC-UNPACK-README.md')) {
        $enginePath = Join-Path $engineDir $engineFile
        if (-not (Test-Path -LiteralPath $enginePath -PathType Leaf)) {
            throw "Publishing did not produce $enginePath. Make sure src\GameDrop.App\engine is present and copied by the project."
        }
        if ((Get-Item -LiteralPath $enginePath).Length -le 0) {
            throw "The published engine file $enginePath is empty."
        }
    }
    Write-Host ("  engine\arc-unpack.exe ({0:N0} bytes) + licence files verified" -f (Get-Item -LiteralPath (Join-Path $engineDir 'arc-unpack.exe')).Length)

    Get-ChildItem -LiteralPath $publishDir -Filter '*.pdb' -File -Recurse | ForEach-Object {
        Remove-Item -LiteralPath $_.FullName -Force
    }
    Copy-Item -LiteralPath $readmePath -Destination (Join-Path $publishDir 'README.txt') -Force
    Copy-Item -LiteralPath $noticesPath -Destination (Join-Path $publishDir 'THIRD-PARTY-NOTICES.txt') -Force

    Write-Host 'Creating portable archive...'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $publishDir,
        $portableZip,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $true)
    Write-Host "  $portableZip"

    $installerProduced = $false
    if ($SkipInstaller) {
        Write-Host 'Skipping the installer because -SkipInstaller was given.' -ForegroundColor Yellow
    }
    else {
        $iscc = Find-InnoCompiler
        if ($null -eq $iscc) {
            Write-Host 'Inno Setup 6 (ISCC.exe) was not found; skipping GameDrop-Setup-*.exe.' -ForegroundColor Yellow
            Write-Host 'Install Inno Setup 6 from https://jrsoftware.org/isinfo.php and rerun this script to produce the installer.'
        }
        else {
            New-Item -ItemType Directory -Path $installerDir -Force | Out-Null
            Write-Host "Compiling installer with $iscc ..."
            Invoke-Checked -FilePath $iscc -Arguments @("/DMyAppVersion=$version", $issPath) -Description 'Inno Setup compile'
            if (-not (Test-Path -LiteralPath $setupExe)) {
                throw "Inno Setup finished but $setupExe was not created."
            }
            $installerProduced = $true
            Write-Host "  $setupExe"
        }
    }

    $produced = New-Object System.Collections.Generic.List[object]
    foreach ($file in @($portableZip)) {
        $produced.Add((Get-Item -LiteralPath $file))
    }
    if ($installerProduced) {
        $produced.Add((Get-Item -LiteralPath $setupExe))
    }

    $sumLines = New-Object System.Collections.Generic.List[string]
    foreach ($file in ($produced | Sort-Object FullName)) {
        $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash.ToLowerInvariant()
        $relative = $file.FullName.Substring($artifactsDir.Length + 1).Replace('\', '/')
        $sumLines.Add(("{0}  {1}" -f $hash, $relative))
    }

    $sumPath = Join-Path $artifactsDir 'SHA256SUMS.txt'
    [System.IO.File]::WriteAllLines(
        $sumPath,
        $sumLines.ToArray(),
        (New-Object System.Text.UTF8Encoding($false)))

    Write-Host ''
    Write-Host 'Release artifacts' -ForegroundColor Green
    foreach ($file in ($produced | Sort-Object FullName)) {
        $relative = $file.FullName.Substring($root.Length + 1)
        Write-Host ("  {0}  ({1:N0} bytes)" -f $relative, $file.Length)
    }
    Write-Host ("  {0}" -f $sumPath.Substring($root.Length + 1))
    Write-Host ''
    Write-Host 'SHA256' -ForegroundColor Green
    foreach ($line in $sumLines) {
        Write-Host "  $line"
    }
}
finally {
    Pop-Location
}
