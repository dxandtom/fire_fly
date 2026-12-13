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
            if (!string.IsNullOrEmpty(stats.Today) && (stats.TodayCompletes > 0 || stats.TodayTools > 0 || stats.TodayPrompts > 0 || stats.TodayClaudeSeconds > 0 ||
                (stats.TodayByAppCompletes != null && stats.TodayByAppCompletes.Count > 0) ||
                (stats.TodayByAppTools != null && stats.TodayByAppTools.Count > 0)))
            {
                if (stats.History == null) stats.History = new List<DayStat>();
                string old = stats.Today;
                stats.History.RemoveAll(x => x.Day == old);
                stats.History.Add(new DayStat
                {
                    Day = old, Completes = stats.TodayCompletes, Tools = stats.TodayTools, Prompts = stats.TodayPrompts, ClaudeSeconds = stats.TodayClaudeSeconds,
                    ByAppCompletes = Stats.CloneAppMap(stats.TodayByAppCompletes),
                    ByAppTools = Stats.CloneAppMap(stats.TodayByAppTools)
                });
                TrimJournal();
            }
            stats.Today = today; stats.TodayCompletes = 0; stats.TodayPats = 0; stats.TodayPlayXp = 0; stats.TodayPrompts = 0; stats.TodayTools = 0; stats.TodayClaudeSeconds = 0;
            stats.TodayByAppCompletes = new Dictionary<string, int>();
            stats.TodayByAppTools = new Dictionary<string, int>();
            statsDirty = true; statsUrgent = true;
        }

        void RecordAppComplete(string app, bool today)
        {
            var all = stats.ByAppCompletes;
            Stats.AddAppCount(ref all, app, 1);
            stats.ByAppCompletes = all;
            if (today)
            {
                var cur = stats.TodayByAppCompletes;
                Stats.AddAppCount(ref cur, app, 1);
                stats.TodayByAppCompletes = cur;
            }
        }

        void RecordAppTool(string app, bool today)
        {
            var all = stats.ByAppTools;
            Stats.AddAppCount(ref all, app, 1);
            stats.ByAppTools = all;
            if (today)
            {
                var cur = stats.TodayByAppTools;
                Stats.AddAppCount(ref cur, app, 1);
                stats.TodayByAppTools = cur;
            }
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
            Session shown;
            if (preferredState == "waiting" && bubbleSticky && sessions.TryGetValue(stickySid, out shown) && shown.State == "waiting")
                return shown;
            if (preferredState == "review" && activeTag != null && DateTime.Now < bubbleUntil &&
                sessions.TryGetValue(activeTag.Sid, out shown) && shown.State == "review") return shown;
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
        string lastNotifyApp = "";
        string lastNotifyProject = "";
        void Notify(string title, string text, Session source = null)
        {
            if (!cfg.SystemNotify || tray == null) return;
            if (IsVisible && Desk.IdleSeconds() < 60) return;
            // 授权请求和对应的通知会接连到达，只弹一次；不同内容（比如紧接着"任务完成"）照常弹
            if (!BeginNotice(title, source, DateTime.UtcNow)) return;
            ShowToast(title, text);
        }

        void ResolveNotifyTarget(out string app, out string project)
        {
            if (!string.IsNullOrEmpty(lastNotifyApp) || !string.IsNullOrEmpty(lastNotifyProject))
            {
                app = lastNotifyApp ?? "";
                project = lastNotifyProject ?? "";
                return;
            }
            var t = TargetSession(null);
            app = t != null ? (t.App ?? "") : "";
            project = t != null ? (t.Project ?? "") : "";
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
            MarkMilestone("feat:" + id);
            statsDirty = true; statsUrgent = true;
            if (!live) return;
            featQueue.Add(def); // 等当前气泡（比如"完成啦"）说完再宣布
            if (handbook != null && handbook.IsVisible) handbook.Refresh();
        }

        readonly List<Feats.Def> featQueue = new List<Feats.Def>();
        readonly Queue<string> announce = new Queue<string>(); // 收藏品等其他要宣布的事

        void AnnounceFeats()
        {
            if (bubbleSticky || bubbleHover || bubbleQueue.Count > 0 || DateTime.Now < bubbleUntil) return;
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
            try
            {
                var m = System.Text.RegularExpressions.Regex.Match(msg, @"^Claude needs your permission to use (.+?)\.?$", System.Text.RegularExpressions.RegexOptions.None, RegexTimeout);
                if (m.Success) return "要用 " + m.Groups[1].Value + "，需要你点一下允许～";
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return msg; }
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
            if (!IsVisible || bubbleSticky || bubbleHover || bubbleQueue.Count > 0 || t < bubbleUntil || idle > 60 || dragging || throwing) return;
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

        static bool IsLongRunningTool(string tool)
        {
            if (string.IsNullOrEmpty(tool)) return false;
            return tool.IndexOf("codex_router_", StringComparison.OrdinalIgnoreCase) >= 0
                || tool.IndexOf("run_workflow", StringComparison.OrdinalIgnoreCase) >= 0
                || string.Equals(tool, "Agent", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tool, "Task", StringComparison.OrdinalIgnoreCase)
                || tool.IndexOf("swarm", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void CheckStale(DateTime t)
        {
            int baseStuckMin = cfg.StuckMinutes > 0 ? cfg.StuckMinutes : StuckMinutes;
            int longStuckMin = Math.Max(baseStuckMin * 3, 30);
            int hardRunningMin = Math.Max(60, longStuckMin + 5);
            List<string> staleKeys = null;
            foreach (var kv in sessions)
            {
                var s = kv.Value;
                double min = (t - s.Last).TotalMinutes;
                if ((s.State == "failed" && min > 0.33) || (s.State == "review" && min > 20) ||
                    (s.State == "running" && min > hardRunningMin) || (s.State == "waiting" && min > 60))
                {
                    s.State = "idle";
                    s.Subagents = 0;
                }
                if (s.State == "idle" && min >= 24 * 60)
                {
                    if (staleKeys == null) staleKeys = new List<string>();
                    staleKeys.Add(kv.Key);
                }
            }
            if (staleKeys != null) foreach (var k in staleKeys) sessions.Remove(k);
            Session pending;
            if (bubbleSticky && stickySid != "" && (!sessions.TryGetValue(stickySid, out pending) || pending.State != "waiting"))
                ReleaseWaitingBubble(stickySid, true, true);
            PruneEndedSessions(t);
            RollDay();
            TrackClaudeTime(t);
            AnnounceFeats();
            CheckCare(t);
            UpdateChip();
            curLevel = Growth.Level(stats.Xp);
            if (gamePoolReleaseAt > 0 && !gameOn && clock.Elapsed.TotalMilliseconds >= gamePoolReleaseAt) ReleaseGamePools();
            foreach (var kv in sessions)
            {
                var s = kv.Value;
                double silentMin = (t - s.Last).TotalMinutes;
                bool longTask = s.Subagents > 0 || IsLongRunningTool(s.LastTool);
                int limitMin = longTask ? longStuckMin : baseStuckMin;
                if (s.Subagents > 0 && silentMin > (s.State == "running" ? longStuckMin : 10))
                    s.Subagents = 0;
                if (s.State != "running" || s.StuckWarned || silentMin < limitMin) continue;
                s.StuckWarned = true;
                string msg = longTask
                    ? ProjectTag(s) + "后台任务跑了挺久，要去看一眼吗？（已 " + limitMin + " 分钟）"
                    : ProjectTag(s) + "已经 " + limitMin + " 分钟没动静了，是在跑很久的命令，还是卡住了？去看看吧～";
                Overlay("waiting", 1);
                if (!bubbleSticky) Say(msg, 1, 10000, true);
                Notify(longTask ? "后台任务耗时较长" : "是不是卡住了？", msg, s);
            }
            FlushDirtyStats(false);
        }

        // ------------------------------------------------------------ 事件

        void DisposeEventWatcher()
        {
            var w = eventsWatcher;
            eventsWatcher = null;
            if (w != null)
            {
                try { w.EnableRaisingEvents = false; w.Error -= OnEventWatcherError; w.Dispose(); } catch { }
            }
        }

        void StartEventWatcher()
        {
            if (isClosed) return;
            DisposeEventWatcher();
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
                eventsWatcher.Error += OnEventWatcherError;
                eventsWatcher.EnableRaisingEvents = true;
            }
            catch (Exception e) { Program.Log("启动事件监听失败: " + e.Message); }
        }

        void OnEventWatcherError(object sender, ErrorEventArgs e)
        {
            if (isClosed || !ReferenceEquals(sender, eventsWatcher)) return;
            var ex = e != null ? e.GetException() : null;
            Program.Log("事件监听异常，准备重建: " + (ex != null ? ex.Message : "unknown"));
            ScheduleRestartEventWatcher();
        }

        void ScheduleRestartEventWatcher()
        {
            if (isClosed || Interlocked.Exchange(ref watcherRestartPending, 1) != 0) return;
            long lastTicks = Interlocked.Read(ref lastWatcherRestartUtc);
            double elapsed = (DateTime.UtcNow.Ticks - lastTicks) / (double)TimeSpan.TicksPerMillisecond;
            int delayMs = elapsed >= 2000 ? 0 : (int)Math.Ceiling(2000 - elapsed);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (delayMs > 0) Thread.Sleep(delayMs);
                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        Interlocked.Exchange(ref watcherRestartPending, 0);
                        if (isClosed) return;
                        Interlocked.Exchange(ref lastWatcherRestartUtc, DateTime.UtcNow.Ticks);
                        StartEventWatcher();
                        PollEvents();
                    }));
                }
                catch { Interlocked.Exchange(ref watcherRestartPending, 0); }
            });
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

        long processingConsumedOffset;
        DateTime processingCreationUtc = DateTime.MinValue;

        void ResetProcessingOffset()
        {
            processingConsumedOffset = 0;
            processingCreationUtc = DateTime.MinValue;
        }

        // Node 打开文件时允许重命名，读方要等一批完整写完才能取走，界面线程不等待锁。
        bool TryClaimEventBatch()
        {
            if (!File.Exists(eventsFile) || new FileInfo(eventsFile).Length == 0) return false;
            string gate = eventsFile + ".lock";
            try
            {
                using (new FileStream(gate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                {
                    if (!File.Exists(eventsFile) || File.Exists(processingFile)) return false;
                    File.Move(eventsFile, processingFile);
                    return true;
                }
            }
            catch (IOException)
            {
                if (File.Exists(gate) && DateTime.UtcNow - File.GetLastWriteTimeUtc(gate) > TimeSpan.FromSeconds(30))
                {
                    // 仅回收崩溃遗留且无持有者的锁。正在使用的句柄会使独占打开失败。
                    try { using (new FileStream(gate, FileMode.Open, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { } }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                return false;
            }
            catch (UnauthorizedAccessException) { return false; }
        }

        void PollEvents()
        {
            try
            {
                if (!File.Exists(processingFile))
                {
                    ResetProcessingOffset();
                    if (!TryClaimEventBatch()) return;
                }
                else if (new FileInfo(processingFile).Length == 0)
                {
                    ResetProcessingOffset();
                    try { File.Delete(processingFile); } catch { return; }
                    if (!TryClaimEventBatch()) return;
                }
                DateTime createdUtc = File.GetCreationTimeUtc(processingFile);
                string text = null;
                long endOffset = 0;
                bool alreadyConsumed = false;
                using (var fs = new FileStream(processingFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long len = fs.Length;
                    if (createdUtc != processingCreationUtc || len < processingConsumedOffset)
                    {
                        processingCreationUtc = createdUtc;
                        processingConsumedOffset = 0;
                    }
                    if (len <= processingConsumedOffset)
                    {
                        alreadyConsumed = true;
                    }
                    else
                    {
                        if (processingConsumedOffset > 0)
                            fs.Seek(processingConsumedOffset, SeekOrigin.Begin);
                        int remain = (int)Math.Min(len - processingConsumedOffset, 8L * 1024 * 1024);
                        var buf = new byte[remain];
                        int readTotal = 0;
                        while (readTotal < buf.Length)
                        {
                            int r = fs.Read(buf, readTotal, buf.Length - readTotal);
                            if (r <= 0) break;
                            readTotal += r;
                        }
                        endOffset = processingConsumedOffset + readTotal;
                        int bomSkip = (processingConsumedOffset == 0 && readTotal >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF) ? 3 : 0;
                        text = Encoding.UTF8.GetString(buf, bomSkip, readTotal - bomSkip);
                    }
                }
                if (alreadyConsumed)
                {
                    ClearProcessingFile();
                    return;
                }
                processingConsumedOffset = endOffset;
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
                ClearProcessingFile();
            }
            catch (IOException) { /* 文件正被 hook 占用，下次再读 */ }
            catch (Exception e) { Program.Log("读取事件失败: " + e); }
        }

        void ClearProcessingFile()
        {
            try
            {
                File.Delete(processingFile);
                ResetProcessingOffset();
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException)
                {
                    try
                    {
                        using (new FileStream(processingFile, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
                        ResetProcessingOffset();
                        Program.Log("删除事件临时文件被占用，已截断为 0 字节防重复入账: " + ex.Message);
                    }
                    catch (Exception te)
                    {
                        Program.Log("截断事件临时文件失败: " + te.Message);
                    }
                }
                else
                {
                    Program.Log("删除事件临时文件失败: " + ex.Message);
                }
            }
        }

        void ReleaseWaitingBubble(string sid, bool recent, bool wasWaiting)
        {
            if (recent && wasWaiting && bubbleSticky && (string.IsNullOrEmpty(stickySid) || stickySid == sid))
            {
                bubbleSticky = false;
                stickySid = "";
                bubbleUntil = DateTime.Now.AddMilliseconds(400);
                RestorePendingWait(sid);
            }
        }

        void Apply(Dictionary<string, object> d, long ts, bool live)
        {
            string prevBase = BaseState();
            string ev = Json.Str(d, "ev"), sid = Json.Str(d, "sid"), tool = Json.Str(d, "tool"), detail = Json.Str(d, "detail");
            string ntKind = Json.Str(d, "ntype");
            if (ev == "Stop" && (ntKind == "permission_prompt" || ntKind == "elicitation_dialog"))
                ev = "Notification";
            DateTime when = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ts).ToLocalTime();
            if (ev == "SessionStart") endedSessions.Remove(sid);
            bool ended = endedSessions.ContainsKey(sid);
            Session s;
            bool created = !sessions.TryGetValue(sid, out s);
            if (created) s = new Session { Last = when };
            string sourceApp = Json.Str(d, "app");
            string turn = Json.Str(d, "turn");
            // 旧轮次结束回调可能比新请求到得更晚，只结算旧轮次，不打断当前工作。
            bool otherTurn = (ev == "Stop" || ev == "StopFailure" || ev == "TaskCanceled") &&
                !s.TurnClosed && s.CurrentTurn.Length > 0 && turn.Length > 0 && turn != s.CurrentTurn;
            if (!AcceptTurn(s, ev, sid, sourceApp.Length == 0 ? s.App : sourceApp, turn, ts)) return;
            if (created && !ended) sessions[sid] = s;
            if (!otherTurn && when > s.Last) s.Last = when;
            // 异步 hook 可能晚到：比这个会话已处理过的事件更早的，只记统计和经验，不改状态、不说话
            bool fresh = !ended && !otherTurn && ts >= s.StateTs;
            if (fresh) s.StateTs = ts;
            bool recent = fresh && (DateTime.Now - when).TotalMinutes < 60;
            bool talk = live && fresh;
            RollDay();
            bool today = when.ToString("yyyy-MM-dd") == stats.Today;
            if ((fresh || s.Project == "") && Json.Str(d, "cwd") != "") s.Project = Json.Str(d, "cwd");
            if ((fresh || s.App == "") && sourceApp != "") s.App = sourceApp.ToLowerInvariant();
            if ((fresh || s.Transcript == "") && Json.Str(d, "tp") != "") s.Transcript = Json.Str(d, "tp");
            if (fresh) s.StuckWarned = false;
            if (live || fresh) WakeFrameRate();
            bool wasWaiting = s.State == "waiting";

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
                    ReleaseWaitingBubble(sid, recent, wasWaiting);
                    if (fresh) s.PromptAt = when;
                    if (fresh) { s.Files.Clear(); s.Commands = 0; s.Subagents = 0; s.LastTool = ""; }
                    GainXp(Growth.XpPrompt, live);
                    if (talk) Tell(s, sid, "思考中", "收到～让我想想…", 1, 2500);
                    break;
                case "PreToolUse":
                    if (recent) s.State = "running";
                    ReleaseWaitingBubble(sid, recent, wasWaiting);
                    if (fresh && tool != "") s.LastTool = tool;
                    if (talk) { Tell(s, sid, "工作中", ToolText(tool, detail), 0, 3000); Beat(); ActionBeat(tool); }
                    break;
                case "PostToolUse":
                    stats.Tools++;
                    if (today) stats.TodayTools++;
                    RecordAppTool(s.App, today);
                    CountWork(s, tool, detail);
                    if (recent) s.State = "running";
                    ReleaseWaitingBubble(sid, recent, wasWaiting);
                    if (fresh) s.LastTool = null;
                    GainXp(Growth.XpTool, live);
                    if (talk && Json.Str(d, "kind") != "")
                    {
                        bool failed = Json.Num(d, "fail") != 0;
                        ToolResult(Json.Str(d, "kind"), failed);
                        ActionResult(failed);
                    }
                    break;
                case "PostToolUseFailure":
                    stats.Tools++;
                    if (today) stats.TodayTools++;
                    RecordAppTool(s.App, today);
                    CountWork(s, tool, detail);
                    if (recent) s.State = "running";
                    ReleaseWaitingBubble(sid, recent, wasWaiting);
                    if (fresh) s.LastTool = null;
                    if (talk && DateTime.Now >= failOverlayCooldown) PlayCue("fail");
                    if (talk && Json.Str(d, "kind") != "") { ToolResult(Json.Str(d, "kind"), true); ActionResult(true); }
                    else if (talk && DateTime.Now >= failOverlayCooldown)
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
                        PendingWait(s, sid, (tool == "Bash" || tool == "PowerShell") && detail.Length > 0
                            ? "要运行 " + detail + " 吗？" : ToolText(tool, detail));
                        Chime();
                        Notify("需要你确认", ProjectTag(s) + ToolText(tool, detail), s);
                    }
                    break;
                case "Notification":
                {
                    string nt = Json.Str(d, "ntype");
                    if (nt == "permission_prompt" || nt == "elicitation_dialog")
                    {
                        if (recent) s.State = "waiting";
                        string text = Json.Str(d, "msg") == "" ? "需要你确认一下～" : Zh(Json.Str(d, "msg"));
                        if (talk) Overlay("waving", 1);
                        if (talk && (!wasWaiting || string.IsNullOrEmpty(s.WaitMessage))) PendingWait(s, sid, text);
                        if (talk) Notify("需要你确认", ProjectTag(s) + text, s);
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
                    ReleaseWaitingBubble(sid, recent, wasWaiting);
                    break;
                case "SubagentStop":
                    if (s.Subagents > 0) s.Subagents--;
                    GainXp(Growth.XpSubagent, live);
                    break;
                case "PreCompact":
                    if (recent) s.State = "running";
                    if (talk) Say("整理一下记忆…", 1, 3000);
                    break;
                case "TaskCanceled":
                    if (!fresh) break;
                    s.State = "idle";
                    s.Subagents = 0;
                    s.LastTool = "";
                    s.PromptAt = null;
                    s.WaitMessage = "";
                    s.StuckWarned = false;
                    s.Files.Clear(); s.Commands = 0;
                    ReleaseWaitingBubble(sid, true, wasWaiting);
                    if (talk && !bubbleSticky) Tell(s, sid, "已取消", "好，先停在这里。", 1, 2300);
                    break;
                case "Stop":
                {
                    stats.Completes++;
                    if (today) stats.TodayCompletes++;
                    RecordAppComplete(s.App, today);
                    MarkActive(when);
                    if (when.Hour < 5) Unlock("night_owl", live);
                    else if (when.Hour >= 5 && when.Hour < 8) Unlock("early_bird", live);
                    if (recent) s.State = "review";
                    ReleaseWaitingBubble(sid, recent, wasWaiting);
                    if (recent && s.Transcript != "") RefreshCtx(s, talk);
                    var span = TimeSpan.Zero;
                    if (fresh && s.PromptAt.HasValue && when > s.PromptAt.Value)
                    {
                        span = when - s.PromptAt.Value;
                        if (span.TotalMinutes >= 30) Unlock("marathon", live);
                    }
                    string took = fresh ? WorkSummary(s, span) : "";
                    if (fresh) { s.PromptAt = null; s.Subagents = 0; s.LastTool = ""; }
                    if (talk)
                    {
                        ActionResult(false);
                        Overlay("jumping", 1);
                        string[] done = { "完成啦！来看看吧～", "做好了，要检查一下吗？", "搞定～等你验收哦。" };
                        string doneText = MyLine("完成", done[rnd.Next(done.Length)]) + took;
                        Tell(s, sid, "待验收", doneText + "  +" + Growth.XpComplete + " XP", 1, 5000);
                        PlayCue("complete");
                        Notify("任务完成", ProjectTag(s) + doneText, s);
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
                    ReleaseWaitingBubble(sid, recent, wasWaiting);
                    if (fresh) { s.Subagents = 0; s.LastTool = ""; s.PromptAt = null; }
                    if (talk)
                    {
                        string err = Json.Str(d, "error");
                        ActionResult(true);
                        Tell(s, sid, "出错了", "呜…请求失败了" + (err == "" ? "。" : "：" + err), 2, 6000);
                        PlayCue("fail");
                        Notify("请求失败", ProjectTag(s) + (err == "" ? "请求失败了" : err), s);
                    }
                    break;
                case "SessionEnd":
                    sessions.Remove(sid);
                    endedSessions[sid] = DateTime.Now;
                    PruneEndedSessions(DateTime.Now);
                    ReleaseWaitingBubble(sid, true, true);
                    if (talk) { Overlay("waving", 1); Say("下次见～", 1, 2500); }
                    break;
            }
            string curBase = BaseState();
            lastBaseState = curBase;
            HealTopmostIfNeeded(prevBase, curBase);
            statsDirty = true;
            CheckFeats(live);
        }

        void HealTopmostIfNeeded(string prevBase, string curBase)
        {
            if (string.Equals(prevBase, curBase, StringComparison.Ordinal)) return;
            if (curBase != "waiting" && curBase != "review") return;
            if (!IsVisible || autoHidden) return;
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            try { if (cfg.HideInFullscreen && Desk.ForegroundFullscreen(hwnd)) return; }
            catch (Exception e) { Program.Log("全屏检测失败: " + e.Message); }
            EnsureTopmost();
        }

        void EnsureTopmost()
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero) Desk.EnsureTopmostNoActivate(hwnd);
            }
            catch (Exception e) { Program.Log("置顶自愈失败: " + e.Message); }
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

        // 提示音（严格白名单映射到 assets\*.wav，<= 2MB；waiting 缺失/失败时回退 Asterisk，complete/fail 静默）
        static readonly Dictionary<string, string> CueFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "waiting", "waiting.wav" },
            { "complete", "complete.wav" },
            { "fail", "fail.wav" },
        };
        const long MaxCueBytes = 2L * 1024 * 1024;
        const int MaxConfigBytes = 256 * 1024;
        const double CueCooldownSeconds = 5.0;
        readonly object cueLock = new object();
        System.Media.SoundPlayer activeCuePlayer;
        long cueSeq;
        long cuePlayedSeq;
        readonly HashSet<string> cueInFlight = new HashSet<string>(StringComparer.Ordinal);
        DateTime lastChime = DateTime.MinValue;
        readonly Dictionary<string, DateTime> lastCueAt = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        static bool TryReadBoundedBytes(FileStream fs, int maxBytes, out byte[] data)
        {
            data = null;
            if (fs.Length < 0 || fs.Length > maxBytes) return false;
            using (var ms = new MemoryStream((int)Math.Min(fs.Length, maxBytes)))
            {
                var buf = new byte[8192];
                int total = 0;
                while (true)
                {
                    int want = Math.Min(buf.Length, maxBytes - total + 1);
                    int r = fs.Read(buf, 0, want);
                    if (r <= 0) break;
                    total += r;
                    if (total > maxBytes) return false;
                    ms.Write(buf, 0, r);
                }
                data = ms.ToArray();
                return true;
            }
        }

        static bool IsValidWaveHeader(byte[] data)
        {
            return data != null && data.Length >= 12
                && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
                && data[8] == (byte)'W' && data[9] == (byte)'A' && data[10] == (byte)'V' && data[11] == (byte)'E';
        }

        internal static string ResolveCuePath(string kind, string baseDir)
        {
            long len; DateTime mtime;
            return ResolveCueFile(kind, baseDir, out len, out mtime);
        }

        static string ResolveCueFile(string kind, string baseDir, out long length, out DateTime mtimeUtc)
        {
            length = 0; mtimeUtc = DateTime.MinValue;
            if (string.IsNullOrEmpty(kind) || string.IsNullOrEmpty(baseDir)) return null;
            string fileName;
            if (!CueFiles.TryGetValue(kind, out fileName)) return null;
            try
            {
                string assetsDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, "assets"));
                string full = ResolveAssetPath(fileName, baseDir);
                if (full == null || !IsSafeFileUnderDir(full, assetsDir)) return null;
                var fi = new FileInfo(full);
                if (!fi.Exists || (fi.Attributes & UnsafeFileAttrs) != 0) return null;
                if (fi.Length <= 0 || fi.Length > MaxCueBytes) return null;
                length = fi.Length;
                mtimeUtc = fi.LastWriteTimeUtc;
                return full;
            }
            catch (Exception e)
            {
                Program.Log("校验提示音失败 (" + kind + "): " + e.Message);
                return null;
            }
        }

        static byte[] TryReadValidCueBytes(string kind, string baseDir)
        {
            string fileName;
            if (string.IsNullOrEmpty(kind) || string.IsNullOrEmpty(baseDir) || !CueFiles.TryGetValue(kind, out fileName))
                return null;
            try
            {
                string assetsDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, "assets"));
                string full = ResolveAssetPath(fileName, baseDir);
                if (full == null || !IsSafeFileUnderDir(full, assetsDir)) return null;
                using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length <= 0 || fs.Length > MaxCueBytes) return null;
                    byte[] data;
                    if (!TryReadBoundedBytes(fs, (int)MaxCueBytes, out data)) return null;
                    if (!IsValidWaveHeader(data))
                    {
                        Program.Log("提示音文件头无效（非 RIFF/WAVE）：" + fileName);
                        return null;
                    }
                    return data;
                }
            }
            catch (Exception e)
            {
                Program.Log("读取提示音失败 (" + kind + "): " + e.Message);
                return null;
            }
        }

        bool IsCueInCooldownLocked(string kind, DateTime now)
        {
            if (kind == "waiting")
                return (now - lastChime).TotalSeconds < CueCooldownSeconds;
            DateTime prev;
            return lastCueAt.TryGetValue(kind, out prev) && (now - prev).TotalSeconds < CueCooldownSeconds;
        }

        void RecordCuePlayedLocked(string kind, DateTime now)
        {
            if (kind == "waiting") lastChime = now;
            lastCueAt[kind] = now;
        }

        void ResetChimeCooldown()
        {
            lock (cueLock)
            {
                lastChime = DateTime.MinValue;
                lastCueAt.Remove("waiting");
            }
        }

        bool PlayCue(string kind)
        {
            if (!cfg.Sound || isClosed || string.IsNullOrEmpty(kind) || !CueFiles.ContainsKey(kind)) return false;
            DateTime now = DateTime.Now;
            lock (cueLock)
            {
                if (isClosed || IsCueInCooldownLocked(kind, now) || !cueInFlight.Add(kind))
                    return false;
            }
            string baseDir = !string.IsNullOrEmpty(Program.AppDir) ? Program.AppDir : AppDomain.CurrentDomain.BaseDirectory;
            long mySeq = Interlocked.Increment(ref cueSeq);
            try
            {
                bool queued = ThreadPool.QueueUserWorkItem(_ => PlayCueWorker(kind, baseDir, mySeq));
                if (!queued)
                {
                    lock (cueLock) { cueInFlight.Remove(kind); }
                    return false;
                }
                return true;
            }
            catch
            {
                lock (cueLock) { cueInFlight.Remove(kind); }
                return false;
            }
        }

        void PlayCueWorker(string kind, string baseDir, long mySeq)
        {
            try
            {
                if (isClosed) return;
                lock (cueLock)
                {
                    if (isClosed || mySeq <= cuePlayedSeq) return;
                }
                byte[] wavBytes = TryReadValidCueBytes(kind, baseDir);
                bool playFallback = false;
                if (wavBytes == null)
                {
                    if (kind != "waiting") return;
                    playFallback = true;
                }
                System.Media.SoundPlayer prevPlayer = null;
                System.Media.SoundPlayer nextPlayer = null;
                MemoryStream ms = null;
                try
                {
                    if (wavBytes != null)
                    {
                        ms = new MemoryStream(wavBytes, false);
                        nextPlayer = new System.Media.SoundPlayer(ms);
                    }
                    lock (cueLock)
                    {
                        cueInFlight.Remove(kind);
                        if (isClosed || mySeq <= cuePlayedSeq) return;
                        DateTime playNow = DateTime.Now;
                        if (IsCueInCooldownLocked(kind, playNow)) return;
                        RecordCuePlayedLocked(kind, playNow);
                        cuePlayedSeq = mySeq;
                        prevPlayer = activeCuePlayer;
                        activeCuePlayer = nextPlayer;
                    }
                    if (prevPlayer != null)
                    {
                        try { prevPlayer.Stop(); } catch { }
                    }
                    if (playFallback)
                    {
                        try { System.Media.SystemSounds.Asterisk.Play(); }
                        catch (Exception e) { Program.Log("播放系统提示音失败: " + e.Message); }
                        return;
                    }
                    try
                    {
                        nextPlayer.PlaySync();
                    }
                    catch (Exception e)
                    {
                        bool current;
                        lock (cueLock) { current = !isClosed && cuePlayedSeq == mySeq; }
                        if (current)
                            Program.Log("播放提示音失败 (" + kind + "): " + e.Message);
                    }
                }
                finally
                {
                    if (nextPlayer != null)
                    {
                        lock (cueLock)
                        {
                            if (ReferenceEquals(activeCuePlayer, nextPlayer))
                                activeCuePlayer = null;
                        }
                        try { nextPlayer.Dispose(); } catch { }
                    }
                    if (ms != null)
                    {
                        try { ms.Dispose(); } catch { }
                    }
                }
            }
            catch (Exception e)
            {
                Program.Log("播放提示音异常 (" + kind + "): " + e.Message);
            }
            finally
            {
                lock (cueLock) { cueInFlight.Remove(kind); }
            }
        }

        void DisposeCuePlayer()
        {
            long stopSeq = Interlocked.Increment(ref cueSeq);
            System.Media.SoundPlayer cur;
            lock (cueLock)
            {
                if (stopSeq > cuePlayedSeq) cuePlayedSeq = stopSeq;
                cur = activeCuePlayer;
                activeCuePlayer = null;
            }
            if (cur != null)
            {
                try { cur.Stop(); } catch { }
            }
        }

        void Chime()
        {
            PlayCue("waiting");
        }

        // Lv.12 收藏品：完成任务时抽到一件，等当前气泡说完再宣布
        void GiveTreasure()
        {
            var t = Treasures.Roll(rnd);
            if (stats.Treasures == null) stats.Treasures = new Dictionary<string, int>();
            int n;
            stats.Treasures.TryGetValue(t.Id, out n);
            stats.Treasures[t.Id] = n + 1;
            if (n == 0) MarkMilestone("treasure:" + t.Id);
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
            for (int lv = before + 1; lv <= after; lv++) MarkMilestone("lv" + lv);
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
            if (!Json.Save(statsFile, stats))
            {
                retryStatsAt = DateTime.UtcNow.AddSeconds(statsBackoff);
                statsBackoff = Math.Min(60, statsBackoff * 2);
                return;
            }
            statsDirty = false;
            statsUrgent = false;
            statsBackoff = 1;
            retryStatsAt = DateTime.MinValue;
            lastStatsSave = DateTime.UtcNow;
        }

        void FlushDirtyStats(bool force)
        {
            if (!statsDirty) return;
            if (!force && DateTime.UtcNow < retryStatsAt) return;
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
            if (festKind == null || stats.FestivalDay == today || !IsVisible || idle > 60 || bubbleSticky || bubbleHover || bubbleQueue.Count > 0 || DateTime.Now < bubbleUntil || dragging) return;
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
            try { myLines = st == DateTime.MinValue ? new Dictionary<string, List<string>>() : ParseLines(File.ReadAllLines(LinesFile, Encoding.UTF8)); linesStamp = st; }
            catch (Exception e) { Program.Log("读取台词文件失败: " + e.Message); } // 记事本正在保存，下次再读
        }

        // 你写了这一组台词时，一半机会用你的
        string MyLine(string key, string fallback)
        {
            List<string> l;
            if (myLines.TryGetValue(key, out l) && l.Count > 0 && rnd.Next(2) == 0) return l[rnd.Next(l.Count)];
            return fallback;
        }

        static bool TrySanitizeNotepadPath(string path, string label, out string fullPath)
        {
            fullPath = null;
            if (string.IsNullOrEmpty(path))
            {
                Program.Log("拒绝打开空的" + label + "路径");
                return false;
            }
            if (path.IndexOf('"') >= 0 || path.IndexOf('\r') >= 0 || path.IndexOf('\n') >= 0 || path.IndexOf('\0') >= 0)
            {
                Program.Log("拒绝打开含非法字符的" + label + "路径");
                return false;
            }
            string full = System.IO.Path.GetFullPath(path);
            if (full.IndexOf('"') >= 0 || full.IndexOf('\r') >= 0 || full.IndexOf('\n') >= 0 || full.IndexOf('\0') >= 0)
            {
                Program.Log("拒绝打开含非法字符的" + label + "路径");
                return false;
            }
            fullPath = full;
            return true;
        }

        static void LaunchNotepad(string fullPath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = System.IO.Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                Arguments = "\"" + fullPath + "\"",
                UseShellExecute = false
            };
            using (Process.Start(psi)) { }
        }

        void EditLines()
        {
            try
            {
                string full;
                if (!TrySanitizeNotepadPath(LinesFile, "台词文件", out full))
                {
                    Say("台词文件打不开…", 1, 3000, true);
                    return;
                }
                if (!File.Exists(full)) File.WriteAllText(full, LinesTemplate, new UTF8Encoding(true));
                LaunchNotepad(full);
                Say("写好保存就行，我马上就会说～", 1, 3000, true);
            }
            catch (Exception e) { Program.Log("打开台词文件失败: " + e.Message); Say("台词文件打不开…", 1, 3000, true); }
        }

        // ------------------------------------------------------------ config.json 编辑与安全热重载（300ms 防抖，忽略自身保存）

        void EditConfig()
        {
            try
            {
                string full;
                if (!TrySanitizeNotepadPath(configFile, "配置文件", out full))
                {
                    Say("配置文件打不开…", 1, 3000, true);
                    return;
                }
                if (!File.Exists(full)) SaveConfig();
                LaunchNotepad(full);
                Say("改好 config.json 保存就行，稍后自动生效～", 1, 3500, true);
            }
            catch (Exception e)
            {
                Program.Log("打开配置文件失败: " + e.Message);
                Say("配置文件打不开…", 1, 3000, true);
            }
        }

        void DisposeConfigWatcher()
        {
            var t = configReloadTimer;
            configReloadTimer = null;
            if (t != null) { try { t.Stop(); } catch { } }
            var w = configWatcher;
            configWatcher = null;
            if (w != null)
            {
                try { w.EnableRaisingEvents = false; w.Error -= OnConfigWatcherError; w.Dispose(); } catch { }
            }
        }

        void StartConfigWatcher()
        {
            if (isClosed) return;
            DisposeConfigWatcher();
            try
            {
                Directory.CreateDirectory(Program.DataDir);
                configWatcher = new FileSystemWatcher(Program.DataDir, "config.json")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false
                };
                FileSystemEventHandler onChg = (s, e) => ScheduleConfigReload();
                RenamedEventHandler onRen = (s, e) => ScheduleConfigReload();
                configWatcher.Changed += onChg;
                configWatcher.Created += onChg;
                configWatcher.Renamed += onRen;
                configWatcher.Error += OnConfigWatcherError;
                configWatcher.EnableRaisingEvents = true;
            }
            catch (Exception e) { Program.Log("启动配置监听失败: " + e.Message); }
        }

        void OnConfigWatcherError(object sender, ErrorEventArgs e)
        {
            if (isClosed || !ReferenceEquals(sender, configWatcher)) return;
            var ex = e != null ? e.GetException() : null;
            Program.Log("配置监听异常，准备重建: " + (ex != null ? ex.Message : "unknown"));
            if (Interlocked.Exchange(ref configWatcherRestartPending, 1) != 0) return;
            long lastTicks = Interlocked.Read(ref lastConfigWatcherRestartUtc);
            double elapsed = (DateTime.UtcNow.Ticks - lastTicks) / (double)TimeSpan.TicksPerMillisecond;
            int delayMs = elapsed >= 2000 ? 0 : (int)Math.Ceiling(2000 - elapsed);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (delayMs > 0) Thread.Sleep(delayMs);
                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        Interlocked.Exchange(ref configWatcherRestartPending, 0);
                        if (isClosed) return;
                        Interlocked.Exchange(ref lastConfigWatcherRestartUtc, DateTime.UtcNow.Ticks);
                        StartConfigWatcher();
                        OnConfigReloadDebounce();
                    }));
                }
                catch { Interlocked.Exchange(ref configWatcherRestartPending, 0); }
            });
        }

        void ScheduleConfigReload()
        {
            if (isClosed || savingConfig) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (isClosed) return;
                    if (configReloadTimer == null)
                    {
                        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                        timer.Tick += (s, e) =>
                        {
                            timer.Stop();
                            OnConfigReloadDebounce();
                        };
                        configReloadTimer = timer;
                    }
                    configReloadTimer.Stop();
                    configReloadTimer.Start();
                }));
            }
            catch { }
        }

        void OnConfigReloadDebounce()
        {
            if (isClosed || !File.Exists(configFile)) return;
            DateTime mtime = DateTime.MinValue;
            try { mtime = File.GetLastWriteTimeUtc(configFile); } catch { return; }
            if (mtime == lastConfigWriteUtc) return;
            if (mtime <= lastConfigWriteUtc && (DateTime.UtcNow - lastConfigSelfWriteUtc).TotalMilliseconds < 600) return;
            TryReloadConfig();
        }

        bool TryReloadConfig()
        {
            try
            {
                if (!File.Exists(configFile)) return false;
                if (!IsSafeFileUnderDir(configFile, Program.DataDir))
                {
                    Program.Log("热重载 config.json 失败: 路径无效或为符号链接/设备，保留旧配置");
                    return false;
                }
                DateTime snapshotWriteUtc = File.GetLastWriteTimeUtc(configFile);
                byte[] bytes;
                using (var fs = new FileStream(configFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (!TryReadBoundedBytes(fs, MaxConfigBytes, out bytes))
                    {
                        Program.Log("热重载 config.json 失败: 文件超过 256 KB 上限，保留旧配置");
                        return false;
                    }
                }
                int bomSkip = (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) ? 3 : 0;
                string raw = Encoding.UTF8.GetString(bytes, bomSkip, bytes.Length - bomSkip);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    Program.Log("热重载 config.json 失败: 文件为空，保留旧配置");
                    return false;
                }
                var probe = Json.S.DeserializeObject(raw) as Dictionary<string, object>;
                if (probe == null)
                {
                    Program.Log("热重载 config.json 失败: 根节点不是 JSON 对象，保留旧配置");
                    return false;
                }
                Config next = Json.S.Deserialize<Config>(raw);
                if (next == null)
                {
                    Program.Log("热重载 config.json 失败: 反序列化为空，保留旧配置");
                    return false;
                }
                next.Sanitize();
                lastConfigWriteUtc = snapshotWriteUtc;

                Config prev = cfg;
                cfg = next;
                configSnapshot = ConfigMap(cfg);
                Desk.SetExtraApps(cfg.ExtraApps);
                if (Math.Abs(scale - cfg.Scale) > 0.001)
                {
                    double oldW = Width, oldH = Height;
                    ApplyScale(cfg.Scale, false);
                    if (!double.IsNaN(oldW) && !double.IsNaN(oldH) && !double.IsNaN(Left) && !double.IsNaN(Top))
                    {
                        Left += (oldW - Width) / 2;
                        Top += oldH - Height;
                    }
                }
                ApplyScaling();
                Title = cfg.PetName;
                if (tray != null)
                {
                    try { tray.Text = TruncateTrayText(cfg.PetName + " · 桌宠"); } catch { }
                }
                string prevSheet = string.IsNullOrEmpty(prev.Spritesheet) ? "firefly-spritesheet.png" : prev.Spritesheet;
                string nextSheet = string.IsNullOrEmpty(cfg.Spritesheet) ? "firefly-spritesheet.png" : cfg.Spritesheet;
                if (!string.Equals(prevSheet, nextSheet, StringComparison.OrdinalIgnoreCase))
                    ReloadSpritesAndTrayIcon();
                if (prev.Festive != cfg.Festive || !string.Equals(prev.Birthday, cfg.Birthday, StringComparison.Ordinal))
                    festDay = null;
                if (!cfg.Perch && perched) StartPerchReturn();
                if (!cfg.HideInFullscreen && autoHidden) { autoHidden = false; Show(); EnsureTopmost(); }
                if (prev.Bubbles != cfg.Bubbles) SyncBubbleMode();
                if (sprite != null && (sprite.ContextMenu == null || !sprite.ContextMenu.IsOpen))
                    sprite.ContextMenu = BuildMenu();
                WakeFrameRate();
                Program.Log("已热重载 config.json");
                return true;
            }
            catch (Exception e)
            {
                Program.Log("热重载 config.json 失败，保留旧配置: " + e.Message);
                return false;
            }
        }

        // ------------------------------------------------------------ 上下文快满提醒：只读会话记录末尾那条回复里的 token 数，不看聊天内容

        Session ctxWarnSession; DateTime ctxWarnAt;

        static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
        static System.Text.RegularExpressions.Regex MakeRx(string pattern, System.Text.RegularExpressions.RegexOptions opts)
        {
            return new System.Text.RegularExpressions.Regex(pattern, opts, RegexTimeout);
        }

        static readonly System.Text.RegularExpressions.Regex RxUsage = MakeRx("(?<!\\\\)\"usage\"\\s*:\\s*\\{", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxAssistantType = MakeRx("(?<!\\\\)\"type\"\\s*:\\s*\"assistant\"", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxSidechainTrue = MakeRx("(?<!\\\\)\"isSidechain\"\\s*:\\s*true\\b", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxModel = MakeRx("(?<!\\\\)\"model\"\\s*:\\s*\"([^\"]+)\"", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxModel1M = MakeRx("(^|[^a-zA-Z0-9])1m([^a-zA-Z0-9]|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxModelGemini = MakeRx("^gemini-", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxInputTok = MakeRx("\"input_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxCacheCreateTok = MakeRx("\"cache_creation_input_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxCacheReadTok = MakeRx("\"cache_read_input_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxAgyType = MakeRx("\"(?:[a-zA-Z0-9_]*type|kind|event|step)\"\\s*:\\s*\"(?:[A-Z0-9_]*_)?PLANNER_RESPONSE\"", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxAgyCacheReadTok = MakeRx("\"cache_read_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxOutputTok = MakeRx("\"output_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxCodexTokenCount = MakeRx("\"type\"\\s*:\\s*\"token_count\"|\"token_count\"\\s*:\\s*(?:\\{|[^,}\\]]+,\\s*\"last_token_usage\"\\s*:\\s*\\{)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxLastTokenUsage = MakeRx("\"last_token_usage\"\\s*:\\s*\\{", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxTotalTok = MakeRx("\"total_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxModelCtxWin = MakeRx("\"model_context_window\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);

        // 剥离 Windows 扩展长路径前缀（\\?\UNC\ / //?/UNC/ / \\?\ / //?/），去首尾空白并拒收设备路径、空尾与含 NUL 的非法路径
        public static string NormalizeWinPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            string s = p.Trim();
            if (s.Length == 0 || s.IndexOf('\0') >= 0) return "";
            string bs = s.Replace('/', '\\');
            if (bs.StartsWith(@"\\.\", StringComparison.Ordinal) || string.Equals(bs, @"\\.", StringComparison.Ordinal))
                return "";
            if (bs.StartsWith(@"\\?\GlobalRoot", StringComparison.OrdinalIgnoreCase) && (bs.Length == 14 || bs[14] == '\\'))
                return "";
            if (bs.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                return "";
            if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) || s.StartsWith("//?/UNC/", StringComparison.OrdinalIgnoreCase))
            {
                string rest = s.Substring(8).Replace('/', '\\');
                return rest.Trim('\\').Length == 0 ? "" : @"\\" + rest;
            }
            if (s.StartsWith(@"\\?\", StringComparison.Ordinal) || s.StartsWith("//?/", StringComparison.Ordinal))
            {
                string rest = s.Substring(4).Replace('/', '\\');
                return rest.Trim('\\').Length == 0 ? "" : rest;
            }
            return s;
        }

        static bool IsAsciiLetter(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
        }

        static bool IsSafeLocalFilePath(string p)
        {
            if (string.IsNullOrEmpty(p) || p.Length < 3 || p.IndexOf('\0') >= 0) return false;
            if (!IsAsciiLetter(p[0]) || p[1] != ':' || p[2] != '\\') return false;
            if (p.IndexOf(':', 2) >= 0) return false;
            if (!System.IO.Path.IsPathRooted(p)) return false;
            try
            {
                string full = System.IO.Path.GetFullPath(p);
                return full.Length >= 3 && IsAsciiLetter(full[0]) && full[1] == ':' && full[2] == '\\';
            }
            catch { return false; }
        }

        // 窗口按 200K 算；用量已经超过 200K 的会话一定是 1M 窗口
        public static long ContextWindow(long tokens)
        {
            return ResolveContextWindowEx(tokens, null, 0, 0);
        }

        public static long ResolveContextWindow(long tokens, string model, long configWindow)
        {
            return ResolveContextWindowEx(tokens, model, configWindow, 0);
        }

        public static long ResolveContextWindowEx(long tokens, string model, long configWindow, long explicitWindow)
        {
            if (configWindow > 0) return configWindow;
            if (explicitWindow > 0) return explicitWindow;
            if (!string.IsNullOrEmpty(model))
            {
                try { if (RxModel1M.IsMatch(model) || RxModelGemini.IsMatch(model)) return 1000000; }
                catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { }
            }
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

        // 从 JSON 行中惰性定位不在字符串字面量内的匹配；requiredDepth > 0 时同时要求处于该对象层级且不在数组内
        static System.Text.RegularExpressions.Match FindJsonMatch(string line, System.Text.RegularExpressions.Regex rx, int requiredDepth, bool last)
        {
            try
            {
                var m = rx.Match(line);
                if (!m.Success) return null;
                bool inStr = false;
                int objDepth = 0, arrDepth = 0, pos = 0;
                System.Text.RegularExpressions.Match picked = null;
                while (m.Success)
                {
                    int target = m.Index;
                    while (pos < target)
                    {
                        char ch = line[pos++];
                        if (inStr)
                        {
                            if (ch == '\\') pos++;
                            else if (ch == '"') inStr = false;
                        }
                        else
                        {
                            if (ch == '"') inStr = true;
                            else if (ch == '{') objDepth++;
                            else if (ch == '}') objDepth--;
                            else if (ch == '[') arrDepth++;
                            else if (ch == ']') arrDepth--;
                        }
                    }
                    if (pos == target && !inStr && (requiredDepth <= 0 || (objDepth == requiredDepth && arrDepth == 0)))
                    {
                        picked = m;
                        if (!last) return picked;
                    }
                    m = m.NextMatch();
                }
                return picked;
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                return null;
            }
        }

        static string ExtractJsonBlock(string line, int openBraceIdx)
        {
            if (openBraceIdx < 0 || openBraceIdx >= line.Length || line[openBraceIdx] != '{') return null;
            bool inStr = false;
            int depth = 0;
            for (int i = openBraceIdx; i < line.Length; i++)
            {
                char ch = line[i];
                if (inStr)
                {
                    if (ch == '\\') i++;
                    else if (ch == '"') inStr = false;
                }
                else
                {
                    if (ch == '"') inStr = true;
                    else if (ch == '{') depth++;
                    else if (ch == '}')
                    {
                        depth--;
                        if (depth == 0) return line.Substring(openBraceIdx, i - openBraceIdx + 1);
                    }
                }
            }
            return null;
        }

        static long TokMatch(System.Text.RegularExpressions.Match m)
        {
            long v;
            return m != null && m.Success && long.TryParse(m.Groups[1].Value, out v) ? v : 0;
        }

        // 兼容既有签名（无重载冲突）：从会话记录末尾读取最后一条上下文用量与 model
        public static bool TryReadContextUsage(string path, out long tokens, out string model)
        {
            long windowLimit;
            return TryReadContextUsageEx(path, out tokens, out model, out windowLimit);
        }

        // 从会话记录末尾 512KB 逆向扫描 Claude Code / Antigravity / Codex 上下文用量；windowLimit > 0 表示记录内给出了精确上限
        public static bool TryReadContextUsageEx(string path, out long tokens, out string model, out long windowLimit)
        {
            tokens = 0; model = ""; windowLimit = 0;
            string normPath = NormalizeWinPath(path);
            if (!IsSafeLocalFilePath(normPath)) return false;
            try
            {
                if (Config.IsReservedDeviceName(System.IO.Path.GetFileName(normPath))) return false;
                FileAttributes attrs = File.GetAttributes(normPath);
                if ((attrs & UnsafeFileAttrs) != 0) return false;
                if ((attrs & FileAttributes.Directory) != 0)
                    throw new UnauthorizedAccessException("Access to the path '" + normPath + "' is denied.");
                using (var fs = new FileStream(normPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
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
                        if (l.Length < 10) continue;

                        // 1) Claude Code assistant usage
                        if (l.IndexOf("usage", StringComparison.Ordinal) >= 0 && l.IndexOf("assistant", StringComparison.Ordinal) >= 0)
                        {
                            var um = FindJsonMatch(l, RxUsage, 0, true);
                            if (um != null && FindJsonMatch(l, RxAssistantType, 1, false) != null && FindJsonMatch(l, RxSidechainTrue, 1, false) == null)
                            {
                                string us = ExtractJsonBlock(l, um.Index + um.Length - 1);
                                if (us != null)
                                {
                                    long sum = Tok(us, RxInputTok) + Tok(us, RxCacheCreateTok) + Tok(us, RxCacheReadTok) + Tok(us, RxOutputTok);
                                    if (sum > 0)
                                    {
                                        tokens = sum;
                                        var mm = FindJsonMatch(l, RxModel, 0, false);
                                        if (mm != null) model = mm.Groups[1].Value;
                                        return true;
                                    }
                                }
                            }
                        }

                        // 2) Antigravity PLANNER_RESPONSE（顶层字段，排除正文字符串与嵌套对象中的假片段）
                        if (l.IndexOf("PLANNER_RESPONSE", StringComparison.Ordinal) >= 0 && l.IndexOf("input_tokens", StringComparison.Ordinal) >= 0)
                        {
                            if (FindJsonMatch(l, RxAgyType, 1, false) != null)
                            {
                                var im = FindJsonMatch(l, RxInputTok, 1, true);
                                if (im != null)
                                {
                                    long sum = TokMatch(im) + TokMatch(FindJsonMatch(l, RxAgyCacheReadTok, 1, true)) + TokMatch(FindJsonMatch(l, RxOutputTok, 1, true));
                                    if (sum > 0)
                                    {
                                        tokens = sum;
                                        var mm = FindJsonMatch(l, RxModel, 1, false);
                                        if (mm != null) model = mm.Groups[1].Value;
                                        return true;
                                    }
                                }
                            }
                        }

                        // 3) Codex token_count（input_tokens 已包含 cached_input_tokens，绝不重复相加）
                        if (l.IndexOf("token_count", StringComparison.Ordinal) >= 0 && l.IndexOf("last_token_usage", StringComparison.Ordinal) >= 0)
                        {
                            if (FindJsonMatch(l, RxCodexTokenCount, 0, false) != null)
                            {
                                var lm = FindJsonMatch(l, RxLastTokenUsage, 0, true);
                                string lb = lm != null ? ExtractJsonBlock(l, lm.Index + lm.Length - 1) : null;
                                if (lb != null)
                                {
                                    long tot = TokMatch(FindJsonMatch(lb, RxTotalTok, 1, false));
                                    long sum = tot > 0 ? tot : TokMatch(FindJsonMatch(lb, RxInputTok, 1, false)) + TokMatch(FindJsonMatch(lb, RxOutputTok, 1, false));
                                    if (sum > 0)
                                    {
                                        tokens = sum;
                                        long win = TokMatch(FindJsonMatch(l, RxModelCtxWin, 0, true));
                                        if (win > 0) windowLimit = win;
                                        var mm = FindJsonMatch(l, RxModel, 0, false);
                                        if (mm != null) model = mm.Groups[1].Value;
                                        return true;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                if (!(e is FileNotFoundException || e is DirectoryNotFoundException))
                {
                    string name = "", full = "";
                    try { name = System.IO.Path.GetFileName(normPath); } catch { }
                    try { full = System.IO.Path.GetFullPath(normPath); } catch { }
                    string errMsg = e.Message ?? "";
                    if (!string.IsNullOrEmpty(name))
                    {
                        if (!string.IsNullOrEmpty(full))
                            errMsg = System.Text.RegularExpressions.Regex.Replace(errMsg, System.Text.RegularExpressions.Regex.Escape(full), name.Replace("$", "$$"), System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (!string.IsNullOrEmpty(normPath))
                            errMsg = System.Text.RegularExpressions.Regex.Replace(errMsg, System.Text.RegularExpressions.Regex.Escape(normPath), name.Replace("$", "$$"), System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    }
                    Program.Log("读取上下文用量失败" + (string.IsNullOrEmpty(name) ? "" : " (" + name + ")") + ": " + errMsg);
                }
            }
            return false;
        }

        // 从会话记录末尾往前找最后一条带 usage 的回复，加起来就是那一刻的上下文大小；读不到返回 0
        public static long ContextTokens(string path)
        {
            long tokens; string model; long win;
            return TryReadContextUsageEx(path, out tokens, out model, out win) ? tokens : 0;
        }

        static long Tok(string s, System.Text.RegularExpressions.Regex rx)
        {
            return TokMatch(FindJsonMatch(s, rx, 1, false));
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
            int seq = ++s.CtxSeq;
            long cfgWin = cfg.ContextWindow > 0 ? cfg.ContextWindow : 0;
            if (!asyncCtx)
            {
                long t; string model; long win;
                if (TryReadContextUsageEx(path, out t, out model, out win) && t > 0)
                    ApplyCtxResult(s, gen, seq, t, ResolveContextWindowEx(t, model, cfgWin, win), talk);
                return;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                long t; string model; long win;
                if (!TryReadContextUsageEx(path, out t, out model, out win) || t <= 0) return;
                long limit = ResolveContextWindowEx(t, model, cfgWin, win);
                try { Dispatcher.BeginInvoke(new Action(() => ApplyCtxResult(s, gen, seq, t, limit, talk))); }
                catch { }
            });
        }

        void ApplyCtxResult(Session s, int gen, int seq, long t, long limit, bool talk)
        {
            if (isClosed || t <= 0 || s.CtxGen != gen || s.CtxSeq != seq || !sessions.ContainsValue(s)) return;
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
            int count = 0, waiting = 0;
            DateTime since = DateTime.Now.AddMinutes(-30);
            foreach (var s in sessions.Values)
            {
                if (s.State == "idle" && s.Last <= since) continue;
                count++;
                if (s.State == "waiting") waiting++;
            }
            bool show = count >= 2;
            chip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) return;
            bool wait = waiting > 0;
            chipText.Text = (wait ? waiting + " 待确认" : count + " 个会话") + " ▾";
            chipText.Foreground = wait ? ChipWaitFg : Brushes.White;
            chip.ToolTip = count + " 个会话，" + waiting + " 个待确认，点开一览";
            var bg = wait ? ChipWaitBg : ChipNormalBg;
            if (chip.Background != bg) chip.Background = bg;
        }
    }
}
