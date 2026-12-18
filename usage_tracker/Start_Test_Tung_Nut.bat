@echo off
chcp 65001 >nul
title Ghi Log Rieng Tung Nut — 2DCutAhead2.0
powershell -ExecutionPolicy Bypass -File "%~dp0test_tung_nut_logger.ps1"
pause
