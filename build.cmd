@echo off
rem Build DeepSeek Chat Server with the compiler shipped with Windows.
rem No SDK, no NuGet, no internet needed.
setlocal
cd /d "%~dp0"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo [ERROR] csc.exe not found: %CSC%
  pause
  exit /b 1
)
"%CSC%" /nologo /codepage:65001 /target:exe /out:DeepSeekChatServer.exe /r:System.Web.dll /r:System.Web.Extensions.dll /resource:page.html DeepSeekChatServer.cs Program.SelfTest.cs
if errorlevel 1 (
  echo [ERROR] Build failed.
  pause
  exit /b 1
)
echo [OK] Built DeepSeekChatServer.exe
pause
