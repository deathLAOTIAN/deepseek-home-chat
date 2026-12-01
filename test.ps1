# DeepSeek 家庭聊天服务器 v2 · 端到端自测
# 在隔离目录启动服务，逐项验证 API 行为与本次修复点，全程不碰真实聊天记录。
# 用法：powershell -ExecutionPolicy Bypass -File .\test.ps1
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$port = 8789
$run = Join-Path $here '_runtime'
$exe = Join-Path $here 'DeepSeekChatServer.exe'
$base = "http://127.0.0.1:$port"
$utf8 = New-Object System.Text.UTF8Encoding($false)
$script:pass = 0
$script:fail = 0

function Check([string]$name, $ok, [string]$detail) {
    if ($ok) { $script:pass++; Write-Host ("  [PASS] " + $name) -ForegroundColor Green }
    else { $script:fail++; Write-Host ("  [FAIL] " + $name + "   " + $detail) -ForegroundColor Red }
}

function Call([string]$method, [string]$url, [string]$bodyFile) {
    $outFile = Join-Path $run ("resp_" + [guid]::NewGuid().ToString("N") + ".json")
    $cargs = @('--noproxy', '*', '-sS', '--max-time', '25', '-X', $method, '-o', $outFile, '-w', '%{http_code}')
    if ($bodyFile) { $cargs += @('--data-binary', "@$bodyFile") }
    elseif ($method -eq 'POST') { $cargs += @('--data-binary', "@$script:emptyBody") }
    $cargs += $url
    $code = 0
    try { $code = [int](& curl.exe @cargs) } catch { $code = 0 }
    $body = ''
    if (Test-Path $outFile) { $body = [System.IO.File]::ReadAllText($outFile, [System.Text.Encoding]::UTF8); Remove-Item $outFile -Force -ErrorAction SilentlyContinue }
    return @{ code = $code; body = $body }
}

function Post-Text([string]$url, [string]$text) {
    $f = Join-Path $run ("body_" + [guid]::NewGuid().ToString("N") + ".txt")
    [System.IO.File]::WriteAllText($f, $text, $utf8)
    $r = Call 'POST' $url $f
    Remove-Item $f -Force -ErrorAction SilentlyContinue
    return $r
}

function Start-Server {
    $stdout = Join-Path $run 'server.out.log'
    $stderr = Join-Path $run 'server.err.log'
    $p = Start-Process -FilePath (Join-Path $run 'DeepSeekChatServer.exe') -ArgumentList $port `
        -WorkingDirectory $run -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 250
        if ($p.HasExited) { throw ("服务启动后立即退出，stderr：" + (Get-Content $stderr -Raw -ErrorAction SilentlyContinue)) }
        $r = Call 'GET' "$base/api/status"
        if ($r.code -eq 200) { return $p }
    }
    throw "服务 15 秒内没有就绪"
}

function Stop-Server($p) {
    if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Milliseconds 500
}

function Wait-Assistant([long]$afterId) {
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 200
        $r = Call 'GET' "$base/api/poll?after=$afterId&rev=-1"
        $d = $r.body | ConvertFrom-Json
        $hit = @($d.msgs | Where-Object { $_.role -eq 'assistant' })
        if ($hit.Count -gt 0) { return $hit[0] }
    }
    return $null
}

# ---------- 准备 ----------
Write-Host "`n== 准备测试环境 ==" -ForegroundColor Cyan
if (-not (Test-Path $exe)) { throw "没找到 $exe，请先运行 build.ps1" }
if (Test-Path $run) { Remove-Item $run -Recurse -Force }
New-Item -ItemType Directory -Force $run | Out-Null
Copy-Item $exe $run -Force
$script:emptyBody = Join-Path $run '_empty.body'
[System.IO.File]::WriteAllBytes($script:emptyBody, (New-Object byte[] 0))
$proc = Start-Server
$st = (Call 'GET' "$base/api/status").body | ConvertFrom-Json
Check "服务启动（端口 $port）" ($null -ne $st) ""

# ---------- 基础 ----------
Write-Host "`n== 基础接口 ==" -ForegroundColor Cyan
$r = Call 'GET' "$base/"
Check "首页返回 200 且是聊天页" ($r.code -eq 200 -and $r.body.Contains('DeepSeek') -and $r.body.Contains('/api/poll')) "code=$($r.code) len=$($r.body.Length)"

$r = Call 'GET' "$base/api/status"
$s = $r.body | ConvertFrom-Json
Check "初始状态：无 Key / 默认模型 / 0 条" ($s.hasKey -eq $false -and $s.model -eq 'deepseek-chat' -and $s.count -eq 0 -and $s.rev -eq 0) $r.body
Check "初始 lastId=0" ($s.lastId -eq 0) "lastId=$($s.lastId)"

$r = Call 'GET' "$base/api/nope"
Check "未知路径返回 404" ($r.code -eq 404) "code=$($r.code)"

# ---------- 中文与演示回复 ----------
Write-Host "`n== 中文消息 + 演示回复 ==" -ForegroundColor Cyan
$r = Post-Text "$base/api/send" "你好，世界"
$j = $r.body | ConvertFrom-Json
Check "发送中文消息返回 id=1" ($r.code -eq 200 -and $j.ok -eq $true -and $j.id -eq 1) $r.body

$reply = Wait-Assistant 0
Check "演示模式自动回复" ($null -ne $reply -and $reply.text.Contains('演示模式')) "reply=$($reply.text)"

$r = Call 'GET' "$base/api/poll?after=0&rev=0"
$d = $r.body | ConvertFrom-Json
Check "历史接口 rev/reset 字段齐全" ($d.rev -eq 0 -and $d.reset -eq $false) $r.body
Check "中文入库→读取完全一致" ($d.msgs[0].text -eq "你好，世界") ("got=" + $d.msgs[0].text)

# ---------- 4000 字长消息（v1 走 URL 可能 400） ----------
Write-Host "`n== 4000 字长消息（走 POST body）==" -ForegroundColor Cyan
$long = ("家庭" * 2000)   # 正好 4000 个字符
$r = Post-Text "$base/api/send" $long
$j = $r.body | ConvertFrom-Json
Check "4000 字中文消息被接受" ($r.code -eq 200 -and $j.ok -eq $true) "code=$($r.code) body=$($r.body)"
$null = Wait-Assistant $j.id

$h = (Call 'GET' "$base/api/history").body | ConvertFrom-Json
$maxLen = ($h.msgs | ForEach-Object { $_.text.Length } | Measure-Object -Maximum).Maximum
Check "长消息未丢字（入库 4000 字）" ($maxLen -eq 4000) "maxLen=$maxLen"

# ---------- 旧版客户端兼容 ----------
$r = Call 'GET' "$base/api/poll?after=0"
$d = $r.body | ConvertFrom-Json
Check "不带 rev 的旧轮询仍可用（不触发复位）" ($r.code -eq 200 -and $d.reset -eq $false) $r.body

# 记录一下清空前的 id
$before = (Call 'GET' "$base/api/status").body | ConvertFrom-Json
$maxIdBefore = [long]$before.lastId

# ---------- 清空同步（核心修复 1） ----------
Write-Host "`n== 清空同步（修复 1）==" -ForegroundColor Cyan
$r = Call 'POST' "$base/api/clear"
$c = $r.body | ConvertFrom-Json
Check "清空后 rev 递增" ($r.code -eq 200 -and $c.rev -eq ($d.rev + 1)) $r.body
Check "清空后条数为 0" (((Call 'GET' "$base/api/status").body | ConvertFrom-Json).count -eq 0) ""

$staleRev = $d.rev   # 模拟另一台还停在旧版本的浏览器
$r = Call 'GET' "$base/api/poll?after=$maxIdBefore&rev=$staleRev"
$p = $r.body | ConvertFrom-Json
Check "另一台设备轮询时收到 reset=true" ($p.reset -eq $true) $r.body
Check "reset 时不返回旧消息" ($p.msgs.Count -eq 0) $r.body

$r = Call 'GET' "$base/api/poll?after=0&rev=$($p.rev)"
$p2 = $r.body | ConvertFrom-Json
Check "新版本号下正常增量（不再复位）" ($p2.reset -eq $false) $r.body

# ---------- 清空后 id 继续递增（核心修复 2） ----------
Write-Host "`n== id 单调递增（修复 2）==" -ForegroundColor Cyan
$r = Post-Text "$base/api/send" "清空后的新消息"
$j = $r.body | ConvertFrom-Json
Check "清空后新消息 id 继续递增" ($j.id -gt $maxIdBefore) "id=$($j.id) 之前最大=$maxIdBefore"
$null = Wait-Assistant $j.id

$stFile = Join-Path $run 'state.json'
Check "state.json 已生成" (Test-Path $stFile) $stFile

# ---------- 重启后 id 不回退 ----------
Write-Host "`n== 重启后状态保持 ==" -ForegroundColor Cyan
$beforeRestart = (Call 'GET' "$base/api/status").body | ConvertFrom-Json
Stop-Server $proc
$proc = Start-Server
$afterRestart = (Call 'GET' "$base/api/status").body | ConvertFrom-Json
Check "重启后 lastId 保持" ($afterRestart.lastId -eq $beforeRestart.lastId) "before=$($beforeRestart.lastId) after=$($afterRestart.lastId)"
Check "重启后 rev 保持" ($afterRestart.rev -eq $beforeRestart.rev) "before=$($beforeRestart.rev) after=$($afterRestart.rev)"
Check "重启后历史条数保持" ($afterRestart.count -eq $beforeRestart.count) "before=$($beforeRestart.count) after=$($afterRestart.count)"

$r = Post-Text "$base/api/send" "重启之后的消息"
$j = $r.body | ConvertFrom-Json
Check "重启后 id 接着往上走（不会从 1 重来）" ($j.id -eq ($beforeRestart.lastId + 1)) "id=$($j.id) 期望=$($beforeRestart.lastId + 1)"
$null = Wait-Assistant $j.id

# ---------- 模型切换 ----------
Write-Host "`n== 模型切换 ==" -ForegroundColor Cyan
$r = Call 'POST' "$base/api/config?model=deepseek-reasoner"
$c = $r.body | ConvertFrom-Json
Check "切换到 deepseek-reasoner" ($c.model -eq 'deepseek-reasoner') $r.body
Check "状态接口同步模型" (((Call 'GET' "$base/api/status").body | ConvertFrom-Json).model -eq 'deepseek-reasoner') ""
$null = Call 'POST' "$base/api/config?model=deepseek-chat"

$r = Call 'POST' "$base/api/config?model=bad%22model"
Check "非法模型名被清洗" (((($r.body | ConvertFrom-Json).model) -ne 'bad"model')) $r.body
$null = Call 'POST' "$base/api/config?model=deepseek-chat"

# ---------- 配置持久化 ----------
Write-Host "`n== 配置与持久化 ==" -ForegroundColor Cyan
$r = Call 'POST' "$base/api/config?key=sk-test-not-a-real-key"
$c = $r.body | ConvertFrom-Json
Check "保存 Key 后 hasKey=true" ($c.hasKey -eq $true) $r.body
$null = Call 'POST' "$base/api/config?clearkey=1"
Check "清除 Key 后 hasKey=false" ((((Call 'GET' "$base/api/status").body | ConvertFrom-Json).hasKey) -eq $false) ""

$cfg = Get-Content (Join-Path $run 'config.json') -Raw -Encoding UTF8 | ConvertFrom-Json
Check "config.json 已落盘" ($cfg.model -eq 'deepseek-chat' -and $cfg.key -eq '') ""

# ---------- 收尾 ----------
Stop-Server $proc
Write-Host "`n== 结果 ==" -ForegroundColor Cyan
Write-Host ("  通过 {0} 项，失败 {1} 项" -f $script:pass, $script:fail) -ForegroundColor $(if ($script:fail -eq 0) { 'Green' } else { 'Red' })
if ($script:fail -ne 0) {
    Write-Host "`n服务端日志（最后 20 行）：" -ForegroundColor Yellow
    Get-Content (Join-Path $run 'server.out.log') -Tail 20 -ErrorAction SilentlyContinue
    exit 1
}
exit 0
