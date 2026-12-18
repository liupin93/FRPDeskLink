@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "runner=%ProgramFiles%\PowerShell\7\pwsh.exe"
if not exist "%runner%" for %%P in (pwsh.exe) do set "runner=%%~$PATH:P"
if not defined runner goto :missing
"%runner%" -NoProfile -STA -File "%~dp0ReleaseKey.ps1" -Action Migrate
if not errorlevel 1 exit /b 0
echo.
echo Check that you have a trusted project checkout and PowerShell 7.5 or newer.
pause
exit /b 1
:missing
echo Install PowerShell 7.5 or newer, then open SigningKey.cmd again.
echo winget install --id Microsoft.PowerShell --source winget
pause
exit /b 1
