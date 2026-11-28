@echo off
chcp 65001 >nul
cd /d "%~dp0"
dotnet run --project "src\THL.Launcher\THL.Launcher.csproj"
if errorlevel 1 pause
