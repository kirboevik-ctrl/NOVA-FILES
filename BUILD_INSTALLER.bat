@echo off
cd /d "%~dp0"
title NOVA PC Monitor - Windows installer build
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -NoExit -File "%~dp0BUILD_INSTALLER.ps1"
