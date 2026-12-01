@echo off
setlocal
cd /d "%~dp0"

set "EXE=DeepSeekChatServer.exe"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

rem ---- 已经在跑就直接开页面 ----
netstat -ano 2>nul | findstr /i /r /c:":8787 .*LISTENING" >nul
if not errorlevel 1 (
    echo 服务已经在运行，直接打开页面……
    start "" http://localhost:8787
    pause
    exit /b 0
)

rem ---- 第一次运行：编译 ----
if not exist "%EXE%" (
    echo [1/3] 第一次运行，正在编译……
    if not exist "%CSC%" (
        echo     找不到 .NET Framework 编译器，请先安装 .NET Framework 4.x。
        pause
        exit /b 1
    )
    "%CSC%" /nologo /codepage:65001 /target:exe /out:%EXE% /r:System.Web.dll /r:System.Web.Extensions.dll /resource:page.html DeepSeekChatServer.cs Program.SelfTest.cs
    if errorlevel 1 (
        echo     编译失败，请把上面的报错发给我。
        pause
        exit /b 1
    )
    echo     编译完成。
)

rem ---- 端口授权（只需一次，需要管理员）----
netsh http show urlacl 2>nul | findstr /i /c:"http://+:8787/" >nul
if errorlevel 1 (
    echo [2/3] 需要一次性授权端口 8787，请在弹窗里点"是"。
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -Verb RunAs -FilePath 'powershell.exe' -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File','%~dp0setup_8787.ps1' -Wait"
) else (
    echo [2/3] 端口授权已就绪。
)

rem ---- 启动 ----
echo [3/3] 启动中，浏览器会自动打开……
echo.
start "" cmd /c "timeout /t 2 >nul & start http://localhost:8787"
"%EXE%"

echo.
echo 服务已停止。记录都保留着，下次接着聊。
pause