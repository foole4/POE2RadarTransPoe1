@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "target=net10.0-windows10.0.19041.0"
dotnet build src\POE2Radar.Overlay -c Release -p:Poe1Ocr=true
if not errorlevel 1 goto launch
echo Windows OCR build unavailable. Retrying without OCR.
set "target=net10.0-windows"
dotnet build src\POE2Radar.Overlay -c Release
if errorlevel 1 goto finish
:launch
dotnet src\POE2Radar.Overlay\bin\Release\%target%\POE2Radar.Overlay.dll --poe1 %*
:finish
set "result=%errorlevel%"
popd
if not "%result%"=="0" pause
exit /b %result%
