@echo off
setlocal
powershell.exe -NoProfile -NonInteractive -File "%~dp0Disable.ps1" %*
set "status=%ERRORLEVEL%"
if "%~1"=="" pause
exit /b %status%
