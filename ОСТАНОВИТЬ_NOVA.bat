@echo off
chcp 65001 >nul
echo Stopping NOVA FILES on port 3000...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$p=Get-NetTCPConnection -LocalPort 3000 -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty OwningProcess; if($p){Stop-Process -Id $p -Force; Write-Host 'NOVA FILES stopped.'} else {Write-Host 'NOVA FILES is not running.'}"
timeout /t 2 >nul
