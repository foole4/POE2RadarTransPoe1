@echo off
setlocal
pushd "%~dp0" || exit /b 1
dotnet build src\POE2Radar.Overlay -c Release -p:Poe1Only=true
if errorlevel 1 goto finish
dotnet src\POE2Radar.Overlay\bin\Platform\net10.0-windows\POE2Radar.Overlay.dll --poe1 --platform %*
:finish
set "result=%errorlevel%"
popd
if not "%result%"=="0" pause
exit /b %result%
