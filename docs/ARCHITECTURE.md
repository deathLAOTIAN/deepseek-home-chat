# 架构说明

## 一张图

```
手机浏览器 ─┐
            ├─ HTTP :8787 ─→ DeepSeekChatServer.exe ─→ api.deepseek.com
电脑浏览器 ─┘                      │
                                   ├─ chat_history.json   给界面同步（最多 2000 条）
                                   ├─ state.json          rev / nextId
                                   ├─ config.json         Key / 模型 / 主动 / 名字
                                   └─ persona/
                                        ├─ logs/          原始记录（永久）
                                        ├─ memory/        长期记忆 + 日记
                                        ├─ stickers/      表情包
                                        └─ backups/       定时备份
```

没有数据库、没有前端构建步骤：一个 C# 文件 + 一个 HTML 文件，用系统自带的
`csc.exe` 编成单个 EXE（页面通过 `/resource` 嵌进去）。

## 线程模型

- **主线程**：`HttpListener.GetContext()` 循环，每个请求丢进线程池
- **回复线程**（单线程队列）：所有模型调用串行执行，保证连发消息时回复不乱序
- **巡检线程**：每 15 秒看一眼要不要主动开口；每 30 分钟做备份、写日记、归纳
- 共享状态集中在 `lockObj`；文件写入先写 `.tmp` 再替换，避免断电留半截

## 同步协议

每条消息有单调递增的 `id`；记录有一个 `rev`，清空时 +1。

客户端轮询 `GET /api/poll?after=<已收到的最大id>&rev=<已知版本>`，服务端在三种情况下
返回 `reset:true` 并把整份历史一起发回：

1. 客户端 `rev` 和服务端不一致（另一端清空过）
2. `after` 大于服务端发出的最大 id（服务端记录被清空/回滚过）
3. `after` 落后于当前最老一条消息（离线太久，中间被裁掉了）

客户端收到 `reset` 就清屏重画，否则只追加。`id` 和 `rev` 都持久化在 `state.json`，
重启后 id 继续递增，不会出现"浏览器还记着旧 id、新消息永远看不到"。

旧客户端不带 `rev` 时按老逻辑处理（只给增量，永不 reset），保证升级不破坏已打开的页面。

## 回复流水线

```
POST /api/send
  → 写 user 消息（拿 id）
  → id 入队
  → 立刻返回 200

回复线程：
  出队 → 在锁内截取 [idx-29, idx] 作为上下文
       → 记下当前 rev
       → 调模型（可带工具，最多 4 轮）
       → 写回前比对 rev，变了就丢弃（避免清空后冒出"孤儿回复"）
```

## 记忆分层

| 层 | 文件 | 何时进入上下文 |
|---|---|---|
| 人设 | `persona/persona.md` | 每轮 |
| 事实卡 | `persona/facts.md` | 每轮 |
| 长期记忆 | `persona/memory/long-term.md` | 每轮 |
| 今天 | `persona/memory/today.md` | 每轮 |
| 索引 | `persona/memory/index.md` | 每轮只带最近 10 行 |
| 日记 | `persona/memory/diary/YYYY-MM-DD.md` | 模型主动 `memory_read` 时 |
| 原始记录 | `persona/logs/YYYY-MM-DD.md` | 只有需要原话时才读 |

回忆顺序是固定的：**目录 → 日记 → 原文**。`memory_index` 返回每天一行、摘要 36 字以内的目录；
`memory_read` 优先读日记；只有需要当时的原话时才去读 `logs/`。索引文件每天一行，不存正文。

数据根目录由 `config.dataDir` 决定（留空 = EXE 所在目录），所有 `persona/` 内容都跟着它走。
网页里改目录时，服务端会把现有的 `persona/` 复制到新位置，重启后生效。

四个工具（走 DeepSeek 的 function calling）：

| 工具 | 作用 |
|---|---|
| `memory_index` | 列出所有日记的一句话摘要和可用记录文件 |
| `memory_search` | 跨日记/长期记忆/原始记录搜关键词，最多 20 条，带文件名和行号 |
| `memory_read` | 读指定文件，一次最多 80 行 / 5000 字 |
| `diary_write` | 把刚才的事写进今天的日记 |

`memory_search` 是兜底：想不起来具体日子时用它跨全部日记和记录搜关键词。

工具输出会在回灌模型前截断到 3000 字，防止一次读爆上下文。

## 日记与归纳

- **自动日记**：巡检时如果现在是 23 点后、当天有聊天记录、当天日记还不存在，
  就把当天记录交给模型整理成第一人称日记（同时补写昨天漏掉的）。
- **每周归纳**：距上次满 7 天且有新日记时，把当前长期记忆 + 新日记交给模型，
  要求它只保留稳定事实、保留小标题、一行一条；结果做长度校验后写入，
  旧版本存到 `memory/history/long-term-<时间>.md`，然后重新加载人设。

两次调用都不带工具，失败一律不写文件。

## 主动说话

`proactive` 开着、有 Key、读到人设、不在安静时段、安静够久、离上次够久、今天没超额
→ 往回复队列塞一个哨兵 `-1` → 回复线程用"最近 20 条 + 一次性的主动指令"调模型，
成功才写入历史。失败只写控制台，不会在聊天里冒出错误。

## 备份

启动时一次 + 每 30 分钟一次，把 `memory/`、`logs/`、`stickers/`、`chat_history.json`、
`state.json` 复制到 `backups/<时间戳>/`，只留最近 20 份。**不备份 `config.json`**，
避免 Key 被复制出一堆副本。

## 人设编辑

网页设置面板里的「头像 / 名字 / 介绍」走两个接口：

- `GET /api/persona` → `{name, intro, hasAvatar}`；`POST /api/persona?name=` 的 body 是介绍正文，
  写入 `persona/persona.md` 后立刻 `LoadPersona()`，下一轮对话就用新的。
- `GET /api/avatar` → 当前头像（自动找 `avatar.jpg/png/webp/gif` 里存在的那个）；
  `POST /api/avatar` 的 body 是图片二进制，按文件头判断格式后存成 `avatar.<ext>`，旧文件删掉。

这两个操作都只改 `persona/` 下的文件，不重启、不影响历史记录。

## 前端

- 单文件 `page.html`，无外部依赖（图标内嵌，字体用系统字体）
- 三套主题用 CSS 变量 + `data-theme` 切换；"跟随系统"用 `prefers-color-scheme`
- 消息按日期分组，同一角色 3 分钟内连发会合并气泡
- 状态机：`ST`（rev/after/model/主题/未读…）+ `BN`（断线/未配置/提示 三种横幅）
- 表情包消息用 `[[表情包:名字]]` 标记，渲染时替换成 `<img>`

## 已知限制

- 仅局域网，无鉴权：不要直接暴露到公网
- 没有流式输出：等完整回复才显示（`deepseek-reasoner` 可能较慢）
- 记忆不会自我反思：`long-term.md` 的归纳是每周一次，`today.md` 需要手动维护
- 表情包目前只支持图片，不支持动图之外的多媒体
