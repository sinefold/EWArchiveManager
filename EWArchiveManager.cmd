@echo off
rem Launcher: run the archive manager under PowerShell 7 - pwsh
cd /d "%~dp0"
where pwsh >nul 2>nul
if %ERRORLEVEL% NEQ 0 goto nops
pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0EWArchiveManager.ps1"
if %ERRORLEVEL% NEQ 0 goto fail
goto :eof

:nops
echo PowerShell 7 - pwsh - not found on PATH. Install it with:
echo    winget install Microsoft.PowerShell
pause
exit /b 1

:fail
echo.
echo The archive manager exited with error code %ERRORLEVEL%.
pause
