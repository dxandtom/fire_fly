// 无图回归。与 src 一起编译到临时目录，不走 Program.Main、不读用户目录、不创建托盘。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FireflyPet
{
    public partial class PetWindow
    {
        static int checks;
        static void AssertCase(bool pass, string label)
        {
            if (!pass) throw new InvalidOperationException(label);
            checks++;
        }

        PetWindow(string rootDir)
        {
            Program.DataDir = Program.AppDir = rootDir;
            configFile = System.IO.Path.Combine(rootDir, "config.json");
            statsFile = System.IO.Path.Combine(rootDir, "stats.json");
            eventsFile = System.IO.Path.Combine(rootDir, "events.jsonl");
            processingFile = System.IO.Path.Combine(rootDir, "events.processing.jsonl");
            cfg = new Config { Sound = false, SystemNotify = false, Festive = false };
            configSnapshot = ConfigMap(cfg);
            stats = new Stats();
            PrepareJournal();
            BuildView();
            ApplyScale(0.7, false);
            curLevel = 1;
        }

        long at = (long)(DateTime.UtcNow - new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalMilliseconds;
        void SendCase(string ev, string sid, string turn, string nt = "")
        {
            Apply(new Dictionary<string,object> {
                {"ev",ev}, {"sid",sid}, {"turn",turn}, {"ntype",nt}, {"app",sid == "A" ? "codex" : sid == "C" ? "claude" : "antigravity"},
                {"cwd","演示项目" + sid}, {"tool","Bash"}, {"detail","git status"},
                {"msg",nt == "permission_prompt" ? "要运行 git status 吗？" : ""}
            }, ++at, true);
        }

        void CheckRelease()
        {
            File.WriteAllText(eventsFile, "{bad" + Environment.NewLine);
            using (File.Open(eventsFile + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None))
                AssertCase(!TryClaimEventBatch() && File.Exists(eventsFile), "do not steal a writer's batch");
            File.Delete(eventsFile + ".lock");
            AssertCase(TryClaimEventBatch() && File.Exists(processingFile), "claim when writer finishes");
            ClearProcessingFile();
            AssertCase(File.Exists(processingFile), "unverified file cannot be deleted");
            PollEvents();
            AssertCase(!File.Exists(processingFile), "verified invalid batch safely retired");
            SendCase("UserPromptSubmit","A","a1");
            SendCase("Notification","A","a1","permission_prompt");
            SendCase("UserPromptSubmit","B","b1");
            SendCase("Notification","B","b1","permission_prompt");
            AssertCase(stickySid == "A" && TargetSession("waiting") == sessions["A"], "first wait owns click");
            AssertCase(speechProject.Text.Contains("Codex") && bubbleText.Text.Contains("git status"), "split header");
            UpdateChip();
            AssertCase(chip.Visibility == Visibility.Visible && chipText.Text.Contains("2 待确认") && chipText.Foreground == ChipWaitFg, "pending count");
            DateTime now = DateTime.UtcNow;
            AssertCase(BeginNotice("wait",sessions["A"],now) && !BeginNotice("wait",sessions["A"],now.AddSeconds(1)), "same session cooldown");
            AssertCase(BeginNotice("wait",sessions["B"],now.AddSeconds(2)) && ambiguousToastUntil > now, "different sessions both notify");
            SendCase("PostToolUse","A","a1");
            AssertCase(stickySid == "B" && speechProject.Text.Contains("Antigravity"), "advance to next wait");
            SendCase("Stop","A","a1");
            AssertCase(bubbleSticky && stickySid == "B", "completion preserves other wait");
            cfg.Bubbles = "off"; SyncBubbleMode();
            AssertCase(!bubbleSticky && bubbleAlpha == 0 && sessions["B"].State == "waiting", "hide without dismissing wait");
            cfg.Bubbles = "all"; SyncBubbleMode();
            AssertCase(bubbleSticky && stickySid == "B", "restore wait when bubbles return");
            long xp = stats.Xp;
            SendCase("Stop","A","a1");
            AssertCase(stats.Completes == 1 && stats.Xp == xp, "duplicate completion");
            SendCase("TaskCanceled","B","b1");
            AssertCase(!bubbleSticky && sessions["B"].State == "idle" && stats.Completes == 1 && stats.Xp == xp, "cancel without XP");
            SendCase("Stop","B","b1");
            AssertCase(stats.Completes == 1, "cancel followed by stop");
            SendCase("UserPromptSubmit","A","a2");
            SendCase("Stop","A","a2","elicitation_dialog");
            AssertCase(stats.Completes == 1 && sessions["A"].State == "waiting", "request is not a completion");
            SendCase("Stop","A","a2");
            AssertCase(stats.Completes == 2 && sessions["A"].State == "review", "same prompt, distinct turn");
            SendCase("UserPromptSubmit","A","a3");
            SendCase("Stop","A","a1");
            AssertCase(stats.Completes == 2 && sessions["A"].State == "running", "ignore old replay");
            SendCase("Stop","A","a3");
            SendCase("UserPromptSubmit","B","");
            SendCase("Stop","B","");
            SendCase("Stop","B","");
            AssertCase(stats.Completes == 4,"legacy no-turn completion");
            SendCase("UserPromptSubmit","B","");
            SendCase("Stop","B","");
            AssertCase(stats.Completes == 5,"next legacy round");

            statsDirty = true;
            using (File.Open(statsFile + ".tmp",FileMode.Create,FileAccess.ReadWrite,FileShare.None))
                SaveStats();
            AssertCase(statsDirty && statsBackoff > 1, "failed write stays dirty");
            retryStatsAt = DateTime.MinValue;
            FlushDirtyStats(false);
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(!statsDirty && disk.Completes == 5 && disk.RecentTurns.Count > 0,"retry survives without new changes");
            SendCase("UserPromptSubmit","A","a4");
            long promptsBeforeReplay = stats.Prompts;
            SendCase("UserPromptSubmit","A","a4");
            AssertCase(stats.Prompts == promptsBeforeReplay, "replayed prompt");
            SendCase("UserPromptSubmit","A","a5");
            SendCase("Stop","A","a4");
            AssertCase(sessions["A"].State == "running" && !sessions["A"].TurnClosed, "late completion leaves new work active");
            SendCase("Stop","A","a5");
            AssertCase(sessions["A"].State == "review" && stats.Completes == 7, "each turn completes once");
            SaveConfig();
            File.WriteAllText(configFile, "{\"PetName\":\"保留名字\",\"CustomKey\":42}");
            cfg.HasPos = true; cfg.Left = 123;
            SaveConfig();
            string saved = File.ReadAllText(configFile);
            AssertCase(saved.Contains("保留名字") && saved.Contains("CustomKey") && Json.Load<Config>(configFile).Left == 123, "position merge");
            File.WriteAllText(configFile, "{");
            SaveConfig();
            AssertCase(File.ReadAllText(configFile) == "{", "incomplete edit preserved");
            File.Delete(configFile);
            cfg.HasPos = true; cfg.Left = 77; cfg.Top = 88;
            Left = 400; Top = 300; perched = true;
            cfg.Scale = 1; ApplyScale(1, true);
            AssertCase(cfg.Left == 77 && cfg.Top == 88 && Json.Load<Config>(configFile).Scale == 1, "scale on perch retains home");
            perched = false; perchReturning = true; SavePos();
            AssertCase(cfg.Left == 77 && cfg.Top == 88, "jumping home retains home");
            perchReturning = false;

            stats.History.Clear();
            for (int n = 750; n > 0; n--)
                stats.History.Add(new DayStat { Day = Program.Today.AddDays(-n).ToString("yyyy-MM-dd"), Completes = 1 });
            stats.History.Insert(0, null);
            TrimJournal();
            AssertCase(stats.History.Count == 740 && !stats.History.Contains(null) &&
                stats.HistoryFrom == Program.Today.AddDays(-740).ToString("yyyy-MM-dd"), "trim valid days only");
            MarkMilestone("lv15");
            AssertCase(stats.MilestoneDates["lv15"] == Program.Today.ToString("yyyy-MM-dd"),"milestone");
            var reportView = new ReportWindow(stats, "流萤", "day");
            foreach (var period in new[] { "day","week","month","year" }) reportView.ShowPeriod(period);
            var book = new HandbookWindow(stats, "流萤");
            book.Refresh();
            reportView.Close(); book.Close();
            AssertCase(true, "report and handbook constructed");
            ballOn = true; ballHeld = true; ballAge = 24990;
            UpdateBall(200);
            AssertCase(ballOn && ballHeld && ballAge == 24990, "held ball does not expire");
            ballOn = false; ballHeld = false;
            foreach (double k in new[] { 0.3, 0.7, 1.5, 2.0 })
            {
                ApplyScale(k, false);
                SendCase("Notification", "Q", "q", "permission_prompt");
                SetBubbleAlpha(1);
                UpdateChip();
                root.Measure(new Size(Width,Height));
                root.Arrange(new Rect(0,0,Width,Height));
                AssertCase(bubble.ActualWidth <= Width && bubble.ActualHeight <= BubbleArea &&
                    speechHeader.ActualHeight > 0 && chip.ActualWidth > 0, "bubble layout at " + k);
                SendCase("PostToolUse","Q","q");
                ActionBeat("Read");
                UpdateLife(100,33,"running"); UpdateActions(100,33,"running");
                ActionBeat("Edit");
                UpdateActions(200,33,"running");
                ActionResult(false); UpdateActions(300,33,"review");
                ActionResult(true); UpdateActions(400,33,"failed");
            }
            CheckWorkMotion();
            CheckPatHearts();
        }

        void CheckTurnRecovery(string root)
        {
            const string sid = "private-canceled-session";
            SendCase("TaskCanceled", sid, "private-turn-B");
            SendCase("UserPromptSubmit", "open", "private-turn-X");
            long submitted = at;
            Apply(new Dictionary<string, object> {
                { "ev", "PreToolUse" }, { "sid", "open" }, { "turn", "private-turn-X" }, { "app", "codex" }
            }, ++at, false);
            SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            string serialized = File.ReadAllText(statsFile);
            AssertCase(disk.TurnStates.Count == 2 && !serialized.Contains(sid) && !serialized.Contains("private-turn-"),
                "only irreversible session and turn fingerprints reach disk");
            var next = new PetWindow(root);
            next.ResumeStats(disk);
            next.at = at;
            next.SendCase("Stop", sid, "private-turn-B");
            AssertCase(next.stats.Completes == 0 && next.stats.Xp == Growth.XpPrompt,
                "canceled explicit turn remains closed after reload");
            next.SendCase("Stop", sid, "private-turn-C");
            next.SendCase("Stop", sid, "private-turn-C");
            AssertCase(next.stats.Completes == 1 && next.stats.Xp == Growth.XpPrompt + Growth.XpComplete &&
                next.sessions[sid].TurnClosed && next.sessions[sid].CurrentTurn == "private-turn-C",
                "different explicit terminal without a prompt settles once after restart");
            next.SendCase("UserPromptSubmit", "open", "private-turn-X");
            next.SendCase("PreToolUse", "open", "wrong");
            AssertCase(!next.sessions.ContainsKey("open"), "wrong callback cannot populate a restored active session");
            next.SendCase("PreToolUse", "open", "private-turn-X");
            AssertCase(next.stats.Prompts == 1 && next.sessions["open"].PromptTs == submitted &&
                next.sessions["open"].LastTool == "Bash", "resume active explicit turn with its prompt boundary");
            next.SendCase("SessionStart", sid, "");
            next.SendCase("Stop", sid, "");
            AssertCase(next.stats.Completes == 2, "fresh session start reopens a closed turn");

            // 老版本的指纹在收据里，读入时并到唯一的全局轮次表。
            string oldKey = TurnDigest("", "legacy-sid", "");
            var old = Json.S.Deserialize<Stats>("{\"EventCursor\":{\"Batch\":1,\"FileId\":\"old\"," +
                "\"ClosedTurns\":{\"" + oldKey + "\":123}}}");
            var upgraded = new PetWindow(root);
            upgraded.ResumeStats(old);
            upgraded.SendCase("Stop", "legacy-sid", "");
            AssertCase(upgraded.stats.Completes == 0 && upgraded.stats.TurnStates[oldKey].Closed &&
                !Json.S.Serialize(upgraded.stats).Contains("\"ClosedTurns\""), "migrate legacy receipt without duplicating its table");
        }

        void CheckCompactTask()
        {
            long start = at - 31 * 60000L;
            Apply(new Dictionary<string, object> {
                { "ev", "UserPromptSubmit" }, { "sid", "job" }, { "turn", "A" }
            }, start, false);
            var s = sessions["job"];
            DateTime? prompt = s.PromptAt;
            string fingerprint = s.CurrentTurnHash;
            Apply(new Dictionary<string, object> { { "ev", "PreCompact" }, { "sid", "job" } }, start + 1, false);
            ctxWarnSession = s; ctxWarnAt = DateTime.Now.AddSeconds(6);
            s.CtxTokens = 170000; s.CtxWarned = true;
            int gen = s.CtxGen, seq = s.CtxSeq;
            Apply(new Dictionary<string, object> {
                { "ev", "SessionStart" }, { "sid", "job" }, { "source", "compact" }
            }, start + 2, false);
            AssertCase(prompt.HasValue && s.PromptAt == prompt && s.PromptTs == start && s.TurnStartTs == start &&
                s.CurrentTurn == "A" && s.CurrentTurnHash == fingerprint && !s.TurnClosed &&
                s.CtxTokens == 0 && s.CtxSeq == seq + 1 && s.CtxGen == gen + 1 &&
                ctxWarnSession == null && ctxWarnAt == DateTime.MinValue, "compact resets context but preserves active turn");
            Apply(new Dictionary<string, object> {
                { "ev", "PostToolUse" }, { "sid", "job" }, { "turn", "A" }, { "tool", "Bash" }
            }, start + 3, false);
            AssertCase(stats.Tools == 1 && s.Commands == 1, "post-compact command belongs to current task");
            Apply(new Dictionary<string, object> { { "ev", "Stop" }, { "sid", "job" }, { "turn", "A" } }, at, false);
            AssertCase(stats.Completes == 1 && activityTasks[0].Commands == 1 &&
                activityTasks[0].Elapsed == TimeSpan.FromMinutes(31) && stats.Achievements.Contains("marathon"),
                "completion includes the command and all 31 minutes across compaction");
            SendCase("UserPromptSubmit", "job", "B");
            SendCase("SessionStart", "job", "");
            AssertCase(!s.PromptAt.HasValue && s.PromptTs == 0 && s.CurrentTurnHash == "",
                "real session start still clears the task boundary");
        }

        static bool HasReportText(DependencyObject root, string expected)
        {
            var label = root as TextBlock;
            if (label != null) return label.Text == expected;
            foreach (object child in LogicalTreeHelper.GetChildren(root))
            {
                var element = child as DependencyObject;
                if (element != null && HasReportText(element, expected)) return true;
            }
            return false;
        }

        void CheckPendingWindows()
        {
            stats.LoadPending = true;
            handbook = new HandbookWindow(stats, "流萤");
            report = new ReportWindow(stats, "流萤", "recent7");
            try
            {
                string title = ((TextBlock)report.Body.Children[0]).Text;
                AssertCase(((TextBlock)handbook.Body.Children[1]).Text.Contains("累计 0 经验") &&
                    !HasReportText(report.Body, "137"), "pending views initially show placeholder data");
                ResumeStats(new Stats { Xp = 4567, TodayCompletes = 137, Completes = 137 });
                AssertCase(!stats.LoadPending && ((TextBlock)handbook.Body.Children[1]).Text.Contains("累计 4567 经验") &&
                    badgeText.Text == "Lv." + Growth.Level(4567), "handbook and badge follow recovered XP");
                AssertCase(((TextBlock)report.Body.Children[0]).Text == title && HasReportText(report.Body, "137"),
                    "open report refreshes recovered totals without changing the selected period");
            }
            finally { handbook.Close(); report.Close(); }
        }

        void CheckPendingIdle()
        {
            tickTimer = new System.Windows.Threading.DispatcherTimer { Interval = ActiveTickSpan };
            curAnim = "idle";
            DateTime noon = DateTime.Today.AddHours(12);
            long before = statsMutationSeq;
            foreach (bool locked in new[] { true, false })
            {
                stats.LoadPending = locked;
                stats.FromFallback = !locked;
                WakeFrameRate();
                UpdateIdleTick(noon, 15);
                AssertCase(lastIdleSeconds == 15 && tickTimer.Interval == TimeSpan.FromMilliseconds(120),
                    "locked primary and pending promotion still reduce idle frame rate");
                UpdateIdleTick(noon, AwaySeconds + 1);
                AssertCase(lastIdleSeconds == AwaySeconds + 1 && tickTimer.Interval == TimeSpan.FromMilliseconds(250) &&
                    !away && statsMutationSeq == before, "away rate changes without updating pending stats or away rewards");
            }
        }

        void CheckTurnBound()
        {
            for (int i = 0; i < 5500; ++i)
            {
                string sid = "private-session-" + i;
                RememberTurnState(new Session { TurnClosed = true, StateTs = at + i,
                    CurrentTurnHash = TurnDigest("codex", sid, "private-turn"), TurnApp = "codex", App = "codex" }, sid);
            }
            for (int i = 1; i <= MaxPendingAcks; ++i)
            {
                stats.EventCursor = new EventCheckpoint { Batch = i, Spool = i, FileId = "file-" + i };
                RememberReceipt(stats.EventCursor);
            }
            MarkStatsDirty();
            SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            string text = File.ReadAllText(statsFile);
            AssertCase(!statsDirty && MaxTurnStates <= 1024 && turnRecency.Count == MaxTurnStates &&
                disk.TurnStates.Count == MaxTurnStates && disk.EventReceipts.Count == MaxPendingAcks &&
                !disk.TurnStates.ContainsKey(TurnDigest("", "private-session-0", "")) &&
                disk.TurnStates.ContainsKey(TurnDigest("", "private-session-5499", "")),
                "5500 sessions retain only the most recent bounded checkpoints");
            AssertCase(text.Length < 512 * 1024 && !text.Contains("private-session-") && !text.Contains("\"ClosedTurns\"") &&
                text.IndexOf("\"TurnStates\"", StringComparison.Ordinal) == text.LastIndexOf("\"TurnStates\"", StringComparison.Ordinal) &&
                Json.S.MaxJsonLength >= 8 * 1024 * 1024, "cursor and receipts do not duplicate the session table");
        }

        void CheckProtectedStage()
        {
            string target = statsFile + ".promotion", path = target + ".save.tmp";
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes("{\"Xp\":111}");
            CheckedFile.Stamp expected;
            bool denied = false;
            using (var stage = CheckedFile.OpenChecked(path, true))
            {
                stage.Write(bytes, 0, bytes.Length);
                stage.Flush(true);
                expected = new CheckedFile.Stamp(stage, bytes);
                try { File.Move(path, path + ".moved"); }
                catch (IOException) { denied = true; }
                catch (UnauthorizedAccessException) { denied = true; }
                AssertCase(denied && expected.Matches(stage), "exclusive stage cannot be swapped while it is in use");
            }
            // 即使把路径换成内容完全相同的另一文件，或对原文件等长改写，也不能提升或清理。
            File.Move(path, path + ".ours");
            File.WriteAllBytes(path, bytes);
            foreach (string candidate in new[] { path, path + ".ours" })
            {
                if (candidate != path) File.WriteAllText(candidate, "{\"Xp\":222}");
                string before = File.ReadAllText(candidate);
                bool refused = false;
                using (var foreign = CheckedFile.OpenForRemoval(candidate))
                {
                    try { Json.PromoteChecked(foreign, expected, target, new PrimaryObservation()); }
                    catch (IOException) { refused = true; }
                    CheckedFile.RemoveIfMatches(foreign, expected);
                }
                AssertCase(refused && !File.Exists(target) && File.ReadAllText(candidate) == before,
                    "file identity and hash guard both promotion and cleanup");
            }
        }

        void CheckLateEvents()
        {
            SendCase("UserPromptSubmit", "A", "old");
            SendCase("SessionEnd", "A", "old");
            long endedAt = at;
            AssertCase(endedSessions.ContainsKey("A") && !sessions.ContainsKey("A"), "fresh end removes session");
            SendCase("SessionStart", "A", "new");
            SendCase("UserPromptSubmit", "A", "new");
            long prompt = at;
            var current = sessions["A"];
            Apply(new Dictionary<string, object> { { "sid", "A" }, { "ev", "SessionEnd" } }, endedAt, true);
            AssertCase(sessions["A"] == current && current.State == "running" && !endedSessions.ContainsKey("A"),
                "QR-003 late end cannot remove a resumed session");
            string lastTool = current.LastTool;
            SendCase("PreToolUse", "A", "old");
            SendCase("SessionEnd", "A", "old");
            AssertCase(sessions["A"] == current && current.StateTs == prompt && current.LastTool == lastTool &&
                !endedSessions.ContainsKey("A"), "newer timestamp does not authorize old pre-tool or session end");

            SendCase("SubagentStart", "A", "new");
            var stop = new Dictionary<string, object> { { "sid", "A" }, { "ev", "SubagentStop" } };
            Apply(stop, endedAt, false);
            AssertCase(current.Subagents == 1, "QR-004 reject stale agent stop without turn");
            stop["turn"] = "old";
            Apply(stop, at + 100, false);
            AssertCase(current.Subagents == 1 && current.StateTs == at, "QR-004 reject newer callback from old turn");
            SendCase("SubagentStop", "A", "new");
            AssertCase(current.Subagents == 0, "QR-004 accept current agent stop");

            long before = stats.Tools;
            var tool = new Dictionary<string, object> {
                { "sid", "A" }, { "ev", "PostToolUse" }, { "tool", "Edit" }, { "detail", "old.cs" }
            };
            Apply(tool, endedAt, false);
            tool["turn"] = "old";
            Apply(tool, at + 100, false);
            tool["ev"] = "PostToolUseFailure"; tool["tool"] = "Bash";
            Apply(tool, at + 100, false);
            tool.Remove("turn");
            Apply(tool, endedAt, false);
            AssertCase(current.Files.Count == 0 && current.Commands == 0 && stats.Tools == before + 4 &&
                stats.ByAppTools["codex"] == 4, "QR-005 old work affects global counts only");
            AssertCase(current.PromptTs == prompt, "prompt boundary retains UTC milliseconds");
            DateTime? localPrompt = current.PromptAt;
            current.PromptAt = localPrompt.Value.AddHours(1); // 模拟夏令时回拨，回调墙钟早于提交
            Apply(tool, prompt, false); // 同一毫秒、无显式 ts/turn 的同轮回调
            SendCase("SubagentStart", "A", "new");
            long stoppedAt = ++at;
            tool["turn"] = "new"; tool["ev"] = "PostToolUse"; tool["tool"] = "Edit"; tool["detail"] = "new.cs";
            Apply(tool, ++at, false);
            AssertCase(current.Subagents == 1 && current.Files.Count == 1 && current.Commands == 1,
                "same-turn work uses UTC boundary even across local clock rollback");
            current.PromptAt = localPrompt;
            stop["turn"] = "new";
            Apply(stop, stoppedAt, true);
            AssertCase(current.Subagents == 0 && current.StateTs == at,
                "out-of-order current agent stop decrements without rolling back StateTs");
            ClearBubbleQueue();
            ExpireBubble();
            SendCase("Stop", "A", "new");
            AssertCase(activityTasks[0].Files == 1 && activityTasks[0].Commands == 1 &&
                bubbleText.Text.Contains("1 个文件") && bubbleText.Text.Contains("1 条命令"),
                "QR-005 completion and recent tasks show current work only");

            SessionFocused(SessionRows().First(row => row[6] == "A"));
            ExpireBubble();
            GainXp((int)(Growth.TotalXp(curLevel + 1) - stats.Xp), true);
            string upgrade = bubbleText.Text;
            OnClick();
            SendCase("PreToolUse", "B", "background");
            AssertCase(upgrade.Contains("升级啦") && bubbleText.Text == upgrade,
                "ordinary pat and background progress cannot interrupt an upgrade");

            cfg.CtxBar = true;
            int seq = current.CtxSeq, gen = current.CtxGen;
            ApplyCtxResult(current, gen, seq, 170000, 200000, true);
            DateTime due = ctxWarnAt;
            Apply(new Dictionary<string, object> {
                { "sid", "A" }, { "ev", "SessionStart" }, { "source", "compact" }
            }, prompt - 1, false);
            AssertCase(ctxWarnSession == current && ctxWarnAt == due && current.CtxTokens == 170000 &&
                current.CtxSeq == seq && current.CtxGen == gen, "stale session start keeps newer warning and reads");
            ApplyCtxResult(current, gen, seq, 150000, 200000, true);
            AssertCase(ctxWarnSession == null && !current.CtxWarned, "75% cancels undelivered warning");
            ApplyCtxResult(current, gen, seq, 170000, 200000, true);
            AssertCase(ctxWarnSession == current, "85% can warn again without a manual reset");

            stats.History = Json.S.Deserialize<List<DayStat>>("[null,{\"Day\":\"2020-01-01\"},null]");
            stats.HistoryFrom = null;
            PrepareJournal();
            AssertCase(stats.History.Count == 1 && stats.HistoryFrom == "2020-01-01", "R200-001 sanitize legacy history");
            stats.Today = "2020-01-02"; stats.TodayCompletes = 3;
            stats.History.Add(null);
            stats.History.Add(new DayStat { Day = stats.Today, Completes = 1 });
            RollDay();
            AssertCase(stats.History.Count == 2 && stats.History.Last().Completes == 3 &&
                !stats.History.Contains(null), "R200-001 safe rollover replaces previous day");
        }

        void CheckPatHearts()
        {
            sessions.Clear();
            RollDay();
            stats.TodayPats = 0;
            var old = Json.S.Deserialize<Config>("{\"LifeEnabled\":true,\"RichMotion\":true}");
            var hearts = BuildLifeMenu().Items.OfType<MenuItem>().Single(i => (string)i.Header == "摸头爱心");
            AssertCase(!old.PatHearts && !cfg.PatHearts && hearts.IsCheckable && !hearts.IsChecked, "hearts opt-in for old and new settings");
            var pats = stats.Pats;
            var xp = stats.Xp;
            OnClick();
            AssertCase(lifePatEnd == 0 && lifePat.Background == null && stats.Pats == pats + 1 &&
                stats.TodayPats == 1 && stats.Xp == xp + Growth.XpPat, "click without hearts still counts and grants XP");

            hearts.IsChecked = true;
            hearts.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            AssertCase(Json.Load<Config>(configFile).PatHearts, "hearts preference saved");
            OnClick();
            AssertCase(lifePatEnd > 0 && lifePat.Background != null, "click with hearts");
            hearts.IsChecked = false;
            hearts.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            AssertCase(lifePatEnd == 0 && lifePat.Background == null && !Json.Load<Config>(configFile).PatHearts &&
                cfg.RichMotion && cfg.LifeEnabled, "switch clears only hearts and saves off");
            OnClick();
            AssertCase(lifePatEnd == 0 && stats.Pats == pats + 3 && stats.TodayPats == 3, "hearts stay off on next pat");
        }

        void CheckWorkMotion()
        {
            // 不显示窗口或加载皮肤，直接检查站立、默认坐姿和自定义坐姿的变换。
            double sy = spriteH / CellH;
            foreach (string mode in new[] { "standing", "sitting", "custom" })
            {
                bool sitting = mode != "standing", custom = mode == "custom";
                DrawActionPose(WorkPose.Start, 93, sitting, custom, 1, sy);
                Matrix start = actionBody.Matrix;
                AssertCase(start.M12 == 0 && start.M21 == 0, "upright start " + mode);
                foreach (WorkPose pose in new[] { WorkPose.Think, WorkPose.Read, WorkPose.Type })
                {
                    DrawActionPose(WorkPose.Spin, 270, sitting, custom, 1, sy);
                    ActionPart prop = pose == WorkPose.Think ? thought : pose == WorkPose.Read ? book : leftPaw;
                    DrawActionPose(pose, 0, sitting, custom, 0, sy);
                    Matrix before = prop.RenderTransform.Value;
                    bool stable = actionBody.Matrix.IsIdentity, moving = false;
                    for (int ms = 33; ms <= 3300; ms += 33)
                    {
                        DrawActionPose(pose, ms, sitting, custom, ms * FullTurn / 1820, sy);
                        stable &= actionBody.Matrix.IsIdentity;
                        moving |= prop.RenderTransform.Value != before;
                    }
                    AssertCase(stable && moving, "steady body and animated prop " + mode + " " + pose);
                }
            }
        }

        void ExpireBubble()
        {
            bubbleHover = false;
            bubbleUntil = DateTime.MinValue;
            AdvanceBubbleQueue(DateTime.Now);
        }

        void CheckApprovalSignals()
        {
            cfg.Bubbles = "all";
            SendCase("UserPromptSubmit", "A", "first");
            SendCase("PreToolUse", "A", "first");
            SendCase("PermissionRequest", "A", "first");
            var s = sessions["A"];
            AssertCase(!bubbleSticky && s.State == "running" && TargetSession("waiting") == null,
                "an automatic check is not a user prompt");
            SendCase("PostToolUse", "A", "first");
            AssertCase(!bubbleSticky && s.State == "running" && !s.PermissionCheck, "quick approval stays quiet");
            ClearBubbleQueue(); ExpireBubble();
            SendCase("PermissionRequest", "A", "first");
            CheckPermissionHint("A", s, s.Last.AddMilliseconds(7999));
            AssertCase(s.PermissionCheck && !bubbleSticky && bubbleUntil == DateTime.MinValue, "grace period is silent");
            CheckPermissionHint("A", s, s.Last.AddSeconds(8));
            AssertCase(!s.PermissionCheck && !bubbleSticky && activeTag.Status == "权限检查" &&
                s.State == "running" && !ReadingImportant(DateTime.Now), "slow check gives only a nonblocking hint");
            var hintUntil = bubbleUntil;
            CheckPermissionHint("A", s, s.Last.AddSeconds(9));
            AssertCase(bubbleUntil == hintUntil, "hint is not repeated");
            SendCase("PostToolUse", "A", "first");
            AssertCase(bubbleUntil <= DateTime.Now && !bubbleSticky, "tool progress withdraws the hint");
            SendCase("PermissionRequest", "A", "first");
            CheckPermissionHint("A", s, s.Last.AddMinutes(1));
            AssertCase(!s.PermissionCheck && bubbleUntil <= DateTime.Now, "no delayed hint after resume");
            SendCase("PermissionRequest", "A", "first");
            Say("重要提醒", 2, 5000, true);
            CheckPermissionHint("A", s, s.Last.AddSeconds(8));
            AssertCase(bubbleText.Text == "重要提醒" && bubbleQueue.Count == 0, "hint never displaces or follows a protected bubble");
            ExpireBubble();
            SendCase("PermissionRequest", "A", "first");
            SendCase("Notification", "A", "first", "permission_prompt");
            AssertCase(bubbleSticky && stickySid == "A" && s.State == "waiting" && !s.PermissionCheck, "explicit authorization takes priority");
            SendCase("PermissionRequest", "A", "first");
            AssertCase(bubbleSticky && stickySid == "A" && s.State == "waiting", "late check cannot erase a real prompt");
            SendCase("PostToolUseFailure", "A", "first");
            AssertCase(!bubbleSticky && s.State == "running", "execution failure resolves authorization");
            SendCase("TaskCanceled", "A", "first");
            SendCase("Notification", "A", "first", "permission_prompt");
            AssertCase(!bubbleSticky && s.State == "idle", "late prompt cannot reopen a cancelled turn");
            SendCase("UserPromptSubmit", "A", "second");
            SendCase("Stop", "A", "first", "elicitation_dialog");
            AssertCase(!bubbleSticky && s.State == "running", "old question cannot interrupt the new turn");
            Apply(new Dictionary<string,object> { {"ev","Notification"}, {"sid","A"}, {"ntype","permission_prompt"} },
                ++at, false);
            AssertCase(s.State == "running" && !bubbleSticky, "replayed prompt does not restore a stale wait");
            SendCase("Notification", "A", "second", "elicitation_dialog");
            SendCase("SessionStart", "A", "third");
            AssertCase(!bubbleSticky && s.State == "idle", "new session clears previous question");
            SendCase("UserPromptSubmit", "C", "third");
            SendCase("PermissionRequest", "C", "third");
            AssertCase(!sessions["C"].PermissionCheck && sessions["C"].State == "running", "Claude waits for its prompt notification");
            SendCase("Notification", "C", "third", "permission_prompt");
            AssertCase(stickySid == "C" && sessions["C"].State == "waiting", "real authorization is still actionable");
            OnBubbleMouseEnter(null, null);
            SendCase("PreCompact", "C", "third");
            AssertCase(!bubbleSticky && !bubbleHover && sessions["C"].State == "running", "resuming clears a hovered wait");
        }

        void CheckPatLimit()
        {
            Program.TestHour = 12;
            cfg.Bubbles = "all";
            stats.TodayPats = Growth.PatsPerDay - 1;
            OnClick();
            long xp = stats.Xp;
            AssertCase(bubbleText.Text.Contains("拿满") && pokes.Count == 0, "rewarded pat does not count as a poke");
            for (int i = 0; i < 4; i++) OnClick();
            AssertCase(bubbleText.Text.Contains("拿满") && !dodging, "four extra pats keep the cap notice");
            OnClick();
            string line = bubbleText.Text;
            AssertCase(PokeLines.Contains(line) && dodging, "fifth extra pat replaces the cap with the dodge line");
            OnClick();
            AssertCase(bubbleText.Text == line && stats.Xp == xp && pokes.Count == 0, "extra click preserves dodge and XP cap");
            dodging = false; pokeQuietUntil = DateTime.MinValue;
            Say("重要提醒", 2, 5000, true);
            for (int i = 0; i < 5; i++) OnClick();
            AssertCase(bubbleText.Text == "重要提醒", "dodge cannot displace other important bubbles");
            dodging = false; pokeQuietUntil = DateTime.MinValue;
            stats.TodayPats = Growth.PatsPerDay - 1;
            OnClick();
            AssertCase(bubbleText.Text == "重要提醒" && bubbleQueue.Count == 1, "pat limit queues behind a critical notice");
            ExpireBubble();
            for (int i = 0; i < 5; i++) OnClick();
            AssertCase(PokeLines.Contains(bubbleText.Text), "queued pat limit also yields to a dodge");
        }

        void CheckInteractions()
        {
            Program.TestHour = 12;
            cfg.Bubbles = "all";
            SendCase("UserPromptSubmit", "work", "one");
            SendCase("Notification", "work", "one", "permission_prompt");
            var s = sessions["work"];
            string waiting = bubbleText.Text;
            FinishPendingFocus("work", s, "waiting", s.StateTs);
            Say("普通点击", 1, 1000, true);
            AssertCase(bubbleSticky && stickySid == "work" && bubbleText.Text == waiting, "navigation does not approve");
            SendCase("UserPromptSubmit", "other", "b1");
            SendCase("Stop", "other", "b1");
            AssertCase(bubbleSticky && bubbleQueue.Count == 1, "preserve other completion during wait");
            SendCase("PostToolUse", "work", "one");
            ExpireBubble();
            var other = sessions["other"];
            var until = bubbleUntil;
            string completed = bubbleText.Text;
            FinishPendingFocus("other", other, "review", other.StateTs);
            OnClick();
            AssertCase(other.State == "idle" && bubbleText.Text == completed && bubbleUntil == until &&
                activeTag.Sid == "other" && speechState.Text.Contains("XP"), "review stays readable after focus and repeat click");
            ExpireBubble();
            SendCase("StopFailure", "work", "one");
            string error = bubbleText.Text;
            OnClick();
            AssertCase(!bubbleSticky && bubbleText.Text == error && activeTag.Status == "出错了", "failure survives pat");
            SessionFocused(new[] { "", "", "", "review", "", "", "work", "1" });
            AssertCase(s.State == "failed", "old row cannot acknowledge a later event");

            Program.TestHour = 19;
            AssertCase(!MaybeSummary() && string.IsNullOrEmpty(stats.SummaryDay), "do not consume hidden summary");
            ExpireBubble();
            OnClick();
            string summary = bubbleText.Text;
            OnClick();
            AssertCase(summary.Contains("辛苦啦") && bubbleText.Text == summary, "daily summary survives repeated clicks");
            ExpireBubble();
            stats.TodayPats = Growth.PatsPerDay - 1;
            OnClick();
            AssertCase(stats.TodayPats == Growth.PatsPerDay && bubbleText.Text.Contains("拿满"), "last rewarded pat");
            ExpireBubble();
            OnClick();
            AssertCase(!bubbleText.Text.Contains("拿满"), "pat cap only once");

            SendCase("UserPromptSubmit", "work", "two");
            ClearBubbleQueue();
            ExpireBubble();
            for (int i = 0; i < 8; i++) NoteTool(s, "work", "Read", "demo.cs");
            AssertCase(toolBurst.Count == 8 && bubbleText.Text.Contains("demo.cs"), "first tool is immediate");
            FlushToolBurst(toolBurst.Next + 1);
            AssertCase(bubbleText.Text.Contains("8 次") && !toolBurst.Pending, "group recent tools without counting unique files");
            NoteTool(s, "work", "Bash", "sample");
            AssertCase(bubbleText.Text.Contains("8 次") && toolBurst.Pending, "tool changes respect the same display interval");
            NoteTool(s, "work", "Read", "later.cs");
            SendCase("Notification", "work", "two", "permission_prompt");
            AssertCase(bubbleSticky && toolBurst == null, "stop deferred progress at permission");
            ToggleFocus();
            AssertCase(FocusQuiet && bubbleSticky, "focus keeps authorization");
            SendCase("PostToolUse", "work", "two");
            ExpireBubble();
            string prior = bubbleText.Text;
            SendCase("PreToolUse", "work", "two");
            AssertCase(bubbleText.Text == prior && toolBurst == null, "focus suppresses progress");
            SendCase("Stop", "work", "two");
            AssertCase(activeTag.Status == "待验收" && bubbleText.Text.Contains("1 条命令"), "focus keeps completion and work details");
            AssertCase(activityTasks.Count == 3 && activityTasks[0].Commands == 1 && activityTasks[1].Outcome == "出错了",
                "record recent results before resetting work counters");
            SessionFocused(SessionRows().First(r => r[6] == "work"));
            AssertCase(s.State == "idle", "successful session row acknowledges current review");
            focusUntilUtc = DateTime.UtcNow.AddSeconds(-1);
            AssertCase(!FocusQuiet && cfg.Bubbles == "all", "focus expires without changing preferences");

            var utc = DateTime.UtcNow;
            stepAsideUntilUtc = utc.AddSeconds(10);
            AssertCase(AwaitingReturn(false, utc) && AwaitingReturn(true, utc.AddSeconds(11)) && !autoHidden, "do not interrupt full screen");
            AssertCase(!AwaitingReturn(false, utc.AddSeconds(12)) && autoHidden, "restore after fullscreen");
            AssertCase(SnapAxis(-1915, -1920, -236) == -1920 && SnapAxis(-212, -1920, -236) == -212, "snap only within ten DIP");
            tickTimer = new System.Windows.Threading.DispatcherTimer();
            overlay = null; overlays.Clear(); sparks.Clear(); squashOn = false;
            workPose = WorkPose.Think;
            toolUntil = 0;
            ExpireBubble();
            UpdateTickInterval(DateTime.Now, 0, "running");
            AssertCase(tickTimer.Interval == WaitingTickSpan, "steady thought runs at reduced rate");
            WakeFrameRate();
            AssertCase(tickTimer.Interval == ActiveTickSpan, "input restores full rate");

            AddWorkSeconds(new DateTime(2026, 12, 14, 11, 0, 2), 6);
            AssertCase(stats.TodayHourSeconds[10] == 4 && stats.TodayHourSeconds[11] == 2, "split hourly sample");
            string oldDay = stats.Today;
            Program.TestDate = Program.Today.AddDays(1);
            RollDay();
            AssertCase(stats.TodayHourSeconds == null && stats.History.Last(x => x.Day == oldDay).HourSeconds.Sum() == 6,
                "hour totals archived independently");
            Program.TestDate = null;
            Program.TestHour = -1;
            CheckActivityViews();
        }

        void CheckActivityViews()
        {
            int pulseCount = activityPulses.Count(p => p.Event != null);
            long xp = stats.Xp;
            AssertCase(ActivityView.CheckSample() && activityPulses.Count(p => p.Event != null) == pulseCount && stats.Xp == xp,
                "sample diagnostics leave real activity untouched");
            for (int i = 0; i < 20; i++)
                RememberTask("codex", @"C:\private\example", "已完成", DateTime.Now.AddMinutes(i), null, 0, i);
            AssertCase(activityTasks.Count == 16 && activityTasks[0].Project == "example", "bounded recent history without paths");
            var view = new ActivityView(this);
            view.SelectPage(false);
            view.SelectPage(true);
            var fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            string reportText = (string)typeof(ActivityView).GetField("report", fields).GetValue(view);
            AssertCase(!reportText.Contains("example") && !reportText.Contains("private") && reportText.Contains("Codex"),
                "copy includes status and omits projects and paths");
            view.Close();
            int outcome = Desk.FocusNotFound, acknowledgments = 0;
            var win = new SessionsWindow(SessionRows, data => acknowledgments++, (app, project) => outcome);
            var list = (StackPanel)typeof(SessionsWindow).GetField("list", fields).GetValue(win);
            var old = list.Children[0];
            typeof(SessionsWindow).GetMethod("Fill", fields).Invoke(win, null);
            AssertCase(list.Children.Count == sessions.Count && old == list.Children[0], "session row reused");
            var hint = (TextBlock)typeof(SessionsWindow).GetField("hint", fields).GetValue(win);
            old.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AssertCase(acknowledgments == 0 && hint.Text.Contains("未找到"), "missing window remains retryable");
            outcome = Desk.FocusFlashed;
            old.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AssertCase(acknowledgments == 0 && hint.Text.Contains("闪烁"), "taskbar flash alone never acknowledges");
            outcome = Desk.FocusOk;
            old.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AssertCase(acknowledgments == 1, "retry success acknowledges once");
        }

        [STAThread]
        public static int Main()
        {
            string temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ff-check-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                var w = new PetWindow(temp);
                w.CheckRelease();
                new PetWindow(temp).CheckLateEvents();
                new PetWindow(temp).CheckApprovalSignals();
                new PetWindow(temp).CheckPatLimit();
                new PetWindow(temp).CheckInteractions();
                new PetWindow(temp).CheckTurnRecovery(temp);
                new PetWindow(temp).CheckCompactTask();
                new PetWindow(temp).CheckPendingIdle();
                new PetWindow(temp).CheckPendingWindows();
                new PetWindow(temp).CheckTurnBound();
                new PetWindow(temp).CheckProtectedStage();
                // v1.11.0 的两处估算字段应能安全跳过，其他记录仍能读写。
                string legacy = System.IO.Path.Combine(temp, "stats-1.11.0.json");
                File.WriteAllText(legacy, "{\"Xp\":1234,\"TodayCompletes\":7,\"TodayClaudeSeconds\":3600," +
                    "\"TodayTokens\":{\"Input\":120,\"ByApp\":{\"codex\":150}},\"Achievements\":[\"first\"]," +
                    "\"History\":[{\"Day\":\"2026-12-15\",\"Completes\":5,\"Tokens\":{\"Output\":30}}]}");
                var previous = Json.Load<Stats>(legacy);
                AssertCase(Json.Save(legacy, previous) && !File.ReadAllText(legacy).Contains("Tokens\""),
                    "retired estimates are no longer saved");
                var restored = Json.Load<Stats>(legacy);
                AssertCase(restored.Xp == 1234 && restored.TodayCompletes == 7 && restored.TodayClaudeSeconds == 3600 &&
                    restored.Achievements.Contains("first") && restored.History.Count == 1 && restored.History[0].Completes == 5,
                    "preserve progress and history from 1.11.0");
                Console.WriteLine("PASS " + checks + " checks");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally
            {
                foreach (var f in Directory.GetFiles(temp)) File.Delete(f);
                Directory.Delete(temp);
            }
        }
    }
}
