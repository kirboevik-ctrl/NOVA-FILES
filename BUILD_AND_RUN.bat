@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo === NOVA PC MONITOR ===
dotnet --list-sdks | findstr "8." >nul
if errorlevel 1 (
  echo Не найден .NET 8 SDK. Установите его с https://dotnet.microsoft.com/download/dotnet/8.0
  pause
  exit /b 1
)
dotnet run
pause
