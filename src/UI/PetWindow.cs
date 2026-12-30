// 桌宠主窗口：字段、构造、精灵与皮肤、视图、托盘、右键菜单、主循环与 Win32 桥接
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
        const int CellW = Program.SpriteCellWidth, CellH = Program.SpriteCellHeight, BubbleArea = 80, BadgeArea = 25;

        static readonly Dictionary<string, Anim> Anims = new Dictionary<string, Anim>
        {
            // 眨眼闭合和睁开都经过半闭眼；首尾长停留分别随机，避免机械循环。
            { "idle",          new Anim(0, new[] { 0, 1, 2, 3, 2, 4, 5 }, 1900, 180, 85, 105, 85, 170, 1000) },
            { "running-right", new Anim(1, 90, 90, 90, 90, 90, 90, 90, 90) },
            { "running-left",  new Anim(2, 90, 90, 90, 90, 90, 90, 90, 90) },
            // 先抬手再微笑，回到抬手后放下；跳跃留出蓄力和落地停顿。
            { "waving",        new Anim(3, new[] { 0, 1, 2, 1, 3 }, 110, 160, 270, 150, 190) },
            { "jumping",       new Anim(4, 90, 140, 170, 110, 140) },
            { "failed",        new Anim(5, 130, 150, 180, 250, 230, 180, 160, 1000) },
            { "waiting",       new Anim(6, 550, 230, 180, 210, 380, 640) },
            { "running",       new Anim(7, 260, 160, 340, 180, 260, 430) },
            { "review",        new Anim(8, 580, 220, 280, 120, 120, 680) },
        };

        // 优先级：需要你处理的 > 出错 > 等你验收 > 工作中 > 空闲
        static readonly Dictionary<string, int> Priority = new Dictionary<string, int>
        {
            { "waiting", 5 }, { "failed", 4 }, { "review", 3 }, { "running", 2 }, { "idle", 1 },
        };

        readonly string eventsFile, processingFile, configFile, statsFile;
        Config cfg;
        readonly Stats stats;
        readonly Random rnd = new Random();
        readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>();
        readonly Dictionary<string, DateTime> endedSessions = new Dictionary<string, DateTime>(); // 已结束的会话，晚到的异步事件不再让它复活
        const int MaxEndedSessions = 200;
        volatile FileSystemWatcher eventsWatcher;
        int eventWatchPending;
        int watcherRestartPending;
        long lastWatcherRestartUtc;
        volatile FileSystemWatcher configWatcher;
        DispatcherTimer configReloadTimer;
        int configWatcherRestartPending;
        long lastConfigWatcherRestartUtc;
        DateTime lastConfigSelfWriteUtc = DateTime.MinValue;
        DateTime lastConfigWriteUtc = DateTime.MinValue;
        volatile bool savingConfig;
        volatile bool isClosed;
        bool displaySettingsHooked;
        BitmapSource[,] frames;
        long skinGeneration;
        bool skinLoading, pendingSkinFromConfig, resumeConfigAfterMenu;
        string pendingSkin, appliedSkin;
        MenuItem skinMenu;

        // 视图
        Grid root;
        Image sprite;
        Canvas fx;
        Border bubble;
        StackPanel bubbleWrap;
        TextBlock bubbleText;
        Polygon bubbleTail;
        Border badge;
        TextBlock badgeText;
        Rectangle badgeBar;
        WF.NotifyIcon tray;
        double scale, spriteW, spriteH;

        // 动画状态
        string curAnim = "";
        int frameIdx;
        double frameElapsed, curFrameDur;
        readonly Queue<KeyValuePair<string, int>> overlays = new Queue<KeyValuePair<string, int>>();
        KeyValuePair<string, int>? overlay;
        string lastOverlayKey;
        const int MaxOverlayQueue = 3;
        int lookIdx = -1;
        bool looking;
        Point lastCursor;
        DateTime lastCursorMove = DateTime.MinValue;
        bool squashOn;
        double squashStart, squashDur, squashSx, squashSy;
        ScaleTransform squashTx;

        // 交互
        bool pressed, dragging;
        Point pressCursor, pressWin;
        double dragPrevX;
        int dragDir;
        DateTime dragDirAt;
        DateTime hoverCooldown = DateTime.MinValue;
        DateTime failOverlayCooldown = DateTime.MinValue;

        // 散步
        bool walking;
        double walkTarget;
        DateTime nextWander;

        // 气泡
        DateTime bubbleUntil = DateTime.MinValue;
        bool bubbleSticky;
        bool bubbleIsGame;
        string stickySid = "";
        bool bubbleHover;
        double bubbleRemainMs;
        int bubbleImportance;
        bool showingPatLimit;
        const int MaxBubbleQueue = 3;
        struct BubbleItem
        {
            public readonly string Text;
            public readonly int Importance;
            public readonly int DurationMs;
            public readonly SpeechTag Tag;
            public readonly bool PatLimit;
            public BubbleItem(string text, int importance, int durationMs, SpeechTag tag, bool patLimit = false)
            {
                Text = text; Importance = importance; DurationMs = durationMs;
                Tag = tag; PatLimit = patLimit;
            }
        }
        readonly Queue<BubbleItem> bubbleQueue = new Queue<BubbleItem>();
        string lastQueuedBubbleText;
        string lastBaseState = "idle";

        // 仅密集的新动作申请 20ms（50Hz调度目标，非实测帧率）；普通活跃、等待、待机及离开档位不变。
        const int DenseMotionTickMs = 20, ActiveTickMs = 33, WaitingTickMs = 66, IdleTickMs = 120, AwayTickMs = 250;
        static readonly TimeSpan DenseMotionTickSpan = TimeSpan.FromMilliseconds(DenseMotionTickMs);
        static readonly TimeSpan ActiveTickSpan = TimeSpan.FromMilliseconds(ActiveTickMs);
        static readonly TimeSpan WaitingTickSpan = TimeSpan.FromMilliseconds(WaitingTickMs);
        static readonly TimeSpan IdleTickSpan = TimeSpan.FromMilliseconds(IdleTickMs);
        static readonly TimeSpan AwayTickSpan = TimeSpan.FromMilliseconds(AwayTickMs);
        DispatcherTimer tickTimer;
        double lastIdleSeconds;

        readonly Stopwatch clock = Stopwatch.StartNew();
        double lastTickMs;
        bool statsDirty, statsUrgent;
        DateTime lastStatsSave = DateTime.UtcNow;
        const double StatsFlushSeconds = 12.0;
        bool asyncCtx;
        bool demoMode;
        int curLevel = 1;
        double cachedDipScaleX, cachedDipScaleY;

        // 甩出去 / 坐窗口 / 子代理萤火 / 夜光 / 会话一览
        bool throwing, throwGrounded;
        double throwVx, throwVy;
        DateTime throwStart;
        readonly Queue<KeyValuePair<double, Point>> dragTrail = new Queue<KeyValuePair<double, Point>>();
        bool perched, perchReturning;
        IntPtr perchWnd, perchSkip;
        DateTime lastPerchCheck;
        double lastPerchMoveMs;
        double perchRetStart, perchRetDur, perchRetX0, perchRetY0, perchRetX1, perchRetY1;
        readonly List<Ellipse> orbiters = new List<Ellipse>();
        Ellipse nightGlow;
        Border chip;
        TextBlock chipText;
        SessionsWindow sessionsWin;

        static readonly Brush BadgeBg = Growth.Frozen(Color.FromArgb(0xB0, 0x1E, 0x26, 0x2C));
        static readonly SolidColorBrush BadgeBorderDefault = Growth.Frozen(Colors.Transparent);
        static readonly Brush BadgeBarBg = Growth.Frozen(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        static readonly Brush ChipWaitBg = Growth.Frozen(Color.FromRgb(0xFF, 0xCA, 0x77));
        static readonly Brush ChipWaitFg = Growth.Frozen(Color.FromRgb(0x2B, 0x1E, 0x0F));
        static readonly Brush ChipNormalBg = Growth.Frozen(Color.FromArgb(0xB0, 0x1E, 0x26, 0x2C));

        public PetWindow(bool demo)
        {
            demoMode = demo;
            asyncCtx = Application.Current != null;
            eventsFile = System.IO.Path.Combine(Program.DataDir, "events.jsonl");
            processingFile = System.IO.Path.Combine(Program.DataDir, "events.processing.jsonl");
            configFile = System.IO.Path.Combine(Program.DataDir, "config.json");
            statsFile = System.IO.Path.Combine(Program.DataDir, "stats.json");
            cfg = Json.Load<Config>(configFile);
            cfg.Sanitize();
            configSnapshot = ConfigMap(cfg);
            Desk.SetExtraApps(cfg.ExtraApps);
            stats = Json.Load<Stats>(statsFile);
            PrepareJournal();
            curLevel = Growth.Level(stats.Xp);
            if (!File.Exists(configFile)) SaveConfig();
            else { try { lastConfigWriteUtc = File.GetLastWriteTimeUtc(configFile); } catch { } }

            Title = cfg.PetName;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            ShowActivated = false;
            UseLayoutRounding = true;

            LoadSprites();
            BuildView();
            ApplyScale(cfg.Scale, false);
            PlaceInitially();
            BuildTray();

            SourceInitialized += (s, e) =>
            {
                var h = new WindowInteropHelper(this).Handle;
                int ex = GetWindowLong(h, GWL_EXSTYLE);
                SetWindowLong(h, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
                RefreshDipScale();
                if (!displaySettingsHooked)
                {
                    displaySettingsHooked = true;
                    Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
                }
            };
            Loaded += (s, e) =>
            {
                RefreshDipScale();
                EnsureOnScreen();
                PollEvents(); // 先吃掉积压事件（只记经验，不演出）
                Overlay("waving", 2);
                if (!cfg.AutorunHintShown)
                {
                    cfg.AutorunHintShown = true; SaveConfig();
                    Say("初次见面～右键我可以开启开机自启哦", 1, 8000, true);
                }
                else Say(Greeting(), 1, 3500);
                nextWander = DateTime.Now.AddSeconds(20 + rnd.Next(30));
                if (demoMode) RunDemo();
                if (Program.SnapDir != null) StartSnapshots();
                if (Program.HandbookOnStart)
                {
                    OpenHandbook();
                    if (Program.SnapDir != null)
                    {
                        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                        t.Tick += (s2, e2) => { t.Stop(); SnapElement(handbook.Body, "handbook.png"); };
                        t.Start();
                    }
                }
            };
            Closed += (s, e) =>
            {
                isClosed = true;
                DisposeEventWatcher();
                DisposeConfigWatcher();
                DisposeCuePlayer();
                CloseActivity();
                SaveStats();
                if (tray != null) { var ic = tray.Icon; tray.Visible = false; tray.Dispose(); if (ic != null) ic.Dispose(); }
            };

            // 交互 33ms，平稳思考或等待 66ms，空闲 120ms，离开时 250ms，隐藏时停帧。
            tickTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = ActiveTickSpan };
            tickTimer.Tick += (s, e) => Tick();
            tickTimer.Start();
            Closed += (s, e) => CloseFloats();
            // 换日、计时、会话超时这些不看画面，每秒一次，藏起来也照常
            var stale = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            stale.Tick += (s, e) =>
            {
                double idle = 0;
                try { idle = Desk.IdleSeconds(); } catch { }
                UpdateIdleTick(DateTime.Now, idle);
            };
            stale.Start();
            StartEventWatcher();
            StartConfigWatcher();
            var poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            poll.Tick += (s, e) => PollEvents();
            poll.Start();

            // 见过任意受支持 AI 桌面端（Claude / Antigravity / Codex）、之后全部连续两次检查都不在了，若无活跃会话则跟着退出
            var follow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            follow.Tick += (s, e) =>
            {
                if (Watcher.AnyHostDesktopRunning()) { sawClaude = true; claudeGone = 0; }
                else if (sawClaude && cfg.FollowClaude)
                {
                    if (claudeGone < 2) claudeGone++;
                    if (claudeGone >= 2 && !HasActiveSession()) Close();
                }
                // 插件升级后安装目录里有了新版、或者内存占用太高：等她闲下来（没任务、没在说话、没开窗口）再换个新进程
                if (!QuietNow()) return;
                if (Program.NewerInstalled())
                {
                    Program.Log("发现新版，换成 " + Program.InstalledExe);
                    Program.RestartExe = Program.InstalledExe;
                    Close();
                    return;
                }
                long mb = 0;
                try { using (var me = Process.GetCurrentProcess()) mb = me.PrivateMemorySize64 >> 20; } catch { }
                if (mb >= MemoryLimitMb + Motion48MemoryAllowanceMb && !EventRecoveryBusy())
                {
                    Program.Log("内存占用 " + mb + "MB，重启一下");
                    Program.RestartExe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                    Close();
                }
            };
            follow.Start();

            var fullscreen = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            fullscreen.Tick += (s, e) => CheckFullscreen();
            fullscreen.Start();
        }

        protected override void OnClosed(EventArgs e)
        {
            isClosed = true;
            try
            {
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                if (tickTimer != null) tickTimer.Stop();
                if (atmosphereWindow != null) { atmosphereWindow.Close(); atmosphereWindow = null; }
                DisposeEventWatcher();
                DisposeConfigWatcher();
                DisposeCuePlayer();
                base.OnClosed(e);
            }
            finally
            {
                // 正常 Closed → SaveStats 已关闭管线。无保存处理器或退出中断时也释放跨段读锁。
                var source = processingSource;
                if ((eventWorker != null && !eventWorker.IsCompleted) || (source != null && source.Reader != null))
                    CloseEventPipeline();
            }
        }

        void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            Interlocked.Exchange(ref cachedDipScaleX, 0);
            Interlocked.Exchange(ref cachedDipScaleY, 0);
            if (isClosed) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (isClosed) return;
                    Interlocked.Exchange(ref cachedDipScaleX, 0);
                    Interlocked.Exchange(ref cachedDipScaleY, 0);
                    RefreshDipScale();
                    EnsureOnScreen();
                    PositionAtmosphere();
                }));
            }
            catch { }
        }

        bool HasActiveSession()
        {
            foreach (var s in sessions.Values)
                if (s.State == "running" || s.State == "waiting") return true;
            return false;
        }

        void OnPetVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (tickTimer != null) tickTimer.IsEnabled = IsVisible;
            if (IsVisible)
            {
                // Only visible ticks contribute elapsed time to throttled overlays.
                lastTickMs = clock.Elapsed.TotalMilliseconds;
                WakeFrameRate();
                return;
            }
            RenderAtmosphere(AtmosphereKind.Off, lastTickMs, 0);
            ResetHiddenLife48();
            bubbleHover = false;
            bubbleRemainMs = 0;
            EndBall();
            EndGame(false);
            ReleaseGamePools();
        }

        void WakeFrameRate()
        {
            if (tickTimer != null && tickTimer.Interval > ActiveTickSpan)
                tickTimer.Interval = ActiveTickSpan;
        }

        void UpdateIdleTick(DateTime now, double idle)
        {
            lastIdleSeconds = idle;
            if (!stats.LoadPending && !stats.FromFallback)
            {
                CheckStale(now);
                UpdateAway(idle);
                CheckFestival(idle);
                CheckCtxWarn();
            }
            CheckLines();
            UpdateTickInterval(now, idle, BaseState());
        }

        bool DenseMotionVisible(double now)
        {
            if (!loadedMotionV3 || !IsVisible || away || lifeNapping || FocusQuiet)
                return false;
            // A missing jump cell does not invalidate a complete work or approval track.
            if (classicPropHandoff.Active || ClassicSuccessRecoveryActive(now)) return true;
            if (v4Moment >= 0 && HasMotion48(Moment48Key(v4Moment))) return true;
            if (HasMotion48(V3AnimationKey(curAnim)) && (curAnim != "idle" || !IsIdleHoldFrame(frameIdx)) &&
                curAnim != "rest" && !perched && actionFrame == null) return true;
            if (curAnim == "rest" && HasMotion48("rest") && frameIdx < 47) return true;
            if (lightweightJump)
            {
                if (walking || throwing || dragging || ballOn || gameOn || V4MotionInProgress) return true;
                if (overlay.HasValue && !perched && HasV3Track(V3AnimationKey(overlay.Value.Key))) return true;
            }
            if (!cfg.RichMotion || !actionVisible || actionFrame == null || perched) return false;
            if (workPose == WorkPose.Approval)
            {
                Anim ask = V3Track("approval");
                return ask != null && (IsMotion48(ask) ? now - poseSince < TrackRangeMs(ask, 0, 31) : ask.Dur.Length == 16 && now - poseSince < TrackRangeMs(ask, 0, 11));
            }
            if (workPose == WorkPose.Rally && HasMotion48("fail")) return true;
            if (workPose == WorkPose.Wave && HasMotion48("wave")) return true;
            if (workPose == WorkPose.Think && HasMotion48("think"))
                return now - poseSince < TrackRangeMs(V3Track("think"), 0, 11);
            if (ClassicPropRow(workPose) >= 0 && (wardrobeV3 || HasMotion48(workPose == WorkPose.Read ? "read" : "type"))) return true;
            return lightweightJump && (workPose == WorkPose.Read || workPose == WorkPose.Type ||
                workPose == WorkPose.Rally || workPose == WorkPose.Celebrate);
        }

        // 只看实际绘制的降级庆祝帧，过期后保留的去重记录不占用快帧。
        bool FallbackCelebrationVisible
        {
            get
            {
                return wardrobeV3 && !lightweightJump && cfg.RichMotion && !perched && !away &&
                    actionVisible && workPose == WorkPose.Celebrate && actionFrame != null;
            }
        }

        void UpdateDenseMotionCadence(double now, DateTime t, string state, bool wasFallbackCelebration)
        {
            if (tickTimer == null) return;
            if (v4SeatActive && HasMotion48("seat") && tickTimer.Interval > ActiveTickSpan)
                tickTimer.Interval = ActiveTickSpan;
            if (DenseMotionVisible(now))
            {
                if (tickTimer.Interval != DenseMotionTickSpan) tickTimer.Interval = DenseMotionTickSpan;
            }
            else if (tickTimer.Interval == DenseMotionTickSpan || (wasFallbackCelebration && !FallbackCelebrationVisible))
            {
                // 回位结束和降级庆祝结束时都立即重新选择节奏，不等下一次空闲轮询。
                UpdateTickIntervalAt(t, lastIdleSeconds, state, now);
            }
        }

        bool ShouldSlowIdle(DateTime t, string baseState)
        {
            if ((v4SeatActive && HasMotion48("seat")) || V4MotionInProgress || V4BlinkActive || classicPropHandoff.Active || ClassicFastAction ||
                FallbackCelebrationVisible) return false;
            if (curAnim != "idle" || baseState != "idle") return false;
            if (!UsesV4Frame && (!IsIdleHoldFrame(frameIdx) || idleGlanceStart >= 0)) return false;
            if (overlay.HasValue || overlays.Count > 0) return false;
            if (walking || throwing || dragging || pressed || perchReturning || perchArriving || ballOn || gameOn) return false;
            if (perched && clock.Elapsed.TotalMilliseconds - lastPerchMoveMs <= 500) return false;
            if (sparks.Count > 0 || orbiters.Count > 0 || squashOn) return false;
            if (looking || lookIdx >= 0) return false;
            double glowTarget = NightGlowTarget(t);
            if (glowTarget <= 0.001 && nightAlpha > 0.001) return false;
            if (bubbleQueue.Count > 0 || bubbleHover) return false;
            double bubbleTarget = (bubbleSticky || t < bubbleUntil) ? 1 : 0;
            if (bubbleAlpha != bubbleTarget) return false;
            return true;
        }

        void UpdateTickInterval(DateTime t, double idleSeconds, string baseState)
        {
            UpdateTickIntervalAt(t, idleSeconds, baseState, clock.Elapsed.TotalMilliseconds);
        }

        void UpdateTickIntervalAt(DateTime t, double idleSeconds, string baseState, double now)
        {
            if (tickTimer == null) return;
            TimeSpan want;
            bool restEntering = curAnim == "rest" && HasV3Track("rest") && frameIdx < RestHoldStep(ActiveAnimation("rest"));
            Anim approvalTrack = V3Track("approval"), thinkingTrack = V3Track("think");
            double poseAge = now - poseSince;
            double approvalEntry = approvalTrack == null ? 0 :
                IsMotion48(approvalTrack) ? TrackRangeMs(approvalTrack, 0, 31) : approvalTrack.Dur.Length == 16 ? TrackRangeMs(approvalTrack, 0, 11) : approvalTrack.TotalMs;
            bool expressiveEntry = cfg.RichMotion && ((workPose == WorkPose.Approval && approvalTrack != null &&
                poseAge < approvalEntry) || (workPose == WorkPose.Think && thinkingTrack != null &&
                poseAge < TrackRangeMs(thinkingTrack, 0, Math.Min(2, thinkingTrack.Dur.Length - 1))));
            if (DenseMotionVisible(now)) want = DenseMotionTickSpan;
            else if (restEntering || expressiveEntry || (v4SeatActive && HasMotion48("seat")) || V4MotionInProgress || V4BlinkActive || classicPropHandoff.Active || ClassicFastAction) want = ActiveTickSpan;
            else if (idleSeconds >= AwaySeconds && (baseState == "idle" || baseState == "waiting") && !walking && !throwing && !ballOn && !gameOn)
                want = AwayTickSpan;
            else if (ShouldSlowIdle(t, baseState))
                want = IdleTickSpan;
            else if ((baseState == "waiting" || (baseState == "running" &&
                (!cfg.RichMotion || workPose == WorkPose.Think) && clock.Elapsed.TotalMilliseconds >= toolUntil)) &&
                !overlay.HasValue && overlays.Count == 0 &&
                !walking && !throwing && !dragging && !pressed && !perchReturning && !perchArriving && !ballOn && !gameOn &&
                sparks.Count == 0 && orbiters.Count == 0 && !squashOn &&
                (!perched || clock.Elapsed.TotalMilliseconds - lastPerchMoveMs > 500) &&
                bubbleAlpha == ((bubbleSticky || (bubbleHover && (bubbleAlpha > 0 || bubbleRemainMs > 0)) || t < bubbleUntil) ? 1 : 0))
                want = WaitingTickSpan;
            else
                want = ActiveTickSpan;
            if (tickTimer.Interval != want) tickTimer.Interval = want;
        }

        bool sawClaude;
        int claudeGone;
        // The retained dense Pbgra frames have known bounded storage, not a leak.
        // Allow twice their decoded size for WPF backing storage and a future swap.
        long Motion48MemoryAllowanceMb
        {
            get { return v3Tracks.Count(p => p.Key != "wake" && IsMotion48(p.Value)) * 48L * CellW * CellH * 8 / (1024 * 1024); }
        }
        const long MemoryLimitMb = 300; // 刚启动约 80MB；万一长时间运行涨到这里，就趁空闲换个新进程（保底，正常到不了）

        bool QuietNow()
        {
            return !skinLoading && BaseState() == "idle" && !dragging && !throwing && !ballOn && !gameOn && !walking && !perchReturning && !perchArriving &&
                featQueue.Count == 0 && announce.Count == 0 && bubbleQueue.Count == 0 && pendingAutoGameText == null && !bubbleHover &&
                !bubbleSticky && DateTime.Now >= bubbleUntil &&
                (handbook == null || !handbook.IsVisible) && report == null && (sessionsWin == null || !sessionsWin.IsVisible) &&
                activityView == null && stepAsideUntilUtc == DateTime.MinValue;
        }
        bool autoHidden; // 因为全屏被自动藏起来（用户手动隐藏的不算）

        void CheckFullscreen()
        {
            bool full = false;
            try { full = cfg.HideInFullscreen && Desk.ForegroundFullscreen(new WindowInteropHelper(this).Handle); }
            catch (Exception e) { Program.Log("全屏检测失败: " + e.Message); }
            if (AwaitingReturn(full, DateTime.UtcNow)) return;
            if (full && IsVisible && !dragging) { autoHidden = true; Hide(); }
            else if (!full && autoHidden) { autoHidden = false; Show(); Topmost = false; Topmost = true; }
        }

        // ------------------------------------------------------------ 构建

        const long MaxSheetBytes = Program.SpriteByteLimit;
        const FileAttributes UnsafeFileAttrs = FileAttributes.ReparsePoint | FileAttributes.Device;

        internal static bool HasUnsafeAttributes(string path)
        {
            if (string.IsNullOrEmpty(path)) return true;
            return (File.GetAttributes(path) & UnsafeFileAttrs) != 0;
        }

        static string TrimDirSep(string fullPath)
        {
            string trimmed = fullPath.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            if (trimmed.Length == 2 && trimmed[1] == ':')
                trimmed += System.IO.Path.DirectorySeparatorChar;
            return trimmed;
        }

        internal static bool IsSafeFileUnderDir(string candidateFullPath, string dirPath)
        {
            if (!IsPathUnderDir(candidateFullPath, dirPath)) return false;
            try
            {
                string fullDir = TrimDirSep(System.IO.Path.GetFullPath(dirPath));
                string fullCand = System.IO.Path.GetFullPath(candidateFullPath);
                if (!Directory.Exists(fullDir) || HasUnsafeAttributes(fullDir)) return false;
                string cur = System.IO.Path.GetDirectoryName(fullCand);
                while (!string.IsNullOrEmpty(cur))
                {
                    string normCur = TrimDirSep(cur);
                    if (string.Equals(normCur, fullDir, StringComparison.OrdinalIgnoreCase)) break;
                    if (!Directory.Exists(normCur) || HasUnsafeAttributes(normCur)) return false;
                    string parent = System.IO.Path.GetDirectoryName(normCur);
                    if (string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) return false;
                    cur = parent;
                }
                if (!File.Exists(fullCand) || HasUnsafeAttributes(fullCand)) return false;
                return true;
            }
            catch { return false; }
        }

        static BitmapImage TryLoadValidSheet(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return null;
                string full = System.IO.Path.GetFullPath(path);
                string baseDir = !string.IsNullOrEmpty(Program.AppDir) ? Program.AppDir : AppDomain.CurrentDomain.BaseDirectory;
                string assetsDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, "assets"));
                if (!IsSafeFileUnderDir(full, assetsDir)) return null;
                using (var fs = CheckedFile.OpenForRead(full))
                {
                    if (fs.Length <= 0 || fs.Length > MaxSheetBytes)
                    {
                        Program.Log("精灵表体积无效（需在 1B~32MB 之间）：" + System.IO.Path.GetFileName(full));
                        return null;
                    }
                    if (!Program.ValidSprite(fs)) return null;
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = fs;
                    bmp.EndInit();
                    bmp.Freeze();
                    if (bmp.PixelWidth / CellW < 8 || bmp.PixelHeight / CellH < 11) return null;
                    return bmp;
                }
            }
            catch (Exception e) { Program.Log("加载精灵表失败 " + path + ": " + e.Message); return null; }
        }

        internal static bool IsPathUnderDir(string candidateFullPath, string dirPath)
        {
            if (string.IsNullOrEmpty(candidateFullPath) || string.IsNullOrEmpty(dirPath)) return false;
            string fullDir = System.IO.Path.GetFullPath(dirPath);
            string prefix = fullDir.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
            string fullCand = System.IO.Path.GetFullPath(candidateFullPath);
            return fullCand.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        internal static string ResolveAssetPath(string fileName, string baseDir)
        {
            if (string.IsNullOrEmpty(fileName) || string.IsNullOrEmpty(baseDir)) return null;
            try
            {
                string assetsDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, "assets"));
                string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(assetsDir, fileName));
                if (!IsPathUnderDir(full, assetsDir)) return null;
                if (Directory.Exists(assetsDir) && HasUnsafeAttributes(assetsDir)) return null;
                if (File.Exists(full) && HasUnsafeAttributes(full)) return null;
                return full;
            }
            catch { return null; }
        }

        // 准备期间仅使用本次加载的数组。交给 Dispatcher 的位图全部独立且已冻结。
        sealed class PreparedSkin
        {
            internal string Name;
            internal BitmapSource[,] Frames, Rig, Bridges, Moments, WorkBridges;
            internal readonly Dictionary<string, Anim> Tracks = new Dictionary<string, Anim>(StringComparer.Ordinal);
            internal bool Jump, Wave, Celebrate, SeatValid, BasicJumpMoves, HeadFollow, LightJump;
            internal readonly bool[,] BridgeValid = new bool[3, 2];
            internal readonly bool[] MomentValid = new bool[2];
            internal readonly bool[] WorkBridgeValid = new bool[2];
            internal readonly int[] WorkBridgeAnchor = new int[2];
            internal readonly Dictionary<BitmapSource, int> WorkBridgeExit = new Dictionary<BitmapSource, int>();
            internal byte[][] Layers;
        }

        static BitmapSource[,] SliceSheet(BitmapImage bmp, byte[] pixels, bool compactBlank, bool companion)
        {
            int rows = bmp.PixelHeight / CellH, cols = bmp.PixelWidth / CellW;
            var next = new BitmapSource[rows, cols];
            // 每帧复制成独立位图：CroppedBitmap 每次绘制都要重新裁剪（显卡渲染下还会漏内存，实测每分钟约 5MB），
            // 独立位图多占约 10MB，软件渲染下 CPU 少三成
            var src = new FormatConvertedBitmap(bmp, PixelFormats.Pbgra32, null, 0);
            src.Freeze();
            int stride = CellW * 4;
            BitmapSource blankV3 = null;
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    src.CopyPixels(new Int32Rect(c * CellW, r * CellH, CellW, CellH), pixels, stride, 0);
                    bool blank = companion || (compactBlank && r >= MotionV3FirstRow);
                    if (blank)
                        for (int i = 3; i < pixels.Length; i += 4)
                            if (pixels[i] >= (companion ? 32 : 1)) { blank = false; break; }
                    if (blank && companion) continue;
                    if (blank && blankV3 != null) { next[r, c] = blankV3; continue; }
                    var f = BitmapSource.Create(CellW, CellH, companion ? 96 : bmp.DpiX, companion ? 96 : bmp.DpiY,
                        PixelFormats.Pbgra32, null, pixels, stride);
                    f.Freeze();
                    next[r, c] = f;
                    if (blank) blankV3 = f;
                }
            return next;
        }

        static PreparedSkin PrepareSkin(BitmapImage bmp, string loadedName, bool loadMotion48 = true)
        {
            var pixels = new byte[CellW * CellH * 4];
            var scan = new byte[CellW * 4];
            bool builtIn = IsBuiltInSkin(loadedName);
            var main = SliceSheet(bmp, pixels, builtIn, false);
            var next = PrepareMotionRows(loadedName, main, scan);
            if (builtIn)
            {
                LoadV4Companions(next, pixels, scan);
                if (loadMotion48)
                {
                    LoadMotion48Companions(next, pixels, scan);
                    LoadLife48Companions(next, pixels, scan);
                }
                LoadClassicWorkBridges(next, pixels, scan);
            }
            return next;
        }

        void ApplyPreparedSkin(PreparedSkin next)
        {
            Dispatcher.VerifyAccess();
            // 先按旧截止时间判定，已结束的结果只保留用于去重。
            bool continuing = resultPose == WorkPose.Celebrate && ResultActive(clock.Elapsed.TotalMilliseconds);
            CancelLife48Eggs();
            if (!next.Tracks.ContainsKey("celebrate"))
            {
                RemoveVisualOverlays(name => name == "celebrate");
                if (curAnim == "celebrate") curAnim = overlay.HasValue ? overlay.Value.Key : BaseState();
            }
            frames = next.Frames;
            ApplyMotionRows(next);
            ApplyV4Companions(next);
            ApplyClassicWorkBridges(next);
            appliedSkin = next.Name;
            // 旧道具和过渡已清空，按新轨道重算总长，沿用原来的 resultSince。
            if (continuing) SetCelebrationTiming();
        }

        void LoadSprites()
        {
            // Only startup needs a sheet synchronously, before the first window is shown.
            skinGeneration++;
            pendingSkin = null;
            ApplyPreparedSkin(PrepareConfiguredSkin(Config.NormalizeSpritesheet(cfg.Spritesheet)));
        }

        static PreparedSkin PrepareConfiguredSkin(string sheetName)
        {
            string sheet = ResolveAssetPath(sheetName, Program.AppDir);
            BitmapImage bmp = TryLoadValidSheet(sheet);
            if (bmp == null)
            {
                string fallback = ResolveAssetPath(Program.DefaultSprite, Program.AppDir);
                if (!string.Equals(sheet, fallback, StringComparison.OrdinalIgnoreCase))
                {
                    Program.Log("精灵表无效（至少需要 8×11 格）：" + (sheet ?? sheetName) + "，已回退默认皮肤");
                    bmp = TryLoadValidSheet(fallback);
                    sheetName = Program.DefaultSprite;
                }
            }
            if (bmp == null) throw new InvalidDataException("精灵表缺失或尺寸不足（需要至少 " + (CellW * 8) + "×" + (CellH * 11) + "）：" + sheet);
            return PrepareSkin(bmp, sheetName);
        }

        void BuildView()
        {
            IsVisibleChanged += OnPetVisibilityChanged;
            root = new Grid();
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition());

            // 气泡
            bubbleText = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 52,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12,
                Foreground = BubbleInk[AlphaSteps],
                TextAlignment = TextAlignment.Center,
            };
            bubble = new Border
            {
                Child = BuildSpeechContent(),
                Background = BubbleBg[AlphaSteps],
                BorderBrush = BubbleLine[AlphaSteps],
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(13),
                Padding = new Thickness(11, 5, 11, 6),
                MaxWidth = 230,
            };
            bubbleTail = new Polygon
            {
                Points = new PointCollection { new Point(0, 0), new Point(12, 0), new Point(6, 7) },
                Fill = bubble.Background,
                Stroke = bubble.BorderBrush,
                StrokeThickness = 1.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, -1.5, 0, 0),
                IsHitTestVisible = false,
            };
            ToolTipService.SetInitialShowDelay(bubble, 250);
            ToolTipService.SetShowDuration(bubble, 15000);
            bubble.MouseEnter += OnBubbleMouseEnter;
            bubble.MouseLeave += OnBubbleMouseLeave;
            bubbleWrap = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Hidden };
            bubbleWrap.Children.Add(bubble);
            bubbleWrap.Children.Add(bubbleTail);
            bubbleWrap.IsHitTestVisible = false;
            Grid.SetRow(bubbleWrap, 0);
            Panel.SetZIndex(bubbleWrap, 10);
            root.Children.Add(bubbleWrap);

            // 精灵
            var spriteHost = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
            sprite = new Image { Stretch = Stretch.Fill, Cursor = Cursors.Hand };
            ApplyScaling();
            fx = new Canvas { IsHitTestVisible = false };
            nightGlow = new Ellipse { IsHitTestVisible = false, Visibility = Visibility.Collapsed, Fill = NightSteps[0] };
            spriteHost.Children.Add(nightGlow);
            BuildAtmosphereLayer();
            spriteHost.Children.Add(sprite);
            spriteHost.Children.Add(fx);
            BuildActionLayer(spriteHost);
            BuildLifeLayer(spriteHost);
            Grid.SetRow(spriteHost, 1);
            root.Children.Add(spriteHost);

            sprite.MouseLeftButtonDown += OnDown;
            sprite.MouseMove += OnMove;
            sprite.MouseLeftButtonUp += OnUp;
            sprite.MouseDown += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle || !CanStepAside()) return;
                e.Handled = true;
                StepAside();
            };
            sprite.MouseEnter += OnEnter;
            sprite.ContextMenuOpening += (s, e) => { sprite.ContextMenu = BuildMenu(); };
            sprite.ContextMenu = BuildMenu();

            // 等级徽章
            badgeText = new TextBlock { FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 10, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center };
            var barBg = new Grid { Width = 40, Height = 2.5, Background = BadgeBarBg, Margin = new Thickness(0, 1, 0, 1) };
            badgeBar = new Rectangle { HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            barBg.Children.Add(badgeBar);
            var badgeStack = new StackPanel();
            badgeStack.Children.Add(badgeText);
            badgeStack.Children.Add(barBg);
            badge = new Border
            {
                Child = badgeStack,
                Background = BadgeBg,
                BorderBrush = BadgeBorderDefault,
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 0, 6, 1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
            };
            Grid.SetRow(badge, 2);
            root.Children.Add(badge);

            // 同时有几个会话时，徽章右边出现「N 个会话」，点开一览
            chipText = new TextBlock { FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis };
            chip = new Border
            {
                Child = chipText, CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 2, 7, 2), MaxWidth = 79,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                RenderTransform = new TranslateTransform(73, 0), Visibility = Visibility.Collapsed,
                Cursor = Cursors.Hand, ToolTip = "同时有几个会话在进行，点我看一览",
            };
            chip.MouseLeftButtonUp += (s, e) => { OpenSessions(); e.Handled = true; };
            Grid.SetRow(chip, 2);
            root.Children.Add(chip);
            UpdateBadge();
            badge.IsHitTestVisible = true;
            badge.Cursor = Cursors.Hand;
            badge.ToolTip = "点我打开成长手册";
            badge.MouseLeftButtonUp += (s, e) => { OpenHandbook(); e.Handled = true; };

            Content = root;
        }

        HandbookWindow handbook;
        ReportWindow report;

        void OpenReport(string period)
        {
            if (report != null) { report.ShowPeriod(period); report.Activate(); return; }
            report = new ReportWindow(stats, cfg.PetName, period);
            report.Closed += (s, e) => report = null;
            report.Show();
            report.Activate();
        }

        void ApplyScaling()
        {
            RenderOptions.SetBitmapScalingMode(sprite, cfg.PixelSharp ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
        }

        void OpenHandbook()
        {
            if (handbook != null) { handbook.Refresh(); handbook.Activate(); return; }
            handbook = new HandbookWindow(stats, cfg.PetName);
            handbook.OpenReport = OpenReport;
            handbook.Closed += (s, e) => handbook = null;
            handbook.Show();
            handbook.Activate();
        }

        void ApplyScale(double s, bool keepFeet)
        {
            double oldW = Width, oldH = Height;
            scale = s;
            spriteW = Math.Round(CellW * s);
            spriteH = Math.Round(CellH * s);
            double w = Math.Max(spriteW + 40, 236), h = BubbleArea + spriteH + BadgeArea;
            root.RowDefinitions[0].Height = new GridLength(BubbleArea);
            root.RowDefinitions[1].Height = new GridLength(spriteH);
            root.RowDefinitions[2].Height = new GridLength(BadgeArea);
            sprite.Width = spriteW; sprite.Height = spriteH;
            fx.Width = spriteW; fx.Height = spriteH;
            nightGlow.Width = spriteW * 1.05; nightGlow.Height = spriteH * 0.85;
            UpdateAtmosphereScale();
            bubbleWrap.Margin = new Thickness(0, 0, 0, -spriteH * 0.06);
            Width = w; Height = h;
            if (keepFeet && !double.IsNaN(oldW))
            {
                Left += (oldW - w) / 2;
                Top += oldH - h;
                if (perched || perchArriving || perchReturning) SaveConfig();
                else SavePos();
            }
        }

        void PlaceInitially()
        {
            if (cfg.HasPos && !double.IsNaN(cfg.Left) && !double.IsNaN(cfg.Top) && IsPointOnAnyWorkArea(cfg.Left + Width / 2, cfg.Top + Height / 2))
            {
                Left = cfg.Left; Top = cfg.Top;
            }
            else ResetPosition();
        }

        bool IsPointOnAnyWorkArea(double dipX, double dipY)
        {
            double k = DipScale();
            foreach (var scr in WF.Screen.AllScreens)
            {
                var wa = scr.WorkingArea;
                var dipWa = new Rect(wa.Left * k, wa.Top * k, wa.Width * k, wa.Height * k);
                if (dipWa.Contains(dipX, dipY)) return true;
            }
            return false;
        }

        void EnsureOnScreen()
        {
            if (double.IsNaN(Left) || double.IsNaN(Top) || Width <= 0 || Height <= 0) return;
            if (!IsPointOnAnyWorkArea(Left + Width / 2, Top + Height / 2)) ResetPosition();
        }

        void ResetPosition()
        {
            perched = perchArriving = perchReturning = false;
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 24;
            Top = wa.Bottom - Height + 4;
            SavePos();
        }

        void SavePos()
        {
            if (perched || perchArriving || perchReturning) return;
            RefreshDipScale();
            cfg.HasPos = true; cfg.Left = Left; cfg.Top = Top;
            SaveConfig();
        }

        void SaveConfig()
        {
            savingConfig = true;
            try
            {
                lastConfigSelfWriteUtc = DateTime.UtcNow;
                if (!WriteConfigChanges()) return;
                try
                {
                    if (File.Exists(configFile))
                        lastConfigWriteUtc = File.GetLastWriteTimeUtc(configFile);
                }
                catch { }
                lastConfigSelfWriteUtc = DateTime.UtcNow;
            }
            finally
            {
                savingConfig = false;
            }
        }

        SD.Icon BuildTrayIcon()
        {
            var f0 = frames[0, 0];
            const int cropX = 40, cropY = 12, cropW = 112, cropH = 112;
            using (var cropBmp = new SD.Bitmap(cropW, cropH, SD.Imaging.PixelFormat.Format32bppPArgb))
            {
                var bd = cropBmp.LockBits(new SD.Rectangle(0, 0, cropW, cropH), SD.Imaging.ImageLockMode.WriteOnly, SD.Imaging.PixelFormat.Format32bppPArgb);
                try { f0.CopyPixels(new Int32Rect(cropX, cropY, cropW, cropH), bd.Scan0, bd.Stride * cropH, bd.Stride); }
                finally { cropBmp.UnlockBits(bd); }
                using (var face = new SD.Bitmap(32, 32))
                {
                    using (var g = SD.Graphics.FromImage(face))
                    {
                        g.InterpolationMode = SD.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(cropBmp, new SD.Rectangle(0, 0, 32, 32), new SD.Rectangle(0, 0, cropW, cropH), SD.GraphicsUnit.Pixel);
                    }
                    IntPtr hIcon = face.GetHicon();
                    try
                    {
                        using (var tmp = SD.Icon.FromHandle(hIcon))
                            return (SD.Icon)tmp.Clone();
                    }
                    finally { DestroyIcon(hIcon); }
                }
            }
        }

        List<string> ScanSkins()
        {
            var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string dir = System.IO.Path.Combine(Program.AppDir, "assets");
                if (Directory.Exists(dir) && !HasUnsafeAttributes(dir))
                {
                    foreach (var f in Directory.GetFiles(dir, "*.png"))
                    {
                        string name = System.IO.Path.GetFileName(f);
                        // 旧别名只用于迁移配置，不在菜单重复列出。伴随图和不安全文件也不展示。
                        if (Program.ResolveSkinName(name) == name && CheckedFile.IsSingleLinkFile(f)) available.Add(name);
                    }
                }
            }
            catch { }
            var list = new List<string>();
            foreach (string skin in Program.BuiltInSprites)
                if (available.Remove(skin)) list.Add(skin);
            list.AddRange(available.OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
            return list;
        }

        void RefreshSpriteViewAndTray()
        {
            shown = null;
            if (curAnim == "look")
            {
                int li = lookIdx < 0 ? 0 : lookIdx;
                SetFrame(li < 8 ? 9 : 10, li % 8);
            }
            else
            {
                Anim anim = ActiveAnimation(curAnim);
                int step = Math.Max(0, Math.Min(frameIdx, anim.Dur.Length - 1));
                SetFrame(anim.RowAt(step), anim.Column(step));
            }
            if (tray != null)
            {
                try
                {
                    var old = tray.Icon;
                    tray.Icon = BuildTrayIcon();
                    if (old != null) old.Dispose();
                }
                catch { }
            }
        }

        bool ConfiguredSkinApplied()
        {
            return string.Equals(appliedSkin, Config.NormalizeSpritesheet(cfg.Spritesheet), StringComparison.OrdinalIgnoreCase);
        }

        void ReloadSpritesAndTrayIcon()
        {
            QueueSkinLoad(Config.NormalizeSpritesheet(cfg.Spritesheet), true);
        }

        bool SwitchSkin(string file)
        {
            if (isClosed || Dispatcher.HasShutdownStarted) return false;
            file = Program.ResolveSkinName(file);
            if (file == null)
            {
                Say("皮肤文件名无效（仅支持 assets 目录下的 .png 文件）～", 1, 4000, true);
                return false;
            }
            return QueueSkinLoad(file, false);
        }

        bool QueueSkinLoad(string file, bool fromConfig)
        {
            if (isClosed || Dispatcher.HasShutdownStarted) return false;
            // One decoder, one latest request across menu selections and file changes.
            skinGeneration++;
            // The latest request may be active or queued. Carry a displaced config
            // request across rapid menu choices, never across a completed fallback.
            resumeConfigAfterMenu = !fromConfig && skinLoading && (pendingSkinFromConfig || resumeConfigAfterMenu);
            pendingSkin = file;
            pendingSkinFromConfig = fromConfig;
            // WPF toggles the clicked item before the new sheet has decoded.
            RefreshSkinChecks();
            return skinLoading || StartSkinLoad();
        }

        bool StartSkinLoad()
        {
            string file = pendingSkin;
            bool fromConfig = pendingSkinFromConfig;
            pendingSkin = null;
            long generation = skinGeneration;
            Dispatcher ui = Dispatcher;
            skinLoading = ThreadPool.QueueUserWorkItem(delegate
            {
                PreparedSkin next = null;
                try
                {
                    if (fromConfig) next = PrepareConfiguredSkin(file);
                    else
                    {
                        var bmp = TryLoadValidSheet(ResolveAssetPath(file, Program.AppDir));
                        if (bmp != null) next = PrepareSkin(bmp, file);
                    }
                }
                catch (Exception e) { Program.Log("切换皮肤失败，保留当前贴图: " + e.Message); }
                try { ui.BeginInvoke(new Action(() => CompleteSkinLoad(generation, next, fromConfig))); }
                catch (InvalidOperationException) { } // Dispatcher 已退出。
            });
            return skinLoading;
        }

        void CompleteSkinLoad(long generation, PreparedSkin next, bool fromConfig)
        {
            Dispatcher.VerifyAccess();
            skinLoading = false;
            if (isClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            if (generation != skinGeneration)
            {
                if (pendingSkin != null) StartSkinLoad();
                return;
            }
            bool resumeConfig = resumeConfigAfterMenu;
            resumeConfigAfterMenu = false;
            if (next == null)
            {
                Say("这张皮肤图无法加载，继续用原来的皮肤～", 1, 4000, true);
                if (resumeConfig && !ConfiguredSkinApplied()) ReloadSpritesAndTrayIcon();
            }
            else
            {
                ApplyPreparedSkin(next);
                // Config reload has already adopted the external settings. Do not
                // write them back or persist a temporary fallback over the user's choice.
                if (!fromConfig) cfg.Spritesheet = next.Name;
                RefreshSpriteViewAndTray();
                WakeFrameRate();
                if (!fromConfig) SaveConfig();
            }
            RefreshSkinChecks();
        }

        void RefreshSkinChecks()
        {
            // 加载途中可能再次打开菜单，只更新当前菜单的勾选项。
            if (skinMenu == null) return;
            string selected = appliedSkin ?? Config.NormalizeSpritesheet(cfg.Spritesheet);
            foreach (MenuItem item in skinMenu.Items)
                if (item.IsCheckable) item.IsChecked = string.Equals(item.Tag as string, selected, StringComparison.OrdinalIgnoreCase);
        }

        static string TruncateTrayText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "桌宠";
            string t = Config.SafeTruncate(text, 63);
            return t.Length > 0 ? t : "桌宠";
        }

        void BuildTray()
        {
            try
            {
                SD.Icon icon = BuildTrayIcon();
                tray = new WF.NotifyIcon { Icon = icon, Text = TruncateTrayText(cfg.PetName + " · 桌宠"), Visible = true };
                var menu = new WF.ContextMenuStrip();
                menu.Items.Add("显示 / 隐藏", null, (s, e) => ToggleVisible());
                menu.Items.Add("回到右下角", null, (s, e) => { Show(); ResetPosition(); });
                menu.Items.Add("成长手册…", null, (s, e) => OpenHandbook());
                menu.Items.Add("陪伴报告…", null, (s, e) => OpenReport("day"));
                menu.Items.Add("会话一览…", null, (s, e) => OpenSessions());
                menu.Items.Add("最近任务…", null, (s, e) => OpenActivity(false));
                menu.Items.Add("运行状态…", null, (s, e) => OpenActivity(true));
                var focus = menu.Items.Add(FocusLabel(), null, (s, e) => ToggleFocus());
                menu.Opening += (s, e) => focus.Text = FocusLabel();
                menu.Items.Add("演示全部动作", null, (s, e) => { Show(); RunDemo(); });
                menu.Items.Add("-");
                menu.Items.Add("退出", null, (s, e) => Close());
                tray.ContextMenuStrip = menu;
                tray.MouseClick += (s, e) => { if (e.Button == WF.MouseButtons.Left) ToggleVisible(); };
                tray.BalloonTipClicked += (s, e) =>
                {
                    try
                    {
                        string app, proj;
                        if (DateTime.UtcNow < ambiguousToastUntil) { OpenSessions(); return; }
                        ResolveNotifyTarget(out app, out proj);
                        if (Desk.FocusApp(app, proj) == Desk.FocusNotFound) OpenSessions();
                    }
                    catch { }
                };
            }
            catch (Exception e) { Program.Log("托盘图标失败: " + e.Message); }
        }

        void ToggleVisible()
        {
            stepAsideUntilUtc = DateTime.MinValue;
            autoHidden = false;
            if (IsVisible) Hide(); else { Show(); Topmost = false; Topmost = true; }
        }

        ContextMenu BuildMenu()
        {
            long into, need;
            int lv = Growth.Level(stats.Xp, out into, out need);
            var m = new ContextMenu();
            m.Items.Add(new MenuItem { Header = cfg.PetName + " · Lv." + lv + "「" + Growth.Title(lv) + "」", IsEnabled = false });
            m.Items.Add(new MenuItem { Header = "经验 " + into + " / " + need + "   今日完成 " + stats.TodayCompletes + " 次", IsEnabled = false });
            m.Items.Add(new MenuItem { Header = "累计：对话 " + stats.Prompts + " · 工具 " + stats.Tools + " · 完成 " + stats.Completes, IsEnabled = false });
            int nx = Growth.NextPerkLevel(lv);
            m.Items.Add(new MenuItem { Header = nx == 0 ? "所有内容都已解锁" : "下一个解锁：Lv." + nx + " " + Growth.PerkNames(nx) + "（还差 " + (Growth.TotalXp(nx) - stats.Xp) + " 经验）", IsEnabled = false });
            var book = new MenuItem { Header = "成长手册（等级、解锁、经验怎么来）…", FontWeight = FontWeights.Bold };
            book.Click += (s, e) => OpenHandbook();
            m.Items.Add(book);
            var rep = new MenuItem { Header = "陪伴报告（今天、本周、本月、今年）…" };
            rep.Click += (s, e) => OpenReport("day");
            m.Items.Add(rep);
            var sess = new MenuItem { Header = "会话一览（" + SessionRows().Count + " 个进行中）…" };
            sess.Click += (s, e) => OpenSessions();
            m.Items.Add(sess);
            AddActivityMenu(m);
            var play = new MenuItem { Header = "陪她玩" };
            var ballItem = new MenuItem { Header = perched ? "扔个光球（坐在窗口上时不行）" : "扔个光球给她（也可以拖着光球甩）", IsEnabled = !perched && !gameOn };
            ballItem.Click += (s, e) => ThrowBall();
            play.Items.Add(ballItem);
            var gameItem = new MenuItem { Header = "接萤火小游戏（30 秒，最高 " + stats.GameBest + " 分）", IsEnabled = !perched && !gameOn };
            gameItem.Click += (s, e) => StartGame();
            play.Items.Add(gameItem);
            play.Items.Add(new Separator());
            var linesItem = new MenuItem { Header = "编辑我的台词…" };
            linesItem.Click += (s, e) => EditLines();
            play.Items.Add(linesItem);
            m.Items.Add(play);
            m.Items.Add(new Separator());

            var appearance = new MenuItem { Header = "外观与显示" };
            var size = new MenuItem { Header = "大小" };
            foreach (var p in new[] {
                new KeyValuePair<string, double>("小 (50%)", 0.5),
                new KeyValuePair<string, double>("中 (70%)", 0.7),
                new KeyValuePair<string, double>("大 (100%)", 1.0),
                new KeyValuePair<string, double>("较大 (125%)", 1.25),
                new KeyValuePair<string, double>("超大 (150%)", 1.5)
            })
            {
                double v = p.Value;
                var it = new MenuItem { Header = p.Key, IsCheckable = true, IsChecked = Math.Abs(cfg.Scale - v) < 0.01 };
                it.Click += (s, e) => { cfg.Scale = v; ApplyScale(v, true); };
                size.Items.Add(it);
            }
            appearance.Items.Add(size);
            var motion = new MenuItem { Header = "丰富动作（工作道具、坐姿与庆祝）", IsCheckable = true, IsChecked = cfg.RichMotion };
            motion.Click += (s, e) => { cfg.RichMotion = motion.IsChecked; WakeFrameRate(); SaveConfig(); };
            appearance.Items.Add(motion);
            var atmosphere = new MenuItem { Header = "动作氛围（角色背后微光）", IsCheckable = true, IsChecked = cfg.AtmosphereEffects };
            atmosphere.Click += (s, e) =>
            {
                cfg.AtmosphereEffects = atmosphere.IsChecked;
                UpdateAtmosphere(clock.Elapsed.TotalMilliseconds, BaseState());
                SaveConfig();
            };
            appearance.Items.Add(atmosphere);
            appearance.Items.Add(BuildLifeMenu());
            if (HasMotion48("sam"))
            {
                var previewSam = new MenuItem { Header = "预览萨姆彩蛋（空闲时）",
                    IsEnabled = CanStartSam(clock.Elapsed.TotalMilliseconds, BaseState()) };
                previewSam.Click += (s, e) => PreviewSam();
                appearance.Items.Add(previewSam);
            }

            skinMenu = new MenuItem { Header = "外观 / 皮肤" };
            var skins = ScanSkins();
            string curSkin = appliedSkin ?? Config.NormalizeSpritesheet(cfg.Spritesheet);
            if (skins.Count == 0)
            {
                skinMenu.Items.Add(new MenuItem { Header = "（assets 目录下暂无皮肤）", IsEnabled = false });
            }
            else
            {
                foreach (var fn in skins)
                {
                    string file = fn;
                    string label = file == Program.DefaultSprite ? "流萤 · 经典动作" :
                        file == Program.CasualSprite ? "流萤 · 日常便装" :
                        file == Program.MilitarySprite ? "流萤 · 航行学院制服" :
                        System.IO.Path.GetFileNameWithoutExtension(file);
                    var it = new MenuItem { Header = label, Tag = file, IsCheckable = true, IsChecked = string.Equals(curSkin, file, StringComparison.OrdinalIgnoreCase) };
                    it.Click += (s, e) => SwitchSkin(file);
                    skinMenu.Items.Add(it);
                }
            }
            appearance.Items.Add(skinMenu);

            var sharp = new MenuItem { Header = "像素清晰（边缘更锐利）", IsCheckable = true, IsChecked = cfg.PixelSharp };
            sharp.Click += (s, e) => { cfg.PixelSharp = !cfg.PixelSharp; ApplyScaling(); SaveConfig(); };
            appearance.Items.Add(sharp);
            appearance.Items.Add(new Separator());

            var look = new MenuItem { Header = "视线跟随鼠标", IsCheckable = true, IsChecked = cfg.LookAtCursor };
            look.Click += (s, e) => { cfg.LookAtCursor = !cfg.LookAtCursor; SaveConfig(); };
            appearance.Items.Add(look);

            var bub = new MenuItem { Header = "气泡" };
            foreach (var p in new[] { new KeyValuePair<string, string>("全部（含工具动态）", "all"), new KeyValuePair<string, string>("精简（只说重要的）", "brief"), new KeyValuePair<string, string>("关闭", "off") })
            {
                string v = p.Value;
                var it = new MenuItem { Header = p.Key, IsCheckable = true, IsChecked = cfg.Bubbles == v };
                it.Click += (s, e) => { cfg.Bubbles = v; SyncBubbleMode(); SaveConfig(); };
                bub.Items.Add(it);
            }
            appearance.Items.Add(bub);

            bool canWander = lv >= Growth.WanderLevel;
            var wander = new MenuItem { Header = canWander ? "散步模式" : "散步模式（Lv." + Growth.WanderLevel + " 解锁）", IsCheckable = true, IsChecked = cfg.Wander && canWander, IsEnabled = canWander };
            wander.Click += (s, e) => { cfg.Wander = !cfg.Wander; SaveConfig(); };
            appearance.Items.Add(wander);

            bool canPerch = lv >= Growth.PerchLevel;
            var perch = new MenuItem { Header = canPerch ? "坐在窗口上" : "坐在窗口上（Lv." + Growth.PerchLevel + " 解锁）", IsCheckable = true, IsChecked = cfg.Perch && canPerch, IsEnabled = canPerch };
            perch.Click += (s, e) => { cfg.Perch = !cfg.Perch; perchSkip = IntPtr.Zero; SaveConfig(); };
            appearance.Items.Add(perch);

            var full = new MenuItem { Header = "全屏时自动隐藏", IsCheckable = true, IsChecked = cfg.HideInFullscreen };
            full.Click += (s, e) => { cfg.HideInFullscreen = !cfg.HideInFullscreen; SaveConfig(); };
            appearance.Items.Add(full);
            m.Items.Add(appearance);

            var care = new MenuItem { Header = "提醒、声音与节日" };
            var ctx = new MenuItem { Header = "会话上下文快满时提醒", IsCheckable = true, IsChecked = cfg.CtxBar };
            ctx.Click += (s, e) => { cfg.CtxBar = !cfg.CtxBar; if (!cfg.CtxBar) ClearCtxWarn(); SaveConfig(); };
            care.Items.Add(ctx);
            var notify = new MenuItem { Header = "系统通知（看不到我时提醒你）", IsCheckable = true, IsChecked = cfg.SystemNotify };
            notify.Click += (s, e) => { cfg.SystemNotify = !cfg.SystemNotify; SaveConfig(); };
            care.Items.Add(notify);

            var testNotify = new MenuItem { Header = "发一条测试通知" };
            testNotify.Click += (s, e) =>
            {
                if (tray == null) { Say("托盘图标还没准备好，过一会儿再试～", 1, 3000, true); return; }
                ShowToast("测试通知", "能看到这条，说明系统通知正常；点它会切回对应窗口。");
                Say("发了一条系统通知，看看屏幕右下角～没看到的话，检查 Windows 的通知设置和勿扰模式。", 1, 6000, true);
            };
            care.Items.Add(testNotify);
            var brk = new MenuItem { Header = "休息提醒（连续忙太久、深夜）", IsCheckable = true, IsChecked = cfg.BreakReminder };
            brk.Click += (s, e) => { cfg.BreakReminder = !cfg.BreakReminder; SaveConfig(); };
            care.Items.Add(brk);
            var snd = new MenuItem { Header = "提示音（确认 / 完成 / 失败）", IsCheckable = true, IsChecked = cfg.Sound };
            snd.Click += (s, e) => { cfg.Sound = !cfg.Sound; SaveConfig(); if (cfg.Sound) { ResetChimeCooldown(); Chime(); } };
            care.Items.Add(snd);
            var fest = new MenuItem { Header = "节日特效（春节、中秋、圣诞、生日…）", IsCheckable = true, IsChecked = cfg.Festive };
            fest.Click += (s, e) => { cfg.Festive = !cfg.Festive; SaveConfig(); festDay = null; };
            care.Items.Add(fest);
            var bday = new MenuItem { Header = string.IsNullOrEmpty(cfg.Birthday) ? "我的生日…" : "我的生日（" + cfg.Birthday + "）…" };
            bday.Click += (s, e) => AskBirthday();
            care.Items.Add(bday);
            m.Items.Add(care);

            var startup = new MenuItem { Header = "启动与跟随" };
            var auto = new MenuItem { Header = "收到会话事件时自动出现", IsCheckable = true, IsChecked = cfg.AutoStart };
            auto.Click += (s, e) => { cfg.AutoStart = !cfg.AutoStart; SaveConfig(); };
            startup.Items.Add(auto);

            var followItem = new MenuItem { Header = "跟随桌面端出现 / 退出", IsCheckable = true, IsChecked = cfg.FollowClaude };
            followItem.Click += (s, e) => { cfg.FollowClaude = !cfg.FollowClaude; SaveConfig(); };
            startup.Items.Add(followItem);

            bool autorunOn = false;
            try { autorunOn = Autorun.Enabled; } catch { }
            var autorun = new MenuItem { Header = "开机自启（打开 AI 桌面端时自动出现）", IsCheckable = true, IsChecked = autorunOn };
            autorun.Click += (s, e) =>
            {
                try { Autorun.Set(!autorunOn); Say(!autorunOn ? "好，以后开机我就在后台等你～" : "已关闭开机自启。", 1, 3000, true); }
                catch (Exception ex) { Program.Log("设置开机自启失败: " + ex.Message); Say("设置开机自启失败了…", 1, 3000, true); }
            };
            startup.Items.Add(autorun);
            startup.Items.Add(new Separator());
            var editCfg = new MenuItem { Header = "编辑 config.json…" };
            editCfg.Click += (s, e) => EditConfig();
            startup.Items.Add(editCfg);
            m.Items.Add(startup);

            m.Items.Add(new Separator());
            var demo = new MenuItem { Header = "演示全部动作" };
            demo.Click += (s, e) => RunDemo();
            m.Items.Add(demo);
            var health = new MenuItem { Header = "运行状态…" };
            health.Click += (s, e) => OpenActivity(true);
            m.Items.Add(health);
            var reset = new MenuItem { Header = "回到右下角" };
            reset.Click += (s, e) => ResetPosition();
            m.Items.Add(reset);
            var avoid = new MenuItem { Header = "暂时让开 10 秒（鼠标中键）", IsEnabled = CanStepAside() };
            avoid.Click += (s, e) => StepAside();
            m.Items.Add(avoid);
            var hide = new MenuItem { Header = "隐藏（托盘图标可唤回）" };
            hide.Click += (s, e) => { stepAsideUntilUtc = DateTime.MinValue; autoHidden = false; Hide(); };
            m.Items.Add(hide);
            var quit = new MenuItem { Header = "退出" };
            quit.Click += (s, e) => Close();
            m.Items.Add(quit);
            return m;
        }

        // ------------------------------------------------------------ 主循环

        void Tick()
        {
            TickAt(clock.Elapsed.TotalMilliseconds, DateTime.Now);
        }

        void TickAt(double now, DateTime t)
        {
            double elapsed = now - lastTickMs;
            double dt = Math.Min(elapsed, 200);
            lastTickMs = now;

            string baseState = BaseState();
            if (baseState == "waiting") InterruptExpandedJumpForWait();
            if (!string.Equals(baseState, lastBaseState, StringComparison.Ordinal))
            {
                HealTopmostIfNeeded(lastBaseState, baseState);
                lastBaseState = baseState;
            }
            UpdateLook(t, baseState);
            UpdateBall(dt);
            UpdateGame(dt);
            UpdateWander(t, dt, baseState);
            UpdateThrow(dt);
            UpdatePerch(t);
            UpdateOrbit();
            UpdateSparks();
            UpdateGlow(t, dt);
            UpdateWaitRing(baseState);
            UpdateAmbient(baseState);
            UpdateSquash();
            UpdateLife(now, dt, baseState);
            UpdateLife48(now, baseState);
            bool wasFallbackCelebration = FallbackCelebrationVisible;
            UpdateActions(now, dt, baseState);
            if (gamePoolReleaseAt > 0 && !gameOn && now >= gamePoolReleaseAt) ReleaseGamePools();

            string want;
            if (dragging) want = dragDir > 0 ? "running-right" : dragDir < 0 ? "running-left" : "idle";
            else if (throwing) want = throwVx >= 0 ? "running-right" : "running-left";
            else if (walking) want = walkTarget > Left ? "running-right" : "running-left";
            else if (overlay.HasValue) want = overlay.Value.Key;
            else if (ShouldRestAway(baseState)) want = "rest";
            else if (baseState == "idle" && looking) want = "look";
            else want = baseState;

            UpdateV4Visual(now, baseState, want);

            if (dragging && (t - dragDirAt).TotalMilliseconds > 250) dragDir = 0;

            if (want != curAnim)
            {
                frameIdx = EntryFrame(want);
                curAnim = want;
                frameElapsed = 0;
                curFrameDur = curAnim == "look" ? 0 : FrameDur(curAnim, frameIdx);
                if (curAnim == "rest") WakeFrameRate();
                // 前一个动作所消耗的 Tick 不计入新动作，否则第一个关键姿势可能直接被跳过。
                Advance(0);
            }
            else Advance(ThrottledOverlay ? elapsed : dt);
            UpdateAtmosphere(now, baseState);

            // 气泡（悬停暂停倒计时，到期自动推进重要气泡短队列）
            if (IsVisible && bubbleHover && (!bubbleWrap.IsVisible || !bubble.IsMouseOver))
                ResumeBubbleAfterHover();
            if (bubbleSticky && baseState != "waiting") { bubbleSticky = false; stickySid = ""; bubbleUntil = t; }
            AdvanceBubbleQueue(t);
            if (toolBurst != null) FlushToolBurst(now);
            bool showBubble = bubbleSticky || (bubbleHover && (bubbleAlpha > 0 || bubbleRemainMs > 0)) || t < bubbleUntil;
            double target = showBubble ? 1 : 0;
            if (bubbleAlpha != target)
            {
                if (lastIdleSeconds < AwaySeconds) WakeFrameRate();
                SetBubbleAlpha(bubbleAlpha + Math.Sign(target - bubbleAlpha) * Math.Min(Math.Abs(target - bubbleAlpha), dt / 160));
            }
            if (lastIdleSeconds < AwaySeconds)
            {
                if (want != "idle" && want != "waiting" && want != "running") WakeFrameRate();
                else if ((want == "waiting" || want == "running") && tickTimer != null && tickTimer.Interval > WaitingTickSpan)
                    tickTimer.Interval = WaitingTickSpan;
            }
            UpdateDenseMotionCadence(now, t, baseState, wasFallbackCelebration);
        }

        // 渐变不用 Opacity（元素或画刷的都不用），换成"颜色里带 alpha"的冻结画刷，分 16 档：
        // 软件渲染下 Opacity 要先画到离屏缓冲再混合，更费 CPU，实测剩余的内存增长也更大
        const int AlphaSteps = 16;
        static Color Fade(Color c, double a) { return Color.FromArgb((byte)Math.Round(c.A * a), c.R, c.G, c.B); }
        static Brush[] Steps(Func<double, Brush> make)
        {
            var r = new Brush[AlphaSteps + 1];
            for (int i = 0; i <= AlphaSteps; i++) { r[i] = make((double)i / AlphaSteps); r[i].Freeze(); }
            return r;
        }
        static Brush Step(Brush[] steps, double a) { return steps[(int)Math.Round(Math.Max(0, Math.Min(1, a)) * AlphaSteps)]; }
        static Brush[] SolidSteps(Color c) { return Steps(a => new SolidColorBrush(Fade(c, a))); }

        static readonly Brush[] BubbleBg = SolidSteps(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
        static readonly Brush[] BubbleLine = SolidSteps(Color.FromRgb(0x6C, 0xCF, 0xB8));
        static readonly Brush[] BubbleInk = SolidSteps(Color.FromRgb(0x2B, 0x33, 0x3A));

        double bubbleAlpha;
        void SetBubbleAlpha(double a)
        {
            bubbleAlpha = a;
            Brush bg = Step(BubbleBg, a);
            if (bubble.Background != bg)
            {
                bubble.Background = bubbleTail.Fill = bg;
                bubble.BorderBrush = bubbleTail.Stroke = Step(BubbleLine, a);
                bubbleText.Foreground = Step(BubbleInk, a);
                TintSpeechHeader(a);
            }
            bool visible = a > 0;
            bubbleWrap.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
            bubbleWrap.IsHitTestVisible = visible;
            if (!visible)
            {
                bubbleHover = false;
                bubbleRemainMs = 0;
            }
        }

        // ------------------------------------------------------------ 气泡

        void OnBubbleMouseEnter(object sender, MouseEventArgs e)
        {
            if (bubbleHover) return;
            bubbleHover = true;
            if (!bubbleSticky)
            {
                double rem = (bubbleUntil - DateTime.Now).TotalMilliseconds;
                bubbleRemainMs = rem > 0 ? rem : 0;
            }
        }

        void ResumeBubbleAfterHover()
        {
            if (!bubbleHover) return;
            bubbleHover = false;
            if (!bubbleSticky && (bubbleAlpha > 0 || bubbleRemainMs > 0))
            {
                bubbleUntil = DateTime.Now.AddMilliseconds(Math.Max(800, bubbleRemainMs));
                bubbleRemainMs = 0;
                WakeFrameRate();
            }
        }

        void OnBubbleMouseLeave(object sender, MouseEventArgs e)
        {
            ResumeBubbleAfterHover();
        }

        void ClearBubbleQueue()
        {
            bubbleQueue.Clear();
            pendingAutoGameText = null;
            lastQueuedBubbleText = null;
        }

        void ShowBubbleNow(BubbleItem item)
        {
            bubbleIsGame = false;
            bubbleText.Text = item.Text;
            SetSpeechHeader(item.Tag, item.Text);
            bubbleImportance = item.Importance;
            showingPatLimit = item.PatLimit;
            bubbleSticky = item.DurationMs <= 0;
            if (!bubbleSticky) stickySid = "";
            int dur = Math.Max(item.DurationMs, 0);
            bubbleUntil = DateTime.Now.AddMilliseconds(dur);
            if (bubbleHover && !bubbleSticky) bubbleRemainMs = dur;
            WakeFrameRate();
        }

        void AdvanceBubbleQueue(DateTime t)
        {
            if (cfg.Bubbles == "off" && (bubbleQueue.Count > 0 || pendingAutoGameText != null))
            {
                ClearBubbleQueue();
                return;
            }
            if (bubbleSticky || bubbleHover || t < bubbleUntil) return;
            while (bubbleQueue.Count > 0)
            {
                var next = bubbleQueue.Dequeue();
                if (bubbleQueue.Count == 0) lastQueuedBubbleText = null;
                if (!StillRelevant(next.Tag) || (FocusQuiet && next.Importance < 2)) continue;
                ShowBubbleNow(next);
                return;
            }
            bubbleImportance = 0;
            if (pendingAutoGameText != null)
            {
                ShowGameBubble(pendingAutoGameText, 5000);
                pendingAutoGameText = null;
            }
        }

        void Say(string text, int importance, int ms) { Say(text, importance, ms, false); }

        // importance：0 工具动态，1 一般，2 需要注意；force 为用户主动交互
        void Say(string text, int importance, int ms, bool force)
        {
            SayTagged(text, importance, ms, force, null);
        }

        // 主动开局可立即显示。自动计分和结算先在游戏逻辑中核对关键提示。
        void ShowGameBubble(string text, int ms)
        {
            if (bubbleSticky) return;
            KeepImportantQueue();
            ShowBubbleNow(new BubbleItem(text, gameOn ? 2 : 1, ms, null));
            bubbleIsGame = true;
        }

        void SayTagged(string text, int importance, int ms, bool force, SpeechTag tag, bool patLimit = false)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (!force)
            {
                if (cfg.Bubbles == "off") return;
                if (FocusQuiet && importance < 2) return;
                if (cfg.Bubbles == "brief" && importance < 1) return;
            }
            DateTime now = DateTime.Now;
            var item = new BubbleItem(text, importance, ms, tag, patLimit);
            // force 允许用户主动交互越过精简模式，不允许它清空关键提醒。
            if (ms <= 0 || (force && !ReadingImportant(now)))
            {
                KeepImportantQueue();
                if (ms > 0 && importance < 2 && bubbleQueue.Count > 0) return;
                ShowBubbleNow(item);
                return;
            }
            if (ReadingImportant(now) && importance < 2) return;
            bool active = bubbleSticky || (bubbleHover && (bubbleAlpha > 0 || bubbleRemainMs > 0)) || now < bubbleUntil;
            if (importance <= 0)
            {
                if (active && bubbleImportance >= 1) return; // 工具动态不顶掉正在显示的重要气泡
                ShowBubbleNow(item);
                return;
            }
            if (!bubbleSticky && (!active || bubbleImportance <= 0 || importance > bubbleImportance ||
                (bubbleIsGame && importance >= 2)))
            {
                if (importance >= 2) KeepImportantQueue();
                ShowBubbleNow(item);
                return;
            }
            string key = SpeechKey(tag, text);
            if (SpeechKey(activeTag, bubbleText.Text) == key) return;
            if (bubbleQueue.Count > 0 && lastQueuedBubbleText == key) return;
            if (importance >= 2) KeepImportantQueue();
            else if (bubbleQueue.Count >= MaxBubbleQueue && bubbleQueue.Any(x => x.Importance >= 2)) return;
            while (bubbleQueue.Count >= MaxBubbleQueue) bubbleQueue.Dequeue();
            bubbleQueue.Enqueue(item);
            lastQueuedBubbleText = key;
        }

        string StatusLine()
        {
            long into, need;
            int lv = Growth.Level(stats.Xp, out into, out need);
            string line = "Lv." + lv + "「" + Growth.Title(lv) + "」 " + into + "/" + need + " XP";
            var s = TargetSession(null);
            if (s != null && s.CtxTokens > 0 && (s.State != "idle" || (DateTime.Now - s.Last).TotalMinutes < 30))
                line += " · 上下文 " + CtxPercentFor(s.CtxTokens, SessionCtxLimit(s)) + "%";
            return line;
        }

        string Greeting()
        {
            int h = DateTime.Now.Hour;
            if (h < 6) return "这么晚还在努力呀…我陪着你。";
            if (h < 11) return "早上好！今天也一起加油吧～";
            if (h < 14) return "中午好～记得吃饭哦。";
            if (h < 18) return "下午好，我们继续吧！";
            return "晚上好～今天辛苦啦。";
        }

        static string ToolText(string tool, string detail)
        {
            string d = string.IsNullOrEmpty(detail) ? "" : detail;
            switch (tool)
            {
                case "Bash": case "PowerShell": return d == "" ? "执行命令中…" : "执行：" + d;
                case "Read": return "阅读 " + d;
                case "Edit": case "MultiEdit": return "修改 " + d;
                case "Write": return "写入 " + d;
                case "NotebookEdit": return "编辑笔记本 " + d;
                case "Grep": case "Glob": return "搜索 " + d;
                case "WebFetch": return "浏览 " + d;
                case "WebSearch": return "上网查查：" + d;
                case "Task": case "Agent": return "派出小帮手：" + d;
                case "TodoWrite": return "整理一下待办清单～";
            }
            if (tool.StartsWith("mcp__"))
            {
                var parts = tool.Split(new[] { "__" }, StringSplitOptions.None);
                string shortName = parts[parts.Length - 1];
                string suffix = d == "" ? "" : "：" + d;
                switch (shortName)
                {
                    case "codex_router_exec": return "请 Codex 编码" + suffix;
                    case "codex_router_review": return "请 Codex 审查" + suffix;
                    case "codex_router_resume": return "继续 Codex" + suffix;
                    case "vl_read_image": return "看图" + suffix;
                    default: return "调用 " + shortName + suffix;
                }
            }
            return "使用 " + tool + (d == "" ? "" : "：" + d);
        }

        // ------------------------------------------------------------ 演示

        void RunDemo()
        {
            const string sid = "__demo__";
            var steps = new List<KeyValuePair<int, Action>>();
            Action<string, string, int> st = (state, text, imp) =>
            {
                Session s;
                if (!sessions.TryGetValue(sid, out s)) { s = new Session(); sessions[sid] = s; }
                s.State = state; s.Last = DateTime.Now;
                Say(text, Math.Max(imp, 1), 2600, true);
            };
            steps.Add(new KeyValuePair<int, Action>(0, () => { Overlay("waving", 2); Say("演示开始～这是打招呼", 1, 2600, true); }));
            steps.Add(new KeyValuePair<int, Action>(2800, () => st("running", "running：思考 / 使用工具中", 1)));
            steps.Add(new KeyValuePair<int, Action>(5800, () => st("waiting", "waiting：需要你确认权限", 2)));
            steps.Add(new KeyValuePair<int, Action>(8800, () => { st("running", "工具出错时会这样…", 1); Overlay("failed", 1); }));
            steps.Add(new KeyValuePair<int, Action>(11300, () => { st("review", "review：完成啦，等你验收", 1); CompleteTaskMotion(); Fireflies(8); }));
            steps.Add(new KeyValuePair<int, Action>(14500, () => { st("failed", "failed：请求失败", 2); ActionResult(true); }));
            steps.Add(new KeyValuePair<int, Action>(17500, () => { sessions.Remove(sid); Overlay("running-right", 2); Overlay("running-left", 2); Say("拖动时会朝拖动方向跑", 1, 2600, true); }));
            steps.Add(new KeyValuePair<int, Action>(20500, () => { Say("移动鼠标，我会看向你～演示结束", 1, 3000, true); }));
            if (loadedMotionV3)
            {
                steps.Clear();
                steps.Add(new KeyValuePair<int, Action>(0, () => { Overlay("waving", 1); Say("演示：招手问候", 1, 2200, true); }));
                steps.Add(new KeyValuePair<int, Action>(2600, () => { st("running", "演示：独立思考动作", 1); ActionBeat(""); }));
                steps.Add(new KeyValuePair<int, Action>(6500, () => { st("running", "演示：阅读与检索", 1); ActionBeat("Read"); }));
                steps.Add(new KeyValuePair<int, Action>(10100, () => { st("running", "演示：编辑与执行", 1); ActionBeat("Edit"); }));
                steps.Add(new KeyValuePair<int, Action>(13700, () => { st("waiting", "演示：真正需要确认", 2); Overlay("waving", 1); }));
                steps.Add(new KeyValuePair<int, Action>(17700, () => { st("failed", "演示：失败恢复", 2); ActionResult(true); }));
                steps.Add(new KeyValuePair<int, Action>(21500, () => { st("review", "演示：完成庆祝", 1); CompleteTaskMotion(); }));
                steps.Add(new KeyValuePair<int, Action>(25000, () => { sessions.Remove(sid); if (!OptionalOverlay("pat")) Overlay("jumping", 1); Say("演示：摸头（不记经验）", 1, 2200, true); }));
                steps.Add(new KeyValuePair<int, Action>(28100, () => { if (!OptionalOverlay("play")) Overlay("jumping", 1); Say("演示：接球动作（不记经验）", 1, 2200, true); }));
                steps.Add(new KeyValuePair<int, Action>(31200, () => { if (HasV3Track("subagent")) OptionalOverlay("subagent"); Say("演示：子代理提示", 1, 2200, true); }));
                steps.Add(new KeyValuePair<int, Action>(34300, () => { Overlay("running-right", 2); Overlay("running-left", 2); Say("演示：两个跑步方向", 1, 2200, true); }));
                steps.Add(new KeyValuePair<int, Action>(37900, () => { if (HasV3Track("rest")) Overlay("rest", 1); Say("演示：休息（不改变活动统计）", 1, 2500, true); }));
                steps.Add(new KeyValuePair<int, Action>(44500, () => Say("动作演示结束～", 1, 2200, true)));
            }
            foreach (var step in steps)
            {
                var a = step.Value;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(step.Key, 1)) };
                timer.Tick += (s, e) => { timer.Stop(); a(); };
                timer.Start();
            }
        }

        static void SaveSnapshot(string file, PngBitmapEncoder encoder)
        {
            try
            {
                if (file != System.IO.Path.GetFileName(file)) return;
                using (CheckedFile.GuardDirectory(Program.SnapDir, true))
                    CheckedFile.WritePrivate(System.IO.Path.Combine(Program.SnapDir, file), f => encoder.Save(f), true);
            }
            catch (IOException e) { Program.Log("截图保存失败: " + e.Message); }
            catch (UnauthorizedAccessException e) { Program.Log("截图保存失败: " + e.Message); }
        }

        void SnapElement(FrameworkElement el, string file)
        {
            var rtb = new RenderTargetBitmap((int)Math.Ceiling(el.ActualWidth), (int)Math.Ceiling(el.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            var host = new DrawingVisual();
            using (var dc = host.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                dc.DrawRectangle(new VisualBrush(el), null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
            }
            rtb.Render(host);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            SaveSnapshot(file, enc);
        }

        void StartSnapshots()
        {
            int n = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
            timer.Tick += (s, e) =>
            {
                if (++n > 30) { timer.Stop(); return; }
                var rtb = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth), (int)Math.Ceiling(ActualHeight), 96, 96, PixelFormats.Pbgra32);
                if (atmosphereWindow != null && atmosphereWindow.IsVisible) rtb.Render(atmosphereRoot);
                rtb.Render(root);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                SaveSnapshot("snap-" + n.ToString("00") + "-" + curAnim + ".png", enc);
            };
            timer.Start();
        }

        // ------------------------------------------------------------ Win32

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] internal static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] internal static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr hdc, int nIndex);
        const int LOGPIXELSX = 88, LOGPIXELSY = 90;
        internal const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    }
}
