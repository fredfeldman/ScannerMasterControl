<#
.SYNOPSIS
    Builds the portable release: ScannerMasterControl.exe and smc-probe.exe as self-contained
    single-file executables (no .NET install needed), zipped with the docs.

.EXAMPLE
    .\build\publish.ps1
    Produces dist\ScannerMasterControl-<version>-win-x64.zip

.PARAMETER SkipTests
    Skip running the test suite before publishing.
#>
param(
    [string]$Runtime = 'win-x64',
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$version = ([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup.Version
$name = "ScannerMasterControl-$version-$Runtime"
$stage = Join-Path $root "dist\$name"
$zip = Join-Path $root "dist\$name.zip"

Write-Host "Scanner Master Control $version -> $zip"

if (-not $SkipTests) {
    Write-Host 'Running tests...'
    dotnet test -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; not publishing.' }
}

if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
if (Test-Path $zip) { Remove-Item -Force $zip }

$common = @(
    '-c', 'Release', '-r', $Runtime, '--self-contained', 'true', '--nologo', '-v', 'q',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',   # SQLite's native library goes inside the exe
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=embedded',                           # stack traces keep line numbers, no .pdb files
    '-o', $stage
)

foreach ($proj in 'src\ScannerMaster.App\ScannerMaster.App.csproj', 'src\ScannerMaster.Probe\ScannerMaster.Probe.csproj') {
    Write-Host "Publishing $proj..."
    dotnet publish $proj @common
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $proj" }
}

Copy-Item README.md, CHANGELOG.md, DESIGN.md $stage
New-Item -ItemType Directory -Force "$stage\docs" | Out-Null
Copy-Item docs\*.jpg, docs\*.png "$stage\docs"
Set-Content -Encoding ascii "$stage\portable.txt.example" @'
Rename this file to portable.txt to keep settings, the call log, logs and
recordings in a "data" folder next to ScannerMasterControl.exe instead of
in your Windows profile (handy on a USB stick).
'@

Compress-Archive -Path "$stage\*" -DestinationPath $zip
Get-ChildItem $stage -File | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize
Write-Host ("Zip: {0} ({1:N1} MB)" -f $zip, ((Get-Item $zip).Length / 1MB))
