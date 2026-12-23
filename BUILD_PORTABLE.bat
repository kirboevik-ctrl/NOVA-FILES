@echo off
chcp 65001 >nul
cd /d "%~dp0"
dotnet publish -c Release -r win-x64 --self-contained true
if errorlevel 1 (
  echo Сборка не удалась. Проверьте .NET 8 SDK и подключение к интернету.
  pause
  exit /b 1
)
echo.
echo Готовая папка программы:
echo %CD%\bin\Release\net8.0-windows\win-x64\publish
pause
