@echo off
chcp 65001 >nul
title Cai dat Tu khoi dong 2DCutAhead Remote Server

:: Yeu cau quyen Administrator 1 lan duy nhat de dang ky Task Scheduler (khong hoi UAC ve sau)
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Dang yeu cau quyen Administrator de cai dat Tu khoi dong cung Windows...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

echo ====================================================================
echo   CAI DAT TU KHOI DONG 2DCutAhead2.0 REMOTE SERVER CUNG WINDOWS
echo ====================================================================
echo.

:: Mo cong tuong lua 8899 neu chua co
netsh advfirewall firewall show rule name="2DCutAhead Remote Server 8899" >nul 2>&1
if %errorlevel% neq 0 (
    netsh advfirewall firewall add rule name="2DCutAhead Remote Server 8899" dir=in action=allow protocol=TCP localport=8899 >nul 2>&1
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Register_AutoStart.ps1"
if %errorlevel% neq 0 (
    echo [LOI] Khong dang ky duoc Task Scheduler!
    pause
    exit /b 1
)

echo.
echo Dang khoi dong lai PC Server ngay bay gio (thu nho duoi thanh Taskbar)...
powershell -NoProfile -WindowStyle Hidden -Command "Start-Process -FilePath '%~dp0Start_Server_Auto.bat' -WorkingDirectory '%~dp0' -WindowStyle Minimized"

echo.
echo ====================================================================
echo   HOAN TAT! Tu lan sau khi mo may tinh Windows:
echo   1. PC Server se TU DONG chay (quyen Admin, thu nho duoi Taskbar)
echo   2. Sau 6 giay, Server tu kiem tra va TU MO 2DCutAhead2.0 neu chua mo
echo   (Muon tat tu khoi dong: chay Uninstall_AutoStart.bat)
echo ====================================================================
pause
