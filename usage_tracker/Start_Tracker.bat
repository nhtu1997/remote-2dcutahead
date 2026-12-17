@echo off
chcp 65001 >nul
title 2DCutAhead2.0 Usage Tracker
powershell -ExecutionPolicy Bypass -File "%~dp0track_usage.ps1"
pause
