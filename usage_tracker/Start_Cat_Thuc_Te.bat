@echo off
chcp 65001 >nul
title Ghi Log Cat Thuc Te - 2DCutAhead2.0
powershell -ExecutionPolicy Bypass -File "%~dp0cat_thuc_te_logger.ps1"
pause
