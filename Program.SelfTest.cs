// 内置自检：DeepSeekChatServer.exe --selftest [工作目录]
//
// 直接调用 Route()（不经过 HttpListener），因此不需要端口、不需要网络、不需要 API Key，
// 就能验证：中文编码、消息 id 单调递增、清空后另一端的 rev 复位、重启后 id 不清零、
// 长消息、模型切换、配置持久化等全部关键行为。
//
// 退出码 0 = 全部通过，1 = 有失败项。
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace DeepSeekChat
{
    public partial class Program
    {
        static int stPass = 0;
        static int stFail = 0;

        static void T(string name, bool ok, string detail)
        {
            if (ok)
            {
                stPass++;
                Console.WriteLine("[PASS] " + name);
            }
            else
            {
                stFail++;
                Console.WriteLine("[FAIL] " + name + "   " + detail);
            }
        }

        static Dictionary<string, object> J(string json)
        {
            object o = js.DeserializeObject(json);
            return o as Dictionary<string, object>;
        }

        static object F(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null) return null;
            if (!d.TryGetValue(key, out v)) return null;
            return v;
        }

        static bool B(Dictionary<string, object> d, string key)
        {
            object v = F(d, key);
            return v is bool && (bool)v;
        }

        static int I(Dictionary<string, object> d, string key)
        {
            object v = F(d, key);
            return v == null ? 0 : Convert.ToInt32(v);
        }

        static long L(Dictionary<string, object> d, string key)
        {
            object v = F(d, key);
            return v == null ? 0 : Convert.ToInt64(v);
        }

        static string S(Dictionary<string, object> d, string key)
        {
            object v = F(d, key);
            return v == null ? "" : Convert.ToString(v);
        }

        static object[] A(Dictionary<string, object> d, string key)
        {
            return F(d, key) as object[];
        }

        // 轮询等待 assistant 回复（后台回复线程是异步的）
        static bool WaitReply(long afterId, int timeoutMs, out string text)
        {
            text = "";
            int waited = 0;
            while (waited < timeoutMs)
            {
                Dictionary<string, object> d = J(Route("GET", "/api/poll?after=" + afterId + "&rev=-1", "").Body);
                object[] msgs = A(d, "msgs");
                if (msgs != null)
                {
                    for (int i = 0; i < msgs.Length; i++)
                    {
                        Dictionary<string, object> m = msgs[i] as Dictionary<string, object>;
                        if (m != null && S(m, "role") == "assistant")
                        {
                            text = S(m, "text");
                            return true;
                        }
                    }
                }
                Thread.Sleep(50);
                waited += 50;
            }
            return false;
        }

        static int RunSelfTest(string dir)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }

            if (string.IsNullOrEmpty(dir))
                dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest_data");
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            Directory.CreateDirectory(dir);

            baseDir = dir;
            history = new List<Msg>();
            nextId = 1;
            rev = 0;
            apiKey = "";
            model = "deepseek-chat";

            Console.WriteLine("DeepSeek 家庭聊天服务器 v" + VERSION + " 自检");
            Console.WriteLine("工作目录: " + dir);
            Console.WriteLine();

            Thread worker = new Thread(WorkerLoop);
            worker.IsBackground = true;
            worker.Start();

            // ---- 1. 首页与初始状态 ----
            HttpResult page = Route("GET", "/", "");
            T("首页返回聊天页面", page.Code == 200 && page.Body.Contains("DeepSeek") && page.Body.Contains("/api/poll"), "code=" + page.Code);
            T("页面资源已嵌入 EXE", page.Body.Length > 3000, "len=" + page.Body.Length);

            Dictionary<string, object> st = J(Route("GET", "/api/status", "").Body);
            T("初始状态：无 Key / 默认模型 / 0 条 / rev=0",
              !B(st, "hasKey") && S(st, "model") == "deepseek-chat" && I(st, "count") == 0 && I(st, "rev") == 0,
              Route("GET", "/api/status", "").Body);
            T("初始 lastId=0", L(st, "lastId") == 0, "lastId=" + L(st, "lastId"));

            // ---- 2. 中文消息与演示回复 ----
            Dictionary<string, object> s1 = J(Route("POST", "/api/send", "你好，世界").Body);
            T("发送中文消息返回 id=1", B(s1, "ok") && L(s1, "id") == 1, "id=" + L(s1, "id"));

            string reply = "";
            bool got = WaitReply(0, 5000, out reply);
            T("演示模式自动回复", got && reply.Contains("演示模式"), reply);

            Dictionary<string, object> poll = J(Route("GET", "/api/poll?after=0&rev=0", "").Body);
            T("轮询带回 rev / lastId / reset", poll != null && F(poll, "rev") != null && F(poll, "lastId") != null && F(poll, "reset") != null, "");
            object[] pm = A(poll, "msgs");
            T("中文入库→读取一字不差", pm != null && pm.Length >= 1 && S(pm[0] as Dictionary<string, object>, "text") == "你好，世界",
              pm == null ? "null" : S(pm[0] as Dictionary<string, object>, "text"));

            // ---- 3. 4000 字长消息（v1 走 URL 可能被拒） ----
            StringBuilder lb = new StringBuilder();
            for (int i = 0; i < 2000; i++) lb.Append("家庭");   // 4000 个字符
            Dictionary<string, object> s2 = J(Route("POST", "/api/send", lb.ToString()).Body);
            T("4000 字中文消息被接受", B(s2, "ok") && L(s2, "id") == 3, "id=" + L(s2, "id"));
            WaitReply(L(s2, "id"), 5000, out reply);

            Dictionary<string, object> hist = J(Route("GET", "/api/history", "").Body);
            int maxLen = 0;
            object[] hm = A(hist, "msgs");
            if (hm != null)
            {
                for (int i = 0; i < hm.Length; i++)
                {
                    int len = S(hm[i] as Dictionary<string, object>, "text").Length;
                    if (len > maxLen) maxLen = len;
                }
            }
            T("长消息未丢字（入库正好 4000 字）", maxLen == 4000, "maxLen=" + maxLen);

            // ---- 4. 旧客户端兼容 ----
            Dictionary<string, object> legacy = J(Route("GET", "/api/poll?after=0", "").Body);
            T("不带 rev 的旧轮询不触发复位", !B(legacy, "reset"), "");

            long maxIdBefore = L(J(Route("GET", "/api/status", "").Body), "lastId");

            // ---- 5. 清空同步（修复点 1） ----
            Dictionary<string, object> clr = J(Route("POST", "/api/clear", "").Body);
            T("清空后 rev 递增", I(clr, "rev") == 1, "rev=" + I(clr, "rev"));
            T("清空后条数为 0", I(J(Route("GET", "/api/status", "").Body), "count") == 0, "");

            Dictionary<string, object> stale = J(Route("GET", "/api/poll?after=" + maxIdBefore + "&rev=0", "").Body);
            T("另一台设备的旧 rev 收到 reset=true", B(stale, "reset"), "");
            object[] sm = A(stale, "msgs");
            T("reset 时不返回旧消息", sm == null || sm.Length == 0, "");

            Dictionary<string, object> fresh = J(Route("GET", "/api/poll?after=0&rev=1", "").Body);
            T("拿到新 rev 后正常增量（不再复位）", !B(fresh, "reset"), "");

            // ---- 6. 清空后 id 继续递增 ----
            Dictionary<string, object> s3 = J(Route("POST", "/api/send", "清空后的新消息").Body);
            T("清空后新消息 id 继续递增", L(s3, "id") == maxIdBefore + 1, "id=" + L(s3, "id") + " 期望=" + (maxIdBefore + 1));
            WaitReply(L(s3, "id"), 5000, out reply);
            T("state.json 已生成", File.Exists(Path.Combine(baseDir, "state.json")), "");

            // ---- 7. 模拟重启（修复点 2） ----
            Dictionary<string, object> beforeRestart = J(Route("GET", "/api/status", "").Body);
            history = new List<Msg>();
            nextId = 1;
            rev = 0;
            apiKey = "";
            model = "deepseek-chat";
            LoadConfig();
            LoadState();
            LoadHistory();

            Dictionary<string, object> afterRestart = J(Route("GET", "/api/status", "").Body);
            T("重启后 lastId 保持", L(afterRestart, "lastId") == L(beforeRestart, "lastId"),
              "before=" + L(beforeRestart, "lastId") + " after=" + L(afterRestart, "lastId"));
            T("重启后 rev 保持", I(afterRestart, "rev") == I(beforeRestart, "rev"),
              "before=" + I(beforeRestart, "rev") + " after=" + I(afterRestart, "rev"));
            T("重启后历史条数保持", I(afterRestart, "count") == I(beforeRestart, "count"),
              "before=" + I(beforeRestart, "count") + " after=" + I(afterRestart, "count"));

            Dictionary<string, object> s4 = J(Route("POST", "/api/send", "重启之后的消息").Body);
            T("重启后 id 接着往上走（不会从 1 重来）", L(s4, "id") == L(beforeRestart, "lastId") + 1,
              "id=" + L(s4, "id") + " 期望=" + (L(beforeRestart, "lastId") + 1));
            WaitReply(L(s4, "id"), 5000, out reply);

            // ---- 8. 模型切换 ----
            Dictionary<string, object> cfg1 = J(Route("POST", "/api/config?model=deepseek-reasoner", "").Body);
            T("切换到 deepseek-reasoner", S(cfg1, "model") == "deepseek-reasoner", S(cfg1, "model"));
            T("状态接口同步模型", S(J(Route("GET", "/api/status", "").Body), "model") == "deepseek-reasoner", "");
            Route("POST", "/api/config?model=deepseek-chat", "");
            Dictionary<string, object> cfgBad = J(Route("POST", "/api/config?model=bad%22model", "").Body);
            T("非法模型名被清洗", S(cfgBad, "model") != "bad\"model", S(cfgBad, "model"));
            Route("POST", "/api/config?model=deepseek-chat", "");

            // ---- 9. API Key 保存与清除 ----
            Dictionary<string, object> cfg2 = J(Route("POST", "/api/config?key=sk-test-not-real", "").Body);
            T("保存 Key 后 hasKey=true", B(cfg2, "hasKey"), "");
            Dictionary<string, object> cfg3 = J(Route("POST", "/api/config?clearkey=1", "").Body);
            T("清除 Key 后 hasKey=false", !B(cfg3, "hasKey"), "");
            T("config.json 已落盘", File.Exists(Path.Combine(baseDir, "config.json")), "");

            // ---- 10. 边界情况 ----
            T("空消息返回 400", Route("POST", "/api/send", "").Code == 400, "");
            T("未知路径返回 404", Route("GET", "/api/nope", "").Code == 404, "");
            T("favicon 返回 204", Route("GET", "/favicon.ico", "").Code == 204, "");
            T("URL 里的旧式 text 参数仍可用", B(J(Route("POST", "/api/send?text=hi", "").Body), "ok"), "");

            // ---- 11. 报错提示不得进入模型上下文（2026-11-30 踩过的坑） ----
            AddMsg("assistant", "⚠️ 调用 DeepSeek 失败（401）：API Key 无效或已失效。");
            Dictionary<string, object> s5 = J(Route("POST", "/api/send", "报错之后再问一句").Body);
            int revCtx;
            string userCtx;
            List<Dictionary<string, object>> ctx = BuildContext(L(s5, "id"), out revCtx, out userCtx);
            bool poisoned = false;
            if (ctx != null)
            {
                for (int i = 0; i < ctx.Count; i++)
                    if (Convert.ToString(ctx[i]["content"]).StartsWith("⚠️", StringComparison.Ordinal)) poisoned = true;
            }
            T("报错提示不进入模型上下文", ctx != null && ctx.Count > 0 && !poisoned,
              ctx == null ? "ctx=null" : ("count=" + ctx.Count + " poisoned=" + poisoned));

            // ---- 12. 主动说话的配置 ----
            Dictionary<string, object> cfgP = J(Route("POST", "/api/config?proactive=0&idle=5&max=2", "").Body);
            T("主动配置可写", !B(cfgP, "proactive") && I(cfgP, "idle") == 5 && I(cfgP, "max") == 2,
              "proactive=" + B(cfgP, "proactive") + " idle=" + I(cfgP, "idle") + " max=" + I(cfgP, "max"));
            Dictionary<string, object> stP = J(Route("GET", "/api/status", "").Body);
            T("状态接口带主动配置", !B(stP, "proactive") && I(stP, "idle") == 5 && I(stP, "max") == 2, Route("GET", "/api/status", "").Body);
            Route("POST", "/api/config?proactive=1&idle=15&max=6", "");

            // ---- 13. 人设与记忆加载 ----
            InitMemoryDirs();
            string perDir = Path.Combine(baseDir, "persona");
            Directory.CreateDirectory(Path.Combine(perDir, "memory", "diary"));
            File.WriteAllText(Path.Combine(perDir, "persona.md"), "你叫小满，住在对方的电脑里。", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(perDir, "facts.md"), "生日是 3 月 2 日。", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(perDir, "memory", "long-term.md"), "对方是个程序员。", new UTF8Encoding(false));
            LoadPersona();
            T("人设与记忆能读进来", personaText.IndexOf("小满", StringComparison.Ordinal) >= 0 && personaText.IndexOf("3 月 2 日", StringComparison.Ordinal) >= 0, Clip(personaText, 50));
            T("system prompt 带人设", SystemPrompt(false, false).IndexOf("小满", StringComparison.Ordinal) >= 0, "");
            T("主动模式 prompt 有额外指令", SystemPrompt(true, false).IndexOf("主动开口", StringComparison.Ordinal) >= 0, "");

            // ---- 14. 原始聊天记录落盘 ----
            Dictionary<string, object> s6 = J(Route("POST", "/api/send", "今天有点累").Body);
            WaitReply(L(s6, "id"), 5000, out reply);
            string todayLog = Path.Combine(logDir, DateTime.Now.ToString("yyyy-MM-dd") + ".md");
            string logText = File.Exists(todayLog) ? File.ReadAllText(todayLog, Encoding.UTF8) : "";
            T("原始聊天记录按天落盘", logText.IndexOf("今天有点累", StringComparison.Ordinal) >= 0, Clip(logText, 60));

            // ---- 15. 索引与回忆工具 ----
            string diaryDir = Path.Combine(memoryDir, "diary");
            File.WriteAllText(Path.Combine(diaryDir, "2026-11-30.md"),
                "# 2026年11月30日\n\n## 20:00\n\n今天聊了很久，记住了几件事。\n", new UTF8Encoding(false));
            RebuildIndex();
            string idx = File.ReadAllText(Path.Combine(memoryDir, "index.md"), Encoding.UTF8);
            T("索引自动生成", idx.IndexOf("2026-11-30", StringComparison.Ordinal) >= 0 && idx.IndexOf("记住了几件事", StringComparison.Ordinal) >= 0, Clip(idx, 80));

            string found = ToolSearch("记住了");
            T("关键词能搜到日记", found.IndexOf("2026-11-30", StringComparison.Ordinal) >= 0, Clip(found, 80));

            string read = ToolRead("memory/diary/2026-11-30.md", 1);
            T("能读回某一天", read.IndexOf("记住了几件事", StringComparison.Ordinal) >= 0, Clip(read, 60));

            string wrote = ToolDiaryWrite("今天第一次自己写日记。");
            string todayDiary = Path.Combine(diaryDir, DateTime.Now.ToString("yyyy-MM-dd") + ".md");
            string todayDiaryText = File.Exists(todayDiary) ? File.ReadAllText(todayDiary, Encoding.UTF8) : "";
            T("日记能自己写", wrote.IndexOf("写好了", StringComparison.Ordinal) >= 0 && todayDiaryText.IndexOf("第一次自己写日记", StringComparison.Ordinal) >= 0, Clip(wrote, 40));

            string indexText = ToolIndex();
            T("目录工具列出日记", indexText.IndexOf("diary/", StringComparison.Ordinal) >= 0, Clip(indexText, 60));

            // ---- 16. 表情包 ----
            byte[] png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 0, 0, 0, 0 };
            HttpResult sp = StickerPost("测试表情.png", png);
            string[] stickerNames = StickerNames();
            T("表情包能收进来", sp.Code == 200 && Array.IndexOf(stickerNames, "测试表情") >= 0, sp.Body);
            HttpResult sg = StickerGet("测试表情");
            T("表情包能发出去", sg.Raw != null && sg.Raw.Length == png.Length && sg.ContentType == "image/png",
              "len=" + (sg.Raw == null ? 0 : sg.Raw.Length));

            // ---- 17. 备份 ----
            BackupMemory();
            string[] bdirs = Directory.GetDirectories(backupRoot);
            T("记忆会自动备份", bdirs.Length > 0 && Directory.Exists(Path.Combine(bdirs[0], "memory")), "count=" + bdirs.Length);

            // ---- 18. 长期记忆每周归纳 ----
            lastConsolidate = DateTime.MinValue;
            T("有日记且没归纳过时需要归纳", NeedsConsolidate(), "");
            lastConsolidate = DateTime.Now.Date;
            SaveConsolidateDate();
            T("刚归纳过就不重复", !NeedsConsolidate(), "");
            string consFile = Path.Combine(memoryDir, "consolidate.txt");
            string consText = File.Exists(consFile) ? File.ReadAllText(consFile, Encoding.UTF8).Trim() : "";
            T("归纳日期能记住", consText == DateTime.Now.ToString("yyyy-MM-dd"), consText);
            Dictionary<string, object> cons = J(Route("POST", "/api/consolidate", "").Body);
            T("没 Key 时不会瞎调接口", !B(cons, "ok"), Route("POST", "/api/consolidate", "").Body);

            // ---- 19. 头像 / 图标 / PWA manifest ----
            File.WriteAllBytes(Path.Combine(baseDir, "persona", "icon-192.png"), png);
            File.WriteAllBytes(Path.Combine(baseDir, "persona", "avatar.jpg"),
                new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 });
            HttpResult av = Route("GET", "/api/asset?f=avatar.jpg", "");
            T("头像能取到", av.Raw != null && av.ContentType == "image/jpeg", "code=" + av.Code + " ct=" + av.ContentType);
            T("非图片不让取", Route("GET", "/api/asset?f=人设.md", "").Code != 200, "");
            T("manifest 指向图标", Route("GET", "/manifest.webmanifest", "").Body.IndexOf("icon-192.png", StringComparison.Ordinal) >= 0, "");
            T("favicon 用图标", Route("GET", "/favicon.ico", "").Raw != null, "");

            // ---- 20. 网页里改人设：名字 / 介绍 / 头像 ----
            Dictionary<string, object> p1 = J(Route("POST", "/api/persona?name=新名字", "你叫新名字，说话慢一点。").Body);
            T("人设能保存", B(p1, "ok") && S(p1, "name") == "新名字", Route("GET", "/api/persona", "").Body);
            Dictionary<string, object> p2 = J(Route("GET", "/api/persona", "").Body);
            T("人设能读回", S(p2, "intro").IndexOf("说话慢一点", StringComparison.Ordinal) >= 0, Clip(S(p2, "intro"), 40));
            T("改完名字立即生效", botName == "新名字" && personaText.IndexOf("新名字", StringComparison.Ordinal) >= 0, botName);

            HttpResult ap = Route("POST", "/api/avatar", "", png);
            HttpResult ag = Route("GET", "/api/avatar", "");
            T("头像能上传并取回", ap.Code == 200 && ag.Raw != null && ag.Raw.Length == png.Length && ag.ContentType == "image/png",
              "code=" + ag.Code + " len=" + (ag.Raw == null ? 0 : ag.Raw.Length));

            // ---- 21. 数据目录可配置 ----
            string newRoot = Path.Combine(baseDir, "movedata");
            Dictionary<string, object> dd = J(Route("POST", "/api/datadir?path=" + Uri.EscapeDataString(newRoot), "").Body);
            T("数据目录能设置", B(dd, "ok") && S(dd, "dataDir") == newRoot, "");
            T("设置时会把现有记忆复制过去", File.Exists(Path.Combine(newRoot, "persona", "persona.md")), "");
            Dictionary<string, object> stD = J(Route("GET", "/api/status", "").Body);
            T("状态里能看到数据目录", S(stD, "dataDir") == newRoot, S(stD, "dataDir"));
            Route("POST", "/api/datadir?path=", "");
            T("可以恢复默认目录", S(J(Route("GET", "/api/status", "").Body), "dataDir") == baseDir, "");

            Console.WriteLine();
            Console.WriteLine("自检结果：通过 " + stPass + " 项，失败 " + stFail + " 项");
            return stFail == 0 ? 0 : 1;
        }
    }
}
