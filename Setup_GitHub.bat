@echo off
chcp 65001 >nul
setlocal
set PATH=C:\Program Files\Git\cmd;%LOCALAPPDATA%\Programs\Git\cmd;%LOCALAPPDATA%\Microsoft\WinGet\Links;%LOCALAPPDATA%\Microsoft\WinGet\Packages\GitHub.cli_Microsoft.Winget.Source_8wekyb3d8bbwe\bin;%PATH%

cd /d "%~dp0"

echo ============================================================
echo   THIET LAP KET NOI GITHUB DE TU DONG CAP NHAT APP ANDROID
echo ============================================================
echo.
echo [Buoc 1] Kiem tra dang nhap GitHub...
gh auth status >nul 2>&1
if %errorlevel% neq 0 (
    echo Ban chua dang nhap GitHub. Trinh duyet se mo de dang nhap...
    echo (Chon: GitHub.com -> HTTPS -> Yes -> Login with a web browser)
    gh auth login -h github.com -p https -w
)

echo.
echo [Buoc 2] Kiem tra kho GitHub (remote origin)...
git remote get-url origin >nul 2>&1
if %errorlevel% neq 0 (
    set /p REPO_NAME="Nhap ten kho GitHub moi muon tao (mac dinh: remote-2dcutahead): "
    if "%REPO_NAME%"=="" set REPO_NAME=remote-2dcutahead
    echo Dang tao kho Public "%REPO_NAME%" (an toan - khong chua PIN/mat khau/config)...
    gh repo create "%REPO_NAME%" --public --source=. --remote=origin --push
) else (
    echo Da co remote origin:
    git remote -v
    git push -u origin HEAD
)

echo.
echo [Buoc 3] Dang tao ban phat hanh dau tien (Release) neu da co file APK...
for /f "usebackq tokens=1,2 delims==" %%A in ("%~dp0version.properties") do (
    if "%%A"=="VERSION_NAME" set VER_NAME=%%B
)
if exist "%~dp0releases\2DCutRemote-v%VER_NAME%.apk" (
    gh release view "v%VER_NAME%" >nul 2>&1
    if %errorlevel% neq 0 (
        gh release create "v%VER_NAME%" "%~dp0releases\2DCutRemote-v%VER_NAME%.apk" --title "v%VER_NAME%" --notes "Phien ban dau tien 2DCutAhead2.0 Remote"
    )
)

echo.
echo ============================================================
echo   HOAN TAT! Sau nay moi lan sua code chi can chay:
echo   Publish_Update.bat
echo ============================================================
pause
endlocal
