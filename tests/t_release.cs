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
            File.WriteAllText(eventsFile, "{}" + Environment.NewLine);
            using (File.Open(eventsFile + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None))
                AssertCase(!TryClaimEventBatch() && File.Exists(eventsFile), "do not steal a writer's batch");
            File.Delete(eventsFile + ".lock");
            AssertCase(TryClaimEventBatch() && File.Exists(processingFile), "claim when writer finishes");
            ClearProcessingFile();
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
            TrimJournal();
            AssertCase(stats.History.Count == 740 && stats.HistoryFrom == stats.History[0].Day,"retain previous year");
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

        static string CodexReading(long input, long output, long cache, int last, int generated, int hit)
        {
            return Json.S.Serialize(new { type = "event_msg", payload = new { type = "token_count", info = new {
                total_token_usage = new { input_tokens = input, output_tokens = output, cached_input_tokens = cache, total_tokens = input + output },
                last_token_usage = new { input_tokens = last, output_tokens = generated, cached_input_tokens = hit,
                    reasoning_output_tokens = 2, total_tokens = last + generated }, model_context_window = 200000
            } } }) + "\n";
        }

        static string ClaudeReading(string id, int input, int output, int created, int hit, bool side = false)
        {
            return Json.S.Serialize(new { type = "assistant", isSidechain = side, message = new { id = id,
                usage = new { input_tokens = input, output_tokens = output, cache_creation_input_tokens = created,
                    cache_read_input_tokens = hit }, content = "只应存在合成记录中"
            } }) + "\n";
        }

        static IEnumerable<TextBlock> ReportTexts(DependencyObject view)
        {
            var text = view as TextBlock;
            if (text != null) { yield return text; yield break; }
            foreach (var child in LogicalTreeHelper.GetChildren(view).OfType<DependencyObject>())
                foreach (var t in ReportTexts(child)) yield return t;
        }

        void CompleteSample(string app, string turn, string path)
        {
            foreach (string ev in new[] { "UserPromptSubmit", "Stop" })
                Apply(new Dictionary<string,object> { {"ev",ev}, {"sid",app}, {"app",app}, {"turn",turn},
                    {"tp", ev == "Stop" ? path : ""} }, ++at, true);
        }

        void CheckTokenEstimates(string temp)
        {
            Program.TestHour = 12;
            cfg.Bubbles = "off";
            var view = new ReportWindow(stats, "流萤", "day");
            AssertCase(ReportTexts(view.Body).Any(x => x.Text.Contains("暂无读数")), "legacy report has no fabricated usage");
            string path = System.IO.Path.Combine(temp, "usage-synthetic.jsonl");
            File.WriteAllText(path, CodexReading(90000, 5000, 80000, 80, 7, 50));
            CompleteSample("codex", "cx-1", path);
            var use = stats.TodayTokens;
            AssertCase(use != null && use.Input == 80 && use.Output == 7 && use.Cached == 50 && use.Partial == 1,
                "first reading never imports lifetime, cached and reasoning tokens are subsets");
            var before = new ReportHistory(stats).At(Program.Today);
            var cx = sessions["codex"];
            AssertCase(cx.CtxTokens == 87 && cx.CtxLimit == 200000, "context still uses the last request");
            string fresh = CodexReading(93000, 5400, 82100, 750, 100, 650);
            File.AppendAllText(path, CodexReading(91200, 5150, 80900, 300, 4, 100) + fresh);
            CompleteSample("codex", "cx-2", path);
            AssertCase(use.Input == 3080 && use.Output == 407 && use.Cached == 2150 && use.Tasks == 2 &&
                use.ByApp["codex"] == 3487 && cx.CtxTokens == 850, "cumulative delta spans several calls independent of context");
            AssertCase(before.Tokens.Input == 80 && before.Tokens.ByApp["codex"] == 87, "report gets an isolated snapshot");
            Apply(new Dictionary<string,object> { {"ev","Stop"}, {"sid","codex"}, {"app","codex"}, {"turn","cx-2"} }, ++at, true);
            File.AppendAllText(path, fresh);
            CompleteSample("codex", "cx-3", path);
            AssertCase(use.Tasks == 2 && use.ByApp["codex"] == 3487, "duplicate Stop and unchanged cumulative counters are ignored");
            File.AppendAllText(path, CodexReading(90, 12, 13, 50, 6, 10));
            CompleteSample("codex", "cx-4", path);
            AssertCase(use.Tasks == 3 && use.Partial == 2 && use.ByApp["codex"] == 3543, "counter reset only samples last call");
            File.WriteAllText(path, ClaudeReading("prior", 99999, 1, 1, 1) + ClaudeReading("m1", 20, 5, 10, 6));
            CompleteSample("claude", "cc-1", path);
            AssertCase(use.ByApp["claude"] == 41, "Claude cache read and creation each counted once");
            File.AppendAllText(path, ClaudeReading("m2", 100, 1, 5, 15) + ClaudeReading("m2", 100, 8, 5, 15) +
                ClaudeReading("m3", 200, 6, 3, 20) + ClaudeReading("branch", 3333, 1, 1, 1, true) +
                Json.S.Serialize(new { type = "user", text = ClaudeReading("fake", 99999, 1, 1, 1) }) + "\n");
            CompleteSample("claude", "cc-2", path);
            AssertCase(use.ByApp["claude"] == 398 && use.Tasks == 5 && use.Cached == 2201,
                "multi-step Claude dedupes message ids, ignores sidechains and forged text");
            CompleteSample("claude", "cc-3", path);
            AssertCase(use.Tasks == 5, "unchanged tail cannot count twice");
            File.WriteAllText(path, "{\"type\":\"PLANNER_RESPONSE\",\"input_tokens\":19,\"output_tokens\":3,\"cache_read_tokens\":5}\n");
            CompleteSample("antigravity", "ag-1", path);
            AssertCase(use.ByApp["antigravity"] == 27 && use.Tasks == 6 && use.Input + use.Output == 3968,
                "three sources sum only known usage");
            foreach (var period in new[] { "day", "recent7", "week", "month", "year" })
            {
                view.ShowPeriod(period);
                var labels = ReportTexts(view.Body).ToList();
                AssertCase(labels.Any(x => x.ToolTip as string == "合计 3,968 Token") &&
                    labels.Any(x => x.Text.Contains("覆盖 6 / 8") && x.Text.Contains("部分")) &&
                    labels.Any(x => x.Text.Contains("Antigravity") && x.Text.Contains("27")) &&
                    labels.Any(x => x.Text.Contains("输入已含缓存读取")), "report totals and coverage " + period);
            }
            view.Close();
            File.AppendAllText(path, "{\"type\":\"PLANNER_RESPONSE\",\"input_tokens\":100");
            CompleteSample("antigravity", "ag-2", path);
            AssertCase(use.Tasks == 6, "incomplete row does not produce fake usage");
            File.AppendAllText(path, ",\"output_tokens\":17}\n");
            CompleteSample("antigravity", "ag-3", path);
            AssertCase(use.Tasks == 7 && use.ByApp["antigravity"] == 144, "next scan recovers a completed row once");
            File.WriteAllText(path, "{\"timestamp\":\"2000-01-01T00:00:00Z\"," + CodexReading(200, 5, 100, 30, 4, 1).Substring(1));
            CompleteSample("codex", "cx-old", path);
            AssertCase(use.Tasks == 7, "stale reading must not be charged to a later prompt");
            File.WriteAllText(path, new string('x', 540000) + "\n" + ClaudeReading("long", 20, 5, 10, 6));
            CompleteSample("claude", "cc-limited", path);
            AssertCase(use.Tasks == 8 && use.ByApp["claude"] == 439 && use.Partial == 6, "bounded tail marks incomplete coverage");
            var serialized = Json.S.Serialize(stats);
            AssertCase(!serialized.Contains("只应存在合成记录中") && !serialized.Contains("usage-synthetic") &&
                !serialized.Contains("cx-1"), "no prompt text, paths or turn ids persisted");
            string today = stats.Today;
            Program.TestDate = DateTime.Today.AddDays(1);
            try
            {
                RollDay();
                var history = new ReportHistory(stats);
                AssertCase(stats.TodayTokens == null && history.At(Program.Today).Tokens == null &&
                    history.At(Program.Today.AddDays(-1)).Tokens.ByApp["codex"] == 3543, "rollover keeps usage on completion date");
                string stored = System.IO.Path.Combine(temp, "token-check.json");
                AssertCase(Json.Save(stored, stats) && Json.Load<Stats>(stored).History.Last(x => x.Day == today).Tokens.Tasks == 8,
                    "daily totals survive a round trip");
                stats.TodayTokens = new TokenUsage { Input = 2000, Output = 114, Tasks = 1 };
                stats.TodayCompletes = 1;
                var rolled = new ReportWindow(stats, "流萤", "recent7");
                AssertCase(ReportTexts(rolled.Body).Any(x => x.ToolTip as string == "合计 6,240 Token"), "multi-day sum includes historical and live tokens exactly once");
                rolled.ShowPeriod("day");
                AssertCase(ReportTexts(rolled.Body).Any(x => x.ToolTip as string == "合计 2,114 Token"), "day only includes today's sample");
                rolled.Close();
            }
            finally { Program.TestDate = null; Program.TestHour = -1; }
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
                new PetWindow(temp).CheckApprovalSignals();
                new PetWindow(temp).CheckPatLimit();
                new PetWindow(temp).CheckInteractions();
                new PetWindow(temp).CheckTokenEstimates(temp);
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
