# DeepSeek 家庭聊天服务器

> 用一台家里的电脑当服务器，手机和电脑打开同一个网页，和 DeepSeek 聊天，聊天记录共享。
>
> A self-hosted LAN chat server for the DeepSeek API: one Windows EXE, a shared web UI,
> long-term memory, proactive messages and a pluggable persona.

不需要云服务器、不需要域名、不需要 Android SDK：**一个 EXE + 浏览器**。

- 手机、电脑打开同一个地址，看到同一份聊天记录
- 单文件 EXE，双击即用，零依赖（用 Windows 自带的 .NET Framework 编译）
- 人设、长期记忆、日记、表情包、主动找话题，全部是可编辑的本地文件

![聊天界面（深色）](docs/screenshots/dark.png)

<sub>浅色主题：`docs/screenshots/light.png`。点右上角 ⚙ → 外观，可在三套皮肤之间切换。</sub>

## 特性

| | |
|---|---|
| **共享记录** | 所有设备看同一份历史；一端清空，另一端自动跟着清空 |
| **人设可换** | `persona/` 下的 Markdown 文件决定它是谁、怎么说话 |
| **三层记忆** | 事实卡 + 长期记忆随时带着；日记和原始聊天记录按需检索（省 token） |
| **会写日记** | 每天 23 点后自动把当天聊天整理成一篇第一人称日记 |
| **每周归纳** | 每 7 天把日记压缩进长期记忆，旧版本自动留档 |
| **主动说话** | 安静一段时间后自己开口；时间段、频率、每日上限都能调 |
| **表情包** | 发一张图给它，它就收进收藏，之后自己会发 |
| **定时备份** | 启动时 + 每 30 分钟备份记忆、记录、表情包，留最近 20 份 |
| **三套皮肤** | 暖夜 / 日间 / 毛玻璃，可跟随系统 |
| **PWA** | 手机"添加到主屏幕"，全屏打开像 App |

## 快速开始

### 一键启动

双击 **`start.cmd`**。它会：

1. 没编译过就先编译（用系统自带的 csc.exe）
2. 检查 8787 端口有没有授权，没有就弹一次管理员授权
3. 启动服务，并在浏览器里自动打开页面
4. 如果服务已经在跑，就直接打开页面，不会再起一个

关掉这个黑窗口 = 停止服务，记录都会保留。

### 手动步骤（想分开做也可以）

```bat
:: 1. 编译（产物 DeepSeekChatServer.exe）
build.cmd

:: 2. 放行端口（管理员，只需一次）
::    右键"以管理员身份运行" PowerShell，然后：
powershell -ExecutionPolicy Bypass -File setup_8787.ps1

:: 3. 启动
DeepSeekChatServer.exe
```

第 2 步会做两件事：给 `http://+:8787/` 添加 URL 保留、给 8787 加防火墙入站规则。
做完之后，以后双击 EXE 不再需要管理员。

> 没做这一步也能跑，但只能本机访问（`http://localhost:8787`），手机连不上。

启动后黑窗口会显示：

```
电脑使用:  http://localhost:8787/
手机使用:  http://192.168.1.23:8787/
```

### 第一次使用

1. 浏览器打开网页，点右上角 ⚙
2. 粘贴 DeepSeek API Key（在 <https://platform.deepseek.com> 申请）
3. 保存；没填 Key 时是演示模式，可以先把界面玩熟

手机连同一个 Wi-Fi，浏览器打开黑窗口里那个地址，Safari/Chrome 里"添加到主屏幕"即可。

## 人设：`persona/` 目录

所有"它是谁"的信息都在这里，改完重启生效。

```
persona/
├─ persona.md            角色设定：名字、语气、习惯
├─ facts.md              事实卡：不能忘的硬信息（称呼、忌口、雷区…）
├─ memory/
│  ├─ long-term.md       长期记忆：稳定的东西，每周自动归纳
│  ├─ today.md           最近这几天发生了什么
│  ├─ index.md           日记索引（自动生成）
│  ├─ diary/             每天一篇日记（自动生成）
│  ├─ history/           归纳前的长期记忆备份（自动生成）
│  └─ consolidate.txt    上次归纳的日期（自动生成）
├─ logs/                 原始聊天记录，一天一个 md，永久保存（自动生成）
├─ stickers/             表情包收藏（自动生成）
├─ backups/              定时备份（自动生成）
├─ avatar.jpg            头像
└─ icon-180/192/512.png  PWA 图标
```

`persona.md` 里写清楚说话风格就行，示例见仓库自带的那份。

### 在网页里改（不用碰文件）

打开网页 → 右上角 ⚙：

- **头像**：点「换一张」选图，保存后立刻换掉（存成 `persona/avatar.jpg|png`）
- **名字**：显示名，同时也是聊天记录里的说话人
- **介绍**：直接编辑 `persona.md`，保存后下一句话就生效

![设置面板](docs/screenshots/settings.png)

### 它是怎么"记住"的

```
每轮都带：persona.md + facts.md + long-term.md + today.md + 最近 10 行日记索引
用到才查：memory_index 看目录 → memory_read 读那天的日记 → 只有要原话才读 logs/
自己会写：diary_write（聊天中随手记）、每天 23 点自动整理当天记录
每周一次：把日记归纳进 long-term.md，旧版本存到 memory/history/
```

索引每天一行、摘要 36 字以内；日记和原始记录都按 `YYYY-MM-DD.md` 一天一个文件。
这样上下文里永远只有 1–2 KB 的设定，而不是把整本日记塞进去。

## 配置项

`config.json` 与 EXE 同目录，网页设置面板会改它。

| 键 | 默认 | 说明 |
|---|---|---|
| `key` | `""` | DeepSeek API Key（**明文**，别外传这个文件） |
| `model` | `deepseek-chat` | 也可换 `deepseek-reasoner` |
| `botName` | `助手` | 显示名 / 聊天记录里的说话人 |
| `userName` | `我` | 你在聊天记录里的名字 |
| `proactive` | `true` | 是否主动找你说话 |
| `idleMin` | `15` | 安静多少分钟后可以开口 |
| `gapMin` | `90` | 两次主动之间至少隔多久 |
| `maxPerDay` | `6` | 每天最多几次 |
| `quietFrom` / `quietTo` | `02:00` / `07:30` | 不打扰的时间段（可跨午夜） |
| `dataDir` | `""` | 数据根目录；留空 = 程序所在目录，可填 `D:\xxx` |

## 换台电脑 / 给别人用

**能，把文件夹复制过去就行**：记忆都是纯文件，没有数据库，也不绑定机器。

1. 新电脑需要 Windows + .NET Framework 4.x（Win10/11 自带）
2. 复制**整个程序目录**（含 `persona/`）——记忆、日记、表情包、配置都跟着走
3. 双击 `start.cmd`（没授权会自己弹管理员窗口）
4. 在网页里填**你自己的** API Key（Key 不跟着目录走）
5. 手机连同一个 Wi-Fi，打开黑窗口显示的地址

只想要程序、不想要别人的记忆：只复制 `DeepSeekChatServer.exe`，
第一次运行会在旁边生成一份空的 `persona/` 模板。

**端口被占用**：`DeepSeekChatServer.exe 8790` 换个端口，再把 `setup_8787.ps1`
里的 8787 改成 8790 重跑一次。

**记忆放到别的盘**：网页 ⚙ →「数据位置」填 `D:\xiaoman` → 设置 → 重启程序。
程序会把现有的 `persona/` 复制过去，之后所有读写都在新位置（适合放移动硬盘）。

> 说明：`persona/`（人设、日记、原始记录、表情包、备份）跟着数据目录走；
> `config.json`（Key）、`chat_history.json`（界面缓存）、`state.json`（id 计数）留在程序目录。
> 真正的长期记录都在 `persona/logs/` 和 `persona/memory/`，所以换盘后记忆不会丢。

## HTTP API

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/` | 聊天页面 |
| GET | `/api/history` | 全量历史 `{rev,lastId,msgs}` |
| GET | `/api/poll?after=&rev=` | 增量；`reset:true` 表示整屏重载 |
| POST | `/api/send` | body 是消息正文 |
| POST | `/api/config?key=&model=&proactive=&idle=&max=&bot=&user=` | 改配置 |
| GET/POST | `/api/persona?name=` | 读 / 存人设（POST 的 body 是介绍正文） |
| GET/POST | `/api/avatar` | 读 / 换头像（POST 的 body 是图片二进制） |
| POST | `/api/datadir?path=` | 改数据根目录（空字符串 = 回到程序目录） |
| POST | `/api/clear` | 清空（另一端会同步复位） |
| GET | `/api/status` | 状态 |
| POST | `/api/consolidate` | 立刻归纳一次长期记忆 |
| GET/POST | `/api/sticker?name=` | 取 / 存表情包 |
| GET | `/api/asset?f=` | 头像、PWA 图标 |
| GET | `/manifest.webmanifest` | PWA 清单 |

同步靠两个数字：消息 `id`（单调递增、跨重启不重置）和 `rev`（清空时 +1）。
客户端 `after`+`rev` 对不上服务端就整屏重放——这样两端永远不会显示不同的历史。

## 安全须知

- 这个服务**只应该在局域网里用**：没有登录，同一网段的人都能打开页面、看记录、点清空。
- `config.json` 里的 API Key 是**明文**；不要把整个目录上传到公开仓库。
- **不要**把 8787 端口直接映射到公网。要从外面访问，用 Tailscale / WireGuard 这类 VPN，
  或者前面挂一层带认证的反向代理。
- EXE 用系统自带编译器生成，源码随附，可自行审阅。

## 开发

```bat
:: 编译
build.cmd

:: 内置自检（不联网、不占端口、不需要 Key）
DeepSeekChatServer.exe --selftest

:: 前端逻辑测试（需要 Node.js 18+）
node page-logic-test.js

:: 端到端 HTTP 测试（会在 8789 起一个隔离实例）
powershell -ExecutionPolicy Bypass -File test.ps1
```

自检覆盖 63 项：中文往返、长消息、清空同步、重启后 id、人设加载与编辑、头像上传、
记忆工具、表情包、备份、归纳、数据目录、PWA 清单等。

技术细节见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。

## 常见问题

**手机打不开？**
确认手机连的是同一个 Wi-Fi；路由器关了"AP 隔离"；电脑没睡眠；地址用的是黑窗口里
显示的那个 IP，不是 `localhost`。

**换了 Wi-Fi 之后 IP 变了？**
在路由器里给这台电脑绑定固定 IP，或者每次看黑窗口第一行。

**提示 401？**
Key 无效。DeepSeek 的 Key 一定以 `sk-` 开头、约 35 位；确认复制完整。

**它能联网查资料吗？**
不能。它只有本地记忆和模型本身的知识。

## 许可

[MIT](LICENSE)
