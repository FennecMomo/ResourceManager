@echo off
setlocal DisableDelayedExpansion
if not exist "%~dp0Install-Server.ps1" (
  echo Please extract the entire ZIP before running Install.cmd.
  pause
  exit /b 1
)
set "autostart="
if /i "%~1"=="-EnableLanRepair" set "autostart=-EnableLanRepair"
if /i "%~1"=="-CheckLanRepair" set "autostart=-CheckLanRepair"
if /i "%~1"=="-WebsiteAccess" set "autostart=-WebsiteAccess"
if /i "%~1"=="-CheckWebsiteAccess" set "autostart=-CheckWebsiteAccess"
if /i "%~1"=="-NoStartup" set "autostart=-NoStartup"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Server.ps1" -Interactive %autostart%
if errorlevel 1 (pause & exit /b 1)
pause
