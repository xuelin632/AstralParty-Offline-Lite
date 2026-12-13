@echo off
setlocal DisableDelayedExpansion
cd /d "%~dp0" || goto location
set "PSModulePath="
set "ps=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
set "log=%~dp0Setup-error.log"
echo [Astral Party Lite] Setup - Please keep this window open.
if not exist "%~dp0Setup.ps1" goto location
if not exist "%ps%" goto nops
2>nul >"%log%" echo [Setup] %date% %time%
if errorlevel 1 goto direct
"%ps%" -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Setup.ps1" %* 2>>"%log%"
set "rc=%errorlevel%"
if "%rc%"=="0" goto done
echo.
type "%log%"
echo.
echo Setup failed. Exit code %rc%. Log: "%log%"
echo For a blocked script, verify the original ZIP and see README.md.
goto failed
:direct
echo Cannot write a log here. Showing errors in this window.
"%ps%" -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Setup.ps1" %*
if "%errorlevel%"=="0" goto done
goto failed
:nops
echo Windows PowerShell 5.1 was not found.
goto failed
:location
echo Extract the entire win-x64.zip into a local folder before running Setup.cmd.
:failed
pause
exit /b 1
:done
pause
exit /b 0
