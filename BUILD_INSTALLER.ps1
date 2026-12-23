$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root
$log = Join-Path $root 'BUILD_INSTALLER_LOG.txt'
try { Start-Transcript -Path $log -Force | Out-Null } catch {}
function Stop-Build([string]$message) {
    Write-Host "`nBUILD ERROR: $message" -ForegroundColor Red
    Write-Host "Log: $log"
    Write-Host 'Press Enter to close this window.'
    Read-Host | Out-Null
    try { Stop-Transcript | Out-Null } catch {}
    exit 1
}
try {
    $Host.UI.RawUI.WindowTitle = 'NOVA PC Monitor - Windows installer build'
    Write-Host '=== NOVA PC Monitor installer build ===' -ForegroundColor Cyan
    Write-Host "Project folder: $root`n"

    if (!(Test-Path '.\PcMonitor.csproj')) { Stop-Build 'PcMonitor.csproj was not found. Extract the complete ZIP first.' }
    if (!(Test-Path '.\NOVA.ico')) { Stop-Build 'NOVA.ico was not found.' }
    if (!(Test-Path '.\INSTALLER.iss')) { Stop-Build 'INSTALLER.iss was not found.' }

    $dotnet = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if (!$dotnet) { Stop-Build 'The .NET 8 SDK is missing. Install the SDK, not only the Runtime.' }
    $sdks = & $dotnet.Source --list-sdks 2>&1
    $sdks | ForEach-Object { Write-Host $_ }
    if (($sdks -join "`n") -notmatch '(^|\s)8\.\d+\.\d+') { Stop-Build '.NET 8 SDK (8.x) was not found.' }

    $candidates = @(
      "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
      "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
      "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    $iscc = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (!$iscc) {
      $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
      if ($cmd) { $iscc = $cmd.Source }
    }
    if (!$iscc) { Stop-Build 'Inno Setup 6 compiler (ISCC.exe) was not found. Install Inno Setup 6.' }

    Write-Host "`n[1/2] Publishing the application for Windows x64..." -ForegroundColor Yellow
    & $dotnet.Source publish '.\PcMonitor.csproj' -c Release -r win-x64 --self-contained true
    if ($LASTEXITCODE -ne 0) { Stop-Build "dotnet publish failed with exit code $LASTEXITCODE." }
    $publishDir = Join-Path $root 'bin\Release\net8.0-windows\win-x64\publish'
    $appExe = Join-Path $publishDir 'NOVA PC Monitor.exe'
    if (!(Test-Path $appExe)) { Stop-Build "Published application was not found: $appExe" }

    Write-Host "`n[2/2] Compiling the single-file Windows installer..." -ForegroundColor Yellow
    & $iscc '.\INSTALLER.iss'
    if ($LASTEXITCODE -ne 0) { Stop-Build "Inno Setup compilation failed with exit code $LASTEXITCODE." }
    $setup = Join-Path $root 'NOVA_PC_Monitor_Setup.exe'
    if (!(Test-Path $setup)) { Stop-Build "Installer was not created: $setup" }

    Write-Host "`nSUCCESS! Installer created:" -ForegroundColor Green
    Write-Host $setup -ForegroundColor Green
    Write-Host 'Copy this one EXE to another Windows 11 PC to install the application.'
    Write-Host "`nPress Enter to close this window."
    Read-Host | Out-Null
    try { Stop-Transcript | Out-Null } catch {}
    exit 0
}
catch {
    Write-Host "`nUNEXPECTED ERROR: $_" -ForegroundColor Red
    Write-Host "Log: $log"
    Write-Host 'Press Enter to close this window.'
    Read-Host | Out-Null
    try { Stop-Transcript | Out-Null } catch {}
    exit 1
}
