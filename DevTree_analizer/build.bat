@echo off
setlocal DisableDelayedExpansion
pushd "%~dp0" || exit /b 1
set "root=%~1"
if not defined root set /p "root=ExileApi folder containing ExileCore.dll: "
if not defined root goto missing
set "root=%root:"=%"
for %%D in ("%root%\.") do set "root=%%~fD"
for %%F in (ExileCore.dll GameOffsets.dll ItemFilterLibrary.dll Hexa.NET.ImGui.dll) do (
  if not exist "%root%\%%F" (
    echo Missing %%F
    goto missing
  )
)
dotnet build DevTree.csproj -c Release -p:exapiPackage="%root%" -o ".\bin\Analyzer" --nologo
if errorlevel 1 goto failed
echo Built "%CD%\bin\Analyzer\DevTree.dll"
echo Your installed plugin was not changed.
popd
pause
exit /b 0
:missing
echo Select the ExileApi directory with all four DLLs.
:failed
popd
pause
exit /b 1
