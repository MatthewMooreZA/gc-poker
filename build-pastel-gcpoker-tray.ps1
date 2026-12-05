<#
build-pastel-gcpoker-tray.ps1 - build the tray icon + setup wizard (.NET 10 WinForms, self-contained single file, win-x64).
Outputs:
  pastel-gcpoker-tray\publish\pastel-gcpoker-tray.exe   the tray / setup exe
  pastel-gcpoker-setup\PastelGcPokerSetup.exe           the same file, renamed: THE thing to hand out (runs the wizard)
pastel-gcpoker.exe is embedded in it, so it is built first if missing (-RebuildPoker forces it).
Needs the .NET 10 SDK and NuGet access.
#>
param([switch]$RebuildPoker)
$ErrorActionPreference = 'Stop'
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
$proj = Join-Path $PSScriptRoot 'pastel-gcpoker-tray\pastel-gcpoker-tray.csproj'
$out = Join-Path $PSScriptRoot 'pastel-gcpoker-tray\publish'
$exe = Join-Path $out 'pastel-gcpoker-tray.exe'
$ico = Join-Path $PSScriptRoot 'pastel-gcpoker-tray\bin-icon.ico'
$poker = Join-Path $PSScriptRoot 'pastel-gcpoker\publish\pastel-gcpoker.exe'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'; $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

if ($RebuildPoker -or -not (Test-Path $poker)) { & (Join-Path $PSScriptRoot 'build-pastel-gcpoker.ps1') | Out-Host }

function Invoke-Publish {
    & $dotnet publish $proj -c Release -o $out --nologo | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
}
Invoke-Publish
if (-not (Test-Path $ico)) {
    # first build has no exe icon yet: draw it with the exe just built, then build again with it
    & $exe -makeico $ico | Out-Null
    Start-Sleep -Milliseconds 500
    if (-not (Test-Path $ico)) { throw "could not create $ico" }
    Invoke-Publish
}

$setupDir = Join-Path $PSScriptRoot 'pastel-gcpoker-setup'
New-Item -ItemType Directory -Force $setupDir | Out-Null
Copy-Item $exe (Join-Path $setupDir 'PastelGcPokerSetup.exe') -Force
Get-Item $exe, (Join-Path $setupDir 'PastelGcPokerSetup.exe') | Select-Object FullName, Length, LastWriteTime
