@echo off
setlocal
pushd "%~dp0" || exit /b 1
dotnet run --project src\POE2Radar.Research -- --poe1-check
set "result=%errorlevel%"
if not "%result%"=="0" echo Check incomplete. See messages above. Requires Windows x64 and .NET 10 SDK.
popd
pause
exit /b %result%
