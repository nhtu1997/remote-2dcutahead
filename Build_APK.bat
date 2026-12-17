@echo off
chcp 65001 >nul
setlocal

set JAVA_HOME=D:\DevTools\jdk17
set ANDROID_HOME=D:\DevTools\AndroidSDK
set ANDROID_SDK_ROOT=D:\DevTools\AndroidSDK
set GRADLE_BIN=D:\DevTools\gradle-8.7\bin\gradle.bat
set PATH=%JAVA_HOME%\bin;%ANDROID_HOME%\platform-tools;%PATH%

for /f "usebackq tokens=1,2 delims==" %%A in ("%~dp0version.properties") do (
    if "%%A"=="VERSION_NAME" set VER_NAME=%%B
    if "%%A"=="VERSION_CODE" set VER_CODE=%%B
)

echo ============================================================
echo   Building 2DCutAhead Remote Android APK v%VER_NAME% (code %VER_CODE%)
echo ============================================================

cd /d "%~dp0android"
call "%GRADLE_BIN%" assembleRelease
if %errorlevel% neq 0 (
    echo [ERROR] Build APK that bai!
    exit /b 1
)

if not exist "%~dp0releases" mkdir "%~dp0releases"
set OUT_APK=%~dp0releases\2DCutRemote-v%VER_NAME%.apk
copy /Y "%~dp0android\app\build\outputs\apk\release\app-release.apk" "%OUT_APK%" >nul

echo ============================================================
echo   [OK] File APK da san sang:
echo   %OUT_APK%
echo ============================================================
endlocal
