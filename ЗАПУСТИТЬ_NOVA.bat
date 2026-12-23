@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"
title NOVA FILES - launcher

echo ==========================================
echo              NOVA FILES
echo ==========================================
echo.

if not exist "package.json" (
  echo ERROR: package.json not found. Extract the whole ZIP folder first.
  pause
  exit /b 1
)

where node >nul 2>nul
if errorlevel 1 (
  echo Node.js 20 or newer is required: https://nodejs.org/
  pause
  exit /b 1
)
where npm >nul 2>nul
if errorlevel 1 (
  echo npm was not found. Reinstall Node.js with npm included.
  pause
  exit /b 1
)

if not exist "node_modules\express" (
  echo Installing website components. This may take a minute...
  call npm install
  if errorlevel 1 (
    echo Installation failed. Please send a photo of this window.
    pause
    exit /b 1
  )
)

if not defined ADMIN_PASSWORD (
  set /p ADMIN_PASSWORD=Create an admin password for deleting files: 
)
if "%ADMIN_PASSWORD%"=="" set "ADMIN_PASSWORD=change-this-password"

echo.
echo Starting the server in a minimized window...
start "NOVA FILES Server" /min cmd /c "cd /d ""%~dp0"" && set "ADMIN_PASSWORD=%ADMIN_PASSWORD%" && npm start"

echo Waiting for NOVA FILES to become available...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ok=$false; for($i=0;$i -lt 30;$i++){ try { $r=Invoke-WebRequest -UseBasicParsing http://127.0.0.1:3000 -TimeoutSec 2; if($r.StatusCode -eq 200){$ok=$true;break} } catch {}; Start-Sleep -Seconds 1 }; if($ok){ Start-Process 'http://localhost:3000'; exit 0 } else { exit 1 }"
if errorlevel 1 (
  echo.
  echo The server did not respond. Check the minimized NOVA FILES Server window.
  pause
  exit /b 1
)

echo.
echo NOVA FILES is running in your browser.
echo You can close this launcher window. Keep the minimized server window open.
timeout /t 4 >nul
exit /b 0
