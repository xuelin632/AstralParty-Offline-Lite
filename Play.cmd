@echo off
setlocal
cd /d "%~dp0"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Play.ps1" %*
if errorlevel 1 (
  echo.
  echo Check the message above and README.md.
  pause
  exit /b 1
)
