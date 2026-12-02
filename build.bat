@echo off
rem Builds KvmBridge.exe using the C# compiler that ships with Windows - nothing to install.
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo Could not find csc.exe - is .NET Framework 4.x installed?
    pause
    exit /b 1
)
"%CSC%" /nologo /target:winexe /optimize+ /out:KvmBridge.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll KvmBridge.cs
if errorlevel 1 (
    echo.
    echo Build failed.
    pause
    exit /b 1
)
echo.
echo Built KvmBridge.exe - double-click it to run. It lives in the system tray.
pause
