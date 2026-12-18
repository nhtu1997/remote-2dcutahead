@echo off
chcp 65001 >nul
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set WPF=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF
if not exist "%CSC%" (
    echo [ERROR] Khong tim thay .NET Framework 4.8 csc.exe
    exit /b 1
)
echo Dang bien dich CncRemoteServer.exe...
"%CSC%" /nologo /optimize+ /target:exe /out:"%~dp0CncRemoteServer.exe" /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.Xml.dll /r:"%WPF%\UIAutomationClient.dll" /r:"%WPF%\UIAutomationTypes.dll" /r:"%WPF%\WindowsBase.dll" "%~dp0Program.cs" "%~dp0UiAutomationHelper.cs" "%~dp0ShapeGenerator.cs" "%~dp0OpcUaBridge.cs"
if %errorlevel% neq 0 (
    echo [ERROR] Bien dich that bai!
    exit /b 1
)
echo [OK] Da tao thanh cong: %~dp0CncRemoteServer.exe
