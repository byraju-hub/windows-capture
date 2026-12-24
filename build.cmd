@echo off
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /optimize+ /platform:anycpu /win32manifest:app.manifest /win32icon:app.ico /resource:app.ico,app.ico /out:WindowsCapture.exe /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll Program.cs
if errorlevel 1 exit /b 1
echo Built WindowsCapture.exe
