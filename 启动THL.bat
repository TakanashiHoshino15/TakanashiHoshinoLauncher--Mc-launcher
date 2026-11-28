@echo off
chcp 65001 >nul
cd /d "%~dp0"
set "THL_RELEASE=%~dp0启动器发行版\THL.Desktop.exe"
if exist "%THL_RELEASE%" (
  start "" "%THL_RELEASE%"
  exit /b 0
)
echo 找不到启动器发行版，请检查 E:\THL\启动器发行版\THL.Desktop.exe。
pause
exit /b 1
