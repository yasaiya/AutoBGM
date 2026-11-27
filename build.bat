@echo off
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FW%\csc.exe" set FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
"%FW%\csc.exe" /nologo /codepage:65001 /target:winexe /out:AutoBGM.exe /lib:"%FW%\WPF" /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll BgmTray.cs
if errorlevel 1 (
  echo.
  echo BUILD FAILED
) else (
  echo.
  echo OK: AutoBGM.exe was created.
)
pause
