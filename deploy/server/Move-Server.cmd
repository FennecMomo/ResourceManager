@echo off
setlocal DisableDelayedExpansion
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -STA -ExecutionPolicy Bypass -File "%~dp0Move-Server.ps1"
if errorlevel 1 echo Migration did not finish. Keep both folders and check the error above.
pause
