@echo off
chcp 65001 >nul
title 2DCutAhead2.0 Remote Bridge Server (Auto-Start)

:: Neu chay thu cong khong co quyen Admin thi tu nang quyen
net session >nul 2>&1
if %errorlevel% neq 0 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

:: Tat phien ban cu neu dang chay
taskkill /F /IM CncRemoteServer.exe >nul 2>&1
timeout /t 1 /nobreak >nul

:: Tu dong cap nhat neu co ban bien dich moi (CncRemoteServer.new.exe)
if exist "%~dp0CncRemoteServer.new.exe" (
    move /Y "%~dp0CncRemoteServer.new.exe" "%~dp0CncRemoteServer.exe" >nul
)

:: Dam bao cong tuong lua 8899 duoc mo
netsh advfirewall firewall show rule name="2DCutAhead Remote Server 8899" >nul 2>&1
if %errorlevel% neq 0 (
    netsh advfirewall firewall add rule name="2DCutAhead Remote Server 8899" dir=in action=allow protocol=TCP localport=8899 >nul 2>&1
)

if not exist "%~dp0CncRemoteServer.exe" (
    call "%~dp0Build_Server.bat"
)

cd /d "%~dp0"
"%~dp0CncRemoteServer.exe"
