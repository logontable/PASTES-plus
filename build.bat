@echo off
rem Builds PASTES_plus.exe with the C# compiler that ships with Windows.
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /out:PASTES_plus.exe /win32icon:app_icon.ico /win32manifest:app.manifest /resource:fonts\Pretendard-Regular.ttf,Pretendard-Regular.ttf /resource:fonts\Pretendard-SemiBold.ttf,Pretendard-SemiBold.ttf /resource:fonts\LICENSE.txt,Pretendard-LICENSE.txt /resource:tray.png,tray.png /resource:app_icon.ico,app_icon.ico /reference:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll PASTES_plus.cs
if errorlevel 1 (echo Build failed.) else (echo Done: PASTES_plus.exe)
if not "%1"=="nopause" pause
