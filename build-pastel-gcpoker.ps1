<#
build-pastel-gcpoker.ps1 - build pastel-gcpoker.exe (.NET 10, self-contained trimmed single file, win-x64).
Output: pastel-gcpoker\publish\pastel-gcpoker.exe - runs with no .NET runtime installed.
Needs the .NET 10 SDK and NuGet access.
#>
$ErrorActionPreference = 'Stop'
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
$proj = Join-Path $PSScriptRoot 'pastel-gcpoker\pastel-gcpoker.csproj'
$out = Join-Path $PSScriptRoot 'pastel-gcpoker\publish'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'; $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
& $dotnet publish $proj -c Release -o $out --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
Get-Item (Join-Path $out 'pastel-gcpoker.exe') | Select-Object FullName, Length, LastWriteTime
