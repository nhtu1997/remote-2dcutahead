@echo off
chcp 65001 >nul
powershell -ExecutionPolicy Bypass -File "%~dp0analyze_usage.ps1"
start "" notepad.exe "%~dp0usage_summary.txt"
