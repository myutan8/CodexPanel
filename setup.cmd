@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo ============================================
echo   Codex 账号面板 - 安装
echo ============================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
set RC=%ERRORLEVEL%
echo.
if not "%RC%"=="0" (
  echo 安装失败，错误码：%RC%
)
pause
exit /b %RC%
