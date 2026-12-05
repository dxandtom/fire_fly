// 桌宠事件与状态：事件监听与轮询、Apply、会话管理、上下文解析、刷盘、关怀、离开、节日与自定义台词
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace FireflyPet
{
    public partial class PetWindow : Window
    {
        // 和 Claude 一起的时长：桌面端（聊天和 Code 标签页都算）在前台、你 2 分钟内动过电脑才计时；锁屏时前台不是它
        DateTime lastTimeTick = DateTime.Now;
        void TrackClaudeTime(DateTime t)
        {
            double gap = (t - lastTimeTick).TotalSeconds;
            if (gap < 5) return;
            lastTimeTick = t;
            if (gap > 15) return; // 电脑睡眠/卡住过，这段不算
            bool on;
            try
            {
                int kind = Desk.IdleSeconds() < 120 ? Desk.ForegroundKind() : 0;
                // 终端或编辑器在前台时，要有 Claude Code 会话 3 分钟内有动静才算（不然只是在写别的代码）
                on = kind == 1 || (kind == 2 && sessions.Values.Any(x => (t - x.Last).TotalMinutes < 3));
            }
            catch { on = false; }
            if (!on) return;
            int add = (int)Math.Round(gap);
            int before = stats.TodayClaudeSeconds;
            stats.TodayClaudeSeconds += add; stats.ClaudeSeconds += add;
            int chunk = Growth.ClaudeXpMinutes * 60;
            if (before / chunk != stats.TodayClaudeSeconds / chunk && stats.TodayClaudeSeconds / chunk <= Growth.ClaudeXpPerDay)
                GainXp(Growth.XpClaudeTime, true);
            if (before / 60 != stats.TodayClaudeSeconds / 60) statsDirty = true; // 每满一分钟存一次，不必每 5 秒写盘
        }

        void RollDay()
        {
            string today = Program.Today.ToString("yyyy-MM-dd");
            if (stats.Today == today) return;
            // 把过去那天记进历史，成长手册画最近 7 天
            if (!string.IsNullOrEmpty(stats.Today) && (stats.TodayCompletes > 0 || stats.TodayTools > 0 || stats.TodayPrompts > 0 || stats.TodayClaudeSeconds > 0))
            {
                if (stats.History == null) stats.History = new List<DayStat>();
                string old = stats.Today;
                stats.History.RemoveAll(x => x.Day == old);
                stats.History.Add(new DayStat { Day = old, Completes = stats.TodayCompletes, Tools = stats.TodayTools, Prompts = stats.TodayPrompts, ClaudeSeconds = stats.TodayClaudeSeconds });
                if (stats.History.Count > 400) stats.History.RemoveRange(0, stats.History.Count - 400); // 够画「今年」
            }
            stats.Today = today; stats.TodayCompletes = 0; stats.TodayPats = 0; stats.TodayPlayXp = 0; stats.TodayPrompts = 0; stats.TodayTools = 0; stats.TodayClaudeSeconds = 0;
            statsDirty = true; statsUrgent = true;
        }

        static string AppDisplayName(string app)
        {
            if (app == "antigravity") return "Antigravity";
            if (app == "codex") return "Codex";
            return "Claude";
        }

        static string FormatProject(Session s, bool forList)
        {
            string proj = string.IsNullOrEmpty(s.Project) ? (forList ? "（未知项目）" : "") : s.Project;
            string prefix = s.App == "antigravity" ? "AGY" : s.App == "codex" ? "Codex" : "";
            if (proj == "") return prefix != "" ? "[" + prefix + "]" : "";
            if (proj.StartsWith("[") && proj.IndexOf(']') > 0) return proj; // 兼容旧事件避免双层括号
            if (prefix != "") return "[" + prefix + "·" + proj + "]";
            return forList ? proj : "[" + proj + "]";
        }

        Session TargetSession(string preferredState)
        {
            return sessions.Values
                .Where(x => preferredState == null || x.State == preferredState)
                .OrderByDescending(x => Priority[x.State])
                .ThenByDescending(x => x.Last)
                .FirstOrDefault();
        }

        // 同时有多个会话在忙时，在气泡前标出项目名
        string ProjectTag(Session s)
        {
            int active = sessions.Values.Count(x => (DateTime.Now - x.Last).TotalMinutes < 30);
            if (active <= 1) return "";
            string label = FormatProject(s, false);
            return label != "" ? label + " " : "";
        }

        // 看不到她（隐藏、被全屏挡住、人走开了）时，弹一个系统通知
        DateTime lastNotify = DateTime.MinValue;
        string lastNotifyTitle = "";
        void Notify(string title, string text)
        {
            if (!cfg.SystemNotify || tray == null) return;
            if (IsVisible && Desk.IdleSeconds() < 60) return;
            // 授权请求和对应的通知会接连到达，只弹一次；不同内容（比如紧接着"任务完成"）照常弹
            if (title == lastNotifyTitle && (DateTime.Now - lastNotify).TotalSeconds < 5) return;
            lastNotify = DateTime.Now; lastNotifyTitle = title;
            ShowToast(title, text);
        }

        void ShowToast(string title, string text)
        {
            try { tray.ShowBalloonTip(6000, cfg.PetName + " · " + title, text, WF.ToolTipIcon.None); }
            catch (Exception e) { Program.Log("系统通知失败: " + e.Message); }
        }

        // 连续一起工作的天数
        void MarkActive(DateTime when)
        {
            string day = when.ToString("yyyy-MM-dd");
            if (string.Compare(day, stats.LastActiveDay ?? "", StringComparison.Ordinal) <= 0) return;
            stats.Streak = stats.LastActiveDay == when.AddDays(-1).ToString("yyyy-MM-dd") ? stats.Streak + 1 : 1;
            stats.BestStreak = Math.Max(stats.BestStreak, stats.Streak);
            stats.LastActiveDay = day;
        }

        void Unlock(string id, bool live)
        {
            if (stats.Achievements == null) stats.Achievements = new List<string>();
            if (stats.Achievements.Contains(id)) return;
            var def = Feats.All.FirstOrDefault(x => x.Id == id);
            if (def == null) return;
            stats.Achievements.Add(id);
            statsDirty = true; statsUrgent = true;
            if (!live) return;
            featQueue.Add(def); // 等当前气泡（比如"完成啦"）说完再宣布
            if (handbook != null && handbook.IsVisible) handbook.Refresh();
        }

        readonly List<Feats.Def> featQueue = new List<Feats.Def>();
        readonly Queue<string> announce = new Queue<string>(); // 收藏品等其他要宣布的事

        void AnnounceFeats()
        {
            if (bubbleSticky || DateTime.Now < bubbleUntil) return;
            if (featQueue.Count == 0)
            {
                if (announce.Count > 0) { Overlay("jumping", 1); Fireflies(5); Say(announce.Dequeue(), 1, 6000, true); }
                return;
            }
            Overlay("jumping", 1);
            Say(featQueue.Count == 1
                ? "解锁成就「" + featQueue[0].Name + "」！" + featQueue[0].Desc + "～"
                : "解锁成就" + string.Concat(featQueue.Select(x => "「" + x.Name + "」").ToArray()) + "！去成长手册看看吧～", 1, 5000, true);
            featQueue.Clear();
        }

        void CheckFeats(bool live)
        {
            foreach (var def in Feats.All)
                if (def.Done != null && def.Done(stats)) Unlock(def.Id, live);
        }

        // 晚上第一次互动时，说说今天一起做了什么
        bool MaybeSummary()
        {
            string today = Program.Today.ToString("yyyy-MM-dd");
            if ((Program.TestHour >= 0 ? Program.TestHour : DateTime.Now.Hour) < 18 || stats.SummaryDay == today || (stats.TodayCompletes < 1 && stats.TodayClaudeSeconds < 600)) return false;
            stats.SummaryDay = today; statsDirty = true;
            int streak = stats.CurrentStreak();
            string with = stats.TodayClaudeSeconds >= 60 ? "一起工作了 " + Growth.Duration(stats.TodayClaudeSeconds) : "";
            Say((stats.TodayCompletes > 0
                    ? "今天一起完成了 " + stats.TodayCompletes + " 个任务、调用了 " + stats.TodayTools + " 次工具" + (with != "" ? "，" + with : "")
                    : "今天" + with) +
                (streak >= 2 ? "，已经连续陪你 " + streak + " 天啦" : "") + "，辛苦啦～", 1, 7000, true);
            return true;
        }

        // Claude Code 的通知原文是英文，常见的几句翻成中文
        static string Zh(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return msg;
            var m = System.Text.RegularExpressions.Regex.Match(msg, @"^Claude needs your permission to use (.+?)\.?$");
            if (m.Success) return "要用 " + m.Groups[1].Value + "，需要你点一下允许～";
            if (msg.StartsWith("Claude is waiting for your input")) return "Claude 在等你回复～";
            if (msg.StartsWith("Claude Code needs your attention") || msg.StartsWith("Claude needs your attention")) return "Claude 需要你看一下～";
            if (msg.StartsWith("Claude Code login successful")) return "登录成功～";
            return msg;
        }

        // ------------------------------------------------------------ 关怀：休息、深夜、纪念日

        DateTime activeSince = DateTime.Now, nextBreakNag = DateTime.MinValue, breakNagAt = DateTime.MinValue;
        const int BreakMinutes = 50, BreakAgainMinutes = 25;

        void CheckCare(DateTime t)
        {
            double idle = Desk.IdleSeconds();
            if (idle >= 300) { activeSince = t; return; } // 离开过 5 分钟（含锁屏），算休息过了
            if (!IsVisible || bubbleSticky || t < bubbleUntil || idle > 60 || dragging || throwing) return;
            if (CheckAnniversary()) return;
            if (!cfg.BreakReminder) return;

            // 深夜还在和 Claude 一起忙：一晚只提醒一次
            int h = t.Hour;
            string night = (h < 5 ? t.AddDays(-1) : t).ToString("yyyy-MM-dd");
            if ((h >= 23 || h < 5) && stats.NightCareDay != night && sessions.Values.Any(x => (t - x.Last).TotalMinutes < 10))
            {
                stats.NightCareDay = night; statsDirty = true;
                Overlay("waving", 1);
                Say(h >= 23 ? "已经 " + h + " 点多啦，忙完这个就早点休息吧～" : "都凌晨 " + h + " 点了…做完这个就去睡吧，明天我还在。", 1, 8000, true);
                return;
            }

            // 连续工作太久：最好趁 Claude 在跑长任务时提；一直没这种机会，就再多等 10 分钟直接提
            int breakMin = cfg.BreakMinutes > 0 ? cfg.BreakMinutes : BreakMinutes;
            double mins = (t - activeSince).TotalMinutes;
            if (mins < breakMin || t < nextBreakNag) return;
            var busy = sessions.Values.FirstOrDefault(x => x.State == "running" && x.PromptAt.HasValue && (t - x.PromptAt.Value).TotalMinutes >= 2);
            if (busy == null && mins < breakMin + 10) return;
            nextBreakNag = t.AddMinutes(BreakAgainMinutes);
            breakNagAt = t;
            Overlay("waving", 1);
            string m = "已经连续忙了 " + (int)mins + " 分钟啦，";
            Say(busy != null ? m + "这边正在干活，正好起来走走、喝口水吧～" : m + "起来活动一下、看看远处吧～", 1, 12000, true);
        }

        static readonly int[] Milestones = { 7, 30, 100, 200, 365, 500, 730, 1000, 1095 };

        bool CheckAnniversary()
        {
            DateTime met;
            if (!DateTime.TryParseExact(stats.FirstMet ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out met)) return false;
            int days = (Program.Today - met).Days;
            int m = Milestones.Where(x => x <= days).DefaultIfEmpty(0).Max();
            if (m <= stats.AnniversaryShown) return false;
            stats.AnniversaryShown = m; statsDirty = true;
            if (days - m > 3) return false; // 早就过去的纪念日不补了
            Overlay("jumping", 2);
            if (Growth.Level(stats.Xp) >= Growth.FirefliesLevel) Fireflies(9);
            Say(m % 365 == 0 ? "我们认识整整 " + (m / 365) + " 年啦！谢谢你一直都在～" : "今天是我们认识的第 " + m + " 天！谢谢你一直陪着我～", 1, 7000, true);
            return true;
        }

        void PruneEndedSessions(DateTime now)
        {
            if (endedSessions.Count == 0) return;
            List<string> expired = null;
            foreach (var kv in endedSessions)
            {
                if ((now - kv.Value).TotalHours >= 24)
                {
                    if (expired == null) expired = new List<string>();
                    expired.Add(kv.Key);
                }
            }
            if (expired != null) foreach (var k in expired) endedSessions.Remove(k);
            if (endedSessions.Count > MaxEndedSessions)
            {
                var old = endedSessions.OrderBy(kv => kv.Value).Take(endedSessions.Count - MaxEndedSessions).Select(kv => kv.Key).ToList();
                foreach (var k in old) endedSessions.Remove(k);
            }
        }

        void CheckStale(DateTime t)
        {
            List<string> staleKeys = null;
            foreach (var kv in sessions)
            {
                var s = kv.Value;
                double min = (t - s.Last).TotalMinutes;
                if ((s.State == "failed" && min > 0.33) || (s.State == "review" && min > 20) ||
                    ((s.State == "running" || s.State == "waiting") && min > 60))
                    s.State = "idle";
                if (s.State == "idle" && min >= 24 * 60)
                {
                    if (staleKeys == null) staleKeys = new List<string>();
                    staleKeys.Add(kv.Key);
                }
            }
            if (staleKeys != null) foreach (var k in staleKeys) sessions.Remove(k);
            PruneEndedSessions(t);
            RollDay();
            TrackClaudeTime(t);
            AnnounceFeats();
            CheckCare(t);
            UpdateChip();
            curLevel = Growth.Level(stats.Xp);
            if (gamePoolReleaseAt > 0 && !gameOn && clock.Elapsed.TotalMilliseconds >= gamePoolReleaseAt) ReleaseGamePools();
            foreach (var s in sessions.Values) if (s.Subagents > 0 && (t - s.Last).TotalMinutes > 10) s.Subagents = 0;
            int stuckMin = cfg.StuckMinutes > 0 ? cfg.StuckMinutes : StuckMinutes;
            foreach (var kv in sessions)
            {
                var s = kv.Value;
                if (s.State != "running" || s.StuckWarned || (t - s.Last).TotalMinutes < stuckMin) continue;
                s.StuckWarned = true;
                string msg = ProjectTag(s) + "已经 " + stuckMin + " 分钟没动静了，是在跑很久的命令，还是卡住了？去看看吧～";
                Overlay("waiting", 1);
                Say(msg, 1, 10000, true);
                Notify("是不是卡住了？", msg);
            }
            FlushDirtyStats(false);
        }

        // ------------------------------------------------------------ 事件

        void StartEventWatcher()
        {
            try
            {
                Directory.CreateDirectory(Program.DataDir);
                eventsWatcher = new FileSystemWatcher(Program.DataDir, "events.jsonl")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false
                };
                FileSystemEventHandler onEv = (s, e) => TriggerEventPoll();
                RenamedEventHandler onRen = (s, e) => TriggerEventPoll();
                eventsWatcher.Changed += onEv;
                eventsWatcher.Created += onEv;
                eventsWatcher.Renamed += onRen;
                eventsWatcher.EnableRaisingEvents = true;
            }
            catch (Exception e) { Program.Log("启动事件监听失败: " + e.Message); }
        }

        void TriggerEventPoll()
        {
            if (Interlocked.Exchange(ref eventWatchPending, 1) != 0) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    Interlocked.Exchange(ref eventWatchPending, 0);
                    PollEvents();
                }));
            }
            catch { Interlocked.Exchange(ref eventWatchPending, 0); }
        }

        void PollEvents()
        {
            try
            {
                if (!File.Exists(processingFile))
                {
                    if (!File.Exists(eventsFile) || new FileInfo(eventsFile).Length == 0) return;
                    File.Move(eventsFile, processingFile); // hook 之后会自动新建 events.jsonl
                }
                string text = File.ReadAllText(processingFile, Encoding.UTF8);
                long nowMs = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                var batch = new List<Dictionary<string, object>>();
                foreach (var line in text.Split('\n'))
                {
                    if (line.Trim().Length == 0) continue;
                    var d = Json.Parse(line); // 半行（裁剪时留下的）解析失败会得到 null
                    if (d != null) batch.Add(d);
                }
                // 异步 hook 写入顺序不一定等于发生顺序，按事件时间排一下（OrderBy 是稳定排序）
                foreach (var d in batch.OrderBy(x => Json.Num(x, "ts")))
                {
                    long ts = Json.Num(d, "ts");
                    Apply(d, ts, nowMs - ts < 10000);
                }
                FlushDirtyStats(false);
                try { File.Delete(processingFile); } catch { }
            }
            catch (IOException) { /* 文件正被 hook 占用，下次再读 */ }
            catch (Exception e) { Program.Log("读取事件失败: " + e); }
        }

        void Apply(Dictionary<string, object> d, long ts, bool live)
        {
            string ev = Json.Str(d, "ev"), sid = Json.Str(d, "sid"), tool = Json.Str(d, "tool"), detail = Json.Str(d, "detail");
            DateTime when = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ts).ToLocalTime();
            if (ev == "SessionStart") endedSessions.Remove(sid);
            bool ended = endedSessions.ContainsKey(sid);
            Session s;
            if (!sessions.TryGetValue(sid, out s)) { s = new Session { Last = when }; if (!ended) sessions[sid] = s; }
            if (when > s.Last) s.Last = when;
            // 异步 hook 可能晚到：比这个会话已处理过的事件更早的，只记统计和经验，不改状态、不说话
            bool fresh = !ended && ts >= s.StateTs;
            if (fresh) s.StateTs = ts;
            bool recent = fresh && (DateTime.Now - when).TotalMinutes < 60;
            bool talk = live && fresh;
            RollDay();
            bool today = when.ToString("yyyy-MM-dd") == stats.Today;
            if (Json.Str(d, "cwd") != "") s.Project = Json.Str(d, "cwd");
            if (Json.Str(d, "app") != "") s.App = Json.Str(d, "app").ToLowerInvariant();
            if (Json.Str(d, "tp") != "") s.Transcript = Json.Str(d, "tp");
            if (fresh) s.StuckWarned = false;

            switch (ev)
            {
                case "SessionStart":
                {
                    string src = Json.Str(d, "source");
                    if (src == "startup") stats.Sessions++;
                    if (fresh && (src == "compact" || src == "clear")) { s.CtxTokens = 0; s.CtxLimit = 0; s.CtxWarned = false; s.CtxGen++; }
                    if (recent) s.State = "idle";
                    if (talk && src != "compact")
                    {
                        Overlay("waving", 2);
                        Say(src == "resume" ? "欢迎回来，我们继续吧。" : src == "clear" ? "好，从头开始～" : Greeting(), 1, 3500);
                    }
                    break;
                }
                case "UserPromptSubmit":
                    stats.Prompts++;
                    if (today) stats.TodayPrompts++;
                    MarkActive(when);
                    if (recent) s.State = "running";
                    if (fresh) s.PromptAt = when;
                    if (fresh) { s.Files.Clear(); s.Commands = 0; s.Subagents = 0; }
                    GainXp(Growth.XpPrompt, live);
                    if (talk) Say("收到～让我想想…", 1, 2500);
                    break;
                case "PreToolUse":
                    if (recent) s.State = "running";
                    if (talk) Say(ToolText(tool, detail), 0, 3000);
                    if (talk) Beat();
                    break;
                case "PostToolUse":
                    stats.Tools++;
                    if (today) stats.TodayTools++;
                    CountWork(s, tool, detail);
                    if (recent) s.State = "running";
                    GainXp(Growth.XpTool, live);
                    if (talk && Json.Str(d, "kind") != "") ToolResult(Json.Str(d, "kind"), Json.Num(d, "fail") != 0);
                    break;
                case "PostToolUseFailure":
                    stats.Tools++;
                    if (today) stats.TodayTools++;
                    CountWork(s, tool, detail);
                    if (recent) s.State = "running";
                    if (talk && Json.Str(d, "kind") != "") ToolResult(Json.Str(d, "kind"), true);
                    else if (talk && DateTime.Now > failOverlayCooldown)
                    {
                        failOverlayCooldown = DateTime.Now.AddSeconds(10);
                        Overlay("failed", 1);
                        Say(tool + " 好像出错了…我再想想。", 1, 3000);
                    }
                    break;
                case "PermissionRequest":
                    if (recent) s.State = "waiting";
                    if (talk)
                    {
                        Overlay("waving", 1);
                        Say(ProjectTag(s) + "需要你确认：" + ToolText(tool, detail), 2, 0);
                        Chime();
                        Notify("需要你确认", ProjectTag(s) + ToolText(tool, detail));
                    }
                    break;
                case "Notification":
                {
                    string nt = Json.Str(d, "ntype");
                    if (nt == "permission_prompt" || nt == "elicitation_dialog")
                    {
                        if (recent) s.State = "waiting";
                        string text = ProjectTag(s) + (Json.Str(d, "msg") == "" ? "需要你确认一下～" : Zh(Json.Str(d, "msg")));
                        if (talk && !bubbleSticky) Say(text, 2, 0);
                        if (talk) Notify("需要你确认", text);
                        if (talk) Chime();
                    }
                    else if (nt == "idle_prompt")
                    {
                        if (recent && s.State == "idle") s.State = "review";
                    }
                    else if (talk) Say(ProjectTag(s) + Zh(Json.Str(d, "msg")), 1, 3500);
                    break;
                }
                case "SubagentStart":
                    if (recent) { s.State = "running"; s.Subagents = Math.Min(s.Subagents + 1, 9); }
                    break;
                case "SubagentStop":
                    if (s.Subagents > 0) s.Subagents--;
                    GainXp(Growth.XpSubagent, live);
                    break;
                case "PreCompact":
                    if (recent) s.State = "running";
                    if (talk) Say("整理一下记忆…", 1, 3000);
                    break;
                case "Stop":
                {
                    stats.Completes++;
                    if (today) stats.TodayCompletes++;
                    MarkActive(when);
                    if (when.Hour < 5) Unlock("night_owl", live);
                    else if (when.Hour >= 5 && when.Hour < 8) Unlock("early_bird", live);
                    if (recent) s.State = "review";
                    if (recent && s.Transcript != "") RefreshCtx(s, talk);
                    var span = TimeSpan.Zero;
                    if (fresh && s.PromptAt.HasValue && when > s.PromptAt.Value)
                    {
                        span = when - s.PromptAt.Value;
                        if (span.TotalMinutes >= 30) Unlock("marathon", live);
                    }
                    string took = fresh ? WorkSummary(s, span) : "";
                    if (fresh) { s.PromptAt = null; s.Subagents = 0; }
                    if (talk)
                    {
                        Overlay("jumping", 1);
                        string[] done = { "完成啦！来看看吧～", "做好了，要检查一下吗？", "搞定～等你验收哦。" };
                        string doneText = ProjectTag(s) + MyLine("完成", done[rnd.Next(done.Length)]) + took;
                        Say(doneText + "  +" + Growth.XpComplete + " XP", 1, 5000);
                        Notify("任务完成", doneText);
                        if (Growth.Level(stats.Xp) >= Growth.FirefliesLevel) Fireflies(7);
                        if (Growth.Level(stats.Xp) >= Growth.TreasureLevel && rnd.NextDouble() < Treasures.Chance(span)) GiveTreasure();
                    }
                    GainXp(Growth.XpComplete, live);
                    statsUrgent = true;
                    break;
                }
                case "StopFailure":
                    stats.Failures++;
                    if (recent) s.State = "failed";
                    s.Subagents = 0;
                    if (talk)
                    {
                        string err = Json.Str(d, "error");
                        Say(ProjectTag(s) + "呜…请求失败了" + (err == "" ? "。" : "：" + err), 2, 6000);
                        Notify("请求失败", ProjectTag(s) + (err == "" ? "请求失败了" : err));
                    }
                    break;
                case "SessionEnd":
                    sessions.Remove(sid);
                    endedSessions[sid] = DateTime.Now;
                    PruneEndedSessions(DateTime.Now);
                    if (talk) { Overlay("waving", 1); Say("下次见～", 1, 2500); }
                    break;
            }
            statsDirty = true;
            CheckFeats(live);
        }

        // 记下这一轮改了哪些文件、跑了几条命令，完成时报给你
        static void CountWork(Session s, string tool, string detail)
        {
            if (!s.PromptAt.HasValue) return; // 这一轮结束后才晚到的异步事件
            if ((tool == "Edit" || tool == "Write" || tool == "MultiEdit" || tool == "NotebookEdit") && detail != "") s.Files.Add(detail);
            else if (tool == "Bash" || tool == "PowerShell") s.Commands++;
        }

        // 「（用了 3 分 20 秒 · 改了 4 个文件 · 跑了 6 条命令）」
        static string WorkSummary(Session s, TimeSpan span)
        {
            var parts = new List<string>();
            if (span.TotalSeconds >= 3) parts.Add("用了 " + Elapsed(span));
            if (s.Files.Count > 0) parts.Add("改了 " + s.Files.Count + " 个文件");
            if (s.Commands > 0) parts.Add("跑了 " + s.Commands + " 条命令");
            s.Files.Clear(); s.Commands = 0;
            return parts.Count == 0 ? "" : "（" + string.Join(" · ", parts.ToArray()) + "）";
        }

        // 等你确认时轻响一声（右键「提醒与声音」里开启）
        DateTime lastChime = DateTime.MinValue;
        void Chime()
        {
            if (!cfg.Sound || (DateTime.Now - lastChime).TotalSeconds < 5) return;
            lastChime = DateTime.Now;
            try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
        }

        // Lv.12 收藏品：完成任务时抽到一件，等当前气泡说完再宣布
        void GiveTreasure()
        {
            var t = Treasures.Roll(rnd);
            if (stats.Treasures == null) stats.Treasures = new Dictionary<string, int>();
            int n;
            stats.Treasures.TryGetValue(t.Id, out n);
            stats.Treasures[t.Id] = n + 1;
            statsDirty = true; statsUrgent = true;
            string rare = t.Rarity > 0 ? "（" + Treasures.RarityNames[t.Rarity] + "！）" : "";
            announce.Enqueue(n == 0 ? "送你一件新收藏「" + t.Name + "」" + rare + t.Desc : "又收到一个「" + t.Name + "」，已经有 " + (n + 1) + " 个啦～");
            if (handbook != null && handbook.IsVisible) handbook.Refresh();
        }

        static string Elapsed(TimeSpan t)
        {
            if (t.TotalHours >= 1) return (int)t.TotalHours + " 小时 " + t.Minutes + " 分";
            if (t.TotalMinutes >= 1) return (int)t.TotalMinutes + " 分 " + t.Seconds + " 秒";
            return (int)t.TotalSeconds + " 秒";
        }

        void GainXp(int amount, bool live)
        {
            int before = curLevel;
            stats.Xp += amount;
            int after = Growth.Level(stats.Xp);
            curLevel = after;
            statsDirty = true;
            if (after > before) statsUrgent = true;
            UpdateBadge();
            if (after > before && live)
            {
                Overlay("jumping", 2);
                Overlay("waving", 2);
                string unlock = Growth.Unlock(after);
                Say("升级啦！Lv." + after + "「" + Growth.Title(after) + "」" + (unlock != null ? "\n" + unlock : ""), 2, 6000);
                Fireflies(12);
            }
        }

        void UpdateBadge()
        {
            long into, need;
            int lv = Growth.Level(stats.Xp, out into, out need);
            curLevel = lv;
            var br = Growth.TierBrush(lv);
            badgeText.Text = "Lv." + lv;
            if (badgeText.Foreground != br) badgeText.Foreground = br;
            if (badgeBar.Fill != br) badgeBar.Fill = br;
            badgeBar.Width = 40.0 * into / need;
        }

        void SaveStats()
        {
            if (!statsDirty) return;
            statsDirty = false;
            statsUrgent = false;
            lastStatsSave = DateTime.UtcNow;
            Json.Save(statsFile, stats);
        }

        void FlushDirtyStats(bool force)
        {
            if (!statsDirty) return;
            if (force || statsUrgent || (DateTime.UtcNow - lastStatsSave).TotalSeconds >= StatsFlushSeconds)
                SaveStats();
        }

        // 你离开 5 分钟以上：她打盹冒 Zzz；你一回来就招手，告诉你离开了多久、这段时间 Claude 完成了几个任务
        const int AwaySeconds = 300;
        bool away;
        DateTime awaySince;
        long awayCompletes;
        void UpdateAway(double idle)
        {
            DateTime now = DateTime.Now;
            if (!away)
            {
                if (idle >= AwaySeconds) { away = true; awaySince = now.AddSeconds(-idle); awayCompletes = stats.Completes; }
                return;
            }
            if (idle >= 3) return;
            away = false;
            if (!IsVisible || bubbleSticky) return; // 正在等你确认的那条更要紧
            long sec = (long)(now - awaySince).TotalSeconds, done = stats.Completes - awayCompletes;
            Overlay("waving", 2);
            Say("回来啦～你离开了 " + Growth.Duration(sec) + (done > 0 ? "，这段时间一共完成了 " + done + " 个任务" : "") + "。", 1, 5000, true);
        }

        string festDay, festKind, festGreet;
        void CheckFestival(double idle)
        {
            string today = Program.Today.ToString("yyyy-MM-dd");
            if (today != festDay)
            {
                festDay = today; festKind = null; festGreet = null;
                if (cfg.Festive) Festival.Find(Program.Today, cfg.Birthday, out festKind, out festGreet);
                nextAmbient = 0;
            }
            if (festKind == null || stats.FestivalDay == today || !IsVisible || idle > 60 || bubbleSticky || DateTime.Now < bubbleUntil || dragging) return;
            stats.FestivalDay = today;
            statsDirty = true;
            SaveStats();
            Overlay("waving", 2);
            FireworkShow();
            Say(festGreet, 1, 6000, true);
        }

        void AskBirthday()
        {
            var w = new Window { Title = "我的生日", SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true };
            var sp = new StackPanel { Margin = new Thickness(18) };
            sp.Children.Add(new TextBlock { Text = "设好后，生日那天她会放烟花给你庆祝。", Margin = new Thickness(0, 0, 0, 12) });
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var mon = new ComboBox { Width = 64 };
            var day = new ComboBox { Width = 64 };
            for (int i = 1; i <= 12; i++) mon.Items.Add(i);
            for (int i = 1; i <= 31; i++) day.Items.Add(i);
            int bm = 0, bd = 0;
            if (!string.IsNullOrEmpty(cfg.Birthday) && cfg.Birthday.Length == 5) { int.TryParse(cfg.Birthday.Substring(0, 2), out bm); int.TryParse(cfg.Birthday.Substring(3, 2), out bd); }
            mon.SelectedIndex = (bm >= 1 && bm <= 12 ? bm : Program.Today.Month) - 1;
            day.SelectedIndex = (bd >= 1 && bd <= 31 ? bd : Program.Today.Day) - 1;
            row.Children.Add(mon);
            row.Children.Add(new TextBlock { Text = " 月   ", VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(day);
            row.Children.Add(new TextBlock { Text = " 日", VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(row);
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var ok = new Button { Content = "保存", Width = 68, IsDefault = true };
            var clear = new Button { Content = "清除", Width = 68, Margin = new Thickness(8, 0, 0, 0) };
            ok.Click += (s, e) =>
            {
                int mm = (int)mon.SelectedItem, dd = Math.Min((int)day.SelectedItem, DateTime.DaysInMonth(2024, mm));
                cfg.Birthday = mm.ToString("00") + "-" + dd.ToString("00");
                SaveConfig();
                festDay = null;
                w.Close();
                Say("记住啦，" + mm + " 月 " + dd + " 日～", 1, 3000, true);
            };
            clear.Click += (s, e) => { cfg.Birthday = null; SaveConfig(); festDay = null; w.Close(); };
            btns.Children.Add(ok);
            btns.Children.Add(clear);
            sp.Children.Add(btns);
            w.Content = sp;
            w.Show();
            w.Activate();
        }

        // ------------------------------------------------------------ 自定义台词：数据目录下的 lines.txt，保存后几秒内生效

        Dictionary<string, List<string>> myLines = new Dictionary<string, List<string>>();
        DateTime linesStamp = DateTime.MinValue, linesCheck = DateTime.MinValue;
        static string LinesFile { get { return System.IO.Path.Combine(Program.DataDir, "lines.txt"); } }

        const string LinesTemplate =
            "# " + "流萤的自定义台词。每行一句，写在对应的 [分组] 下面；# 开头的是注释，不会说出来。\r\n" +
            "# 保存后几秒内就生效，不用重启。你写的台词和自带的各占一半机会。\r\n" +
            "\r\n" +
            "[摸头]\r\n" +
            "# 点她一下时说，例如：\r\n" +
            "# 今天也辛苦啦～\r\n" +
            "\r\n" +
            "[完成]\r\n" +
            "# 完成一轮任务时说（前面自动加项目名，后面加耗时），例如：\r\n" +
            "# 搞定！奖励自己一杯奶茶吧～\r\n" +
            "\r\n" +
            "[连戳]\r\n" +
            "# 短时间连续点她好几下时说，说完她会躲开，例如：\r\n" +
            "# 别戳啦，痒～\r\n";

        public static Dictionary<string, List<string>> ParseLines(IEnumerable<string> lines)
        {
            var d = new Dictionary<string, List<string>>();
            List<string> cur = null;
            foreach (var raw in lines)
            {
                string l = (raw ?? "").Trim();
                if (l == "" || l.StartsWith("#")) continue;
                if (l.StartsWith("[") && l.EndsWith("]"))
                {
                    string k = l.Substring(1, l.Length - 2).Trim();
                    if (!d.TryGetValue(k, out cur)) d[k] = cur = new List<string>();
                    continue;
                }
                if (cur != null) cur.Add(l.Length > 80 ? l.Substring(0, 80) : l);
            }
            return d;
        }

        void CheckLines()
        {
            if (DateTime.Now < linesCheck) return;
            linesCheck = DateTime.Now.AddSeconds(3);
            DateTime st = DateTime.MinValue;
            try { if (File.Exists(LinesFile)) st = File.GetLastWriteTimeUtc(LinesFile); } catch { }
            if (st == linesStamp) return;
            try { myLines = st == DateTime.MinValue ? new Dictionary<string, List<string>>() : ParseLines(File.ReadAllLines(LinesFile)); linesStamp = st; }
            catch (Exception e) { Program.Log("读取台词文件失败: " + e.Message); } // 记事本正在保存，下次再读
        }

        // 你写了这一组台词时，一半机会用你的
        string MyLine(string key, string fallback)
        {
            List<string> l;
            if (myLines.TryGetValue(key, out l) && l.Count > 0 && rnd.Next(2) == 0) return l[rnd.Next(l.Count)];
            return fallback;
        }

        void EditLines()
        {
            try
            {
                if (!File.Exists(LinesFile)) File.WriteAllText(LinesFile, LinesTemplate, new UTF8Encoding(true));
                Process.Start("notepad.exe", "\"" + LinesFile + "\"");
                Say("写好保存就行，我马上就会说～", 1, 3000, true);
            }
            catch (Exception e) { Program.Log("打开台词文件失败: " + e.Message); Say("台词文件打不开…", 1, 3000, true); }
        }

        // ------------------------------------------------------------ 上下文快满提醒：只读会话记录末尾那条回复里的 token 数，不看聊天内容

        Session ctxWarnSession; DateTime ctxWarnAt;

        static readonly System.Text.RegularExpressions.Regex RxUsage = new System.Text.RegularExpressions.Regex("(?<!\\\\)\"usage\"\\s*:\\s*\\{", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxAssistantType = new System.Text.RegularExpressions.Regex("(?<!\\\\)\"type\"\\s*:\\s*\"assistant\"", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxSidechainTrue = new System.Text.RegularExpressions.Regex("(?<!\\\\)\"isSidechain\"\\s*:\\s*true\\b", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxModel = new System.Text.RegularExpressions.Regex("(?<!\\\\)\"model\"\\s*:\\s*\"([^\"]+)\"", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxModel1M = new System.Text.RegularExpressions.Regex("(^|[^a-zA-Z0-9])1m([^a-zA-Z0-9]|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxInputTok = new System.Text.RegularExpressions.Regex("\"input_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxCacheCreateTok = new System.Text.RegularExpressions.Regex("\"cache_creation_input_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxCacheReadTok = new System.Text.RegularExpressions.Regex("\"cache_read_input_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxOutputTok = new System.Text.RegularExpressions.Regex("\"output_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);

        // 窗口按 200K 算；用量已经超过 200K 的会话一定是 1M 窗口
        public static long ContextWindow(long tokens)
        {
            return ResolveContextWindow(tokens, null, 0);
        }

        public static long ResolveContextWindow(long tokens, string model, long configWindow)
        {
            if (configWindow > 0) return configWindow;
            if (!string.IsNullOrEmpty(model) && RxModel1M.IsMatch(model)) return 1000000;
            return tokens > 200000 ? 1000000 : 200000;
        }

        public static int CtxPercent(long tokens)
        {
            return CtxPercentFor(tokens, ContextWindow(tokens));
        }

        public static int CtxPercentFor(long tokens, long limit)
        {
            if (tokens <= 0) return 0;
            long w = limit > 0 ? limit : ContextWindow(tokens);
            return (int)Math.Min(100, tokens * 100 / w);
        }

        // 从会话记录末尾往前找最后一条带 usage 的回复，同时提取 model 字段；读不到返回 false
        public static bool TryReadContextUsage(string path, out long tokens, out string model)
        {
            tokens = 0; model = "";
            try
            {
                if (string.IsNullOrEmpty(path)) return false;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long len = fs.Length, start = Math.Max(0, len - 512 * 1024);
                    fs.Seek(start, SeekOrigin.Begin);
                    var buf = new byte[len - start];
                    int n = 0;
                    while (n < buf.Length) { int r = fs.Read(buf, n, buf.Length - n); if (r <= 0) break; n += r; }
                    var lines = Encoding.UTF8.GetString(buf, 0, n).Split('\n');
                    for (int i = lines.Length - 1; i >= (start > 0 ? 1 : 0); i--) // 截断的第一行不完整，跳过
                    {
                        string l = lines[i];
                        if (l.IndexOf("usage", StringComparison.Ordinal) < 0) continue;
                        var um = RxUsage.Matches(l);
                        if (um.Count == 0 || !RxAssistantType.IsMatch(l)) continue;
                        if (RxSidechainTrue.IsMatch(l)) continue;
                        string us = l.Substring(um[um.Count - 1].Index);
                        long sum = Tok(us, RxInputTok) + Tok(us, RxCacheCreateTok) + Tok(us, RxCacheReadTok) + Tok(us, RxOutputTok);
                        if (sum > 0)
                        {
                            tokens = sum;
                            var mm = RxModel.Match(l);
                            if (mm.Success) model = mm.Groups[1].Value;
                            return true;
                        }
                    }
                }
            }
            catch (Exception e) { if (!(e is FileNotFoundException || e is DirectoryNotFoundException)) Program.Log("读取上下文用量失败: " + e.Message); }
            return false;
        }

        // 从会话记录末尾往前找最后一条带 usage 的回复，加起来就是那一刻的上下文大小；读不到返回 0
        public static long ContextTokens(string path)
        {
            long tokens; string model;
            return TryReadContextUsage(path, out tokens, out model) ? tokens : 0;
        }

        static long Tok(string s, System.Text.RegularExpressions.Regex rx)
        {
            var m = rx.Match(s);
            long v;
            return m.Success && long.TryParse(m.Groups[1].Value, out v) ? v : 0;
        }

        long SessionCtxLimit(Session s)
        {
            if (cfg.ContextWindow > 0) return cfg.ContextWindow;
            return s.CtxLimit > 0 ? s.CtxLimit : ContextWindow(s.CtxTokens);
        }

        void RefreshCtx(Session s, bool talk)
        {
            string path = s.Transcript;
            if (string.IsNullOrEmpty(path)) return;
            int gen = s.CtxGen;
            long cfgWin = cfg.ContextWindow > 0 ? cfg.ContextWindow : 0;
            if (!asyncCtx)
            {
                long t; string model;
                if (TryReadContextUsage(path, out t, out model) && t > 0)
                    ApplyCtxResult(s, gen, t, ResolveContextWindow(t, model, cfgWin), talk);
                return;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                long t; string model;
                if (!TryReadContextUsage(path, out t, out model) || t <= 0) return;
                long limit = ResolveContextWindow(t, model, cfgWin);
                try { Dispatcher.BeginInvoke(new Action(() => ApplyCtxResult(s, gen, t, limit, talk))); }
                catch { }
            });
        }

        void ApplyCtxResult(Session s, int gen, long t, long limit, bool talk)
        {
            if (t <= 0 || s.CtxGen != gen) return;
            s.CtxTokens = t;
            s.CtxLimit = limit;
            int used = CtxPercentFor(t, SessionCtxLimit(s));
            if (used < 50) s.CtxWarned = false;
            else if (used >= 80 && !s.CtxWarned && talk && cfg.CtxBar)
            {
                s.CtxWarned = true;
                ctxWarnSession = s; ctxWarnAt = DateTime.Now.AddSeconds(6); // 等"完成啦"说完再提醒
            }
        }

        void CheckCtxWarn()
        {
            if (ctxWarnSession != null && DateTime.Now >= ctxWarnAt && !bubbleSticky && IsVisible)
            {
                var w = ctxWarnSession; ctxWarnSession = null;
                Overlay("waiting", 1);
                Say(ProjectTag(w) + "这个会话的上下文已经用了 " + CtxPercentFor(w.CtxTokens, SessionCtxLimit(w)) + "%，快装满啦。告一段落时可以 /compact 一下，或者开个新会话～", 2, 8000);
            }
        }

        // ------------------------------------------------------------ 会话一览

        // 每行：项目、状态、时长、状态键
        List<string[]> SessionRows()
        {
            var now = DateTime.Now;
            return sessions.Values
                .Where(x => x.State != "idle" || (now - x.Last).TotalMinutes < 30)
                .OrderByDescending(x => Priority[x.State]).ThenByDescending(x => x.Last)
                .Select(x => new[]
                {
                    FormatProject(x, true),
                    StateName(x) + (x.CtxTokens > 0 ? " · 上下文 " + CtxPercentFor(x.CtxTokens, SessionCtxLimit(x)) + "%" : ""),
                    x.State == "running" && x.PromptAt.HasValue ? "已 " + Elapsed(now - x.PromptAt.Value) : Ago(now - x.Last),
                    x.State,
                    x.App ?? "",
                    x.Project ?? "",
                }).ToList();
        }

        static string StateName(Session x)
        {
            switch (x.State)
            {
                case "waiting": return "等你确认";
                case "failed": return "出错了";
                case "review": return "完成了，待验收";
                case "running": return x.Subagents > 0 ? "工作中（" + x.Subagents + " 个小帮手）" : "工作中";
                default: return "空闲";
            }
        }

        static string Ago(TimeSpan t)
        {
            if (t.TotalMinutes < 1) return "刚刚";
            return t.TotalHours < 1 ? (int)t.TotalMinutes + " 分钟前" : (int)t.TotalHours + " 小时前";
        }

        void OpenSessions()
        {
            if (sessionsWin != null && sessionsWin.IsVisible) { sessionsWin.Activate(); return; }
            sessionsWin = new SessionsWindow(SessionRows);
            sessionsWin.Show();
            var wa = MyWorkArea();
            double w = sessionsWin.ActualWidth, h = sessionsWin.ActualHeight;
            double x = Left + (Width + spriteW) / 2 - 8;
            if (x + w > wa.Right) x = Left + (Width - spriteW) / 2 - w + 8;
            sessionsWin.Left = Math.Max(wa.Left, Math.Min(x, wa.Right - w));
            sessionsWin.Top = Math.Max(wa.Top, Math.Min(Top + BubbleArea, wa.Bottom - h));
        }

        void UpdateChip()
        {
            var rows = SessionRows();
            bool show = rows.Count >= 2;
            chip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) return;
            chipText.Text = rows.Count + " 个会话";
            bool wait = rows.Any(r => r[3] == "waiting");
            var bg = wait ? ChipWaitBg : ChipNormalBg;
            if (chip.Background != bg) chip.Background = bg;
        }
    }
}
