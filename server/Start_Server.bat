@echo off
chcp 65001 >nul
title 2DCutAhead2.0 Remote Bridge Server

:: Tu dong yeu cau quyen Administrator de mo cong LAN/Tailscale va dieu khien chuot vao 2DCutAhead2.0
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Dang khoi chay voi quyen Administrator...
    powershell -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

:: Tat phien ban cu neu dang chay de cap nhat
taskkill /F /IM CncRemoteServer.exe >nul 2>&1
timeout /t 1 /nobreak >nul

:: Neu co ban bien dich moi (CncRemoteServer.new.exe) thi tu dong thay the
if exist "%~dp0CncRemoteServer.new.exe" (
    move /Y "%~dp0CncRemoteServer.new.exe" "%~dp0CncRemoteServer.exe" >nul
)

:: Mo cong tuong lua Windows cho 8899 (chi chay 1 lan neu chua co)
netsh advfirewall firewall show rule name="2DCutAhead Remote Server 8899" >nul 2>&1
if %errorlevel% neq 0 (
    netsh advfirewall firewall add rule name="2DCutAhead Remote Server 8899" dir=in action=allow protocol=TCP localport=8899 >nul 2>&1
)

if not exist "%~dp0CncRemoteServer.exe" (
    call "%~dp0Build_Server.bat"
)

cd /d "%~dp0"
"%~dp0CncRemoteServer.exe"
pause
