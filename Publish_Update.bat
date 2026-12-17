@echo off
chcp 65001 >nul
setlocal

set PATH=C:\Program Files\Git\cmd;%LOCALAPPDATA%\Programs\Git\cmd;%LOCALAPPDATA%\Microsoft\WinGet\Links;%LOCALAPPDATA%\Microsoft\WinGet\Packages\GitHub.cli_Microsoft.Winget.Source_8wekyb3d8bbwe\bin;%PATH%

echo ============================================================
echo   DANG BAN CAP NHAT MOI LEN GITHUB (TU DONG CAP NHAT APP)
echo ============================================================
for /f "usebackq tokens=1,2 delims==" %%A in ("%~dp0version.properties") do (
    if "%%A"=="VERSION_NAME" set CUR_VER=%%B
    if "%%A"=="VERSION_CODE" set CUR_CODE=%%B
)
echo Phien ban hien tai: v%CUR_VER% (code %CUR_CODE%)
set /p NEW_VER="Nhap phien ban moi (vd 1.0.1, Enter de giu %CUR_VER%): "
if "%NEW_VER%"=="" set NEW_VER=%CUR_VER%
set /a NEW_CODE=%CUR_CODE%+1
set /p REL_NOTES="Nhap mo ta thay doi (vd: Them nut Home Z): "
if "%REL_NOTES%"=="" set REL_NOTES=Cap nhat v%NEW_VER%

(
echo VERSION_NAME=%NEW_VER%
echo VERSION_CODE=%NEW_CODE%
) > "%~dp0version.properties"

:: Cap nhat APP_VERSION trong www\app.js
powershell -Command "(Get-Content '%~dp0www\app.js' -Raw) -replace 'const APP_VERSION = \"[^\"]+\";', 'const APP_VERSION = \"%NEW_VER%\";' | Set-Content '%~dp0www\app.js' -Encoding UTF8"

:: Bien dich lai Server + APK
call "%~dp0server\Build_Server.bat"
call "%~dp0Build_APK.bat"
if %errorlevel% neq 0 (
    echo [ERROR] Build APK that bai, huy phat hanh!
    pause
    exit /b 1
)

cd /d "%~dp0"
git add -A
git commit -m "Release v%NEW_VER%: %REL_NOTES%"
git push origin HEAD

gh release create "v%NEW_VER%" "%~dp0releases\2DCutRemote-v%NEW_VER%.apk" --title "v%NEW_VER%" --notes "%REL_NOTES%"
if %errorlevel% neq 0 (
    echo [WARN] Khong tao duoc GitHub Release. Hay kiem tra da dang nhap 'gh auth login' va co remote origin chua.
    pause
    exit /b 1
)

echo.
echo ============================================================
echo   [OK] Da phat hanh v%NEW_VER% len GitHub!
echo   Tren dien thoai chi can bam: Cai dat -> Kiem tra & Cap nhat App
echo ============================================================
pause
endlocal
