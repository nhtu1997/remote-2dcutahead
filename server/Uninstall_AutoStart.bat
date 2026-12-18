@echo off
chcp 65001 >nul
title Go bo Tu khoi dong 2DCutAhead Remote Server

net session >nul 2>&1
if %errorlevel% neq 0 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

schtasks /Delete /TN "2DCutAheadRemoteServer" /F >nul 2>&1
if %errorlevel% equ 0 (
    echo [OK] Da tat che do tu khoi dong cung Windows cho 2DCutAhead Remote Server.
) else (
    echo [INFO] Khong tim thay tac vu tu khoi dong (co the da duoc go bo truoc do).
)
pause
