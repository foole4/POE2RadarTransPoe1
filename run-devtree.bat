@echo off
setlocal
pushd "%~dp0" || exit /b 1
dotnet build src\POE2Radar.Research -c Debug --nologo -v q
if errorlevel 1 goto finish
dotnet src\POE2Radar.Research\bin\Debug\net10.0-windows\POE2Radar.Research.dll --devtree --poe1 %*
:finish
set "result=%errorlevel%"
popd
if not "%result%"=="0" pause
exit /b %result%
