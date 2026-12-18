# PoE1 Steam by default. Use -Poe2 for the original explorer.
param([ValidateRange(1,65535)][int]$Port = 7778, [int]$GamePid = 0, [switch]$Poe2)
$ErrorActionPreference = 'Stop'
$proj = Join-Path $PSScriptRoot 'src/POE2Radar.Research/POE2Radar.Research.csproj'
dotnet build $proj -c Debug --nologo -v q
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$dll = Join-Path $PSScriptRoot 'src/POE2Radar.Research/bin/Debug/net10.0-windows/POE2Radar.Research.dll'
$launch = @('--devtree','--port',"$Port")
if (!$Poe2) { $launch += '--poe1' }
if ($GamePid -gt 0) { $launch += @('--pid',"$GamePid") }
dotnet $dll @launch
exit $LASTEXITCODE
