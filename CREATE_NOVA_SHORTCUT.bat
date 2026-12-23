@echo off
setlocal
set "APP=%~dp0bin\Release\net8.0-windows\win-x64\publish\NOVA PC Monitor.exe"
if not exist "%APP%" (
  echo Сначала запустите СОБРАТЬ_И_ЗАПУСТИТЬ.bat для сборки приложения.
  pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -Command "$w=New-Object -ComObject WScript.Shell; $p=[Environment]::GetFolderPath('Desktop'); $s=$w.CreateShortcut((Join-Path $p 'NOVA PC Monitor.lnk')); $s.TargetPath='%APP%'; $s.WorkingDirectory='%~dp0bin\Release\net8.0-windows\win-x64\publish'; $s.IconLocation='%APP%,0'; $s.Description='NOVA PC Monitor'; $s.Save()"
echo Ярлык NOVA PC Monitor создан на рабочем столе.
