@echo off
chcp 65001 >nul
cd /d "%~dp0"
title OrbytideUI Launcher
echo.
echo  ============================================
echo   OrbytideUI - launch (single instance)
echo   Publishes to publish\current and starts it.
echo  ============================================
echo.

powershell -ExecutionPolicy Bypass -NoProfile -File "%~dp0launch-fresh.ps1" %*
set RC=%ERRORLEVEL%

echo.
if "%RC%"=="0" (
  echo  [OK] Launcher finished. The app window should open shortly.
) else (
  echo  [FAIL] Exit code %RC%. See the messages above and launch-*.log next to the exe.
)
echo.
echo  Press any key to close this window...
pause >nul
