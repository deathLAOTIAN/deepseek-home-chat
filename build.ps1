# 编译 DeepSeek 家庭聊天服务器（只用 Windows 自带的 csc.exe，无需安装任何工具链）
# 用法：在 PowerShell 里执行 .\build.ps1，或右键"使用 PowerShell 运行"
#
# 注意：/resource:page.html 这一项不能省，网页是嵌进 EXE 的，少了它服务能启动但打开是错误提示。
$ErrorActionPreference = 'Stop'
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "找不到系统自带编译器：$csc" }

Push-Location $PSScriptRoot
try {
    & $csc /nologo /codepage:65001 /target:exe /out:DeepSeekChatServer.exe `
        /r:System.Web.dll /r:System.Web.Extensions.dll `
        /resource:page.html DeepSeekChatServer.cs Program.SelfTest.cs
    if ($LASTEXITCODE -ne 0) { throw "编译失败，csc 退出码 $LASTEXITCODE" }
    $f = Get-Item '.\DeepSeekChatServer.exe'
    Write-Host ("编译成功：{0}  {1:N1} KB  {2}" -f $f.Name, ($f.Length / 1KB), $f.LastWriteTime) -ForegroundColor Green
}
finally { Pop-Location }
