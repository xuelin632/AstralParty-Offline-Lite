@echo off
setlocal
cd /d "%~dp0"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Play.ps1" %*
if not errorlevel 1 exit /b 0
echo.
for /f "tokens=2 delims=:" %%i in ('chcp') do set "oldcp=%%i"
chcp 65001 >nul
echo 启动失败，请查看上面的错误信息。
echo 如果提示脚本未签名，请先核对下载来源和 SHA-256 校验值。
echo 确认可信后，在原 ZIP 文件的属性中勾选“解除锁定”，再解压到新目录。
if defined oldcp chcp %oldcp% >nul
pause
exit /b 1
