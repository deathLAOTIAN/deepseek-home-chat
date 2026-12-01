# 一次性授权脚本：给 DeepSeek 家庭聊天服务器放行 8787 端口
# 1) URL 保留：让 EXE 双击即可监听全网卡（以后不需要管理员）
netsh http add urlacl url=http://+:8787/ user=Everyone 2>$null
if ($LASTEXITCODE -ne 0) {
    netsh http add urlacl url=http://+:8787/ user=$env:USERNAME 2>$null
}
# 2) 防火墙入站规则：允许局域网设备（手机）访问 8787
netsh advfirewall firewall delete rule name="DeepSeekChat-8787" >$null 2>$null
netsh advfirewall firewall add rule name="DeepSeekChat-8787" dir=in action=allow protocol=TCP localport=8787 profile=any
Write-Output "SETUP-DONE urlacl=$LASTEXITCODE"
