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
        const int CellW = 192, CellH = 208, BubbleArea = 70, BadgeArea = 22;

        static readonly Dictionary<string, Anim> Anims = new Dictionary<string, Anim>
        {
            { "idle",          new Anim(0, 900, 320, 140, 160, 320, 900) },
            { "running-right", new Anim(1, 90, 90, 90, 90, 90, 90, 90, 90) },
            { "running-left",  new Anim(2, 90, 90, 90, 90, 90, 90, 90, 90) },
            { "waving",        new Anim(3, 170, 170, 170, 220) },
            { "jumping",       new Anim(4, 90, 110, 160, 110, 130) },
            { "failed",        new Anim(5, 160, 160, 200, 260, 900, 220, 180, 300) },
            { "waiting",       new Anim(6, 220, 220, 220, 220, 220, 220) },
            { "running",       new Anim(7, 130, 130, 130, 130, 130, 130) },
            { "review",        new Anim(8, 260, 260, 260, 260, 260, 260) },
        };

        // 优先级：需要你处理的 > 出错 > 等你验收 > 工作中 > 空闲
        static readonly Dictionary<string, int> Priority = new Dictionary<string, int>
        {
            { "waiting", 5 }, { "failed", 4 }, { "review", 3 }, { "running", 2 }, { "idle", 1 },
        };

        readonly string eventsFile, processingFile, configFile, statsFile;
        readonly Config cfg;
        readonly Stats stats;
        readonly Random rnd = new Random();
        readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>();
        readonly Dictionary<string, DateTime> endedSessions = new Dictionary<string, DateTime>(); // 已结束的会话，晚到的异步事件不再让它复活
        const int MaxEndedSessions = 200;
        FileSystemWatcher eventsWatcher;
        int eventWatchPending;
        BitmapSource[,] frames;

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
        double perchRetStart, perchRetDur, perchRetX0, perchRetY0, perchRetX1, perchRetY1;
        readonly List<Ellipse> orbiters = new List<Ellipse>();
        Ellipse nightGlow;
        Border chip;
        TextBlock chipText;
        SessionsWindow sessionsWin;

        static readonly Brush BadgeBg = Growth.Frozen(Color.FromArgb(0xB0, 0x1E, 0x26, 0x2C));
        static readonly Brush BadgeBarBg = Growth.Frozen(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        static readonly Brush ChipWaitBg = Growth.Frozen(Color.FromArgb(0xE0, 0xF0, 0x9A, 0x3E));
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
            Desk.SetExtraApps(cfg.ExtraApps);
            stats = Json.Load<Stats>(statsFile);
            curLevel = Growth.Level(stats.Xp);
            if (!File.Exists(configFile)) Json.Save(configFile, cfg);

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
                var hs = HwndSource.FromHwnd(h);
                if (hs != null) hs.AddHook(WndProc);
            };
            Loaded += (s, e) =>
            {
                RefreshDipScale();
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
                if (eventsWatcher != null)
                {
                    try { eventsWatcher.EnableRaisingEvents = false; eventsWatcher.Dispose(); } catch { }
                    eventsWatcher = null;
                }
                SaveStats();
                if (tray != null) { var ic = tray.Icon; tray.Visible = false; tray.Dispose(); if (ic != null) ic.Dispose(); }
            };

            // 画面每 33ms 一帧；藏起来时停掉，人离开 5 分钟以上（多半锁屏了）降到每秒 4 帧
            var tick = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            tick.Tick += (s, e) => Tick();
            tick.Start();
            IsVisibleChanged += (s, e) => { tick.IsEnabled = IsVisible; if (!IsVisible) { EndBall(); EndGame(false); ReleaseGamePools(); } };
            Closed += (s, e) => CloseFloats();
            // 换日、计时、会话超时这些不看画面，每秒一次，藏起来也照常
            var stale = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            stale.Tick += (s, e) =>
            {
                CheckStale(DateTime.Now);
                double idle = 0;
                try { idle = Desk.IdleSeconds(); } catch { }
                UpdateAway(idle);
                CheckFestival(idle);
                CheckLines();
                CheckCtxWarn();
                var want = TimeSpan.FromMilliseconds(idle > 300 && BaseState() == "idle" && !walking && !throwing && !ballOn && !gameOn ? 250 : 33);
                if (tick.Interval != want) tick.Interval = want;
            };
            stale.Start();
            StartEventWatcher();
            var poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            poll.Tick += (s, e) => PollEvents();
            poll.Start();

            // 见过 Claude 桌面端、之后它连续两次检查都不在了，就跟着退出（只用 CLI 时从没见过桌面端，不受影响）
            var follow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            follow.Tick += (s, e) =>
            {
                if (Watcher.ClaudeDesktopRunning()) { sawClaude = true; claudeGone = 0; }
                else if (sawClaude && cfg.FollowClaude && ++claudeGone >= 2) Close();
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
                if (mb >= MemoryLimitMb)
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

        bool sawClaude;
        int claudeGone;
        const long MemoryLimitMb = 300; // 刚启动约 80MB；万一长时间运行涨到这里，就趁空闲换个新进程（保底，正常到不了）

        bool QuietNow()
        {
            return BaseState() == "idle" && !dragging && !throwing && !ballOn && !gameOn && !walking && !perchReturning &&
                featQueue.Count == 0 && announce.Count == 0 &&
                !bubbleSticky && DateTime.Now >= bubbleUntil &&
                (handbook == null || !handbook.IsVisible) && report == null && (sessionsWin == null || !sessionsWin.IsVisible);
        }
        bool autoHidden; // 因为全屏被自动藏起来（用户手动隐藏的不算）

        void CheckFullscreen()
        {
            bool full = false;
            try { full = cfg.HideInFullscreen && Desk.ForegroundFullscreen(new WindowInteropHelper(this).Handle); }
            catch (Exception e) { Program.Log("全屏检测失败: " + e.Message); }
            if (full && IsVisible && !dragging) { autoHidden = true; Hide(); }
            else if (!full && autoHidden) { autoHidden = false; Show(); Topmost = false; Topmost = true; }
        }

        // ------------------------------------------------------------ 构建

        static BitmapImage TryLoadValidSheet(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                if (bmp.PixelWidth / CellW < 8 || bmp.PixelHeight / CellH < 11) return null;
                return bmp;
            }
            catch (Exception e) { Program.Log("加载精灵表失败 " + path + ": " + e.Message); return null; }
        }

        void LoadSprites()
        {
            string sheet = cfg.Spritesheet;
            if (!System.IO.Path.IsPathRooted(sheet)) sheet = System.IO.Path.Combine(Program.AppDir, "assets", sheet);
            BitmapImage bmp = TryLoadValidSheet(sheet);
            if (bmp == null)
            {
                string fallback = System.IO.Path.Combine(Program.AppDir, "assets", "firefly-spritesheet.png");
                if (!string.Equals(sheet, fallback, StringComparison.OrdinalIgnoreCase))
                {
                    Program.Log("精灵表无效（至少需要 8×11 格）：" + sheet + "，已回退默认皮肤");
                    bmp = TryLoadValidSheet(fallback);
                }
            }
            if (bmp == null) throw new InvalidDataException("精灵表缺失或尺寸不足（需要至少 " + (CellW * 8) + "×" + (CellH * 11) + "）：" + sheet);
            int rows = bmp.PixelHeight / CellH, cols = bmp.PixelWidth / CellW;
            frames = new BitmapSource[rows, cols];
            // 每帧复制成独立位图：CroppedBitmap 每次绘制都要重新裁剪（显卡渲染下还会漏内存，实测每分钟约 5MB），
            // 独立位图多占约 10MB，软件渲染下 CPU 少三成
            var src = new FormatConvertedBitmap(bmp, PixelFormats.Pbgra32, null, 0);
            src.Freeze();
            int stride = CellW * 4;
            var px = new byte[stride * CellH];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    src.CopyPixels(new Int32Rect(c * CellW, r * CellH, CellW, CellH), px, stride, 0);
                    var f = BitmapSource.Create(CellW, CellH, bmp.DpiX, bmp.DpiY, PixelFormats.Pbgra32, null, px, stride);
                    f.Freeze();
                    frames[r, c] = f;
                }
        }

        void BuildView()
        {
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
                Child = bubbleText,
                Background = BubbleBg[AlphaSteps],
                BorderBrush = BubbleLine[AlphaSteps],
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 4, 9, 5),
                MaxWidth = 220,
            };
            bubbleTail = new Polygon
            {
                Points = new PointCollection { new Point(0, 0), new Point(12, 0), new Point(6, 7) },
                Fill = bubble.Background,
                Stroke = bubble.BorderBrush,
                StrokeThickness = 1.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, -1.5, 0, 0),
            };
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
            spriteHost.Children.Add(sprite);
            spriteHost.Children.Add(fx);
            Grid.SetRow(spriteHost, 1);
            root.Children.Add(spriteHost);

            sprite.MouseLeftButtonDown += OnDown;
            sprite.MouseMove += OnMove;
            sprite.MouseLeftButtonUp += OnUp;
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
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 0, 6, 1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
            };
            Grid.SetRow(badge, 2);
            root.Children.Add(badge);

            // 同时有几个会话时，徽章右边出现「N 个会话」，点开一览
            chipText = new TextBlock { FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
            chip = new Border
            {
                Child = chipText, CornerRadius = new CornerRadius(7), Padding = new Thickness(6, 1, 6, 2),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                RenderTransform = new TranslateTransform(58, 0), Visibility = Visibility.Collapsed,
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
            bubbleWrap.Margin = new Thickness(0, 0, 0, -spriteH * 0.06);
            Width = w; Height = h;
            if (keepFeet && !double.IsNaN(oldW))
            {
                Left += (oldW - w) / 2;
                Top += oldH - h;
                SavePos();
            }
        }

        void PlaceInitially()
        {
            bool ok = false;
            if (cfg.HasPos && !double.IsNaN(cfg.Left) && !double.IsNaN(cfg.Top))
            {
                double cx = cfg.Left + Width / 2, cy = cfg.Top + Height / 2;
                double kSys = DipScale();
                foreach (var scr in WF.Screen.AllScreens)
                {
                    var wa = scr.WorkingArea;
                    double k = DipScaleAt(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2);
                    var dipWa = new Rect(wa.Left * k, wa.Top * k, wa.Width * k, wa.Height * k);
                    if (dipWa.Contains(cx, cy)) { ok = true; break; }
                    if (Math.Abs(k - kSys) > 0.001)
                    {
                        var sysWa = new Rect(wa.Left * kSys, wa.Top * kSys, wa.Width * kSys, wa.Height * kSys);
                        if (sysWa.Contains(cx, cy)) { ok = true; break; }
                    }
                }
            }
            if (ok) { Left = cfg.Left; Top = cfg.Top; }
            else ResetPosition();
        }

        void ResetPosition()
        {
            perched = false; perchReturning = false;
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 24;
            Top = wa.Bottom - Height + 4;
            SavePos();
        }

        void SavePos()
        {
            RefreshDipScale();
            cfg.HasPos = true; cfg.Left = Left; cfg.Top = Top;
            Json.Save(configFile, cfg);
        }

        void SaveConfig() { Json.Save(configFile, cfg); }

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
            var list = new List<string>();
            try
            {
                string dir = System.IO.Path.Combine(Program.AppDir, "assets");
                if (Directory.Exists(dir))
                {
                    foreach (var f in Directory.GetFiles(dir, "*.png"))
                        list.Add(System.IO.Path.GetFileName(f));
                    list.Sort(StringComparer.OrdinalIgnoreCase);
                }
            }
            catch { }
            return list;
        }

        bool SwitchSkin(string file)
        {
            if (string.IsNullOrEmpty(file)) return false;
            string path = System.IO.Path.IsPathRooted(file) ? file : System.IO.Path.Combine(Program.AppDir, "assets", file);
            if (TryLoadValidSheet(path) == null)
            {
                Say("这张皮肤图尺寸不对（至少需要 8×11 格）～", 1, 4000, true);
                return false;
            }
            cfg.Spritesheet = file;
            LoadSprites();
            shown = null;
            int row = Anims.ContainsKey(curAnim) ? Anims[curAnim].Row : 0;
            int col = Math.Max(0, Math.Min(frameIdx, frames.GetLength(1) - 1));
            SetFrame(row, col);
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
            SaveConfig();
            return true;
        }

        void BuildTray()
        {
            try
            {
                SD.Icon icon = BuildTrayIcon();
                tray = new WF.NotifyIcon { Icon = icon, Text = cfg.PetName + " · 桌宠", Visible = true };
                var menu = new WF.ContextMenuStrip();
                menu.Items.Add("显示 / 隐藏", null, (s, e) => ToggleVisible());
                menu.Items.Add("回到右下角", null, (s, e) => { Show(); ResetPosition(); });
                menu.Items.Add("成长手册…", null, (s, e) => OpenHandbook());
                menu.Items.Add("陪伴报告…", null, (s, e) => OpenReport("day"));
                menu.Items.Add("会话一览…", null, (s, e) => OpenSessions());
                menu.Items.Add("演示全部动作", null, (s, e) => { Show(); RunDemo(); });
                menu.Items.Add("-");
                menu.Items.Add("退出", null, (s, e) => Close());
                tray.ContextMenuStrip = menu;
                tray.MouseClick += (s, e) => { if (e.Button == WF.MouseButtons.Left) ToggleVisible(); };
                tray.BalloonTipClicked += (s, e) =>
                {
                    try
                    {
                        var t = TargetSession(null);
                        Desk.FocusApp(t != null ? t.App : "", t != null ? t.Project : "");
                    }
                    catch { }
                };
            }
            catch (Exception e) { Program.Log("托盘图标失败: " + e.Message); }
        }

        void ToggleVisible()
        {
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
                it.Click += (s, e) => { cfg.Scale = v; ApplyScale(v, true); SaveConfig(); };
                size.Items.Add(it);
            }
            m.Items.Add(size);

            var skinMenu = new MenuItem { Header = "外观 / 皮肤" };
            var skins = ScanSkins();
            string curSkin = System.IO.Path.GetFileName(cfg.Spritesheet ?? "firefly-spritesheet.png");
            if (skins.Count == 0)
            {
                skinMenu.Items.Add(new MenuItem { Header = "（assets 目录下暂无皮肤）", IsEnabled = false });
            }
            else
            {
                foreach (var fn in skins)
                {
                    string file = fn;
                    string label = System.IO.Path.GetFileNameWithoutExtension(file);
                    var it = new MenuItem { Header = label, IsCheckable = true, IsChecked = string.Equals(curSkin, file, StringComparison.OrdinalIgnoreCase) };
                    it.Click += (s, e) => SwitchSkin(file);
                    skinMenu.Items.Add(it);
                }
            }
            m.Items.Add(skinMenu);

            var bub = new MenuItem { Header = "气泡" };
            foreach (var p in new[] { new KeyValuePair<string, string>("全部（含工具动态）", "all"), new KeyValuePair<string, string>("精简（只说重要的）", "brief"), new KeyValuePair<string, string>("关闭", "off") })
            {
                string v = p.Value;
                var it = new MenuItem { Header = p.Key, IsCheckable = true, IsChecked = cfg.Bubbles == v };
                it.Click += (s, e) => { cfg.Bubbles = v; SaveConfig(); };
                bub.Items.Add(it);
            }
            m.Items.Add(bub);

            var look = new MenuItem { Header = "视线跟随鼠标", IsCheckable = true, IsChecked = cfg.LookAtCursor };
            look.Click += (s, e) => { cfg.LookAtCursor = !cfg.LookAtCursor; SaveConfig(); };
            m.Items.Add(look);

            var ctx = new MenuItem { Header = "会话上下文快满时提醒", IsCheckable = true, IsChecked = cfg.CtxBar };
            ctx.Click += (s, e) => { cfg.CtxBar = !cfg.CtxBar; SaveConfig(); };
            m.Items.Add(ctx);

            bool canWander = lv >= Growth.WanderLevel;
            var wander = new MenuItem { Header = canWander ? "散步模式" : "散步模式（Lv." + Growth.WanderLevel + " 解锁）", IsCheckable = true, IsChecked = cfg.Wander && canWander, IsEnabled = canWander };
            wander.Click += (s, e) => { cfg.Wander = !cfg.Wander; SaveConfig(); };
            m.Items.Add(wander);

            bool canPerch = lv >= Growth.PerchLevel;
            var perch = new MenuItem { Header = canPerch ? "坐在窗口上" : "坐在窗口上（Lv." + Growth.PerchLevel + " 解锁）", IsCheckable = true, IsChecked = cfg.Perch && canPerch, IsEnabled = canPerch };
            perch.Click += (s, e) => { cfg.Perch = !cfg.Perch; perchSkip = IntPtr.Zero; SaveConfig(); };
            m.Items.Add(perch);

            var full = new MenuItem { Header = "全屏时自动隐藏", IsCheckable = true, IsChecked = cfg.HideInFullscreen };
            full.Click += (s, e) => { cfg.HideInFullscreen = !cfg.HideInFullscreen; SaveConfig(); };
            m.Items.Add(full);

            var sharp = new MenuItem { Header = "像素清晰（边缘更锐利）", IsCheckable = true, IsChecked = cfg.PixelSharp };
            sharp.Click += (s, e) => { cfg.PixelSharp = !cfg.PixelSharp; ApplyScaling(); SaveConfig(); };
            m.Items.Add(sharp);

            var care = new MenuItem { Header = "提醒、声音与节日" };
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
            var snd = new MenuItem { Header = "提示音（等你确认时）", IsCheckable = true, IsChecked = cfg.Sound };
            snd.Click += (s, e) => { cfg.Sound = !cfg.Sound; SaveConfig(); if (cfg.Sound) { lastChime = DateTime.MinValue; Chime(); } };
            care.Items.Add(snd);
            var fest = new MenuItem { Header = "节日特效（春节、中秋、圣诞、生日…）", IsCheckable = true, IsChecked = cfg.Festive };
            fest.Click += (s, e) => { cfg.Festive = !cfg.Festive; SaveConfig(); festDay = null; };
            care.Items.Add(fest);
            var bday = new MenuItem { Header = string.IsNullOrEmpty(cfg.Birthday) ? "我的生日…" : "我的生日（" + cfg.Birthday + "）…" };
            bday.Click += (s, e) => AskBirthday();
            care.Items.Add(bday);
            m.Items.Add(care);

            var auto = new MenuItem { Header = "收到会话事件时自动出现", IsCheckable = true, IsChecked = cfg.AutoStart };
            auto.Click += (s, e) => { cfg.AutoStart = !cfg.AutoStart; SaveConfig(); };
            m.Items.Add(auto);

            var followItem = new MenuItem { Header = "跟随 Claude 桌面端出现 / 退出", IsCheckable = true, IsChecked = cfg.FollowClaude };
            followItem.Click += (s, e) => { cfg.FollowClaude = !cfg.FollowClaude; SaveConfig(); };
            m.Items.Add(followItem);

            bool autorunOn = false;
            try { autorunOn = Autorun.Enabled; } catch { }
            var autorun = new MenuItem { Header = "开机自启（Claude 桌面端一打开我就出现）", IsCheckable = true, IsChecked = autorunOn };
            autorun.Click += (s, e) =>
            {
                try { Autorun.Set(!autorunOn); Say(!autorunOn ? "好，以后开机我就在后台等你～" : "已关闭开机自启。", 1, 3000, true); }
                catch (Exception ex) { Program.Log("设置开机自启失败: " + ex.Message); Say("设置开机自启失败了…", 1, 3000, true); }
            };
            m.Items.Add(autorun);

            m.Items.Add(new Separator());
            var demo = new MenuItem { Header = "演示全部动作" };
            demo.Click += (s, e) => RunDemo();
            m.Items.Add(demo);
            var reset = new MenuItem { Header = "回到右下角" };
            reset.Click += (s, e) => ResetPosition();
            m.Items.Add(reset);
            var hide = new MenuItem { Header = "隐藏（托盘图标可唤回）" };
            hide.Click += (s, e) => Hide();
            m.Items.Add(hide);
            var quit = new MenuItem { Header = "退出" };
            quit.Click += (s, e) => Close();
            m.Items.Add(quit);
            return m;
        }

        // ------------------------------------------------------------ 主循环

        void Tick()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            double dt = Math.Min(now - lastTickMs, 200);
            lastTickMs = now;
            DateTime t = DateTime.Now;

            string baseState = BaseState();
            UpdateLook(t, baseState);
            UpdateBall(dt);
            UpdateGame(dt);
            UpdateWander(t, dt, baseState);
            UpdateThrow(dt);
            UpdatePerch(t);
            UpdateOrbit();
            UpdateSparks();
            UpdateGlow(t, dt);
            UpdateSquash();
            UpdateAmbient(baseState);
            if (gamePoolReleaseAt > 0 && !gameOn && now >= gamePoolReleaseAt) ReleaseGamePools();

            string want;
            if (dragging) want = dragDir > 0 ? "running-right" : dragDir < 0 ? "running-left" : "idle";
            else if (throwing) want = throwVx >= 0 ? "running-right" : "running-left";
            else if (walking) want = walkTarget > Left ? "running-right" : "running-left";
            else if (overlay.HasValue) want = overlay.Value.Key;
            else if (baseState == "idle" && looking) want = "look";
            else want = baseState;

            if (dragging && (t - dragDirAt).TotalMilliseconds > 250) dragDir = 0;

            if (want != curAnim)
            {
                curAnim = want;
                frameIdx = 0;
                frameElapsed = 0;
                curFrameDur = Anims.ContainsKey(curAnim) ? FrameDur(curAnim, 0) : 0;
            }
            Advance(dt);

            // 气泡
            if (bubbleSticky && baseState != "waiting") { bubbleSticky = false; bubbleUntil = t; }
            bool showBubble = bubbleSticky || t < bubbleUntil;
            double target = showBubble ? 1 : 0;
            if (bubbleAlpha != target)
                SetBubbleAlpha(bubbleAlpha + Math.Sign(target - bubbleAlpha) * Math.Min(Math.Abs(target - bubbleAlpha), dt / 160));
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
            }
            bubbleWrap.Visibility = a > 0 ? Visibility.Visible : Visibility.Hidden;
        }

        // ------------------------------------------------------------ 气泡

        void Say(string text, int importance, int ms) { Say(text, importance, ms, false); }

        // importance：0 工具动态，1 一般，2 需要注意；force 为用户主动交互
        void Say(string text, int importance, int ms, bool force)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (!force)
            {
                if (cfg.Bubbles == "off") return;
                if (cfg.Bubbles == "brief" && importance < 1) return;
            }
            if (bubbleSticky && ms > 0 && importance < 2) return; // 等待确认的提示不被普通消息覆盖
            bubbleText.Text = text;
            bubbleSticky = ms <= 0;
            bubbleUntil = DateTime.Now.AddMilliseconds(Math.Max(ms, 0));
        }

        string StatusLine()
        {
            long into, need;
            int lv = Growth.Level(stats.Xp, out into, out need);
            return "Lv." + lv + "「" + Growth.Title(lv) + "」 " + into + "/" + need + " XP";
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
            if (tool.StartsWith("mcp__")) { var parts = tool.Split(new[] { "__" }, StringSplitOptions.None); return "调用 " + parts[parts.Length - 1]; }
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
            steps.Add(new KeyValuePair<int, Action>(11300, () => { st("review", "review：完成啦，等你验收", 1); Overlay("jumping", 1); Fireflies(8); }));
            steps.Add(new KeyValuePair<int, Action>(14500, () => st("failed", "failed：请求失败", 2)));
            steps.Add(new KeyValuePair<int, Action>(17500, () => { sessions.Remove(sid); Overlay("running-right", 2); Overlay("running-left", 2); Say("拖动时会朝拖动方向跑", 1, 2600, true); }));
            steps.Add(new KeyValuePair<int, Action>(20500, () => { Say("移动鼠标，我会看向你～演示结束", 1, 3000, true); }));
            foreach (var step in steps)
            {
                var a = step.Value;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(step.Key, 1)) };
                timer.Tick += (s, e) => { timer.Stop(); a(); };
                timer.Start();
            }
        }

        void SnapElement(FrameworkElement el, string file)
        {
            Directory.CreateDirectory(Program.SnapDir);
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
            using (var f = File.Create(System.IO.Path.Combine(Program.SnapDir, file))) enc.Save(f);
        }

        void StartSnapshots()
        {
            Directory.CreateDirectory(Program.SnapDir);
            int n = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
            timer.Tick += (s, e) =>
            {
                if (++n > 30) { timer.Stop(); return; }
                var rtb = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth), (int)Math.Ceiling(ActualHeight), 96, 96, PixelFormats.Pbgra32);
                rtb.Render(root);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using (var f = File.Create(System.IO.Path.Combine(Program.SnapDir, "snap-" + n.ToString("00") + "-" + curAnim + ".png"))) enc.Save(f);
            };
            timer.Start();
        }

        // ------------------------------------------------------------ Win32

        const int WM_DISPLAYCHANGE = 0x007E, WM_DPICHANGED = 0x02E0;
        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_DPICHANGED || msg == WM_DISPLAYCHANGE) RefreshDipScale();
            return IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] internal static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] internal static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, int flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
        internal const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    }
}
