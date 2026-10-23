@echo off
chcp 65001 >nul
title Phone Touch Bridge (Wi-Fi)
cd /d "%~dp0"
powershell.exe -NoLogo -NoProfile -NoExit -ExecutionPolicy Bypass -File "%~dp0start.ps1" -Wireless
