// DeepSeek 家庭聊天服务器 v2.0
// 电脑运行本程序 -> 手机/电脑浏览器打开同一地址 -> 共享聊天记录 -> 调用 DeepSeek API 回复
//
// 相比 v1 的改动（均为 v1 实测/代码审查发现的问题）：
//   1) 清空记录时 rev +1；客户端轮询带回自己的 rev，不一致就整屏复位
//      —— 修复"一台设备点清空，另一台还显示旧记录"
//   2) 消息 id 与 rev 持久化到 state.json，重启后 id 继续递增
//      —— 修复"清空后重启，id 从 1 重来，浏览器永远看不到新消息"
//   3) 回复任务串行执行，上下文只取到触发消息为止
//      —— 修复连发多条时 AI 回复乱序、上下文互相串味
//   4) 长消息改走 POST body（v1 走 query，4000 字中文 URL 约 36KB，可能被拒）
//   5) 模型切换改成页面内的按钮，不再弹 prompt 手输
//   6) 调用失败按 HTTP 状态码给中文提示（401 无效 Key / 402 余额 / 429 限流 / 超时）
//   7) 页面独立成 page.html，编译时作为嵌入资源打包（仍保持单 EXE 分发）
//   8) 自带 --selftest 自检（不依赖网络和 HTTP，可用于回归验证）
//
// 编译：见 build.ps1 / build.cmd（系统自带 csc.exe，无需安装任何工具链）
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web;
using System.Web.Script.Serialization;

namespace DeepSeekChat
{
    public class Msg
    {
        public long id;
        public string role;   // user / assistant
        public string text;
        public string t;
    }

    // 路由结果：把 HTTP 适配层和业务逻辑分开，业务逻辑可以脱离 HttpListener 自测
    public class HttpResult
    {
        public int Code = 200;
        public string ContentType = "application/json; charset=utf-8";
        public string Body = "";
        public byte[] Raw = null;     // 非空时直接输出字节（表情包）
    }

    public partial class Program
    {
        const string VERSION = "4.2";
        const int HISTORY_MAX = 2000;        // 历史最多保留条数
        const int TEXT_MAX = 4000;           // 单条消息最大字符数
        const int CTX_MAX = 30;              // 每次带给模型的历史条数
        const int REPLY_TIMEOUT_MS = 180000; // 推理模型较慢，给 3 分钟
        const int BODY_MAX = 200000;         // 文本请求体上限，防滥用
        const int BODY_MAX_BYTES = 4 * 1024 * 1024;   // 二进制请求体（表情包）上限

        static readonly object lockObj = new object();
        static readonly object queueLock = new object();
        static List<Msg> history = new List<Msg>();
        static Queue<long> pending = new Queue<long>();
        static long nextId = 1;      // 下一条消息的 id（持久化，重启不清零）
        static int rev = 0;          // 记录版本号，清空时 +1
        static string apiKey = "";
        static string model = "deepseek-chat";
        static string baseDir = "";
        static JavaScriptSerializer js = new JavaScriptSerializer();
        static string pageCache = null;

        // ---- 人设与记忆 ----
        static string personaText = "";        // 人设 + 记忆，启动时从 persona 目录读
        static string personaDir = "";
        static string memoryDir = "";          // persona\memory
        static string logDir = "";             // persona\logs（原始对话，永久保存）
        static string stickerDir = "";         // persona\stickers
        static string backupRoot = "";         // persona\backups
        static string botName = "助手";        // 显示名 / 聊天记录里的说话人
        static string userName = "我";          // 你自己在聊天记录里的名字
        static string dataDir = "";            // 数据根目录；留空 = EXE 所在目录
        static DateTime lastMaintenance = DateTime.MinValue;
        static DateTime lastConsolidate = DateTime.MinValue;   // 上次把日记归纳进长期记忆的日期
        static readonly Encoding utf8NoBom = new UTF8Encoding(false);

        // ---- 主动说话 ----
        static bool proactive = true;          // 开不开
        static int idleMin = 15;               // 安静多少分钟后可以开口
        static int gapMin = 90;                // 两次主动之间至少隔多久
        static int maxPerDay = 6;              // 每天最多几次
        static string quietFrom = "02:00";     // 安静时段（她睡觉），可跨午夜
        static string quietTo = "07:30";
        static DateTime lastUserAt = DateTime.MinValue;
        static DateTime lastProactiveAt = DateTime.MinValue;
        static string proactiveDay = "";
        static int proactiveCount = 0;
        static bool proactiveQueued = false;

        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--selftest")
            {
                try
                {
                    Environment.ExitCode = RunSelfTest(args.Length > 1 ? args[1] : null);
                }
                catch (Exception ex)
                {
                    CrashLog(ex);
                    Environment.ExitCode = 2;
                }
                return;
            }

            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                CrashLog(e.ExceptionObject as Exception);
            };
            try
            {
                Run(args);
            }
            catch (Exception ex)
            {
                CrashLog(ex);
                throw;
            }
        }

        // 启动阶段出问题时，把原因写进 crash.log（不依赖控制台/异常 ToString，防止再次抛异常）
        static void CrashLog(Exception ex)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                if (ex != null)
                {
                    try { sb.AppendLine("type: " + ex.GetType().FullName); } catch { }
                    try { sb.AppendLine("message: " + ex.Message); } catch { }
                    try { sb.AppendLine(ex.ToString()); } catch { }
                }
                string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.log");
                File.AppendAllText(p, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        static void Run(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            DisableQuickEdit();
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; } catch { }

            baseDir = AppDomain.CurrentDomain.BaseDirectory;
            LoadConfig();
            LoadState();
            LoadHistory();
            InitMemoryDirs();
            LoadPersona();
            LoadConsolidateDate();
            RebuildIndex();
            BackupMemory();
            lastMaintenance = DateTime.Now;     // 启动时已经备份过，第一次巡检放到 30 分钟后
            lastUserAt = DateTime.Now;         // 从启动开始算"安静"

            int port = 8787;
            if (args.Length > 0)
            {
                int p;
                if (int.TryParse(args[0], out p) && p > 0 && p < 65536) port = p;
            }

            // 回复线程：串行处理，保证两条消息的回复不会交叉
            Thread worker = new Thread(WorkerLoop);
            worker.IsBackground = true;
            worker.Start();

            // 主动说话：每 15 秒看一眼是不是安静到该开口了
            Thread ticker = new Thread(ProactiveLoop);
            ticker.IsBackground = true;
            ticker.Start();

            HttpListener listener = new HttpListener();
            bool full = false;
            try
            {
                listener.Prefixes.Add("http://+:" + port + "/");
                listener.Start();
                full = true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("全网卡监听失败(" + ex.Message + ")，退回仅本机模式。");
                listener = new HttpListener();
                try
                {
                    listener.Prefixes.Add("http://localhost:" + port + "/");
                    listener.Start();
                }
                catch (Exception ex2)
                {
                    Console.WriteLine("端口 " + port + " 也无法监听: " + ex2.Message);
                    Console.WriteLine("如果提示访问被拒绝：以管理员运行 setup_8787.ps1 放行端口后重开。");
                    Console.WriteLine("按回车退出...");
                    try { Console.ReadLine(); } catch { }
                    return;
                }
            }

            PrintBanner(port, full);

            while (true)
            {
                HttpListenerContext ctx = listener.GetContext();
                ThreadPool.QueueUserWorkItem(delegate(object o) { Handle((HttpListenerContext)o); }, ctx);
            }
        }

        // ---- 控制台快速编辑 ----
        // Windows 控制台默认开着"快速编辑"：只要在黑窗口里点一下、或选中文字，
        // 程序的所有输出就会被挂起，整个服务随之假死（要按回车才恢复）。
        // 启动时关掉它，免得用户无意点一下就以为服务崩了。
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr GetStdHandle(int nStdHandle);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

        static void DisableQuickEdit()
        {
            try
            {
                IntPtr h = GetStdHandle(-10);              // STD_INPUT_HANDLE
                if (h == IntPtr.Zero || h == new IntPtr(-1)) return;
                uint mode;
                if (!GetConsoleMode(h, out mode)) return;
                const uint ENABLE_EXTENDED_FLAGS = 0x0080;
                const uint ENABLE_QUICK_EDIT_MODE = 0x0040;
                mode = (mode | ENABLE_EXTENDED_FLAGS) & ~ENABLE_QUICK_EDIT_MODE;
                SetConsoleMode(h, mode);
            }
            catch { }
        }

        static void PrintBanner(int port, bool full)
        {
            Console.WriteLine("===========================================");
            Console.WriteLine("  DeepSeek 家庭聊天服务器  v" + VERSION);
            Console.WriteLine("  电脑使用:  http://localhost:" + port + "/");
            if (full)
            {
                string ip = GetLocalIP();
                if (ip != "") Console.WriteLine("  手机使用:  http://" + ip + ":" + port + "/");
                else Console.WriteLine("  (没检测到局域网 IP，手机地址请用 ipconfig 查看)");
            }
            else
            {
                Console.WriteLine("  (当前仅本机可访问，手机连不上)");
                Console.WriteLine("  (如需手机访问：以管理员运行 setup_8787.ps1 后重开本程序)");
            }
            Console.WriteLine("  模型: " + model + "    历史: " + Count() + " 条");
            Console.WriteLine("  人设: " + (personaText == "" ? "(没读到 persona\\persona.md，按普通助手回复)" : botName));
            Console.WriteLine("  主动说话: " + (proactive ? ("开（安静 " + idleMin + " 分钟，每天最多 " + maxPerDay + " 次）") : "关"));
            Console.WriteLine("  首次使用: 网页右上角 [设置] 粘贴 DeepSeek API Key");
            Console.WriteLine("  关闭本窗口即停止服务（聊天记录保留）");
            Console.WriteLine("===========================================");
        }

        // ---------- HTTP 适配层（很薄，逻辑都在 Route 里） ----------
        static void Handle(HttpListenerContext ctx)
        {
            try
            {
                HttpListenerRequest req = ctx.Request;
                byte[] raw = req.HttpMethod == "POST" ? ReadBodyBytes(req) : new byte[0];
                string body = Encoding.UTF8.GetString(raw);
                HttpResult r = Route(req.HttpMethod, req.Url.PathAndQuery, body, raw);
                if (r.Raw != null) WriteRaw(ctx.Response, r.Code, r.ContentType, r.Raw);
                else WriteText(ctx.Response, r.Code, r.ContentType, r.Body);
            }
            catch (Exception ex)
            {
                try { WriteText(ctx.Response, 500, "application/json; charset=utf-8", "{\"ok\":false,\"err\":" + js.Serialize(ex.Message) + "}"); } catch { }
            }
        }

        // 纯逻辑路由：不碰 socket，所以 --selftest 能直接调用它
        static HttpResult Route(string method, string pathAndQuery, string body)
        {
            return Route(method, pathAndQuery, body, null);
        }

        static HttpResult Route(string method, string pathAndQuery, string body, byte[] rawBody)
        {
            string path = pathAndQuery;
            string query = "";
            int qi = pathAndQuery == null ? -1 : pathAndQuery.IndexOf('?');
            if (qi >= 0) { path = pathAndQuery.Substring(0, qi); query = pathAndQuery.Substring(qi + 1); }
            if (path == null) path = "";

            HttpResult r = new HttpResult();

            if (path == "/favicon.ico")
            {
                HttpResult fav = AssetGet("icon-192.png");
                if (fav.Raw != null) return fav;
                r.Code = 204;
                r.ContentType = "text/plain; charset=utf-8";
                return r;
            }
            if (method == "GET" && (path == "/" || path == "/index.html"))
            {
                r.ContentType = "text/html; charset=utf-8";
                r.Body = Page();
                return r;
            }
            if (method == "GET" && path == "/api/history")
            {
                r.Body = Snapshot(0, -1, false);
                return r;
            }
            if (method == "GET" && path == "/api/poll")
            {
                long after;
                long.TryParse(QueryParam(query, "after"), out after);
                if (after < 0) after = 0;
                int clientRev;
                bool hasRev = int.TryParse(QueryParam(query, "rev"), out clientRev);
                r.Body = Snapshot(after, clientRev, hasRev);
                return r;
            }
            if (method == "POST" && path == "/api/send")
            {
                string text = QueryParam(query, "text");
                if (string.IsNullOrEmpty(text)) text = body;
                text = text == null ? "" : text.Trim();
                if (text.Length > TEXT_MAX) text = text.Substring(0, TEXT_MAX);
                if (text.Length == 0)
                {
                    r.Code = 400;
                    r.Body = "{\"ok\":false,\"err\":\"empty\"}";
                    return r;
                }
                long id = AddMsg("user", text);
                lastUserAt = DateTime.Now;
                EnqueueReply(id);
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 用户消息 #" + id + "（" + text.Length + " 字）");
                r.Body = "{\"ok\":true,\"id\":" + id + "}";
                return r;
            }
            if (method == "POST" && path == "/api/config")
            {
                string k = QueryParam(query, "key");
                string m = QueryParam(query, "model");
                string ck = QueryParam(query, "clearkey");
                string pv = QueryParam(query, "proactive");
                string bn = QueryParam(query, "bot");
                string un = QueryParam(query, "user");
                string idleS = QueryParam(query, "idle");
                string maxS = QueryParam(query, "max");
                string outJson;
                lock (lockObj)
                {
                    if (ck == "1" || ck == "true") apiKey = "";
                    if (!string.IsNullOrEmpty(k))
                    {
                        k = k.Trim();
                        if (k.Length > 200) k = k.Substring(0, 200);
                        apiKey = k;
                    }
                    if (!string.IsNullOrEmpty(m))
                    {
                        m = CleanModel(m);
                        if (m.Length > 0) model = m;
                    }
                    if (pv == "1" || pv == "true") proactive = true;
                    else if (pv == "0" || pv == "false") proactive = false;
                    if (bn != null && bn.Trim() != "") { botName = bn.Trim(); if (botName.Length > 20) botName = botName.Substring(0, 20); }
                    if (un != null && un.Trim() != "") { userName = un.Trim(); if (userName.Length > 20) userName = userName.Substring(0, 20); }
                    int iv;
                    if (int.TryParse(idleS, out iv) && iv >= 1 && iv <= 720) idleMin = iv;
                    int mv;
                    if (int.TryParse(maxS, out mv) && mv >= 0 && mv <= 50) maxPerDay = mv;
                    SaveConfig();
                    outJson = "{\"ok\":true,\"hasKey\":" + Bool(apiKey != "")
                            + ",\"model\":" + js.Serialize(model)
                            + ",\"botName\":" + js.Serialize(botName)
                            + ",\"userName\":" + js.Serialize(userName)
                            + ",\"proactive\":" + Bool(proactive)
                            + ",\"idle\":" + idleMin
                            + ",\"max\":" + maxPerDay + "}";
                }
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 配置更新：模型=" + model + " 有Key=" + Bool(apiKey != ""));
                r.Body = outJson;
                return r;
            }
            if (method == "POST" && path == "/api/clear")
            {
                int rv;
                lock (lockObj)
                {
                    history.Clear();
                    rev++;
                    rv = rev;
                    PersistHistory();
                    SaveState();
                }
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 记录已清空，rev=" + rv);
                r.Body = "{\"ok\":true,\"rev\":" + rv + "}";
                return r;
            }
            if (method == "GET" && path == "/api/status")
            {
                lock (lockObj)
                {
                    r.Body = "{\"hasKey\":" + Bool(apiKey != "")
                           + ",\"model\":" + js.Serialize(model)
                           + ",\"botName\":" + js.Serialize(botName)
                           + ",\"userName\":" + js.Serialize(userName)
                           + ",\"count\":" + history.Count
                           + ",\"rev\":" + rev
                           + ",\"lastId\":" + (nextId - 1)
                           + ",\"proactive\":" + Bool(proactive)
                           + ",\"idle\":" + idleMin
                           + ",\"max\":" + maxPerDay
                           + ",\"dataDir\":" + js.Serialize(DataRoot())
                           + ",\"dataDirCustom\":" + Bool(!string.IsNullOrEmpty(dataDir))
                           + ",\"lastConsolidate\":" + js.Serialize(lastConsolidate == DateTime.MinValue ? "" : lastConsolidate.ToString("yyyy-MM-dd"))
                           + ",\"version\":" + js.Serialize(VERSION) + "}";
                }
                return r;
            }

            if (path == "/api/persona")
            {
                if (method == "GET") return PersonaGet();
                if (method == "POST") return PersonaPost(QueryParam(query, "name"), body);
            }
            if (path == "/api/datadir")
            {
                if (method == "POST") return SetDataDir(QueryParam(query, "path"));
            }
            if (path == "/api/avatar")
            {
                if (method == "GET") return AvatarGet();
                if (method == "POST") return AvatarPost(rawBody);
            }

            if (method == "GET" && path == "/api/asset")
            {
                return AssetGet(QueryParam(query, "f"));
            }
            if (method == "GET" && path == "/manifest.webmanifest")
            {
                r.ContentType = "application/manifest+json; charset=utf-8";
                r.Body = ManifestJson();
                return r;
            }

            if (method == "POST" && path == "/api/consolidate")
            {
                bool ok = ConsolidateMemory(true);
                r.Body = "{\"ok\":" + Bool(ok)
                       + ",\"at\":" + js.Serialize(lastConsolidate == DateTime.MinValue ? "" : lastConsolidate.ToString("yyyy-MM-dd")) + "}";
                return r;
            }

            if (path == "/api/sticker")
            {
                if (method == "GET") return StickerGet(QueryParam(query, "name"));
                if (method == "POST") return StickerPost(QueryParam(query, "name"), rawBody);
            }

            r.Code = 404;
            r.Body = "{\"ok\":false,\"err\":\"not found\"}";
            return r;
        }

        static string CleanModel(string m)
        {
            m = m.Trim();
            StringBuilder sb = new StringBuilder();
            foreach (char ch in m)
            {
                if (ch >= 33 && ch <= 126 && ch != '"' && ch != '\\') sb.Append(ch);
            }
            string s = sb.ToString();
            if (s.Length > 60) s = s.Substring(0, 60);
            return s;
        }

        // HttpListenerRequest.QueryString 默认按系统 ANSI(GBK) 解码，中文会乱码；这里手动按 UTF-8 解码
        static string QueryParam(string query, string name)
        {
            if (string.IsNullOrEmpty(query)) return "";
            string[] parts = query.Split('&');
            foreach (string p in parts)
            {
                int eq = p.IndexOf('=');
                if (eq < 0) { if (p == name) return ""; continue; }
                if (p.Substring(0, eq) == name)
                    return HttpUtility.UrlDecode(p.Substring(eq + 1), Encoding.UTF8);
            }
            return "";
        }

        static string ReadBody(HttpListenerRequest req)
        {
            try
            {
                if (!req.HasEntityBody) return "";
                using (StreamReader sr = new StreamReader(req.InputStream, Encoding.UTF8))
                {
                    char[] buf = new char[4096];
                    StringBuilder sb = new StringBuilder();
                    int n;
                    while ((n = sr.Read(buf, 0, buf.Length)) > 0)
                    {
                        sb.Append(buf, 0, n);
                        if (sb.Length > BODY_MAX) break;
                    }
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }

        static byte[] ReadBodyBytes(HttpListenerRequest req)
        {
            try
            {
                if (!req.HasEntityBody) return new byte[0];
                using (MemoryStream ms = new MemoryStream())
                {
                    byte[] buf = new byte[8192];
                    int n;
                    int total = 0;
                    while ((n = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                    {
                        ms.Write(buf, 0, n);
                        total += n;
                        if (total > BODY_MAX_BYTES) break;
                    }
                    return ms.ToArray();
                }
            }
            catch { return new byte[0]; }
        }

        // 返回增量；reset=true 表示客户端必须整屏重载（另一端清空 / 服务器状态对不上）
        static string Snapshot(long after, int clientRev, bool hasRev)
        {
            bool reset = false;
            long lastId = 0;
            int curRev = 0;
            List<Msg> outList = new List<Msg>();
            lock (lockObj)
            {
                curRev = rev;
                lastId = nextId - 1;
                if (hasRev && clientRev != rev) reset = true;
                else if (hasRev && after > lastId) reset = true;
                else if (hasRev && after > 0 && history.Count > 0 && after < history[0].id - 1) reset = true;

                long from = reset ? 0 : after;
                for (int i = 0; i < history.Count; i++)
                    if (history[i].id > from) outList.Add(history[i]);
            }

            StringBuilder sb = new StringBuilder(4096);
            sb.Append("{\"rev\":").Append(curRev)
              .Append(",\"lastId\":").Append(lastId)
              .Append(",\"reset\":").Append(reset ? "true" : "false")
              .Append(",\"msgs\":[");
            for (int i = 0; i < outList.Count; i++)
            {
                if (i > 0) sb.Append(',');
                Msg m = outList[i];
                sb.Append("{\"id\":").Append(m.id)
                  .Append(",\"role\":").Append(js.Serialize(m.role))
                  .Append(",\"text\":").Append(js.Serialize(m.text))
                  .Append(",\"t\":").Append(js.Serialize(m.t))
                  .Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        static long AddMsg(string role, string text)
        {
            lock (lockObj)
            {
                return AddMsgLocked(role, text);
            }
        }

        // 调用方必须已持有 lockObj
        static long AddMsgLocked(string role, string text)
        {
            Msg m = new Msg();
            m.id = nextId++;
            m.role = role;
            m.text = text;
            m.t = DateTime.Now.ToString("MM-dd HH:mm:ss");
            history.Add(m);
            AppendChatLog(role, text);
            if (history.Count > HISTORY_MAX) history.RemoveRange(0, history.Count - HISTORY_MAX);
            PersistHistory();
            SaveState();
            return m.id;
        }

        static int Count()
        {
            lock (lockObj) { return history.Count; }
        }

        static void EnqueueReply(long id)
        {
            lock (queueLock)
            {
                pending.Enqueue(id);
                Monitor.Pulse(queueLock);
            }
        }

        static void WorkerLoop()
        {
            while (true)
            {
                long id;
                lock (queueLock)
                {
                    while (pending.Count == 0) Monitor.Wait(queueLock);
                    id = pending.Dequeue();
                }
                try
                {
                    if (id < 0) GenerateProactive();      // 负数是"主动开口"的哨兵
                    else Reply(id);
                }
                catch (Exception ex) { Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 回复异常: " + ex.Message); }
            }
        }

        static void Reply(long triggerId)
        {
            int revAtStart;
            string userText;
            List<Dictionary<string, object>> ctx = BuildContext(triggerId, out revAtStart, out userText);
            if (ctx == null) return;

            if (apiKey == "")
            {
                AppendReply(revAtStart, "（演示模式）收到：" + Clip(userText, 80)
                    + "\n\n在网页右上角 [设置] 里粘贴 DeepSeek API Key 后即可开始真实对话。\nKey 申请：https://platform.deepseek.com");
                return;
            }

            List<Dictionary<string, object>> msgs = WithSystem(ctx, false, true);
            string content, error;
            if (!AskModel(msgs, true, out content, out error)) content = error;
            AppendReply(revAtStart, content);
        }

        // 发一次请求；tools 为 null 表示不带工具
        static bool PostChat(List<Dictionary<string, object>> messages, List<Dictionary<string, object>> tools, out string resp, out string error)
        {
            resp = "";
            error = "";
            try
            {
                Dictionary<string, object> body = new Dictionary<string, object>();
                body["model"] = model;
                body["messages"] = messages;
                body["stream"] = false;
                if (tools != null && tools.Count > 0) body["tools"] = tools;
                byte[] data = Encoding.UTF8.GetBytes(js.Serialize(body));

                HttpWebRequest rq = (HttpWebRequest)WebRequest.Create("https://api.deepseek.com/chat/completions");
                rq.Method = "POST";
                rq.ContentType = "application/json";
                rq.Headers.Add("Authorization", "Bearer " + apiKey);
                rq.Timeout = REPLY_TIMEOUT_MS;
                rq.ReadWriteTimeout = REPLY_TIMEOUT_MS;
                rq.KeepAlive = false;
                rq.ContentLength = data.Length;
                using (Stream s = rq.GetRequestStream()) s.Write(data, 0, data.Length);

                using (WebResponse rs = rq.GetResponse())
                using (StreamReader sr = new StreamReader(rs.GetResponseStream(), Encoding.UTF8))
                    resp = sr.ReadToEnd();
                return true;
            }
            catch (Exception ex)
            {
                error = ErrorText(ex);
                return false;
            }
        }

        // 带工具的对话循环：模型可以要求查记忆，执行完再喂回去，最多四轮
        static bool AskModel(List<Dictionary<string, object>> messages, bool allowTools, out string content, out string error)
        {
            content = "";
            error = "";
            List<Dictionary<string, object>> tools = allowTools ? BuildTools() : null;
            int maxRounds = allowTools ? 4 : 1;

            for (int round = 0; round < maxRounds; round++)
            {
                string resp;
                if (!PostChat(messages, tools, out resp, out error)) return false;

                Dictionary<string, object> msg = PickMessage(resp);
                if (msg == null)
                {
                    error = "⚠️ 收到响应但没解析出内容：" + Clip(resp, 300);
                    return false;
                }

                object tcs;
                bool hasCalls = false;
                if (msg.TryGetValue("tool_calls", out tcs) && tcs is object[])
                    hasCalls = ((object[])tcs).Length > 0;

                if (hasCalls && allowTools)
                {
                    messages.Add(msg);
                    object[] arr = (object[])tcs;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        Dictionary<string, object> call = arr[i] as Dictionary<string, object>;
                        if (call == null) continue;
                        Dictionary<string, object> fn = GetDict(call, "function");
                        string name = GetStr(fn, "name");
                        string args = GetStr(fn, "arguments");
                        string result = RunTool(name, args);
                        Dictionary<string, object> tr = new Dictionary<string, object>();
                        tr["role"] = "tool";
                        tr["tool_call_id"] = GetStr(call, "id");
                        tr["content"] = Clip(result, 3000);
                        messages.Add(tr);
                        Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 回忆工具 " + name + "：" + Clip(result.Replace("\n", " "), 60));
                    }
                    continue;
                }

                content = GetStr(msg, "content");
                if (content == "") content = "⚠️ 模型没有给出内容：" + Clip(resp, 200);
                return true;
            }

            error = "⚠️ 这次想太久啦，先说到这儿。";
            return false;
        }

        static Dictionary<string, object> PickMessage(string resp)
        {
            object o = js.DeserializeObject(resp);
            Dictionary<string, object> root = o as Dictionary<string, object>;
            if (root == null) return null;
            object choicesObj;
            if (!root.TryGetValue("choices", out choicesObj)) return null;
            object[] arr = choicesObj as object[];
            if (arr == null || arr.Length == 0) return null;
            Dictionary<string, object> ch = arr[0] as Dictionary<string, object>;
            if (ch == null) return null;
            object msgObj;
            if (!ch.TryGetValue("message", out msgObj)) return null;
            return msgObj as Dictionary<string, object>;
        }

        static string GetStr(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return "";
            return Convert.ToString(v);
        }

        static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v)) return null;
            return v as Dictionary<string, object>;
        }

        static int ToInt(string s)
        {
            int v;
            if (int.TryParse(s, out v)) return v;
            return 0;
        }

        static List<Dictionary<string, object>> WithSystem(List<Dictionary<string, object>> ctx, bool proactiveMode, bool withTools)
        {
            List<Dictionary<string, object>> msgs = new List<Dictionary<string, object>>();
            string sys = SystemPrompt(proactiveMode, withTools);
            if (sys != "")
            {
                Dictionary<string, object> s = new Dictionary<string, object>();
                s["role"] = "system";
                s["content"] = sys;
                msgs.Add(s);
            }
            msgs.AddRange(ctx);
            return msgs;
        }

        // 人设 + 记忆 + 说话规矩 + 当前时间；没读到人设就返回空（退回普通助手）
        static string SystemPrompt(bool proactiveMode, bool withTools)
        {
            if (personaText == "") return "";
            StringBuilder sb = new StringBuilder();
            sb.AppendLine(personaText);
            sb.AppendLine();
            sb.AppendLine("【通用规则】");
            sb.AppendLine("- 你就是设定里的角色，不要自称 AI、模型、助手；记不清就说记不清，别编。");
            sb.AppendLine("- 说话方式按人设来，人设没写的部分自然一点。");
            sb.AppendLine();

            string digest = RecentIndexDigest(10);
            if (digest != "")
            {
                sb.AppendLine("【记忆目录（最近的）】");
                sb.AppendLine(digest);
                sb.AppendLine();
            }

            string[] stickers = StickerNames();
            sb.AppendLine("【表情包】");
            if (stickers.Length == 0)
                sb.AppendLine("还没有收藏。他发给你之后，你就能用了。");
            else
            {
                sb.AppendLine("你收藏了：" + JoinCapped(stickers, "、", 60));
                sb.AppendLine("想发的时候，在回复里单独写一行 [[表情包:名字]]，它就会变成图片。一次一张，别连着发。");
            }
            sb.AppendLine("他发来 [[表情包:名字]] 表示他给你发了一张表情包。");
            sb.AppendLine();
            sb.AppendLine("现在是 " + DateTime.Now.ToString("yyyy年M月d日 dddd HH:mm") + "。");

            if (withTools)
            {
                sb.AppendLine();
                sb.AppendLine("【怎么回忆】想不起细节别编。按这个顺序来，最省：");
                sb.AppendLine("1) memory_index 看目录（每天一句摘要）；2) memory_read 读那天的日记；");
                sb.AppendLine("3) 只有需要当时的原话时，才去读 logs/ 里那一天的记录。");
                sb.AppendLine("遇到值得记住的事，用 diary_write 写进当天的日记。");
            }

            if (proactiveMode)
            {
                sb.AppendLine();
                sb.AppendLine("【这一次是你主动开口】");
                sb.AppendLine("聊天窗口安静了一阵，你想主动找他说句话。一两句就好，自然一点：");
                sb.AppendLine("可以问他在做什么、想起一件小事、或者只是说一声「我在」。");
                sb.AppendLine("别连着问好几个问题，别提这条提示，别问「你怎么不理我」。");
            }
            return sb.ToString();
        }

        static List<Dictionary<string, object>> RecentContext(int max, out int revAtStart)
        {
            List<Dictionary<string, object>> ctx = new List<Dictionary<string, object>>();
            revAtStart = 0;
            lock (lockObj)
            {
                revAtStart = rev;
                int from = Math.Max(0, history.Count - max);
                for (int i = from; i < history.Count; i++)
                {
                    if (history[i].role != "user" && IsErrorNote(history[i].text)) continue;
                    Dictionary<string, object> mm = new Dictionary<string, object>();
                    mm["role"] = history[i].role == "user" ? "user" : "assistant";
                    mm["content"] = history[i].text;
                    ctx.Add(mm);
                }
            }
            return ctx;
        }

        // ---- 主动说话 ----
        static void ProactiveLoop()
        {
            while (true)
            {
                Thread.Sleep(15000);
                try { ProactiveTick(); }
                catch { }
                try { MaintenanceTick(); }
                catch { }
            }
        }

        static void ProactiveTick()
        {
            if (!proactive || apiKey == "" || personaText == "") return;
            if (proactiveQueued) return;
            if (lastUserAt == DateTime.MinValue) return;

            DateTime now = DateTime.Now;
            if (InQuietHours(now)) return;
            if ((now - lastUserAt).TotalMinutes < idleMin) return;
            if (lastProactiveAt != DateTime.MinValue && (now - lastProactiveAt).TotalMinutes < gapMin) return;

            string day = now.ToString("yyyy-MM-dd");
            lock (lockObj)
            {
                if (proactiveDay != day) { proactiveDay = day; proactiveCount = 0; }
                if (proactiveCount >= maxPerDay) return;
                proactiveCount++;
            }

            proactiveQueued = true;
            EnqueueReply(-1);
        }

        // 她睡觉的时间段，安静段跨午夜也支持
        static bool InQuietHours(DateTime now)
        {
            TimeSpan f, t;
            if (!TimeSpan.TryParse(quietFrom, out f)) return false;
            if (!TimeSpan.TryParse(quietTo, out t)) return false;
            if (f == t) return false;
            TimeSpan x = now.TimeOfDay;
            if (f < t) return x >= f && x < t;
            return x >= f || x < t;
        }

        // 没有用户输入，让模型自己开个头
        static void GenerateProactive()
        {
            try
            {
                int revAtStart;
                List<Dictionary<string, object>> ctx = RecentContext(20, out revAtStart);
                List<Dictionary<string, object>> msgs = WithSystem(ctx, true, false);
                string content, error;
                if (!AskModel(msgs, false, out content, out error))
                {
                    Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 主动开口失败：" + Clip(error, 100));
                    return;
                }
                content = content == null ? "" : content.Trim();
                if (content == "") return;
                lock (lockObj)
                {
                    if (rev != revAtStart) return;      // 期间被清空过，这条就丢掉
                    AddMsgLocked("assistant", content);
                }
                lastProactiveAt = DateTime.Now;
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 主动开口了一次");
            }
            finally { proactiveQueued = false; }
        }

        // ============================================================
        //  记忆：原始记录 / 目录索引 / 日记 / 回忆工具 / 备份 / 表情包
        // ============================================================

        // 数据根目录：默认是 EXE 所在目录，可以在网页里改到别的盘
        static string DataRoot()
        {
            if (string.IsNullOrEmpty(dataDir)) return baseDir;
            try
            {
                string p = dataDir.Trim().Trim('"');
                if (p == "") return baseDir;
                if (!Path.IsPathRooted(p)) p = Path.Combine(baseDir, p);
                return Path.GetFullPath(p);
            }
            catch { return baseDir; }
        }

        static void InitMemoryDirs()
        {
            string root = DataRoot();
            personaDir = Path.Combine(root, "persona");
            memoryDir = Path.Combine(personaDir, "memory");
            logDir = Path.Combine(personaDir, "logs");
            stickerDir = Path.Combine(personaDir, "stickers");
            backupRoot = Path.Combine(personaDir, "backups");
            try
            {
                Directory.CreateDirectory(root);
                Directory.CreateDirectory(memoryDir);
                Directory.CreateDirectory(Path.Combine(memoryDir, "diary"));
                Directory.CreateDirectory(logDir);
                Directory.CreateDirectory(stickerDir);
                Directory.CreateDirectory(backupRoot);
            }
            catch (Exception ex)
            {
                Console.WriteLine("数据目录不可用（" + ex.Message + "），改用程序所在目录");
            }
        }

        // 每条消息都往当天的原始记录里追加一行，永久保存（chat_history.json 只有 2000 条上限）
        static void AppendChatLog(string role, string text)
        {
            try
            {
                if (logDir == "" || string.IsNullOrEmpty(text)) return;
                string file = Path.Combine(logDir, DateTime.Now.ToString("yyyy-MM-dd") + ".md");
                string who = role == "user" ? userName : botName;
                string one = text.Replace("\r\n", " ").Replace("\n", " ⏎ ").Replace("\r", " ");
                string line = "- " + DateTime.Now.ToString("HH:mm:ss") + " · " + who + "：" + one;
                File.AppendAllText(file, line + Environment.NewLine, utf8NoBom);
            }
            catch { }
        }

        static string[] SafeFiles(string dir, string pattern)
        {
            try
            {
                if (dir != "" && Directory.Exists(dir)) return Directory.GetFiles(dir, pattern);
            }
            catch { }
            return new string[0];
        }

        static string FirstLine(string file, int max)
        {
            try
            {
                string[] lines = File.ReadAllLines(file, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    string t = lines[i].Trim();
                    if (t == "" || t.StartsWith("#") || t.StartsWith(">")) continue;
                    return t.Length > max ? t.Substring(0, max) + "…" : t;
                }
            }
            catch { }
            return "";
        }

        // 索引：一行一天，给模型当"目录"用；不塞整本日记，省 token
        static void RebuildIndex()
        {
            try
            {
                string dir = Path.Combine(memoryDir, "diary");
                if (!Directory.Exists(dir)) return;
                string[] files = Directory.GetFiles(dir, "*.md");
                Array.Sort(files);
                Array.Reverse(files);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# 记忆索引");
                sb.AppendLine();
                sb.AppendLine("> 自动生成，别手改。一行一天，最新在上。");
                sb.AppendLine();
                for (int i = 0; i < files.Length; i++)
                {
                    string name = Path.GetFileName(files[i]);
                    if (name == "index.md") continue;
                    sb.AppendLine("- " + Path.GetFileNameWithoutExtension(name) + " · " + FirstLine(files[i], 60));
                }
                File.WriteAllText(Path.Combine(memoryDir, "index.md"), sb.ToString(), utf8NoBom);
            }
            catch { }
        }

        static string RecentIndexDigest(int maxLines)
        {
            try
            {
                string p = Path.Combine(memoryDir, "index.md");
                if (!File.Exists(p)) return "";
                string[] lines = File.ReadAllLines(p, Encoding.UTF8);
                List<string> keep = new List<string>();
                for (int i = lines.Length - 1; i >= 0 && keep.Count < maxLines; i--)
                    if (lines[i].StartsWith("- ")) keep.Insert(0, lines[i]);
                return string.Join("\n", keep.ToArray());
            }
            catch { return ""; }
        }

        static string JoinCapped(string[] arr, string sep, int max)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < arr.Length && i < max; i++)
            {
                if (i > 0) sb.Append(sep);
                sb.Append(arr[i]);
            }
            if (arr.Length > max) sb.Append(sep).Append("…还有 " + (arr.Length - max) + " 张");
            return sb.ToString();
        }

        // ---- 回忆工具 ----
        static Dictionary<string, object> StrProp(string desc)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            p["type"] = "string";
            p["description"] = desc;
            return p;
        }

        static Dictionary<string, object> IntProp(string desc)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            p["type"] = "integer";
            p["description"] = desc;
            return p;
        }

        static Dictionary<string, object> ToolDef(string name, string desc, Dictionary<string, object> props, string[] required)
        {
            Dictionary<string, object> fn = new Dictionary<string, object>();
            fn["name"] = name;
            fn["description"] = desc;
            Dictionary<string, object> prm = new Dictionary<string, object>();
            prm["type"] = "object";
            prm["properties"] = props;
            if (required != null && required.Length > 0) prm["required"] = required;
            fn["parameters"] = prm;
            Dictionary<string, object> t = new Dictionary<string, object>();
            t["type"] = "function";
            t["function"] = fn;
            return t;
        }

        static List<Dictionary<string, object>> BuildTools()
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            list.Add(ToolDef("memory_index",
                "查看记忆目录：每天日记的一句话摘要 + 有哪些天的原始记录。先调这个，最省 token。",
                new Dictionary<string, object>(), new string[0]));

            Dictionary<string, object> sp = new Dictionary<string, object>();
            sp["q"] = StrProp("关键词，例如 生日、爱好、约定");
            list.Add(ToolDef("memory_search", "在日记、长期记忆和原始聊天记录里搜关键词，返回匹配的原话（带文件名和行号）。", sp, new string[] { "q" }));

            Dictionary<string, object> rp = new Dictionary<string, object>();
            rp["file"] = StrProp("文件名，例如 memory/diary/2026-11-30.md 或 logs/2026-11-30.md");
            rp["offset"] = IntProp("从第几行开始读，默认 1");
            list.Add(ToolDef("memory_read", "读一篇日记或某一天的聊天记录，一次最多 80 行。", rp, new string[] { "file" }));

            Dictionary<string, object> dp = new Dictionary<string, object>();
            dp["text"] = StrProp("日记正文，第一人称，写具体：时间、聊了什么、答应了什么");
            list.Add(ToolDef("diary_write", "把刚才发生的事写进今天的日记，方便以后想起来。", dp, new string[] { "text" }));
            return list;
        }

        static string RunTool(string name, string argsJson)
        {
            try
            {
                Dictionary<string, object> a = null;
                if (!string.IsNullOrEmpty(argsJson)) a = js.DeserializeObject(argsJson) as Dictionary<string, object>;
                if (name == "memory_index") return ToolIndex();
                if (name == "memory_search") return ToolSearch(GetStr(a, "q"));
                if (name == "memory_read") return ToolRead(GetStr(a, "file"), ToInt(GetStr(a, "offset")));
                if (name == "diary_write") return ToolDiaryWrite(GetStr(a, "text"));
                return "没有这个工具：" + name;
            }
            catch (Exception ex) { return "工具出错：" + ex.Message; }
        }

        static string ToolIndex()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("【日记】");
            string[] diaries = SafeFiles(Path.Combine(memoryDir, "diary"), "*.md");
            Array.Sort(diaries);
            Array.Reverse(diaries);
            int shown = 0;
            for (int i = 0; i < diaries.Length; i++)
            {
                string name = Path.GetFileName(diaries[i]);
                if (name == "index.md") continue;
                sb.AppendLine("- memory/diary/" + name + " · " + FirstLine(diaries[i], 36));
                shown++;
                if (shown >= 60) break;
            }
            if (shown == 0) sb.AppendLine("(还没有日记)");

            sb.AppendLine();
            sb.AppendLine("【原始聊天记录】");
            string[] logs = SafeFiles(logDir, "*.md");
            Array.Sort(logs);
            Array.Reverse(logs);
            for (int i = 0; i < logs.Length && i < 60; i++)
                sb.AppendLine("- logs/" + Path.GetFileName(logs[i]));
            if (logs.Length == 0) sb.AppendLine("(还没有)");

            sb.AppendLine();
            sb.AppendLine("【一直在脑子里的】memory/long-term.md、memory/today.md");
            return sb.ToString();
        }

        static List<string> CollectMemoryFiles()
        {
            List<string> files = new List<string>();
            try
            {
                string[] diaries = SafeFiles(Path.Combine(memoryDir, "diary"), "*.md");
                Array.Sort(diaries);
                Array.Reverse(diaries);
                for (int i = 0; i < diaries.Length; i++)
                    if (Path.GetFileName(diaries[i]) != "index.md") files.Add(diaries[i]);

                string[] logs = SafeFiles(logDir, "*.md");
                Array.Sort(logs);
                Array.Reverse(logs);
                files.AddRange(logs);

                string lt = Path.Combine(memoryDir, "long-term.md");
                if (File.Exists(lt)) files.Add(lt);
                string td = Path.Combine(memoryDir, "today.md");
                if (File.Exists(td)) files.Add(td);
            }
            catch { }
            return files;
        }

        static string RelPath(string full)
        {
            try
            {
                if (full.StartsWith(personaDir, StringComparison.OrdinalIgnoreCase))
                    return full.Substring(personaDir.Length).TrimStart('\\', '/').Replace('\\', '/');
            }
            catch { }
            return full;
        }

        static string ToolSearch(string q)
        {
            if (string.IsNullOrEmpty(q)) return "要搜什么？";
            StringBuilder sb = new StringBuilder();
            int hits = 0;
            List<string> files = CollectMemoryFiles();
            for (int fi = 0; fi < files.Count && hits < 20; fi++)
            {
                string[] lines;
                try { lines = File.ReadAllLines(files[fi], Encoding.UTF8); }
                catch { continue; }
                for (int i = 0; i < lines.Length && hits < 20; i++)
                {
                    if (lines[i].IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    hits++;
                    sb.AppendLine("- " + RelPath(files[fi]) + ":" + (i + 1) + "  " + Clip(lines[i].Trim(), 160));
                }
            }
            if (hits == 0) return "没找到「" + q + "」。";
            return "找到 " + hits + " 处：\n" + sb.ToString();
        }

        static string ToolRead(string file, int offset)
        {
            if (string.IsNullOrEmpty(file)) return "要读哪个文件？";
            string full;
            try
            {
                string root = Path.GetFullPath(personaDir);
                full = Path.GetFullPath(Path.Combine(root, file.Replace('/', '\\')));
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return "只能读记忆目录里的文件。";
            }
            catch { return "路径不对。"; }
            if (!File.Exists(full)) return "没有这个文件：" + file;
            try
            {
                string[] lines = File.ReadAllLines(full, Encoding.UTF8);
                if (offset < 1) offset = 1;
                StringBuilder sb = new StringBuilder();
                int end = Math.Min(lines.Length, offset - 1 + 80);
                for (int i = offset - 1; i < end; i++) sb.AppendLine(lines[i]);
                string text = sb.ToString().Trim();
                if (text == "") return "(这一页是空的)";
                if (text.Length > 5000) text = text.Substring(0, 5000) + "\n…（后面的先不看了）";
                return text;
            }
            catch (Exception ex) { return "读不了：" + ex.Message; }
        }

        static string ToolDiaryWrite(string text)
        {
            if (text == null || text.Trim() == "") return "没写内容。";
            try
            {
                string dir = Path.Combine(memoryDir, "diary");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd") + ".md");
                string block = "## " + DateTime.Now.ToString("HH:mm") + "\n\n" + text.Trim() + "\n\n";
                if (!File.Exists(file))
                    File.WriteAllText(file, "# " + DateTime.Now.ToString("yyyy年M月d日") + "\n\n" + block, utf8NoBom);
                else
                    File.AppendAllText(file, block, utf8NoBom);
                RebuildIndex();
                return "写好了，" + DateTime.Now.ToString("HH:mm") + " 这一条记在今天的日记里。";
            }
            catch (Exception ex) { return "写不进去：" + ex.Message; }
        }

        // ---- 每天自动整理一篇日记 ----
        static void MaybeAutoDiary()
        {
            if (apiKey == "" || personaText == "") return;
            DateTime now = DateTime.Now;
            string today = now.ToString("yyyy-MM-dd");
            if (now.Hour >= 23
                && !File.Exists(Path.Combine(memoryDir, "diary", today + ".md"))
                && File.Exists(Path.Combine(logDir, today + ".md")))
            {
                DiaryFromLog(today);
                return;
            }
            string ymd = now.AddDays(-1).ToString("yyyy-MM-dd");
            if (!File.Exists(Path.Combine(memoryDir, "diary", ymd + ".md"))
                && File.Exists(Path.Combine(logDir, ymd + ".md")))
                DiaryFromLog(ymd);
        }

        static void DiaryFromLog(string date)
        {
            try
            {
                string logFile = Path.Combine(logDir, date + ".md");
                if (!File.Exists(logFile)) return;
                string[] lines = File.ReadAllLines(logFile, Encoding.UTF8);
                int from = Math.Max(0, lines.Length - 120);
                StringBuilder raw = new StringBuilder();
                for (int i = from; i < lines.Length; i++) raw.AppendLine(lines[i]);
                string text = raw.ToString();
                if (text.Length > 7000) text = text.Substring(text.Length - 7000);

                List<Dictionary<string, object>> msgs = new List<Dictionary<string, object>>();
                Dictionary<string, object> sys = new Dictionary<string, object>();
                sys["role"] = "system";
                sys["content"] = personaText
                    + "\n\n【任务】把下面这一天的聊天写成一篇日记，第一人称，写具体：聊了什么、你当时怎么想、答应了什么。"
                    + "三百字以内，只输出日记正文，不要标题，不要解释。";
                msgs.Add(sys);
                Dictionary<string, object> u = new Dictionary<string, object>();
                u["role"] = "user";
                u["content"] = "这是 " + date + " 的聊天记录：\n" + text;
                msgs.Add(u);

                string content, error;
                if (!AskModel(msgs, false, out content, out error)) return;
                content = content == null ? "" : content.Trim();
                if (content == "" || content.StartsWith("⚠️")) return;

                string dir = Path.Combine(memoryDir, "diary");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, date + ".md");
                if (File.Exists(file)) return;
                File.WriteAllText(file,
                    "# " + date + "\n\n## 自动整理 · " + DateTime.Now.ToString("HH:mm") + "\n\n" + content + "\n",
                    utf8NoBom);
                RebuildIndex();
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 写好了 " + date + " 的日记");
            }
            catch (Exception ex) { Console.WriteLine("写日记失败：" + ex.Message); }
        }

        // ---- 每周把日记归纳进长期记忆 ----
        static void LoadConsolidateDate()
        {
            try
            {
                string p = Path.Combine(memoryDir, "consolidate.txt");
                if (!File.Exists(p)) return;
                DateTime d;
                if (DateTime.TryParse(File.ReadAllText(p, Encoding.UTF8).Trim(), out d)) lastConsolidate = d.Date;
            }
            catch { }
        }

        static void SaveConsolidateDate()
        {
            try
            {
                Directory.CreateDirectory(memoryDir);
                File.WriteAllText(Path.Combine(memoryDir, "consolidate.txt"),
                    lastConsolidate.ToString("yyyy-MM-dd"), utf8NoBom);
            }
            catch { }
        }

        static bool NeedsConsolidate()
        {
            if (lastConsolidate != DateTime.MinValue && (DateTime.Now.Date - lastConsolidate.Date).TotalDays < 7) return false;
            string[] files = SafeFiles(Path.Combine(memoryDir, "diary"), "*.md");
            for (int i = 0; i < files.Length; i++)
            {
                DateTime d;
                if (!DateTime.TryParse(Path.GetFileNameWithoutExtension(files[i]), out d)) continue;
                if (lastConsolidate == DateTime.MinValue || d.Date > lastConsolidate.Date) return true;
            }
            return false;
        }

        static void MaybeConsolidate()
        {
            if (apiKey == "" || personaText == "") return;
            if (!NeedsConsolidate()) return;
            ConsolidateMemory(false);
        }

        // 把上次归纳之后的新日记读进来，让模型合并进长期记忆（旧的会备份到 memory\history\）
        static bool ConsolidateMemory(bool force)
        {
            if (apiKey == "" || personaText == "") return false;
            if (!force && !NeedsConsolidate()) return false;
            try
            {
                string ltPath = Path.Combine(memoryDir, "long-term.md");
                if (!File.Exists(ltPath)) return false;
                string current = File.ReadAllText(ltPath, Encoding.UTF8);

                List<string> picked = new List<string>();
                string[] files = SafeFiles(Path.Combine(memoryDir, "diary"), "*.md");
                Array.Sort(files);
                Array.Reverse(files);
                for (int i = 0; i < files.Length && picked.Count < 14; i++)
                {
                    DateTime d;
                    if (!DateTime.TryParse(Path.GetFileNameWithoutExtension(files[i]), out d)) continue;
                    if (lastConsolidate != DateTime.MinValue && d.Date <= lastConsolidate.Date) continue;
                    picked.Add("### " + d.ToString("yyyy-MM-dd") + "\n" + Clip(File.ReadAllText(files[i], Encoding.UTF8), 1500));
                }
                if (picked.Count == 0) return false;

                List<Dictionary<string, object>> msgs = new List<Dictionary<string, object>>();
                Dictionary<string, object> sys = new Dictionary<string, object>();
                sys["role"] = "system";
                sys["content"] = personaText
                    + "\n\n【任务】把这段日子的日记归纳进长期记忆。\n"
                    + "规则：\n"
                    + "- 长期记忆只放稳定的东西：她是谁、他是谁、约定、雷区、偏好、正在做的事。\n"
                    + "- 一次性的细节和过时的内容删掉，新的稳定事实补进去。\n"
                    + "- 保留原来的小标题结构（## 我是谁 / ## 他 / ## 我们之间 / ## 说话），可以增删条目。\n"
                    + "- 文中的「我」是角色自己，「他」是对方；不要改错主语，不要把「我」的事写成「他」的事。\n"
                    + "- 一行一条，不要写日期，不要解释，不要用代码块。\n"
                    + "- 直接输出完整的长期记忆全文。";
                msgs.Add(sys);

                Dictionary<string, object> u = new Dictionary<string, object>();
                u["role"] = "user";
                u["content"] = "【现在的长期记忆】\n" + Clip(current, 3000)
                    + "\n\n【最近这些天的日记】\n" + string.Join("\n", picked.ToArray());
                msgs.Add(u);

                string content, error;
                if (!AskModel(msgs, false, out content, out error))
                {
                    Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 归纳长期记忆失败：" + Clip(error, 80));
                    return false;
                }
                content = content == null ? "" : content.Trim();
                if (content.StartsWith("```"))
                {
                    int nl = content.IndexOf('\n');
                    if (nl > 0) content = content.Substring(nl + 1);
                    if (content.EndsWith("```")) content = content.Substring(0, content.Length - 3);
                    content = content.Trim();
                }
                if (content.Length < 100 || content.Length > 8000)
                {
                    Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 归纳结果长度异常，已放弃（" + content.Length + " 字）");
                    return false;
                }

                string histDir = Path.Combine(memoryDir, "history");
                Directory.CreateDirectory(histDir);
                File.WriteAllText(Path.Combine(histDir, "long-term-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".md"), current, utf8NoBom);
                File.WriteAllText(ltPath, content + "\n", utf8NoBom);
                lastConsolidate = DateTime.Now.Date;
                SaveConsolidateDate();
                LoadPersona();
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 长期记忆已归纳（" + picked.Count + " 篇日记）");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("归纳长期记忆出错：" + ex.Message);
                return false;
            }
        }

        // ---- 定时维护：备份 + 日记 ----
        static void MaintenanceTick()
        {
            DateTime now = DateTime.Now;
            if (lastMaintenance != DateTime.MinValue && (now - lastMaintenance).TotalMinutes < 30) return;
            lastMaintenance = now;
            BackupMemory();
            MaybeAutoDiary();
            MaybeConsolidate();
        }

        static void BackupMemory()
        {
            try
            {
                if (backupRoot == "") return;
                string dir = Path.Combine(backupRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(dir);
                CopyDir(memoryDir, Path.Combine(dir, "memory"));
                CopyDir(logDir, Path.Combine(dir, "logs"));
                CopyDir(stickerDir, Path.Combine(dir, "stickers"));
                CopyIfExists(Path.Combine(baseDir, "chat_history.json"), Path.Combine(dir, "chat_history.json"));
                CopyIfExists(Path.Combine(baseDir, "state.json"), Path.Combine(dir, "state.json"));

                string[] dirs = Directory.GetDirectories(backupRoot);
                Array.Sort(dirs);
                for (int i = 0; i < dirs.Length - 20; i++)
                {
                    try { Directory.Delete(dirs[i], true); } catch { }
                }
            }
            catch (Exception ex) { Console.WriteLine("备份失败：" + ex.Message); }
        }

        static void CopyDir(string from, string to)
        {
            try
            {
                if (from == "" || !Directory.Exists(from)) return;
                Directory.CreateDirectory(to);
                foreach (string f in Directory.GetFiles(from))
                    File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
                foreach (string d in Directory.GetDirectories(from))
                    CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
            }
            catch { }
        }

        static void CopyIfExists(string from, string to)
        {
            try { if (File.Exists(from)) File.Copy(from, to, true); } catch { }
        }

        // ---- 表情包 ----
        static string[] StickerNames()
        {
            try
            {
                if (stickerDir == "" || !Directory.Exists(stickerDir)) return new string[0];
                string[] files = Directory.GetFiles(stickerDir);
                List<string> names = new List<string>();
                for (int i = 0; i < files.Length; i++)
                {
                    string ext = Path.GetExtension(files[i]).ToLower();
                    if (ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".gif" || ext == ".webp")
                        names.Add(Path.GetFileNameWithoutExtension(files[i]));
                }
                names.Sort();
                return names.ToArray();
            }
            catch { return new string[0]; }
        }

        static string SanitizeName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            StringBuilder sb = new StringBuilder();
            foreach (char ch in name)
                if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == ' ') sb.Append(ch);
            string s = sb.ToString().Trim();
            if (s.Length > 40) s = s.Substring(0, 40);
            return s;
        }

        static string ContentTypeFor(string file)
        {
            string ext = Path.GetExtension(file).ToLower();
            if (ext == ".png") return "image/png";
            if (ext == ".gif") return "image/gif";
            if (ext == ".webp") return "image/webp";
            return "image/jpeg";
        }

        static string SniffExt(byte[] d)
        {
            if (d.Length > 8 && d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47) return ".png";
            if (d.Length > 3 && d[0] == 0xFF && d[1] == 0xD8) return ".jpg";
            if (d.Length > 6 && d[0] == 0x47 && d[1] == 0x49 && d[2] == 0x46) return ".gif";
            if (d.Length > 12 && d[0] == 0x52 && d[1] == 0x49 && d[2] == 0x46 && d[3] == 0x46
                && d[8] == 0x57 && d[9] == 0x45 && d[10] == 0x42 && d[11] == 0x50) return ".webp";
            return ".png";
        }

        static string FindSticker(string name)
        {
            try
            {
                string nm = SanitizeName(name);
                if (nm == "") return null;
                string[] exts = new string[] { ".png", ".jpg", ".jpeg", ".gif", ".webp" };
                for (int i = 0; i < exts.Length; i++)
                {
                    string f = Path.Combine(stickerDir, nm + exts[i]);
                    if (File.Exists(f)) return f;
                }
            }
            catch { }
            return null;
        }

        static HttpResult StickerGet(string name)
        {
            HttpResult r = new HttpResult();
            string file = FindSticker(name);
            if (file == null) { r.Code = 404; r.Body = "没有这张表情包"; return r; }
            try
            {
                r.ContentType = ContentTypeFor(file);
                r.Raw = File.ReadAllBytes(file);
                return r;
            }
            catch { r.Code = 404; r.Body = "读不出来"; return r; }
        }

        static HttpResult StickerPost(string name, byte[] data)
        {
            HttpResult r = new HttpResult();
            if (data == null || data.Length == 0) { r.Code = 400; r.Body = "{\"ok\":false,\"err\":\"empty\"}"; return r; }
            if (data.Length > 4 * 1024 * 1024) { r.Code = 413; r.Body = "{\"ok\":false,\"err\":\"too large\"}"; return r; }
            try
            {
                string raw = name == null ? "" : name;
                string nm = SanitizeName(Path.GetFileNameWithoutExtension(raw));
                if (nm == "") nm = "sticker_" + DateTime.Now.ToString("HHmmss");
                string ext = Path.GetExtension(raw).ToLower();
                if (ext != ".png" && ext != ".jpg" && ext != ".jpeg" && ext != ".gif" && ext != ".webp") ext = SniffExt(data);
                Directory.CreateDirectory(stickerDir);
                File.WriteAllBytes(Path.Combine(stickerDir, nm + ext), data);
                r.Body = "{\"ok\":true,\"name\":" + js.Serialize(nm) + "}";
            }
            catch (Exception ex)
            {
                r.Code = 500;
                r.Body = "{\"ok\":false,\"err\":" + js.Serialize(ex.Message) + "}";
            }
            return r;
        }

        // ---- 人设：名字 / 介绍 / 头像，都能在网页里改 ----
        static string AvatarPath()
        {
            string[] exts = new string[] { ".jpg", ".jpeg", ".png", ".webp", ".gif" };
            for (int i = 0; i < exts.Length; i++)
            {
                string f = Path.Combine(personaDir, "avatar" + exts[i]);
                if (File.Exists(f)) return f;
            }
            return null;
        }

        // 把数据根目录改到别处：路径留空 = 回到程序所在目录；换新位置时会把现有 persona 复制过去
        static HttpResult SetDataDir(string path)
        {
            HttpResult r = new HttpResult();
            try
            {
                string p = path == null ? "" : path.Trim().Trim('"');
                if (p == "")
                {
                    lock (lockObj) { dataDir = ""; SaveConfig(); }
                    r.Body = "{\"ok\":true,\"dataDir\":" + js.Serialize(DataRoot()) + ",\"restart\":true}";
                    return r;
                }
                if (!Path.IsPathRooted(p)) p = Path.Combine(baseDir, p);
                p = Path.GetFullPath(p);
                Directory.CreateDirectory(p);
                string probe = Path.Combine(p, ".write-test");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);

                string targetPersona = Path.Combine(p, "persona");
                if (!Directory.Exists(targetPersona) && Directory.Exists(personaDir))
                    CopyDir(personaDir, targetPersona);

                lock (lockObj) { dataDir = p; SaveConfig(); }
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 数据目录改为 " + p + "（重启后生效）");
                r.Body = "{\"ok\":true,\"dataDir\":" + js.Serialize(p) + ",\"restart\":true}";
            }
            catch (Exception ex)
            {
                r.Code = 400;
                r.Body = "{\"ok\":false,\"err\":" + js.Serialize(ex.Message) + "}";
            }
            return r;
        }

        static HttpResult PersonaGet()
        {
            HttpResult r = new HttpResult();
            string intro = "";
            try
            {
                string f = Path.Combine(personaDir, "persona.md");
                if (File.Exists(f)) intro = File.ReadAllText(f, Encoding.UTF8);
            }
            catch { }
            r.Body = "{\"name\":" + js.Serialize(botName)
                   + ",\"intro\":" + js.Serialize(intro)
                   + ",\"hasAvatar\":" + Bool(AvatarPath() != null) + "}";
            return r;
        }

        static HttpResult PersonaPost(string name, string intro)
        {
            HttpResult r = new HttpResult();
            try
            {
                Directory.CreateDirectory(personaDir);
                if (intro != null)
                {
                    string t = intro.Trim();
                    if (t.Length > 4000) t = t.Substring(0, 4000);
                    File.WriteAllText(Path.Combine(personaDir, "persona.md"), t + "\n", utf8NoBom);
                }
                if (name != null && name.Trim() != "")
                {
                    string bn = name.Trim();
                    if (bn.Length > 20) bn = bn.Substring(0, 20);
                    lock (lockObj) { botName = bn; SaveConfig(); }
                }
                LoadPersona();
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 人设已更新（" + botName + "）");
                r.Body = "{\"ok\":true,\"name\":" + js.Serialize(botName)
                       + ",\"intro\":" + js.Serialize(intro == null ? "" : intro.Trim()) + "}";
            }
            catch (Exception ex)
            {
                r.Code = 500;
                r.Body = "{\"ok\":false,\"err\":" + js.Serialize(ex.Message) + "}";
            }
            return r;
        }

        static HttpResult AvatarGet()
        {
            HttpResult r = new HttpResult();
            string f = AvatarPath();
            if (f == null) { r.Code = 404; r.Body = "no avatar"; return r; }
            try
            {
                r.ContentType = ContentTypeFor(f);
                r.Raw = File.ReadAllBytes(f);
                return r;
            }
            catch { r.Code = 404; r.Body = "no avatar"; return r; }
        }

        static HttpResult AvatarPost(byte[] data)
        {
            HttpResult r = new HttpResult();
            if (data == null || data.Length == 0) { r.Code = 400; r.Body = "{\"ok\":false,\"err\":\"empty\"}"; return r; }
            if (data.Length > 4 * 1024 * 1024) { r.Code = 413; r.Body = "{\"ok\":false,\"err\":\"too large\"}"; return r; }
            try
            {
                Directory.CreateDirectory(personaDir);
                string ext = SniffExt(data);
                string[] olds = new string[] { ".jpg", ".jpeg", ".png", ".webp", ".gif" };
                for (int i = 0; i < olds.Length; i++)
                {
                    string f = Path.Combine(personaDir, "avatar" + olds[i]);
                    try { if (File.Exists(f)) File.Delete(f); } catch { }
                }
                File.WriteAllBytes(Path.Combine(personaDir, "avatar" + ext), data);
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 头像已更新");
                r.Body = "{\"ok\":true}";
            }
            catch (Exception ex)
            {
                r.Code = 500;
                r.Body = "{\"ok\":false,\"err\":" + js.Serialize(ex.Message) + "}";
            }
            return r;
        }

        // 静态图片（头像、PWA 图标）放在 persona 目录，只放行图片扩展名
        static string SafeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            StringBuilder sb = new StringBuilder();
            foreach (char ch in name)
                if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.' || ch == ' ') sb.Append(ch);
            string s = sb.ToString().Trim();
            if (s.Length > 60) s = s.Substring(0, 60);
            return s;
        }

        static HttpResult AssetGet(string name)
        {
            HttpResult r = new HttpResult();
            try
            {
                string nm = SafeFileName(Path.GetFileName(name == null ? "" : name));
                if (nm == "") { r.Code = 404; r.Body = "no file"; return r; }
                string ext = Path.GetExtension(nm).ToLower();
                if (ext != ".png" && ext != ".jpg" && ext != ".jpeg" && ext != ".webp" && ext != ".gif")
                {
                    r.Code = 403;
                    r.Body = "not an image";
                    return r;
                }
                string file = Path.Combine(personaDir, nm);
                if (!File.Exists(file)) { r.Code = 404; r.Body = "not found"; return r; }
                r.ContentType = ContentTypeFor(file);
                r.Raw = File.ReadAllBytes(file);
                return r;
            }
            catch { r.Code = 404; r.Body = "not found"; return r; }
        }

        static string ManifestJson()
        {
            string n = js.Serialize(botName);
            return "{\"name\":" + n + ",\"short_name\":" + n + ",\"start_url\":\"/\",\"scope\":\"/\","
                 + "\"display\":\"standalone\",\"orientation\":\"portrait\","
                 + "\"background_color\":\"#0b0f16\",\"theme_color\":\"#0b0f16\","
                 + "\"icons\":["
                 + "{\"src\":\"/api/asset?f=icon-192.png\",\"sizes\":\"192x192\",\"type\":\"image/png\",\"purpose\":\"any\"},"
                 + "{\"src\":\"/api/asset?f=icon-512.png\",\"sizes\":\"512x512\",\"type\":\"image/png\",\"purpose\":\"any\"}]}";
        }

        // 组装发给模型的历史。
        // 注意：以 ⚠️ 开头的 assistant 消息是我们自己的报错提示，绝不能回灌给模型，
        // 否则模型会照着那个格式继续"演"报错（2026-11-30 实测踩过这个坑：
        // 换好 Key 后模型仍然复读 401，还自己编了一个 request_id）。
        static List<Dictionary<string, object>> BuildContext(long triggerId, out int revAtStart, out string userText)
        {
            revAtStart = 0;
            userText = "";
            List<Dictionary<string, object>> ctx = new List<Dictionary<string, object>>();
            lock (lockObj)
            {
                revAtStart = rev;
                int idx = -1;
                for (int i = history.Count - 1; i >= 0; i--)
                    if (history[i].id == triggerId) { idx = i; break; }
                if (idx < 0) return null;                  // 已被清空或裁剪，不再回复
                userText = history[idx].text;
                int from = Math.Max(0, idx + 1 - CTX_MAX);
                for (int i = from; i <= idx; i++)
                {
                    if (history[i].role != "user" && IsErrorNote(history[i].text)) continue;
                    Dictionary<string, object> mm = new Dictionary<string, object>();
                    mm["role"] = history[i].role == "user" ? "user" : "assistant";
                    mm["content"] = history[i].text;
                    ctx.Add(mm);
                }
            }
            return ctx;
        }

        static bool IsErrorNote(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return text.StartsWith("⚠️", StringComparison.Ordinal);
        }

        // 清空后迟到的回复直接丢弃，避免出现"孤零零的 AI 消息"
        static void AppendReply(int revAtStart, string text)
        {
            lock (lockObj)
            {
                if (rev != revAtStart)
                {
                    Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 记录已被清空，丢弃迟到的回复");
                    return;
                }
                AddMsgLocked("assistant", text);
            }
        }

        static string ExtractContent(string resp)
        {
            object o = js.DeserializeObject(resp);
            Dictionary<string, object> root = o as Dictionary<string, object>;
            if (root == null) return "";
            object choicesObj;
            if (!root.TryGetValue("choices", out choicesObj)) return "";
            object[] arr = choicesObj as object[];
            if (arr == null || arr.Length == 0) return "";
            Dictionary<string, object> ch = arr[0] as Dictionary<string, object>;
            if (ch == null) return "";
            object msgObj;
            if (!ch.TryGetValue("message", out msgObj)) return "";
            Dictionary<string, object> msg = msgObj as Dictionary<string, object>;
            if (msg == null) return "";
            object c;
            if (!msg.TryGetValue("content", out c)) return "";
            return c == null ? "" : Convert.ToString(c);
        }

        static string ErrorText(Exception ex)
        {
            WebException we = ex as WebException;
            if (we == null) return "⚠️ 调用 DeepSeek 失败：" + ex.Message;

            int code = 0;
            string body = "";
            HttpWebResponse hr = we.Response as HttpWebResponse;
            if (hr != null)
            {
                try { code = (int)hr.StatusCode; } catch { }
                try
                {
                    using (StreamReader sr = new StreamReader(hr.GetResponseStream(), Encoding.UTF8))
                        body = sr.ReadToEnd();
                }
                catch { }
            }

            string hint;
            if (code == 401) hint = "API Key 无效或已失效，请在 [设置] 里重新粘贴。";
            else if (code == 402) hint = "账户余额不足，请到 platform.deepseek.com 充值。";
            else if (code == 429) hint = "请求过于频繁，请稍后再试。";
            else if (code == 400) hint = "请求被拒绝：模型名不正确或参数不合法。";
            else if (code >= 500) hint = "DeepSeek 服务端错误，请稍后重试。";
            else if (we.Status == WebExceptionStatus.Timeout) hint = "请求超时（推理模型可能较慢），请稍后重试。";
            else if (we.Status == WebExceptionStatus.NameResolutionFailure
                  || we.Status == WebExceptionStatus.ConnectFailure
                  || we.Status == WebExceptionStatus.ProxyNameResolutionFailure) hint = "无法连接 api.deepseek.com，请检查这台电脑的网络。";
            else hint = "网络异常：" + we.Status;

            string codeText = code > 0 ? code.ToString() : we.Status.ToString();
            return "⚠️ 调用 DeepSeek 失败（" + codeText + "）：" + hint + (body == "" ? "" : "\n" + Clip(body, 500));
        }

        static string Clip(string s, int n)
        {
            if (s == null) return "";
            return s.Length > n ? s.Substring(0, n) + "…" : s;
        }

        static string Bool(bool b) { return b ? "true" : "false"; }

        static void PersistHistory()
        {
            try { WriteAtomic(Path.Combine(baseDir, "chat_history.json"), js.Serialize(history)); }
            catch (Exception ex) { Console.WriteLine("历史保存失败: " + ex.Message); }
        }

        static void SaveState()
        {
            try
            {
                Dictionary<string, object> st = new Dictionary<string, object>();
                st["rev"] = rev;
                st["nextId"] = nextId;
                WriteAtomic(Path.Combine(baseDir, "state.json"), js.Serialize(st));
            }
            catch (Exception ex) { Console.WriteLine("状态保存失败: " + ex.Message); }
        }

        // 先写临时文件再替换，避免断电/崩溃留下半截 JSON
        static void WriteAtomic(string path, string content)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, Encoding.UTF8);
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch
            {
                File.Copy(tmp, path, true);
                try { File.Delete(tmp); } catch { }
            }
        }

        static void LoadHistory()
        {
            string p = Path.Combine(baseDir, "chat_history.json");
            history = new List<Msg>();
            if (!File.Exists(p)) return;
            try
            {
                List<Msg> loaded = js.Deserialize<List<Msg>>(File.ReadAllText(p, Encoding.UTF8));
                if (loaded != null) history = loaded;
            }
            catch
            {
                Console.WriteLine("聊天记录读取失败，已按空记录启动（原文件未改动）");
                history = new List<Msg>();
            }
            long maxId = 0;
            foreach (Msg m in history) if (m.id > maxId) maxId = m.id;
            if (maxId >= nextId) nextId = maxId + 1;   // state.json 丢失也能保证 id 不重复
        }

        static void LoadState()
        {
            string p = Path.Combine(baseDir, "state.json");
            if (!File.Exists(p)) return;
            try
            {
                Dictionary<string, object> st = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(p, Encoding.UTF8));
                if (st != null)
                {
                    object v;
                    if (st.TryGetValue("rev", out v) && v != null) rev = Convert.ToInt32(v);
                    if (st.TryGetValue("nextId", out v) && v != null) nextId = Convert.ToInt64(v);
                }
            }
            catch { }
            if (rev < 0) rev = 0;
            if (nextId < 1) nextId = 1;
        }

        static void SaveConfig()
        {
            Dictionary<string, object> cfg = new Dictionary<string, object>();
            cfg["key"] = apiKey;
            cfg["model"] = model;
            cfg["botName"] = botName;
            cfg["userName"] = userName;
            cfg["dataDir"] = dataDir;
            cfg["proactive"] = proactive;
            cfg["idleMin"] = idleMin;
            cfg["gapMin"] = gapMin;
            cfg["maxPerDay"] = maxPerDay;
            cfg["quietFrom"] = quietFrom;
            cfg["quietTo"] = quietTo;
            try { WriteAtomic(Path.Combine(baseDir, "config.json"), js.Serialize(cfg)); }
            catch (Exception ex) { Console.WriteLine("配置保存失败: " + ex.Message); }
        }

        static void LoadConfig()
        {
            string p = Path.Combine(baseDir, "config.json");
            if (!File.Exists(p)) return;
            try
            {
                Dictionary<string, object> cfg = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(p, Encoding.UTF8));
                if (cfg != null)
                {
                    object v;
                    if (cfg.TryGetValue("key", out v) && v != null) apiKey = Convert.ToString(v);
                    if (cfg.TryGetValue("model", out v) && v != null && Convert.ToString(v) != "") model = Convert.ToString(v);
                    if (cfg.TryGetValue("botName", out v) && v != null && Convert.ToString(v).Trim() != "") botName = Convert.ToString(v).Trim();
                    if (cfg.TryGetValue("userName", out v) && v != null && Convert.ToString(v).Trim() != "") userName = Convert.ToString(v).Trim();
                    if (cfg.TryGetValue("dataDir", out v) && v != null) dataDir = Convert.ToString(v).Trim();
                    if (cfg.TryGetValue("proactive", out v) && v != null) proactive = Convert.ToBoolean(v);
                    if (cfg.TryGetValue("idleMin", out v) && v != null) idleMin = Convert.ToInt32(v);
                    if (cfg.TryGetValue("gapMin", out v) && v != null) gapMin = Convert.ToInt32(v);
                    if (cfg.TryGetValue("maxPerDay", out v) && v != null) maxPerDay = Convert.ToInt32(v);
                    if (cfg.TryGetValue("quietFrom", out v) && v != null && Convert.ToString(v) != "") quietFrom = Convert.ToString(v);
                    if (cfg.TryGetValue("quietTo", out v) && v != null && Convert.ToString(v) != "") quietTo = Convert.ToString(v);
                }
            }
            catch { }
            if (idleMin < 1 || idleMin > 720) idleMin = 15;
            if (gapMin < 1 || gapMin > 1440) gapMin = 90;
            if (maxPerDay < 0 || maxPerDay > 50) maxPerDay = 6;
        }

        // 人设与记忆：persona\persona.md + facts.md + memory\long-term.md + memory\today.md
        static void LoadPersona()
        {
            personaDir = Path.Combine(baseDir, "persona");
            StringBuilder sb = new StringBuilder();
            AppendFileIfExists(sb, Path.Combine(personaDir, "persona.md"));
            AppendFileIfExists(sb, Path.Combine(personaDir, "facts.md"));
            AppendFileIfExists(sb, Path.Combine(personaDir, "memory", "long-term.md"));
            AppendFileIfExists(sb, Path.Combine(personaDir, "memory", "today.md"));
            personaText = sb.ToString().Trim();
        }

        static void AppendFileIfExists(StringBuilder sb, string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                string t = File.ReadAllText(path, Encoding.UTF8).Trim();
                if (t == "") return;
                if (sb.Length > 0) sb.AppendLine().AppendLine("---");
                sb.AppendLine(t);
            }
            catch { }
        }

        // 优先返回有默认网关的网卡地址，避免 VMware/Hyper-V 虚拟网卡抢在前面
        static string GetLocalIP()
        {
            try
            {
                List<string> withGw = new List<string>();
                List<string> others = new List<string>();
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    IPInterfaceProperties props = ni.GetIPProperties();
                    bool hasGw = false;
                    foreach (GatewayIPAddressInformation g in props.GatewayAddresses)
                        if (g.Address != null && g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) hasGw = true;

                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(ua.Address)) continue;
                        string s = ua.Address.ToString();
                        if (s.StartsWith("169.254.")) continue;
                        if (hasGw) withGw.Add(s); else others.Add(s);
                    }
                }
                if (withGw.Count > 0) return withGw[0];
                if (others.Count > 0) return others[0];
            }
            catch { }
            try
            {
                IPAddress[] ips = Dns.GetHostAddresses(Dns.GetHostName());
                foreach (IPAddress ip in ips)
                    if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip)) return ip.ToString();
            }
            catch { }
            return "";
        }

        static void WriteText(HttpListenerResponse res, int code, string ctype, string content)
        {
            byte[] b = Encoding.UTF8.GetBytes(content);
            res.StatusCode = code;
            res.ContentType = ctype;
            res.ContentLength64 = b.Length;
            try { res.Headers["Cache-Control"] = "no-store"; } catch { }
            try { res.Headers["X-Content-Type-Options"] = "nosniff"; } catch { }
            try { res.OutputStream.Write(b, 0, b.Length); }
            finally { try { res.OutputStream.Close(); } catch { } }
        }

        static void WriteRaw(HttpListenerResponse res, int code, string ctype, byte[] data)
        {
            res.StatusCode = code;
            res.ContentType = ctype;
            res.ContentLength64 = data.Length;
            try { res.Headers["Cache-Control"] = "no-store"; } catch { }
            try { res.Headers["X-Content-Type-Options"] = "nosniff"; } catch { }
            try { res.OutputStream.Write(data, 0, data.Length); }
            finally { try { res.OutputStream.Close(); } catch { } }
        }

        // 页面以嵌入资源方式打包，仍是单 EXE
        static string Page()
        {
            if (pageCache != null) return pageCache;
            try
            {
                Assembly asm = typeof(Program).Assembly;
                foreach (string n in asm.GetManifestResourceNames())
                {
                    if (n.EndsWith("page.html", StringComparison.OrdinalIgnoreCase))
                    {
                        using (Stream s = asm.GetManifestResourceStream(n))
                        using (StreamReader sr = new StreamReader(s, Encoding.UTF8))
                            pageCache = sr.ReadToEnd();
                        break;
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine("页面资源读取失败: " + ex.Message); }
            if (pageCache == null)
                pageCache = "<!DOCTYPE html><meta charset='utf-8'><body style='background:#111;color:#eee;font-family:sans-serif;padding:24px'>"
                    + "<h3>页面资源缺失</h3><p>请用 build.ps1 重新编译（需要 /resource:page.html）。</p></body>";
            return pageCache;
        }
    }
}
