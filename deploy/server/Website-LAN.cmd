@echo off
setlocal DisableDelayedExpansion
if not exist "%~dp0setup\Install.cmd" (
  echo Please extract the entire ZIP before running Website-LAN.cmd.
  pause
  exit /b 1
)
if /i "%~1"=="-Check" (
  "%~dp0setup\Install.cmd" -CheckWebsiteAccess
) else (
  "%~dp0setup\Install.cmd" -WebsiteAccess
)
