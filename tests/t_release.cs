// 与 src 一起编译到临时目录。只用合成测试图，不走 Program.Main、不读用户目录、不创建托盘。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IOPath = System.IO.Path;

namespace FireflyPet
{
    public partial class PetWindow
    {
        static int checks;
        const string CustomSkin = "A-custom.PNG";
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

        void CheckV4()
        {
            AssertCase(CursorLookSector(0, -100, -1) == 0 && CursorLookSector(100, 0, -1) == 4 &&
                CursorLookSector(0, 100, -1) == 8 && CursorLookSector(-100, 0, -1) == 12,
                "cursor directions are clockwise from actual up, including down and left");
            AssertCase(AdvanceCursorLook(15, 0, true) == 0 && AdvanceCursorLook(0, 1, true) == 1 &&
                AdvanceCursorLook(1, 15, true) == 0, "cursor follows shortest ring across 15/0/1");
            AssertCase(CursorLookSector(Math.Sin(12 * Math.PI / 180), -Math.Cos(12 * Math.PI / 180), 0) == 0 &&
                CursorLookSector(Math.Sin(16 * Math.PI / 180), -Math.Cos(16 * Math.PI / 180), 0) == 1,
                "cursor sector hysteresis avoids border jitter");
            AssertCase(AdvanceCursorLook(-1, 8, true) == 8 && ReturnCursorLook(8, true) == -1 &&
                AdvanceCursorLook(-1, 8, false) == 2 && ReturnCursorLook(8, false) == 10,
                "modern down pose enters directly and exits to actual idle; legacy convention retained");
            AssertCase(AdvanceCursorLook(-1, 4, true) == 2 && AdvanceCursorLook(2, 4, true) == 3 &&
                ReturnCursorLook(4, true) == 2 && ReturnCursorLook(2, true) == -1 &&
                AdvanceCursorLook(-1, 12, true) == 14 && ReturnCursorLook(12, true) == 14 &&
                ReturnCursorLook(14, true) == -1,
                "extreme yaw uses a short same-side intermediate instead of a half-circle detour");
            AssertCase(!CursorLookSuspended(100, 0, 192, 3, false) &&
                CursorLookSuspended(70, 0, 192, 0, false) && CursorLookSuspended(1101, 0, 192, 0, false) &&
                CursorLookSuspended(100, 0, 192, 3.01, false) && CursorLookSuspended(100, 0, 192, 0, true),
                "cursor dead zone, distance, stationary timeout and hover suspend following");
            AssertCase(CursorLookAllowed(true, false, false, "idle") &&
                !CursorLookAllowed(false, false, false, "idle") &&
                !CursorLookAllowed(true, true, false, "idle") && !CursorLookAllowed(true, false, true, "idle") &&
                !CursorLookAllowed(true, false, false, "running") && !CursorLookAllowed(true, false, false, "waiting"),
                "cursor does not override work, approval or physical movement");
            AssertCase(Program.MotionCompanionRows("firefly-classic-rig.png") == 2 &&
                Program.MotionCompanionRows("firefly-casual-transitions.png") == 3 &&
                Program.MotionCompanionRows("firefly-military-moments.png") == 2 &&
                Program.MotionCompanionRows("firefly-classic-work-transitions.png") == 2 &&
                Program.ResolveSkinName("firefly-classic-work-transitions.png") == null &&
                Program.MotionCompanionRows("firefly-custom-work-transitions.png") == 0 &&
                Program.MotionCompanionRows("firefly-custom-rig.png") == 0 &&
                Program.MotionCompanionRows("firefly-military-motion48-4.png") == 18 &&
                Program.MotionCompanionRows("firefly-casual-motion48-extra.png") == 18 &&
                Program.ResolveSkinName("firefly-casual-motion48-extra.png") == null &&
                Program.MotionCompanionRows("firefly-classic-life48-0.png") == 6 &&
                Program.MotionCompanionRows("firefly-military-life48-1.png") == 12 &&
                Program.ResolveSkinName("firefly-casual-life48-1.png") == null &&
                Program.MotionCompanionRows("firefly-custom-life48-0.png") == 0 &&
                Program.ResolveSkinName("firefly-classic-motion48-0.png") == null &&
                Program.MotionCompanionRows("firefly-classic-motion48-5.png") == 0 &&
                Program.MotionCompanionRows("firefly-custom-motion48-0.png") == 0,
                "V4 only fixed local companion names");
            CheckClassicHandoffRouting();
            AssertCase(V4BridgeRequest(true, 1, 0) == 0 && V4BridgeRequest(true, -1, 0) == 1 &&
                V4BridgeRequest(true, 1, -1) == 2 && V4BridgeRequest(true, -1, 1) == 3,
                "V4 stop and alternating reversal route without queue");
            AssertCase(V4BridgeRequest(false, -1, 1) == -1 && V4BridgeRequest(true, 1, 1) == -1 &&
                V4BridgeRequest(true, 0, -1) == -1, "V4 urgent/physical state rejects obsolete bridge");
            byte[] dest = new byte[CellW * CellH * 4], overlayTest = new byte[dest.Length];
            dest[3] = 255; dest[0] = 20;
            overlayTest[0] = 40; overlayTest[3] = 128;
            V4Blend(dest, overlayTest, 0, 0);
            AssertCase(dest[0] == 50 && dest[3] == 255, "V4 premultiplied source-over");
            Array.Clear(dest, 0, dest.Length);
            V4Blend(dest, overlayTest, 1, 0);
            AssertCase(dest[3] == 0 && dest[7] == 128 && dest[4] == 40, "V4 independent translation without changing body");
            AssertCase(V4Step(V4BridgeDur, 0) == 0 && V4Step(V4BridgeDur, 70) == 1 &&
                V4Step(V4BridgeDur, 255) == 3 && V4Step(V4BridgeDur, 380) == 3,
                "V4 bridge timing clamped at final recovery frame");
            byte[] p0 = new byte[CellW * CellH * 4], p1 = new byte[p0.Length], scan = new byte[CellW * 4];
            for (int i = 0; i < p0.Length; i += 4) { p0[i] = 10; p0[i+3] = 255; }
            Array.Copy(p0,p1,p0.Length); p1[CellW*120*4] = 20;
            var first = BitmapSource.Create(CellW, CellH, 96, 96, PixelFormats.Pbgra32, null, p0, CellW*4);
            var other = BitmapSource.Create(CellW, CellH, 96, 96, PixelFormats.Pbgra32, null, p1, CellW*4);
            var fallback = new BitmapSource[11,8];
            for (int c = 0; c < 5; c++) fallback[4,c] = first;
            AssertCase(!HasBasicJumpMotion(fallback,scan), "static neutral jump fallback rejected");
            fallback[4,2] = other;
            AssertCase(HasBasicJumpMotion(fallback,scan), "real distinct base jump fallback retained");
            fallback[0,0] = first;
            for (int i = 0; i < 16; i++) fallback[9+i/8,i%8] = first;
            AssertCase(!HasHeadFollowArt(fallback,scan), "unchanged neutral direction rows retain legacy routing");
            for (int i = 0; i < 3; i++)
            {
                var turning = (byte[])p0.Clone();
                for (int y = 10; y < 50; y++)
                    for (int x = 30; x < 80; x++) turning[(y*CellW+x)*4] = (byte)(60+i*60);
                int dir = 4+i*4;
                fallback[9+dir/8,dir%8] = BitmapSource.Create(CellW,CellH,96,96,PixelFormats.Pbgra32,null,turning,CellW*4);
            }
            AssertCase(HasHeadFollowArt(fallback,scan), "substantial right/down/left head differences enable explicit neutral routing");
        }

        // 每格第 48 行画一小段不透明标记，首字节标识来源和格号。无需仓库素材。
        static void WriteMotionFixture(string dir, string name, int rows, int first)
        {
            int width = CellW * 8, height = CellH * rows;
            var pixels = new byte[width * height * 4];
            for (int i = 0; i < rows * 8; i++)
                for (int x = 0; x < 12; x++)
                {
                    int offset = ((CellH * (i / 8) + 48) * width + CellW * (i % 8) + x) * 4;
                    pixels[offset] = (byte)(first + i);
                    pixels[offset + 3] = 255;
                }
            var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            image.Freeze();
            var frame = BitmapFrame.Create(image);
            frame.Freeze();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(frame);
            using (var output = File.Create(IOPath.Combine(dir, name))) encoder.Save(output);
        }

        static int MotionMarker(BitmapSource frame)
        {
            byte[] pixel = new byte[4];
            frame.CopyPixels(new Int32Rect(0, 48, 1, 1), pixel, 4, 0);
            return pixel[0];
        }

        void WaitForSkinLoad()
        {
            // 只泵送真实 Dispatcher 回调。超时仅用于防止异常时挂起，不用机器速度判断成败。
            var frame = new DispatcherFrame();
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            var check = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
            check.Tick += delegate { if (!skinLoading || timeout.ElapsedMilliseconds > 20000) frame.Continue = false; };
            check.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { check.Stop(); }
            AssertCase(!skinLoading, "skin preparation returned to the STA dispatcher");
        }

        void CheckWardrobeReload(string legacy, string current, int marker)
        {
            var config = new Config { Spritesheet = legacy, SystemNotify = false, Festive = false };
            string raw = Json.S.Serialize(config);
            File.WriteAllText(configFile, raw);
            var previous = frames;
            AssertCase(TryReloadConfig() && cfg.Spritesheet == current && skinLoading && frames == previous,
                "reload accepts settings without preparing a sheet on the dispatcher");
            WaitForSkinLoad();
            AssertCase(frames != previous && File.ReadAllText(configFile) == raw && wardrobeV3 &&
                casualV3 == (current == Program.CasualSprite) && MotionMarker(frames[0, 0]) == marker &&
                v4Rig != null && v4Rig[0, 0].IsFrozen && MotionMarker(v4Rig[0, 0]) == marker + 1 &&
                v4Bridges == null && v4Moments == null && classicWorkBridges == null &&
                !classicWorkBridgeValid.Any(v => v) &&
                (skinMenu.Items.Cast<MenuItem>().Single(i => i.IsChecked).Tag as string) == current,
                "legacy config reload selects the matching main sheet, rig and menu entry for " + current);
        }

        void CheckFailedMenuDuringReload()
        {
            var classic = frames;
            string raw = Json.S.Serialize(new Config { Spritesheet = Program.CasualSprite, SystemNotify = false, Festive = false });
            File.WriteAllText(configFile, raw);
            AssertCase(TryReloadConfig() && skinLoading && cfg.Spritesheet == Program.CasualSprite &&
                frames == classic && MotionMarker(classic[0, 0]) == 10, "config adopts casual while classic is displayed");

            // Hold the dispatcher until the menu has superseded the config request.
            var broken = skinMenu.Items.Cast<MenuItem>().Single(i => (string)i.Tag == "broken.png");
            broken.IsChecked = true;
            broken.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            bool superseded = pendingSkin == "broken.png" && frames == classic;
            var checkedDuringLoad = skinMenu.Items.Cast<MenuItem>().Where(i => i.IsChecked).Select(i => (string)i.Tag).ToArray();
            WaitForSkinLoad();
            var casual = frames;
            AssertCase(casual != classic && MotionMarker(casual[0, 0]) == 30 && sprite.Source == casual[0, 0] &&
                cfg.Spritesheet == Program.CasualSprite && File.ReadAllText(configFile) == raw &&
                (string)skinMenu.Items.Cast<MenuItem>().Single(i => i.IsChecked).Tag == Program.CasualSprite,
                "failed menu decode resumes the external skin and leaves the config file untouched");
            AssertCase(superseded && checkedDuringLoad.SequenceEqual(new[] { Program.DefaultSprite }),
                "pending menu selection keeps only the displayed skin checked");
            AssertCase(TryReloadConfig() && !skinLoading && frames == casual && sprite.Source == casual[0, 0] &&
                (string)skinMenu.Items.Cast<MenuItem>().Single(i => i.IsChecked).Tag == Program.CasualSprite,
                "reloading the same config keeps the applied casual frames and menu in sync");
        }

        void CheckSkinPreparation()
        {
            LoadSprites();
            curAnim = "idle";
            RefreshSpriteViewAndTray();
            AssertCase(cfg.Spritesheet == "firefly-classic.png" && HasV3Track("idle") && v4Rig != null &&
                sprite.Source == frames[MotionV3FirstRow, 0] && classicWorkBridges != null &&
                !classicWorkBridgeValid.Any(v => v), "startup loads classic companions but rejects unmatched work endpoints");
            var menu = skinMenu.Items.Cast<MenuItem>().ToArray();
            AssertCase(menu.Select(i => (string)i.Header).SequenceEqual(new[] {
                    "流萤 · 经典动作", "流萤 · 日常便装", "流萤 · 航行学院制服", "A-custom", "broken", "Z-last" }) &&
                menu.Select(i => (string)i.Tag).SequenceEqual(new[] {
                    "firefly-classic.png", "firefly-casual.png", "firefly-military.png", CustomSkin, "broken.png", "Z-last.png" }) &&
                menu.Single(i => i.IsChecked) == menu[0],
                "built-ins lead alphabetized custom sheets, excluding retired names and companions");

            CheckWardrobeReload("FIREFLY-V3-CASUAL.PNG", "firefly-casual.png", 30);
            AssertCase(SwitchSkin(CustomSkin), "menu request in flight before file change");
            CheckWardrobeReload("firefly-v3-military.png", "firefly-military.png", 60);
            File.WriteAllText(configFile, Json.S.Serialize(new Config { Spritesheet = "broken.png", SystemNotify = false, Festive = false }));
            AssertCase(TryReloadConfig() && skinLoading && wardrobeV3, "malformed config skin loads asynchronously");
            WaitForSkinLoad();
            AssertCase(MotionMarker(frames[0,0]) == 10 && Json.Load<Config>(configFile).Spritesheet == "broken.png",
                "external fallback uses the default without rewriting the requested path");
            // The fallback is complete. A repaired config file must not be picked
            // up as a side effect of rejecting a different broken menu selection.
            var fallback = frames;
            var displayed = sprite.Source;
            string configured = IOPath.Combine(Program.AppDir, "assets", "broken.png");
            byte[] damaged = File.ReadAllBytes(configured);
            long generation = skinGeneration;
            try
            {
                File.Copy(IOPath.Combine(Program.AppDir, "assets", CustomSkin), configured, true);
                AssertCase(SwitchSkin("Z-last.png"), "select a broken menu item after config fallback");
                WaitForSkinLoad();
                AssertCase(skinGeneration == generation + 1 && frames == fallback && sprite.Source == displayed &&
                    cfg.Spritesheet == "broken.png" && Json.Load<Config>(configFile).Spritesheet == "broken.png" &&
                    (string)skinMenu.Items.Cast<MenuItem>().Single(i => i.IsChecked).Tag == Program.DefaultSprite,
                    "a failed menu choice never restarts an already completed fallback");
            }
            finally { File.WriteAllBytes(configured, damaged); }
            CheckFailedMenuDuringReload();
            File.WriteAllText(configFile, Json.S.Serialize(new Config { Spritesheet = Program.MilitarySprite, SystemNotify = false, Festive = false }));
            AssertCase(TryReloadConfig() && skinLoading, "external request in flight before menu selection");
            AssertCase(SwitchSkin(CustomSkin), "select an 11-row custom sheet");
            WaitForSkinLoad();
            var original = frames;
            string originalName = cfg.Spritesheet;
            string savedConfig = File.ReadAllText(configFile);
            AssertCase(originalName == CustomSkin && original.GetLength(0) == 11 && original.GetLength(1) == 8 &&
                sprite.Source == original[0, 0] && original[10, 7].IsFrozen && !loadedMotionV3 &&
                v4Rig == null && v4Bridges == null && v4Moments == null && classicWorkBridges == null &&
                !classicPropHandoff.Active && ActiveAnimation("jumping").Row == 4 &&
                (skinMenu.Items.Cast<MenuItem>().Single(i => i.IsChecked).Tag as string) == CustomSkin,
                "11-row sheets use their own basic frames and drop all companions");
            var scratch = new byte[CellW * CellH * 4];
            var probe = new PreparedSkin { Name = Program.DefaultSprite };
            LoadV4Companions(probe, scratch, new byte[CellW * 4]);
            AssertCase(probe.Rig != null && probe.Bridges != null && probe.Moments != null &&
                scratch[48 * CellW * 4] == 215, "the shared main/companion slice buffer reaches the 56th companion cell");
            Array.Clear(scratch, 0, scratch.Length);
            AssertCase(MotionMarker(probe.Rig[0, 0]) == 150 && MotionMarker(probe.Bridges[2, 7]) == 193 &&
                MotionMarker(probe.Moments[1, 7]) == 215 && probe.Layers[0][48 * CellW * 4] == 150,
                "reusing the slice buffer cannot mutate frozen cells or retained layers");

            // 不让出 UI 线程，连续发出选择。第一张有效图即使先完成也不得提交，最后一张损坏。
            AssertCase(!SwitchSkin("../invalid.png") && !SwitchSkin("firefly-classic-rig.png") &&
                !SwitchSkin("firefly-v3-casual-rig.png") && !SwitchSkin("firefly-classic-work-transitions.png"),
                "invalid names and companions are refused synchronously");
            long before = skinGeneration;
            AssertCase(SwitchSkin(Program.DefaultSprite) && SwitchSkin(originalName) && SwitchSkin("broken.png") &&
                skinLoading && skinGeneration == before + 3 && pendingSkin == "broken.png" &&
                frames == original && cfg.Spritesheet == originalName, "switch queues work and keeps only the newest choice");
            WaitForSkinLoad();
            AssertCase(frames == original && sprite.Source == original[0, 0] && cfg.Spritesheet == originalName &&
                File.ReadAllText(configFile) == savedConfig, "stale success and latest failure leave the active sheet and config intact");

            v4Composed.Add(0, original[0, 0]);
            var uiThread = System.Threading.Thread.CurrentThread;
            int workerPosts = 0;
            DispatcherHookEventHandler posted = delegate
            {
                if (System.Threading.Thread.CurrentThread != uiThread)
                    System.Threading.Interlocked.Increment(ref workerPosts);
            };
            Dispatcher.Hooks.OperationPosted += posted;
            try
            {
                AssertCase(SwitchSkin("FIREFLY-MOTION-V3.PNG") && frames == original && v4Composed.Count == 1,
                    "a legacy choice resolves before decoding with no partial swap before dispatch");
                WaitForSkinLoad();
            }
            finally { Dispatcher.Hooks.OperationPosted -= posted; }
            AssertCase(System.Threading.Interlocked.CompareExchange(ref workerPosts, 0, 0) > 0,
                "background preparation posts back to the window dispatcher");
            AssertCase(frames != original && frames.GetLength(0) == 16 && HasV3Track("idle") &&
                v4LayerPixels != null && v4SeatValid && HasV4Bridge(2, 0) && HasV4Moment(1) &&
                v4Composed.Count == 0 && sprite.Source == frames[MotionV3FirstRow, 0] &&
                cfg.Spritesheet == Program.DefaultSprite && Json.Load<Config>(configFile).Spritesheet == Program.DefaultSprite &&
                (skinMenu.Items.Cast<MenuItem>().Single(i => i.IsChecked).Tag as string) == Program.DefaultSprite,
                "one UI commit publishes validated tracks, layers, menu, frame and configuration");
            var sheets = new[] { frames, v4Rig, v4Bridges, v4Moments, classicWorkBridges };
            int[] first = { 10, 150, 170, 200, 220 };
            for (int sheet = 0; sheet < sheets.Length; sheet++)
            {
                int cell = 0;
                foreach (var bitmap in sheets[sheet])
                {
                    AssertCase(bitmap != null && bitmap.IsFrozen && bitmap.CheckAccess() &&
                        MotionMarker(bitmap) == first[sheet] + cell, "independent frozen cell " + sheet + "/" + cell);
                    cell++;
                }
            }
            var committed = frames;
            var composed = V4Compose(1, 0, 0);
            AssertCase(SwitchSkin("broken.png"), "malformed bytes are checked off the UI thread");
            WaitForSkinLoad();
            AssertCase(frames == committed && composed.IsFrozen && V4Compose(1, 0, 0) == composed &&
                cfg.Spritesheet == Program.DefaultSprite && Json.Load<Config>(configFile).Spritesheet == Program.DefaultSprite,
                "failed decode retains the last working rig, cache and persisted choice");
        }

        void CheckMotionSequences()
        {
            // 固定事件时钟，按绝对毫秒推进动作。复用异步加载的独立帧，避免再解码大图。
            clock.Reset();
            cfg.Bubbles = "off"; SyncBubbleMode();
            cfg.Perch = cfg.LookAtCursor = false;
            tickTimer = new DispatcherTimer { Interval = IdleTickSpan };
            v4NextMoment = double.MaxValue;
            var atlas = new BitmapSource[45, 8];
            for (int r = 0; r < MotionV3FirstRow; r++)
                for (int c = 0; c < 8; c++) atlas[r, c] = frames[r, c];
            foreach (string key in new[] { "idle", "think", "read", "type", "pat", "play", "fail", "rest", "jump", "subagent" })
            {
                int row = MotionV3FirstRow + 2 * Array.IndexOf(MotionV3Tracks, key);
                int count = key == "idle" ? 8 : key == "jump" ? 16 : 12;
                for (int i = 0; i < count; i++) atlas[row + i / 8, i % 8] = frames[1 + i / 8, i % 8];
            }
            frames = atlas;
            ConfigureMotionRows(Program.DefaultSprite, atlas);
            CheckVisibleIdle();
            CheckWalkAndRest();
            CheckInteractionJumps();
            CheckWorkDeadline();
            CheckResultOrder();
        }

        void CheckVisibleIdle()
        {
            DateTime noon = DateTime.Today.AddHours(12);
            curAnim = "idle"; frameIdx = 0; curFrameDur = 1900; frameElapsed = 1890;
            UpdateV4Visual(3950, "idle", "idle");
            Advance(120);
            AssertCase(frameIdx == 1 && !IsIdleHoldFrame(frameIdx) && sprite.Source == V4Frame(null) &&
                sprite.Source != frames[MotionV3FirstRow, 1] && tickTimer.Interval == IdleTickSpan &&
                ShouldSlowIdle(noon, "idle"), "covered legacy blink neither wakes nor blocks slow idle");
            WakeFrameRate();
            // Match t_core.ps1 and t_ux.ps1: name-only lookup, exactly three arguments.
            var interval = typeof(PetWindow).GetMethod("UpdateTickInterval",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            AssertCase(interval != null && interval.GetParameters().Length == 3, "unique three-argument tick policy");
            interval.Invoke(this, new object[] { noon, 0.0, "idle" });
            AssertCase(tickTimer.Interval == IdleTickSpan, "idle polling follows the visible rig");
            v4NextBlink = 3960;
            UpdateV4Visual(3960, "idle", "idle");
            Advance(10);
            AssertCase(V4BlinkActive && v4IdleFace == 2 && tickTimer.Interval == ActiveTickSpan &&
                !ShouldSlowIdle(noon, "idle") && sprite.Source == V4Frame(null),
                "visible rig blink wakes the timer, not the covered legacy frame");
            UpdateV4Visual(v4FaceUntil - 1, "idle", "idle");
            AssertCase(V4BlinkActive && tickTimer.Interval == ActiveTickSpan, "blink keeps fast ticks until expiry");
            UpdateV4Visual(v4FaceUntil, "idle", "idle");
            AssertCase(!V4BlinkActive && v4IdleFace == 1 && tickTimer.Interval == IdleTickSpan,
                "blink expiry itself restores neutral and sparse idle cadence");
            cfg.LifeEnabled = false;
            UpdateV4Visual(4250, "idle", "idle");
            frameIdx = 0; curFrameDur = 1900; frameElapsed = 1890;
            Advance(120);
            AssertCase(tickTimer.Interval == ActiveTickSpan && !ShouldSlowIdle(noon, "idle") &&
                sprite.Source == frames[MotionV3FirstRow, 1], "visible legacy blink still wakes");

            frameIdx = 0; frameElapsed = 0; curFrameDur = 2000;
            idleGlanceStart = nextIdleGlance = 0;
            AssertCase(IdleGlance() < 0 && idleGlanceStart < 0 && nextIdleGlance < 0,
                "life disabled cancels a glance and its cooldown");
            cfg.LifeEnabled = true;
            nextIdleGlance = 0;
            AssertCase(IdleGlance() == 0 && idleGlanceStart == 0, "otherwise eligible gaze starts on a hold");
            focusUntilUtc = DateTime.MaxValue;
            AssertCase(IdleGlance() < 0 && idleGlanceStart < 0 && nextIdleGlance < 0,
                "focus quiet cancels the current and scheduled glance");
            focusUntilUtc = DateTime.MinValue;
            cfg.RichMotion = false;
            curAnim = "idle"; frameIdx = 0; frameElapsed = 0; curFrameDur = 1900;
            UpdateV4Visual(4300, "idle", "idle"); Advance(0);
            AssertCase(sprite.Source == frames[MotionV3FirstRow, 0] && !UsesV4Frame && !V4BlinkActive,
                "quiet-mode fallback uses the selected modern idle track, no hidden layer");
            cfg.RichMotion = true;
            focusUntilUtc = DateTime.MaxValue;
            UpdateV4Visual(4320, "idle", "idle"); Advance(0);
            AssertCase(sprite.Source == frames[MotionV3FirstRow, 0] && !UsesV4Frame,
                "focus mode keeps modern selected-skin idle image");
            focusUntilUtc = DateTime.MinValue;
            looking = true; lookIdx = 11; curAnim = "look";
            UpdateV4Visual(4350, "idle", "look"); Advance(0);
            AssertCase(!UsesV4Frame && sprite.Source == frames[10, 3],
                "cursor look is the selected skin's 16-way atlas, never overwritten by rig");
            looking = false; lookIdx = -1; curAnim = "idle"; frameIdx = 0;
            UpdateV4Visual(4400, "idle", "idle");
            AssertCase(v4IdleFace == 1 && v4NextBlink > 4400 && !V4BlinkActive,
                "after cursor gaze, rig reenters at neutral and reschedules blinking");
        }

        void CheckWalkAndRest()
        {
            DateTime start = DateTime.Today.AddHours(12);
            cfg.Wander = true; curLevel = Growth.WanderLevel;
            // 固定目标，走真实物理、姿势选择和渲染路径。每次停留均超过收步时长。
            for (int leg = 0; leg < 3; leg++)
            {
                int dir = leg == 1 ? -1 : 1;
                int ms = leg * 70000;
                walking = true; walkTarget = Left + 40 * dir;
                TickAt(ms, start.AddMilliseconds(ms));
                int col = dir < 0 ? 0 : 4;
                AssertCase(walking && v4LastWalkDir == dir && (leg == 0 ? v4BridgeRow == -1 :
                    v4BridgeRow == 1 && v4BridgeColumn == col && sprite.Source == v4Bridges[1, col]),
                    "walk after a full stop uses the correct reversal art, leg " + leg);
                for (int step = 1; step <= 10 && walking; step++)
                    TickAt(ms + step * 200, start.AddMilliseconds(ms + step * 200));
                AssertCase(!walking && !v4Walking && v4LastWalkDir == dir && v4BridgeRow == 0 &&
                    sprite.Source == v4Bridges[0, 4 - col], "arrival displays directional stop, leg " + leg);
                TickAt(ms + 3000, start.AddMilliseconds(ms + 3000));
                AssertCase(v4BridgeRow == -1 && v4LastWalkDir == dir, "stationary ticks retain facing without replaying stop");
            }
            ConfigureMotionRows(Program.CasualSprite, frames);
            UpdateAway(AwaySeconds + 1);
            lastIdleSeconds = AwaySeconds + 1;
            nextWander = DateTime.MinValue;
            walking = true; walkTarget = Left + 100;
            double home = Left;
            TickAt(150000, start.AddSeconds(150));
            AssertCase(!walking && Left == home && curAnim == "rest" && v4LastWalkDir == 0,
                "away cancels an ordinary walk and forgets its bridge");
            Advance(4000);
            TickAt(220000, start.AddSeconds(220));
            AssertCase(!walking && nextWander == DateTime.MinValue && curAnim == "rest" && frameIdx == 7,
                "overdue level-five wander cannot reset casual sleep");
            UpdateAway(0); lastIdleSeconds = 0;
            AssertCase(overlay.HasValue && overlay.Value.Key == "wake" && overlays.Peek().Key == "waving",
                "return from uninterrupted rest plays wake before greeting");
            RemoveVisualOverlays(name => true);
            away = true;
            foreach (bool chasing in new[] { true, false })
            {
                walking = true; ballOn = chasing; dodging = !chasing; walkTarget = Left + 100;
                double before = Left;
                UpdateWander(start, 33, "idle");
                AssertCase(walking && Left > before, "physical chase or dodge still moves during away " + chasing);
            }
            ballOn = dodging = walking = false;
            dragging = true; dragDir = 1; dragDirAt = start.AddSeconds(221);
            TickAt(221000, dragDirAt);
            AssertCase(curAnim == "running-right", "drag remains above away rest");
            away = dragging = cfg.Wander = false;
            ConfigureMotionRows(Program.DefaultSprite, frames);
        }

        void CheckInteractionJumps()
        {
            cfg.PatHearts = true;
            lastTickMs = 0;
            OnEnter(null, null);
            AssertCase(overlay.HasValue && overlay.Value.Key == "jumping" && jumpPreparation == "pat",
                "hover starts a replaceable jump");
            curAnim = "jumping"; frameIdx = 5; frameElapsed = 20; curFrameDur = 55;
            OnClick();
            TickAt(33, DateTime.Now);
            AssertCase(curAnim == "pat" && frameIdx == 0 && overlays.Count == 0 && stats.Pats == 1 && lifePatEnd > 0,
                "real pat replaces hover jump while hearts are visible");
            RemoveVisualOverlays(name => true);
            ThrowBall();
            AssertCase(ballOn && jumpPreparation == "play" && overlay.Value.Key == "jumping", "throw prepares a jump");
            walking = true;
            CatchBall();
            TickAt(66, DateTime.Now);
            AssertCase(!walking && !ballOn && curAnim == "play" && frameIdx == 0 && overlays.Count == 0 && stats.Balls == 1,
                "catch immediately takes over the unconsumed throw jump");
            RemoveVisualOverlays(name => true);
            PrepareInteractionJump("pat");
            Overlay("failed", 1);
            OptionalOverlay("pat");
            AssertCase(overlay.Value.Key == "failed" && overlays.Single().Key == "pat",
                "pat removes only its preparation and preserves a queued result");
            PrepareInteractionJump("play");
            OptionalOverlay("play");
            AssertCase(overlay.Value.Key == "failed" && overlays.Select(item => item.Key).SequenceEqual(new[] { "pat", "play" }),
                "throw and catch never displace an active failure");
            RemoveVisualOverlays(name => true);
            Overlay("jumping", 2);
            OptionalOverlay("play");
            AssertCase(overlay.Value.Key == "jumping" && overlay.Value.Value == 2 && overlays.Single().Key == "play",
                "an unrelated jump is not mistaken for preparation");
            RemoveVisualOverlays(name => true);
        }

        static void CheckClassicHandoffRouting()
        {
            var route = new ClassicPropHandoff();
            int entered, step = ClassicPropHandoff.FrameMs;
            AssertCase(route.Select(0, 0, out entered) && entered < 0 && route.Row == 0 && route.Cell == 0,
                "read starts at exact neutral");
            AssertCase(route.Select(0, step - 1, out entered) && route.Cell == 0,
                "short dispatcher tick holds the first authored frame");
            AssertCase(route.Select(0, step * 10, out entered) && route.Cell == 1,
                "late dispatcher tick does not skip intermediate frames");
            AssertCase(route.Select(1, step * 11, out entered) && route.Row == 0 && route.Cell == 0,
                "latest tool reverses from the actually shown cell");
            AssertCase(route.Select(1, step * 12, out entered) && route.Row == 1 && route.Cell == 1,
                "read to typing crosses the shared neutral without holding two copies");
            for (int i = 2; i <= ClassicPropHandoff.Last; i++)
                AssertCase(route.Select(1, step * (11 + i), out entered) && route.Cell == i,
                    "typing handoff authored pose " + i);
            AssertCase(!route.Select(1, step * 19, out entered) && entered == 1 && route.Steady && !route.Active,
                "exact final anchor becomes the steady pose once");
            AssertCase(!route.Select(1, step * 20, out entered) && entered == -1,
                "steady repeated tool does not replay approach");
            AssertCase(route.Select(0, step * 21, out entered) && route.Row == 1 && route.Cell == 7,
                "type exit begins from its ready anchor");
            AssertCase(route.Select(0, step * 22, out entered) && route.Cell == 6 &&
                route.Select(1, step * 23, out entered) && route.Cell == 7,
                "rapid target change reverses the current exit, not a queued stale transition");
            route.Reset();
            AssertCase(route.Row == -1 && !route.Active && !route.Select(-1, step * 100, out entered),
                "urgent cancellation resets visual state without hidden queue");
        }

        void CheckWorkDeadline()
        {
            Anim read = V3Track("read");
            AssertCase(read.TotalMs == 3250 && TrackRangeMs(read, 0, 10) == 2800, "classic reading schedule");
            ActionBeat("Read");
            UpdateActions(0, 0, "running");
            AssertCase(workPose == WorkPose.Start, "work entry precedes the first read");
            UpdateActions(StartMs + 33, 33, "running");
            AssertCase(workPose == WorkPose.Read && toolUntil == poseSince + read.TotalMs,
                "late first tick after startup grants a full track");
            UpdateActions(toolUntil, 33, "running");
            AssertCase(workPose == WorkPose.Think, "reading naturally returns to thought");

            // 时钟停在 0，Think 已播 100ms。780ms 最短保持还剩 680ms。
            readyUntil = toolUntil = 0; poseSince = -100;
            ActionBeat("Read");
            UpdateActions(679, 33, "running");
            AssertCase(workPose == WorkPose.Think, "previous work pose is held for 780ms");
            UpdateActions(680, 1, "running");
            AssertCase(workPose == WorkPose.Read && poseSince == 680 && toolUntil == 3930,
                "read deadline starts at the actual switch");
            UpdateActions(3479, 33, "running");
            AssertCase(actionFrame == frames[read.RowAt(10), read.Column(10)], "penultimate reading cell through 2799ms");
            foreach (int ms in new[] { 3480, 3929 })
            {
                UpdateActions(ms, 33, "running");
                AssertCase(workPose == WorkPose.Read && actionFrame == frames[read.RowAt(11), read.Column(11)],
                    "actual final reading frame is visible at " + ms);
            }
            UpdateActions(3930, 1, "running");
            AssertCase(workPose == WorkPose.Think, "no extra loop after the full reading window");
        }

        void ResetMotionResult()
        {
            sessions.Clear();
            UpdateOrbit();
            RemoveVisualOverlays(name => true);
            ResetActionLayer();
            actionFrame = null;
            resultPose = WorkPose.Rest;
            CancelCelebration();
            readyUntil = toolUntil = 0;
            workRunning = true;
            passCooldown = failOverlayCooldown = DateTime.MinValue;
        }

        void SendTestResult(string sid, bool failed)
        {
            Apply(new Dictionary<string, object> {
                { "ev", "PostToolUse" }, { "sid", sid }, { "app", "antigravity" },
                { "tool", "Bash" }, { "kind", "test" }, { "fail", failed ? 1 : 0 }
            }, ++at, true);
        }

        void CheckResultOrder()
        {
            ResetMotionResult();
            SendCase("UserPromptSubmit", "pass", "");
            UpdateActions(0, 0, BaseState());
            SendTestResult("pass", false);
            UpdateActions(0, 0, BaseState());
            AssertCase(v4SuccessBridge && ActiveCelebrationMs() == 2705 && actionFrame == v4Bridges[2, 0] &&
                !overlay.HasValue, "test pass starts one real work-to-success bridge");
            resultSince = -2200;
            SendCase("Stop", "pass", "");
            AssertCase(sessions["pass"].State == "review" && resultSince == -2200 && !overlay.HasValue &&
                overlays.Count == 0, "Stop at 2200ms merges without a second jumping overlay");
            TickAt(504, DateTime.Now);
            AssertCase(workPose == WorkPose.Celebrate && actionFrame != null, "last celebration pose survives the merge");
            TickAt(505, DateTime.Now);
            AssertCase(curAnim == "review" && actionFrame == null && !overlay.HasValue && overlays.Count == 0,
                "celebration ends directly on review, with no half-played jump");

            ResetMotionResult();
            UpdateActions(0, 0, "running");
            SendTestResult("ordinary", false);
            resultSince = -500;
            UpdateActions(0, 0, BaseState());
            AssertCase(v4SuccessBridge && workPose == WorkPose.Celebrate && starOne.Visibility == Visibility.Visible,
                "ordinary failure fixture starts during success");
            SendCase("PostToolUseFailure", "ordinary", "");
            AssertCase(resultPose == WorkPose.Rest && !v4SuccessBridge && !celebrateWithIdea && !celebrateAfterRally &&
                overlay.Value.Key == "failed", "untyped failure retires the old celebration and bridge");
            curAnim = "failed"; frameIdx = 0; frameElapsed = curFrameDur = 0;
            UpdateActions(0, 0, BaseState());
            Advance(ActiveRallyMs());
            UpdateActions(ActiveRallyMs(), 33, BaseState());
            AssertCase(!overlay.HasValue && workPose != WorkPose.Celebrate && starOne.Visibility == Visibility.Hidden &&
                starTwo.Visibility == Visibility.Hidden, "failure exit cannot reveal old success stars");

            ResetMotionResult();
            ActionResult(true);
            CompleteTaskMotion();
            AssertCase(celebrateAfterRally && !overlay.HasValue, "success deferred behind rally does not queue a jump");
            SendCase("PostToolUseFailure", "pending", "");
            AssertCase(!celebrateAfterRally && ChooseAction(ActiveRallyMs() + 1, "running") != WorkPose.Celebrate,
                "a newer ordinary failure cancels deferred success too");

            foreach (string outcome in new[] { "pass", "fail", "StopFailure", "PostToolUseFailure" })
                foreach (bool agentFirst in new[] { true, false })
                {
                    ResetMotionResult();
                    string id = outcome + "-" + agentFirst, agent = "agent-" + id;
                    if (agentFirst)
                    {
                        SendCase("SubagentStart", agent, "");
                        AssertCase(overlay.HasValue && overlay.Value.Key == "subagent", "agent enters before " + outcome);
                    }
                    if (outcome == "pass" || outcome == "fail") SendTestResult(id, outcome == "fail");
                    else SendCase(outcome, id, "");
                    if (!agentFirst) SendCase("SubagentStart", agent, "");
                    UpdateActions(50, 33, BaseState());
                    UpdateOrbit();
                    bool ordinary = outcome == "PostToolUseFailure";
                    AssertCase(sessions[agent].Subagents == 1 && orbiters.Count == 1 && overlays.Count == 0 &&
                        (ordinary ? overlay.HasValue && overlay.Value.Key == "failed" :
                            !overlay.HasValue && actionFrame != null &&
                            workPose == (outcome == "pass" ? WorkPose.Celebrate : WorkPose.Rally)),
                        "agent count and orbit survive without displacing result " + id);
                }
            ResetMotionResult();
            SendCase("StopFailure", "still-failed", "");
            resultSince = -ActiveRallyMs() - 1;
            SendCase("SubagentStart", "other-session", "");
            UpdateOrbit();
            AssertCase(!ResultActive(0) && BaseState() == "failed" && !overlay.HasValue &&
                sessions["other-session"].Subagents == 1 && orbiters.Count == 1,
                "a failed session still owns the base frame after rally expires");
            CheckConsecutiveResults();
            ResetMotionResult();
            cfg.RichMotion = false;
            CompleteTaskMotion();
            AssertCase(overlay.Value.Key == "jumping", "basic mode retains the original completion jump");
        }

        void CheckConsecutiveResults()
        {
            curLevel = 2; stats.Xp = Growth.TotalXp(curLevel); // 避免累计经验触发独立的升级动作。
            DateTime t = DateTime.Now;
            foreach (string skin in new[] { CustomSkin, Program.DefaultSprite })
            {
                ResetMotionResult();
                cfg.Spritesheet = skin;
                ConfigureMotionRows(skin, frames);
                lastTickMs = 0;
                string sid = "bye-" + skin;
                SendCase("Stop", sid, "");
                SendCase("SessionEnd", sid, "");
                TickAt(0, t);
                Anim jump = ActiveAnimation("jumping");
                AssertCase(endedSessions.ContainsKey(sid) && !sessions.ContainsKey(sid) && !overlay.HasValue &&
                    overlays.Count == 0 && workPose == WorkPose.Celebrate && sprite.Source == frames[jump.Row, 0],
                    "Stop then SessionEnd preserves the first visible jump cell on " + skin);
                SendCase("SessionStart", "hello-" + skin, "");
                TickAt(jump.Dur[0], t);
                AssertCase(!overlay.HasValue && overlays.Count == 0 && sprite.Source == frames[jump.Row, 1],
                    "session greeting cannot interrupt the next jump cell on " + skin);
                SendCase("Notification", "hello-" + skin, "", "permission_prompt");
                AssertCase(BaseState() == "waiting" && overlay.HasValue && overlay.Value.Key == "waving",
                    "real approval still waves during a result on " + skin);
            }

            foreach (bool sameBatch in new[] { true, false })
                foreach (bool stop in new[] { true, false })
                {
                    ResetMotionResult();
                    lastTickMs = 0;
                    string sid = (stop ? "retry-stop" : "retry-pass") + (sameBatch ? "-batch" : "-visible");
                    UpdateActions(0, 0, "running");
                    SendTestResult(sid, false);
                    if (!sameBatch)
                    {
                        resultSince = -500;
                        TickAt(0, t);
                    }
                    AssertCase(resultPose == WorkPose.Celebrate && v4SuccessBridge && (sameBatch || starOne.IsVisible),
                        "prior success starts before ordinary failure " + sid);
                    SendCase("PostToolUseFailure", sid, "");
                    if (stop) SendCase("Stop", sid, "");
                    else { passCooldown = DateTime.MinValue; SendTestResult(sid, false); }
                    TickAt(0, t);
                    Anim fail = ActiveAnimation("failed");
                    AssertCase(celebrateAfterRally && !v4SuccessBridge && !starOne.IsVisible && !starTwo.IsVisible &&
                        curAnim == "failed" && overlay.HasValue && overlay.Value.Key == "failed" &&
                        overlays.Count == 0 && sprite.Source == frames[fail.Row, 0], "failure wins the first frame " + sid);
                    int last = fail.Dur.Length - 1;
                    for (int ms = 100; ms < fail.TotalMs - 1; ms += 100) TickAt(ms, t);
                    TickAt(fail.TotalMs - 1, t);
                    AssertCase(celebrateAfterRally && curAnim == "failed" && frameIdx == last &&
                        sprite.Source == frames[fail.RowAt(last), fail.Column(last)], "failure retains its last frame " + sid);
                    TickAt(fail.TotalMs, t);
                    TickAt(fail.TotalMs + 1, t);
                    AssertCase(!celebrateAfterRally && !overlay.HasValue && overlays.Count == 0 &&
                        workPose == WorkPose.Celebrate && resultSince == fail.TotalMs + 1 &&
                        sprite.Source == frames[V3Track("jump").Row, 0], "one fresh jump follows the full failure " + sid);
                }
        }

        // Check the actual shipped art through the production loader as well as the synthetic
        // fixtures. The path is passed by t_release.ps1; no installed data or files are opened.
        void CheckBundledClassicIdle(string assetsDir)
        {
            string savedApp = Program.AppDir;
            try
            {
                Program.AppDir = IOPath.GetDirectoryName(IOPath.GetFullPath(assetsDir));
                var bitmap = TryLoadValidSheet(ResolveAssetPath(Program.DefaultSprite, Program.AppDir));
                AssertCase(bitmap != null, "bundled classic atlas decodes through real loader");
                PreparedSkin bundled = PrepareSkin(bitmap, Program.DefaultSprite, false);
                Anim idle;
                AssertCase(bundled.Tracks.TryGetValue("idle", out idle) && idle.Dur.Length == 8 &&
                    idle.RowAt(0) == MotionV3FirstRow,
                    "real classic has eight complete modern idle frames");
                AssertCase(bundled.Layers != null, "real classic has complete corresponding rig");
                AssertCase(bundled.HeadFollow, "classic contains substantial newly articulated head turns, not just iris motion");
                byte[] basePixels = new byte[CellW * CellH * 4], framePixels = new byte[basePixels.Length];
                bundled.Frames[0, 0].CopyPixels(basePixels, CellW * 4, 0);
                bundled.Frames[MotionV3FirstRow, 0].CopyPixels(framePixels, CellW * 4, 0);
                AssertCase(basePixels.SequenceEqual(framePixels), "modern fallback and track neutral are byte-identical");
                CheckBundledLookArtwork(bundled, 130);
                ApplyPreparedSkin(bundled);
                CheckNapCursor();
            }
            finally { Program.AppDir = savedApp; }
        }

        static void CheckBundledClassicWork(string temp, string assetsDir)
        {
            var pet = new PetWindow(temp);
            string savedApp = Program.AppDir;
            try
            {
                Program.AppDir = IOPath.GetDirectoryName(IOPath.GetFullPath(assetsDir));
                var bitmap = TryLoadValidSheet(ResolveAssetPath(Program.DefaultSprite, Program.AppDir));
                var prepared = PrepareSkin(bitmap, Program.DefaultSprite, false);
                AssertCase(prepared.WorkBridgeValid.All(v => v), "both bundled handoff rows match exact neutral and loop anchors");
                // A stale row must not activate merely because all its cells contain ink.
                var oneTrack = prepared.Tracks["read"];
                int row = oneTrack.RowAt(2), column = oneTrack.Column(2);
                var anchor = prepared.Frames[row, column];
                prepared.Frames[row, column] = prepared.Frames[0,0];
                LoadClassicWorkBridges(prepared, new byte[CellW*CellH*4], new byte[CellW*4]);
                AssertCase(!prepared.WorkBridgeValid[0] && prepared.WorkBridgeValid[1],
                    "mismatched read endpoint rejects only that row");
                prepared.Frames[row, column] = anchor;
                LoadClassicWorkBridges(prepared, new byte[CellW*CellH*4], new byte[CellW*4]);
                AssertCase(prepared.WorkBridgeValid.All(v => v) && prepared.WorkBridgeExit[anchor] == 7 &&
                    prepared.WorkBridgeExit.Values.All(c => c >= 5 && c <= 7),
                    "real loop frames map to bounded nearest drawable exit pose; anchor exact");
                pet.ApplyPreparedSkin(prepared);
                pet.cfg.RichMotion = true;
                pet.cfg.LifeEnabled = true;
                pet.cfg.Wander = pet.cfg.Perch = pet.cfg.LookAtCursor = false;
                pet.ShowInTaskbar = pet.ShowActivated = false;
                pet.Left = pet.Top = -10000; pet.Show();
                pet.clock.Reset();
                pet.tickTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = IdleTickSpan };
                pet.sessions.Clear(); pet.RemoveVisualOverlays(name => true);
                var session = new Session { State = "idle" };
                pet.sessions.Add("visual-work", session);
                var t = DateTime.Today.AddHours(12);
                int step = ClassicPropHandoff.FrameMs, at = 0;
                pet.TickAt(at, t);
                AssertCase(pet.UsesV4Frame && pet.actionFrame == null && pet.sprite.Source == pet.V4Frame(null),
                    "idle starts on the actual layered rig");
                session.State = "running";
                pet.workRunning = true;
                pet.readyUntil = 0; pet.toolUntil = 100000;
                pet.nextWork = WorkPose.Read;
                at += step;
                for (int i = 0; i <= ClassicPropHandoff.Last; i++, at += step)
                {
                    pet.TickAt(at, t.AddMilliseconds(at));
                    AssertCase(pet.sprite.Source == pet.classicWorkBridges[0,i] &&
                        pet.classicPropHandoff.Active && pet.actionBody.Matrix.IsIdentity &&
                        pet.actionProps.Visibility == Visibility.Hidden,
                        "real renderer read handoff pose " + i);
                }
                pet.TickAt(at, t.AddMilliseconds(at));
                var read = pet.V3Track("read");
                AssertCase(pet.workPose == WorkPose.Read && pet.sprite.Source == pet.frames[read.RowAt(2), read.Column(2)] &&
                    pet.classicPropHandoff.Steady, "read loop enters its exact matching anchor, not old closed-book pose");
                pet.nextWork = WorkPose.Type;
                at = 1300; // past minimum ordinary work-pose dwell
                for (int i = 7; i >= 0; i--, at += step)
                {
                    pet.TickAt(at, t.AddMilliseconds(at));
                    AssertCase(pet.sprite.Source == pet.classicWorkBridges[0,i], "stow book pose " + i);
                }
                for (int i = 1; i <= 7; i++, at += step)
                {
                    pet.TickAt(at, t.AddMilliseconds(at));
                    AssertCase(pet.sprite.Source == pet.classicWorkBridges[1,i], "raise tablet pose " + i);
                }
                pet.TickAt(at, t.AddMilliseconds(at));
                var type = pet.V3Track("type");
                AssertCase(pet.workPose == WorkPose.Type && pet.sprite.Source == pet.frames[type.RowAt(1), type.Column(1)],
                    "type loop enters exact same ready pose");
                // Ordinary return with a prop passes through actual neutral before layered
                // idle takes over. Cursor and pat subsequently select their own render sources.
                at += type.Dur[1];
                pet.TickAt(at, t.AddMilliseconds(at));
                int exitCell = pet.classicWorkExit[(BitmapSource)pet.sprite.Source];
                session.State = "idle"; pet.toolUntil = 0;
                at += step;
                for (int i = exitCell; i >= 0; i--, at += step)
                {
                    pet.TickAt(at, t.AddMilliseconds(at));
                    AssertCase(pet.sprite.Source == pet.classicWorkBridges[1,i], "return to idle stows tablet " + i);
                }
                pet.TickAt(at, t.AddMilliseconds(at));
                AssertCase(pet.classicPropHandoff.Row == -1 && pet.UsesV4Frame &&
                    pet.actionFrame == null && pet.sprite.Source == pet.V4Frame(null), "returns to layered idle without residual prop");
                pet.cfg.LookAtCursor = true;
                pet.cachedDipScaleX = pet.cachedDipScaleY = 1e-12;
                pet.Top = -BubbleArea - pet.spriteH * 0.32;
                pet.Left = -pet.Width / 2 - 300;
                pet.lastCursorMove = t.AddMilliseconds(at);
                at += step;
                pet.TickAt(at, t.AddMilliseconds(at));
                AssertCase(pet.curAnim == "look" && !pet.UsesV4Frame && pet.actionFrame == null &&
                    pet.sprite.Source == pet.frames[9+pet.lookIdx/8,pet.lookIdx%8], "idle to look selects actual gaze atlas");
                var pat = pet.V3Track("pat");
                AssertCase(pet.OptionalOverlay("pat"), "request same-skin pat");
                at += step;
                pet.TickAt(at, t.AddMilliseconds(at));
                AssertCase(pet.curAnim == "pat" && pet.sprite.Source == pet.frames[pat.RowAt(0), pat.Column(0)],
                    "pat interrupts look with actual pat source");
                int patEnd = at + pat.TotalMs;
                for (; at < patEnd; )
                {
                    at = Math.Min(patEnd, at + step);
                    pet.TickAt(at, t.AddMilliseconds(at));
                }
                var idle = pet.V3Track("idle");
                AssertCase(!pet.overlay.HasValue && pet.curAnim == "idle" && pet.actionFrame == null &&
                    pet.sprite.Source == pet.frames[idle.RowAt(0), idle.Column(0)] && pet.lookIdx == -1,
                    "pat returns to actual neutral first; no invisible extreme head angle");
                at += step;
                pet.TickAt(at, t.AddMilliseconds(at));
                AssertCase(pet.curAnim == "look" && pet.lookIdx == 2 && pet.actionFrame == null &&
                    pet.sprite.Source == pet.frames[9,2], "visible right gaze restarts through authored same-side intermediate");
                pet.cfg.LookAtCursor = false;
                at += step;
                pet.TickAt(at, t.AddMilliseconds(at));
                AssertCase(pet.curAnim == "idle" && pet.UsesV4Frame && pet.sprite.Source == pet.V4Frame(null),
                    "look releases to layered idle");
                session.State = "running"; pet.workRunning = true; pet.nextWork = WorkPose.Type; pet.toolUntil = 100000;
                at += step;
                for (int i = 0; i <= 7; i++, at += step) pet.TickAt(at, t.AddMilliseconds(at));
                pet.TickAt(at, t.AddMilliseconds(at));
                AssertCase(pet.classicPropHandoff.Steady && pet.workPose == WorkPose.Type,
                    "typing reacquires its prop after idle interaction");
                // Real approval interrupts; no delayed transition or stale prop after resume.
                session.State = "waiting";
                pet.TickAt(at + step, t.AddMilliseconds(at + step));
                var approval = pet.V3Track("approval");
                AssertCase(pet.workPose == WorkPose.Approval && pet.sprite.Source == pet.frames[approval.RowAt(0), approval.Column(0)] &&
                    pet.classicPropHandoff.Row == -1 && !pet.classicPropHandoff.Active, "approval is immediate even with a held tablet");
                session.State = "running"; pet.workRunning = true; pet.nextWork = WorkPose.Read; pet.toolUntil = 100000;
                at += step * 2;
                for (int i = 0; i <= 7; i++, at += step) pet.TickAt(at, t.AddMilliseconds(at));
                pet.TickAt(at, t.AddMilliseconds(at));
                AssertCase(pet.classicPropHandoff.Steady && pet.workPose == WorkPose.Read, "fresh read after approval");
                session.State = "idle";
                pet.ActionResult(false);
                pet.resultSince = at += step;
                AssertCase(pet.ClassicSuccessRecoveryMs == step * 8 && !pet.v4SuccessBridge,
                    "success reserves a bounded prop recovery rather than generic work bridge");
                for (int i = 7; i >= 0; i--, at += step)
                {
                    pet.TickAt(at, t.AddMilliseconds(at));
                    pet.UpdateTickInterval(t.AddMilliseconds(at), 0, "idle");
                    AssertCase(pet.sprite.Source == pet.classicWorkBridges[0,i] &&
                        pet.tickTimer.Interval == DenseMotionTickSpan,
                        "idle-base success retains fast ticks for prop recovery " + i);
                }
                pet.TickAt(at, t.AddMilliseconds(at));
                var jump = pet.V3Track("jump");
                AssertCase(pet.sprite.Source == pet.frames[jump.RowAt(0), jump.Column(0)], "success starts full jump after neutral");
                for (int i = 1; i < jump.Dur.Length; i++)
                {
                    at += jump.Dur[i-1];
                    pet.TickAt(at, t.AddMilliseconds(at));
                    AssertCase(pet.sprite.Source == pet.frames[jump.RowAt(i), jump.Column(i)],
                        "success recovery preserves actual jump pose through landing " + i);
                }
                pet.ActionResult(true); pet.resultSince = at += step; session.State = "failed";
                pet.TickAt(at, t.AddMilliseconds(at));
                var fail = pet.V3Track("fail");
                AssertCase(pet.ClassicSuccessRecoveryMs == 0 && pet.workPose == WorkPose.Rally &&
                    pet.sprite.Source == pet.frames[fail.RowAt(0), fail.Column(0)], "actual failure preempts without a prop handoff");
            }
            finally { pet.CloseFloats(); if (!pet.isClosed) pet.Close(); Program.AppDir = savedApp; }
        }

        void CheckNapCursor()
        {
            cfg.RichMotion = cfg.LifeEnabled = cfg.LookAtCursor = true;
            cfg.Wander = cfg.Perch = false;
            tickTimer = new DispatcherTimer { Interval = IdleTickSpan };
            DateTime noon = DateTime.Today.AddHours(12);
            // 未显示的测试窗口：将任意屏幕坐标缩到原点附近，通过窗口位置控制相对距离。
            cachedDipScaleX = cachedDipScaleY = 1e-12;
            Top = -BubbleArea - spriteH * 0.32;
            Left = -Width / 2 - 300;
            lastCursorMove = noon;
            for (int ms = 0; ms <= 66; ms += 33) TickAt(ms, noon.AddMilliseconds(ms));
            AssertCase(looking && lookIdx == 4 && curAnim == "look" && sprite.Source == frames[9, 4],
                "before nap the right-side cursor selects the real right turn");

            // 固定午间时刻，按 TickAt 的顺序在视线更新之后入睡，不依赖宿主机当前小时。
            cfg.Wander = true;
            curLevel = Growth.WanderLevel;
            nextWander = noon;
            lifeQuietMs = 25000 - 33;
            UpdateLook(noon.AddMilliseconds(99), "idle");
            UpdateWander(noon.AddMilliseconds(99), 33, "idle");
            AssertCase(!walking && nextWander == noon, "active gaze holds an overdue level-five wander");
            UpdateLifePose(99, 33, 12);
            Advance(33);
            var neutral = frames[MotionV3FirstRow, 0];
            AssertCase(lifeNapping && !looking && lookIdx == -1 && curAnim == "idle" &&
                sprite.Source == neutral && frameElapsed == 0, "nap entry immediately drops the previous head turn");
            UpdateTickInterval(noon, 0, "idle");
            AssertCase(tickTimer.Interval == IdleTickSpan, "cleared gaze allows slow idle during nap");

            Left = -Width / 2 + 300;
            UpdateLook(noon.AddMilliseconds(1099), "idle");
            UpdateWander(noon.AddMilliseconds(1099), 120, "idle");
            AssertCase(lifeNapping && !walking && nextWander == noon,
                "clearing gaze for a nap neither starts nor reschedules overdue wander");
            UpdateLifePose(1099, 1000, 12);
            AssertCase(lifeNapping && lifeMask.Background != null && !LifeCursorNear(),
                "cursor 300 DIP to the left stays outside the wake area with mask on");
            Advance(120);
            AssertCase(!looking && lookIdx == -1 && curAnim == "idle" && sprite.Source == neutral &&
                tickTimer.Interval == IdleTickSpan, "side cursor cannot turn the masked head or wake fast ticks");

            foreach (bool chasing in new[] { true, false })
            {
                walking = true; ballOn = chasing; dodging = !chasing; walkTarget = Left + 100;
                double before = Left;
                UpdateWander(noon.AddMilliseconds(1132), 33, "idle");
                AssertCase(walking && Left > before, "nap still permits " + (chasing ? "ball chase" : "dodge"));
            }
            ballOn = dodging = walking = cfg.Wander = false;

            Left = -Width / 2;
            UpdateLifePose(1219, 120, 12);
            AssertCase(!lifeNapping && lifeMask.Background == null, "near cursor wakes the pet and removes the mask");
            Left = -Width / 2 + 300;
            TickAt(1252, noon.AddMilliseconds(1252));
            AssertCase(looking && lookIdx == 14 && curAnim == "look" && sprite.Source == frames[10, 6],
                "after waking the left turn starts from neutral without stale right-side gaze");
            TickAt(1285, noon.AddMilliseconds(1285));
            TickAt(1318, noon.AddMilliseconds(1318));
            AssertCase(lookIdx == 12 && sprite.Source == frames[10, 4], "awake cursor reaches the real left turn");

            // 冷却结束后再睡满一轮。固定采样点在原点附近，用上次采样位置模拟位移，不移动系统光标。
            double start = lifeNextNap;
            UpdateLook(noon.AddMilliseconds(start), "idle");
            UpdateLifePose(start, 25000, 12);
            Advance(33);
            AssertCase(lifeNapping && !looking && lookIdx == -1, "second nap starts after cooldown");
            lastCursor = new Point(600, 0);
            DateTime moved = noon.AddMilliseconds(start + 1000);
            UpdateLook(moved, "idle");
            UpdateLifePose(start + 1000, 1000, 12);
            AssertCase(lifeNapping && !looking && lookIdx == -1 && lastCursorMove == moved &&
                (lastCursor - CursorDip()).Length <= 2, "nap records movement 300 DIP away without turning");

            double end = start + LifeNapMs;
            UpdateLook(noon.AddMilliseconds(end), "idle");
            UpdateLifePose(end, LifeNapMs - 1000, 12);
            AssertCase(!lifeNapping && lastCursorMove == moved, "natural wake preserves the last movement time");
            TickAt(end + 33, noon.AddMilliseconds(end + 33));
            AssertCase(!looking && lookIdx == -1 && curAnim == "idle" && lastCursorMove == moved,
                "first awake tick ignores a cursor stationary for over three seconds");
            lastCursor = new Point(10, 0);
            TickAt(end + 66, noon.AddMilliseconds(end + 66));
            AssertCase(looking && lookIdx == 14 && curAnim == "look" && sprite.Source == frames[10, 6],
                "fresh movement after natural wake starts the left turn");
        }

        static void CheckBundledLookArtwork(PreparedSkin bundled, int stableY)
        {
            AssertCase(bundled.HeadFollow, "substantial head turns loaded: " + bundled.Name);
            byte[] basePixels = new byte[CellW * CellH * 4], framePixels = new byte[basePixels.Length];
            bundled.Frames[0,0].CopyPixels(basePixels, CellW * 4, 0);
            var lookHashes = new HashSet<string>();
            using (var sha = System.Security.Cryptography.SHA256.Create())
            for (int i = 0; i < 16; i++)
            {
                var frame = bundled.Frames[9+i/8,i%8];
                AssertCase(HasV3Ink(frame, new byte[CellW*4]), "look direction exists " + bundled.Name + "/" + i);
                frame.CopyPixels(framePixels, CellW * 4, 0);
                AssertCase(lookHashes.Add(Convert.ToBase64String(sha.ComputeHash(framePixels))),
                    "cursor head turn is unique " + bundled.Name + "/" + i);
                // The authored head and upper hair may vary; hips, legs and feet stay exact.
                AssertCase(basePixels.Skip(stableY*CellW*4).SequenceEqual(framePixels.Skip(stableY*CellW*4)),
                    "cursor keeps lower body stable " + bundled.Name + "/" + i);
            }
        }

        void CheckResultPats(string skin)
        {
            DateTime noon = DateTime.Today.AddHours(12);
            cfg.PatHearts = true;
            foreach (bool fail in new[] { false, true })
            {
                ActionResult(fail);
                TickAt(0, noon);
                WorkPose expected = fail ? WorkPose.Rally : WorkPose.Celebrate;
                double duration = fail ? ActiveRallyMs() : ActiveCelebrationMs();
                long xp = stats.Xp, pats = stats.Pats;
                int daily = stats.TodayPats;
                OnClick();
                AssertCase(stats.Xp == xp + Growth.XpPat && stats.Pats == pats + 1 && stats.TodayPats == daily + 1 &&
                    lifePatEnd > 0 && !squashOn && !overlay.HasValue && overlays.Count == 0,
                    "pat rewards and hearts without displacing " + expected + " on " + skin);
                foreach (double age in new[] { 150.0, duration - 1 })
                {
                    TickAt(age, noon);
                    int cell = fail ? FrameCellAt(ActiveAnimation("failed"), age) : ActiveCelebrationCell(age, false);
                    AssertCase(ResultActive(age) && workPose == expected && actionFrame == frames[cell / 8, cell % 8] &&
                        sprite.Source == actionFrame, "pat preserves " + expected + " at " + age + " on " + skin);
                }
                // 事件时钟固定为零。让结果恰好到期，下一次点击应立即响应。
                resultSince = -duration;
                lastTickMs = 0;
            }
            cfg.PatHearts = false;
        }

        void CheckPerchedPat(string skin, Anim pat)
        {
            // 固定在已落稳的窗沿，直接推进绘制，避免 UpdatePerch 查询真实前台窗口。
            cfg.Perch = perched = true;
            curLevel = Growth.PerchLevel;
            stats.Xp = Growth.TotalXp(curLevel);
            UpdateActions(0, 0, "idle");
            OnClick();
            AssertCase(overlay.HasValue && overlay.Value.Key == "pat", "perched click starts pat on " + skin);
            curAnim = overlay.Value.Key;
            Matrix expected = Matrix.Identity;
            if (skin != Program.DefaultSprite) expected.Translate(0, (SeatPivot - 203) * (spriteH / CellH));
            double age = 0;
            for (int i = 0; i < pat.Dur.Length; i++)
            {
                int dt = i == 0 ? 0 : pat.Dur[i - 1];
                age += dt;
                UpdateActions(age, dt, "idle");
                Advance(dt);
                AssertCase(sprite.Source == frames[pat.RowAt(i), pat.Column(i)] && actionBody.Matrix == expected,
                    "perched pat keeps its window edge alignment on " + skin + " frame " + i);
            }
            cfg.Perch = perched = false;
            RemoveVisualOverlays(name => true);
        }

        void CheckBundledLightJump(PreparedSkin prepared, string skin)
        {
            int expectedCount = skin == Program.DefaultSprite ? 24 : 16;
            Anim jump = V3Track("jump");
            AssertCase(lightweightJump && jump != null && jump.Dur.Length == expectedCount &&
                jump.Dur.Min() >= 32 && jump.Dur.Min() > DenseMotionTickMs &&
                (expectedCount == 24 ? jump.TotalMs >= 980 && jump.TotalMs <= 1020 :
                    jump.TotalMs >= 760 && jump.TotalMs <= 820),
                "real bundled expressive hop has authored poses with dense movement and relaxed acting cadence: " + skin);
            int peakIndex = expectedCount == 24 ? 10 : 7;
            double peak = TrackRangeMs(jump, 0, peakIndex - 1) + jump.Dur[peakIndex] * 0.5;
            AssertCase(jump.Dur[peakIndex] == (expectedCount == 24 ? 72 : 105) &&
                TrackRangeMs(jump, expectedCount == 24 ? 17 : 11, expectedCount - 1) <= 300 &&
                jump.Dur[expectedCount-1] + LightCelebrateHoldMs <= 140 &&
                LightCelebrationProgress(0, jump) == 0 &&
                LightCelebrationProgress(peak, jump) == 0.5 &&
                LightCelebrationProgress(jump.TotalMs + LightCelebrateHoldMs, jump) == 1,
                "delight hold preserved, short hands-down recovery and neutral, sparkle peaks there: " + skin);
            var scan = new byte[CellW * 4];
            var p = new byte[CellW * CellH * 4];
            var q = new byte[p.Length];
            AssertCase(SameClassicPixels(frames[0,0], frames[jump.RowAt(0),jump.Column(0)], p, q) &&
                SameClassicPixels(frames[0,0], frames[jump.RowAt(expectedCount-1),jump.Column(expectedCount-1)], p, q),
                "actual jump starts and lands on registered neutral: " + skin);
            if (skin == Program.DefaultSprite)
            {
                var bad = (BitmapSource[,])prepared.Frames.Clone();
                bad[ClassicLongJumpRow,1] = bad[ClassicLongJumpRow,0];
                var fallback = PrepareMotionRows(skin, bad, scan);
                AssertCase(fallback.LightJump && fallback.Tracks["jump"].Dur.Length == 16 &&
                    fallback.Tracks["jump"].Row == 39, "duplicate optional 24-cell interior falls back to valid 16 poses");
                bad[ClassicLongJumpRow,1] = null;
                fallback = PrepareMotionRows(skin, bad, scan);
                AssertCase(fallback.LightJump && fallback.Tracks["jump"].Dur.Length == 16,
                    "missing optional 24-cell interior falls back without disabling other tracks");
                AssertCase(!PrepareMotionRows(CustomSkin, prepared.Frames, scan).LightJump,
                    "custom filenames do not opt in to built-in dense jump art");
            }

            DateTime noon = DateTime.Today.AddHours(12);
            ResetMotionResult(); lastTickMs = 0; curAnim = "idle"; frameIdx = 0; curFrameDur = frameElapsed = 0;
            ActionResult(false);
            resultSince = 0;
            AssertCase(!v4SuccessBridge && ActiveCelebrationMs() == jump.TotalMs + LightCelebrateHoldMs,
                "single new hop without old heavy crouch or second celebration: " + skin);
            var visited = new HashSet<int>();
            for (int age = 0; age < jump.TotalMs; age += DenseMotionTickMs)
            {
                TickAt(age, noon);
                int i = FrameStepAt(jump, age);
                visited.Add(i);
                AssertCase(workPose == WorkPose.Celebrate && sprite.Source == frames[jump.RowAt(i),jump.Column(i)] &&
                    actionBody.Matrix.IsIdentity && tickTimer.Interval == DenseMotionTickSpan &&
                    !overlay.HasValue && !squashOn,
                    "actual success renderer selects only authored low-hop pose " + skin + "/" + i);
            }
            AssertCase(visited.Count == expectedCount, "all real key poses observed at requested 20ms dispatch cadence: " + skin);
            TickAt(jump.TotalMs, noon);
            AssertCase(sprite.Source == frames[jump.RowAt(expectedCount-1),jump.Column(expectedCount-1)],
                "success holds the landed pose instead of a second jump: " + skin);
            double complete = ActiveCelebrationMs();
            TickAt(complete, noon);
            AssertCase(!ResultActive(complete) && tickTimer.Interval != DenseMotionTickSpan,
                "dense cadence ends with the actual success, then ordinary idle policy returns: " + skin);
            perched = true;
            AssertCase(!ResultActive(complete + 1) && ChooseAction(complete + 1, "idle") == WorkPose.Rest,
                "perching after a standing celebration cannot revive the expired result: " + skin);
            perched = false;
            // A delayed Stop following the test-pass event must not create a second jump.
            resultSince = -2200;
            ActionResult(false);
            AssertCase(resultSince == -2200, "shorter gentle clip preserves duplicate-result merge window: " + skin);

            ResetMotionResult();
            ActionResult(true);
            ActionResult(false);
            double start = ActiveRallyMs();
            perched = true;
            AssertCase(ChooseAction(start, "idle") == WorkPose.Celebrate && ActiveCelebrationMs() > complete,
                "deferred success takes the seated duration when it actually starts: " + skin);
            double leave = start + Math.Max(1000, complete + 1);
            UpdateActions(leave, 0, "idle");
            AssertCase(ResultActive(leave) && workPose == WorkPose.Celebrate && resultMergeMs == LightResultMergeMs,
                "seated celebration still owns the sprite before departure: " + skin);
            // 物理回跳先落地，jumping 叠层仍需继续播放自己的后半段。
            perchRetX1 = Left; perchRetY1 = Top;
            perchWidth = Width; perchHeight = Height;
            Left -= 40;
            StartPerchReturn();
            AssertCase(perchReturning && overlay.HasValue && overlay.Value.Key == "jumping" &&
                !ResultActive(leave) && ActiveCelebrationMs() == complete && resultMergeMs == LightResultMergeMs,
                "leaving the perch clips playback without shortening the merge window: " + skin);
            TickAt(leave, noon);
            TickAt(leave + 200, noon);
            FinishPerchReturn(false);
            TickAt(leave + perchRetDur, noon);
            int returnCell = FrameCellAt(jump, perchRetDur);
            AssertCase(actionFrame == null && curAnim == "jumping" && sprite.Source == frames[returnCell / 8, returnCell % 8],
                "the return jump stays visible after physical landing: " + skin);
            perched = true;
            AssertCase(!ResultActive(leave + perchRetDur + 1), "sitting again cannot revive the clipped tail: " + skin);
            perched = false;

            ResetMotionResult(); curAnim = "idle"; lastTickMs = 0;
            frameIdx = 0; curFrameDur = frameElapsed = 0;
            // Hover is a real entry point too, not the work-result code path.
            DateTime previousHover = hoverCooldown;
            hoverCooldown = DateTime.MinValue;
            OnEnter(null, null);
            AssertCase(overlay.HasValue && overlay.Value.Key == "jumping" && jumpPreparation == "pat",
                "real hover selects expressive authored jump before optional click: " + skin);
            visited.Clear();
            for (int age = 0; age < jump.TotalMs; age += DenseMotionTickMs)
            {
                TickAt(age, noon);
                int i = FrameStepAt(jump, age);
                visited.Add(i);
                AssertCase(curAnim == "jumping" && sprite.Source == frames[jump.RowAt(i), jump.Column(i)] &&
                    actionBody.Matrix.IsIdentity && tickTimer.Interval == DenseMotionTickSpan && !squashOn,
                    "hover renderer retains each actual acting and jump cell " + skin + "/" + i);
            }
            AssertCase(visited.Count == expectedCount, "hover shows all authored frames at dense cadence: " + skin);
            TickAt(jump.TotalMs, noon);
            AssertCase(!overlay.HasValue && curAnim != "jumping", "hover completes one jump, no replay at neutral: " + skin);
            hoverCooldown = previousHover;
            ResetMotionResult(); curAnim = "idle"; lastTickMs = 0;
        }

        void CheckCelebrationSkinSwitch(PreparedSkin casual)
        {
            var bitmap = TryLoadValidSheet(ResolveAssetPath(Program.DefaultSprite, Program.AppDir));
            var classic = PrepareSkin(bitmap, Program.DefaultSprite, false);
            foreach (bool expired in new[] { false, true })
            {
                ResetMotionResult();
                UpdateActions(0, 0, "running");
                ActionResult(false);
                double oldEnd = ActiveCelebrationMs();
                AssertCase(celebrateWithIdea && ThinkExitMs() == 0 && oldEnd == 857,
                    "casual thinking success starts with the short hop");
                // 事件时钟停在零，分别在起跳后 200ms 和恰好到期时提交换肤。
                const double elapsed = 200;
                resultSince = expired ? -oldEnd : -elapsed;
                UpdateActions(0, 0, "idle");
                AssertCase(ResultActive(0) == !expired, "old celebration deadline before skin commit");
                ApplyPreparedSkin(classic);
                if (expired)
                {
                    AssertCase(!ResultActive(0), "longer classic track cannot revive an expired casual success");
                    perched = true;
                    AssertCase(!ResultActive(1) && ChooseAction(1, "idle") == WorkPose.Rest,
                        "perching after the skin change cannot revive success");
                    perched = false;
                }
                else
                {
                    Anim jump = V3Track("jump");
                    double duration = ThinkExitMs() + jump.TotalMs + LightCelebrateHoldMs;
                    double end = duration - elapsed;
                    AssertCase(resultSince == -elapsed && ThinkExitMs() == 610 && ActiveCelebrationMs() == duration &&
                        duration == 1676 && resultMergeMs == LightResultMergeMs &&
                        ClassicSuccessRecoveryMs == 0 && classicPropHandoff.Row == -1 && !v4SuccessBridge,
                        "skin commit keeps the result clock and uses only the new tracks");
                    UpdateActions(oldEnd - elapsed, 0, "idle");
                    int cell = FrameCellAt(jump, oldEnd - ThinkExitMs());
                    AssertCase(workPose == WorkPose.Celebrate && actionFrame == frames[cell / 8, cell % 8] &&
                        ResultActive(end - 1) && !ResultActive(end),
                        "classic jump crosses the old deadline and finishes after its own landing hold");
                }
                ApplyPreparedSkin(casual);
            }

            // 构造只有跳跃和招手扩展行的 V2 皮肤，复用已冻结的中性帧。
            var v2 = new BitmapSource[MotionCelebrateRow + 1, 8];
            for (int row = 0; row <= MotionWaveRow; row++)
                for (int col = 0; col < 8; col++) v2[row, col] = casual.Frames[0, 0];
            ResetMotionResult();
            ActionResult(false);
            resultSince = -857;
            AssertCase(!ResultActive(0), "casual hop expires before switching to V2");
            var shortV2 = PrepareMotionRows(MotionV2Skin, v2, sitScan);
            ApplyPreparedSkin(shortV2);
            AssertCase(!lightweightJump && MeasureCelebrationMs() == MotionJumpMs + MotionWaveMs &&
                !ResultActive(0) && resultMergeMs == 2700, "expired skin swap keeps the original light-hop merge window");
            resultSince = -1900;
            SendCase("Stop", "late-skin-stop", "");
            AssertCase(sessions["late-skin-stop"].State == "review" && resultSince == -1900 &&
                !ResultActive(0) && !overlay.HasValue, "Stop at 1900ms merges even on the shorter-window V2 skin");
            resultSince = -2700;
            ActionResult(false);
            AssertCase(resultSince == 0 && ResultActive(0) && resultMergeMs == MotionJumpMs + MotionWaveMs,
                "a new V2 success at the boundary gets its own playback-length merge window");
            var longer = (BitmapSource[,])v2.Clone();
            for (int col = 0; col < 8; col++) longer[MotionCelebrateRow, col] = casual.Frames[0, 0];
            resultSince = -200;
            ApplyPreparedSkin(PrepareMotionRows(MotionV2Skin, longer, sitScan));
            AssertCase(resultMergeMs == MotionJumpMs + MotionCelebrateMs && resultMergeMs == ActiveCelebrationMs(),
                "a longer active track extends the merge window to cover playback");
            ApplyPreparedSkin(shortV2);
            AssertCase(resultMergeMs == MotionJumpMs + MotionCelebrateMs && ActiveCelebrationMs() == MotionJumpMs + MotionWaveMs,
                "switching back shortens only the visual track");

            foreach (bool expired in new[] { false, true })
            {
                ResetMotionResult();
                ApplyPreparedSkin(shortV2);
                ActionResult(false);
                AssertCase(resultMergeMs == 1895 && ActiveCelebrationMs() == 1895, "V2 starts with its own merge window");
                resultSince = expired ? -1895 : -200;
                ApplyPreparedSkin(casual);
                if (expired)
                {
                    AssertCase(!ResultActive(0) && resultMergeMs == 1895,
                        "an expired V2 success neither restarts nor adopts the light-hop merge floor");
                    continue;
                }
                AssertCase(resultSince == -200 && ResultActive(0) && ActiveCelebrationMs() == 857 && resultMergeMs == 2700,
                    "an active V2 success adopts the casual merge floor despite shorter playback");
                resultSince = -2200;
                SendCase("Stop", "late-casual-stop", "");
                AssertCase(sessions["late-casual-stop"].State == "review" && resultSince == -2200 &&
                    !ResultActive(0) && !overlay.HasValue && overlays.Count == 0,
                    "Stop at 2200ms merges without replaying the casual hop");
            }
            var failFrames = (BitmapSource[,])casual.Frames.Clone();
            int failRow = MotionV3FirstRow + 2 * Array.IndexOf(MotionV3Tracks, "fail");
            for (int i = 0; i < 16; i++) failFrames[failRow + i / 8, i % 8] = casual.Frames[0, 0];
            var longFail = PrepareMotionRows(casual.Name, failFrames, sitScan);
            foreach (bool expired in new[] { false, true })
            {
                ResetMotionResult();
                ApplyPreparedSkin(shortV2);
                ActionResult(true);
                AssertCase(ActiveRallyMs() == RallyMs && resultMergeMs == 1800, "fallback failure uses the default merge floor");
                resultSince = expired ? -RallyMs : -200;
                UpdateActions(0, 0, "idle");
                ApplyPreparedSkin(longFail);
                AssertCase(ActiveRallyMs() == 2130 && ResultActive(0) == !expired &&
                    resultMergeMs == (expired ? 1800 : 2130), "only a live failure adopts the longer 16-frame track");
                if (expired) continue;
                resultSince = -1900;
                ActionResult(true);
                AssertCase(resultSince == -1900 && ResultActive(229) && !ResultActive(230),
                    "a duplicate failure at 1900ms preserves the original 2130ms deadline");
            }
            ResetMotionResult();
            ApplyPreparedSkin(casual);
        }

        void CheckWardrobeTrackFallback(PreparedSkin prepared)
        {
            if (prepared.Name == Program.DefaultSprite) return;
            var pixels = new byte[CellW * CellH * 4];
            var scan = new byte[CellW * 4];
            foreach (string missing in new[] { "jump", "read", "type", "approval" })
            {
                Anim track;
                if (!prepared.Tracks.TryGetValue(missing, out track)) continue;
                var damaged = (BitmapSource[,])prepared.Frames.Clone();
                damaged[track.RowAt(4), track.Column(4)] = null;
                var fallback = PrepareMotionRows(prepared.Name, damaged, scan);
                LoadClassicWorkBridges(fallback, pixels, scan);
                AssertCase(!fallback.Tracks.ContainsKey(missing) && fallback.LightJump == (missing != "jump") &&
                    fallback.Tracks.ContainsKey("approval") == (missing != "approval" && prepared.Tracks.ContainsKey("approval")),
                    "only the damaged track falls back: " + prepared.Name + "/" + missing);
                for (int row = 0; row < ClassicPropKeys.Length; row++)
                    AssertCase(fallback.WorkBridgeValid[row] == (prepared.WorkBridgeValid[row] && missing != ClassicPropKeys[row]),
                        "independent " + ClassicPropKeys[row] + " handoff with missing " + missing + " on " + prepared.Name);
                if (missing == "jump")
                {
                    ApplyPreparedSkin(fallback);
                    CheckWardrobePropTracks(prepared.Name);
                    CheckDegradedPropExit(prepared.Name);
                    ApplyPreparedSkin(prepared);
                }
            }
        }

        void CheckDegradedPropExit(string skin)
        {
            int row = skin == Program.CasualSprite ? 0 : 1;
            AssertCase(!lightweightJump && classicWorkBridgeValid[row] && modernHeadFollow,
                "missing jump leaves work and cursor art intact on " + skin);
            DateTime noon = DateTime.Today.AddHours(12);
            int step = ClassicPropHandoff.FrameMs, duration = 8 * step;
            string bubbles = cfg.Bubbles;
            double oldX = cachedDipScaleX, oldY = cachedDipScaleY;
            double left = Left, top = Top;
            cfg.Bubbles = "off";
            SyncBubbleMode();
            // 与午睡测试相同，固定采样点并模拟右侧指针移动，不移动系统光标。
            cachedDipScaleX = cachedDipScaleY = 1e-12;
            Left = -Width / 2 - 300;
            Top = -BubbleArea - spriteH * 0.32;
            foreach (bool success in new[] { false, true })
            {
                ResetMotionResult(); lastTickMs = 0;
                const string sid = "degraded-work";
                sessions.Add(sid, new Session { State = "running" });
                nextWork = row == 0 ? WorkPose.Read : WorkPose.Type;
                toolUntil = 100000;
                for (int ms = 0; ms <= duration; ms += step) TickAt(ms, noon);
                AssertCase(classicPropHandoff.Steady && workPose == nextWork, "degraded work holds its prop");
                int start = duration + step;
                if (success)
                {
                    SendCase("Stop", sid, "");
                    SendCase("SessionEnd", sid, "");
                    resultSince = start;
                    AssertCase(endedSessions.ContainsKey(sid) && BaseState() == "idle" &&
                        classicPropHandoff.Row == -1 && ClassicSuccessRecoveryMs == duration &&
                        !overlay.HasValue && overlays.Count == 0 && sparks.Count == 0 && orbiters.Count == 0 && !squashOn,
                        "Stop and SessionEnd leave only the captured recovery on idle");
                }
                else { sessions[sid].State = "idle"; toolUntil = 0; }

                int previousLevel = curLevel;
                DateTime previousWander = nextWander;
                cfg.Wander = true;
                curLevel = Growth.WanderLevel;
                nextWander = noon;
                cfg.LookAtCursor = true;
                lastCursor = new Point(-600, 0);
                lastCursorMove = noon;
                DateTime moved = noon.AddMilliseconds(start);
                for (int age = 0; age < duration; age += DenseMotionTickMs)
                {
                    int now = start + age;
                    DateTime t = noon.AddMilliseconds(now);
                    if (age == 100) { lastCursor = new Point(-50, 0); moved = t; }
                    TickAt(now, t);
                    UpdateTickIntervalAt(t, 0, BaseState(), now);
                    AssertCase(tickTimer.Interval == DenseMotionTickSpan &&
                        sprite.Source == classicWorkBridges[row, 7 - age / step],
                        "missing jump preserves 20ms ticks and all prop frames at " + age);
                    AssertCase(!looking && lookIdx == -1 && lastCursorMove == moved,
                        "prop exit samples movement without advancing hidden gaze at " + age);
                    AssertCase(!walking && nextWander == noon, "overdue wander waits for prop exit at " + age);
                }
                int end = start + duration;
                if (success)
                {
                    cfg.LookAtCursor = false;
                    UpdateTickIntervalAt(noon.AddMilliseconds(end - 1), 0, "idle", end - 1);
                    AssertCase(tickTimer.Interval == DenseMotionTickSpan, "last millisecond of recovery stays dense");
                }
                TickAt(end, noon.AddMilliseconds(end));
                if (success)
                {
                    AssertCase(ResultActive(end) && tickTimer.Interval == ActiveTickSpan && !ShouldSlowIdle(noon, "idle"),
                        "the first fallback gesture frame switches from 20ms to 33ms");
                    double finish = resultSince + ActiveCelebrationMs();
                    // 固定底层待机保持帧，避免随机眨眼恰好落在结果结束时。
                    curFrameDur = frameElapsed + finish - end + 1;
                    for (double now = end; now < finish; now += ActiveTickMs)
                    {
                        DateTime t = noon.AddMilliseconds(now);
                        if (now > end) TickAt(now, t);
                        UpdateTickIntervalAt(t, 0, "idle", now);
                        AssertCase(!walking && nextWander == noon && ResultActive(now) && workPose == WorkPose.Celebrate && actionFrame != null &&
                            tickTimer.Interval == ActiveTickSpan, "idle polling preserves 33ms throughout the fallback gesture");
                    }
                    cfg.Wander = false; // 单独验证静止待机降帧。
                    TickAt(finish, noon.AddMilliseconds(finish));
                    AssertCase(!ResultActive(finish) && actionFrame == null && tickTimer.Interval == IdleTickSpan,
                        "the first quiet frame after the fallback gesture restores 120ms");
                }
                else
                {
                    AssertCase(classicPropHandoff.Row == -1 && !looking && lookIdx == -1,
                        "ordinary stow releases at neutral");
                    for (int i = 1; i <= 3; i++)
                    {
                        int now = end + i * DenseMotionTickMs;
                        TickAt(now, noon.AddMilliseconds(now));
                        AssertCase(looking && lookIdx == i + 1 && sprite.Source == frames[9, i + 1],
                            "visible right turn resumes through sectors 2, 3 and 4");
                    }
                }
                cfg.Wander = false;
                curLevel = previousLevel;
                nextWander = previousWander;
            }
            cfg.Bubbles = bubbles;
            Left = left; Top = top;
            cachedDipScaleX = oldX; cachedDipScaleY = oldY;
            ResetMotionResult(); lastTickMs = 0;
        }

        void CheckWardrobePropTracks(string skin)
        {
            if (skin == Program.DefaultSprite) return;
            var noon = DateTime.Today.AddHours(12);
            foreach (int row in new[] { 0, 1 })
            {
                string key = row == 0 ? "read" : "type";
                WorkPose pose = row == 0 ? WorkPose.Read : WorkPose.Type;
                Anim track = V3Track(key);
                if ((skin == Program.CasualSprite && row == 0) || (skin == Program.MilitarySprite && row == 1))
                    AssertCase(track != null && track.Dur.Length == 16, "new same-outfit prop action is present: " + skin + "/" + key);
                if (track == null || track.Dur.Length != 16) continue;
                AssertCase(classicWorkBridgeValid[row] && workBridgeAnchor[row] == 7,
                    "new work track has a reversible entry and held-prop anchor: " + skin + "/" + key);
                ResetMotionResult(); lastTickMs = 0;
                sessions.Add("prop-test", new Session { State = "running" });
                nextWork = pose; toolUntil = 100000;
                int step = ClassicPropHandoff.FrameMs, at = 0;
                for (int i = 0; i <= 7; i++, at += step)
                {
                    TickAt(at, noon);
                    AssertCase(sprite.Source == frames[track.RowAt(i),track.Column(i)] && tickTimer.Interval == DenseMotionTickSpan,
                        "actual wardrobe work renderer plays each same-skin entry cell: " + key + "/" + i);
                }
                TickAt(at, noon);
                AssertCase(workPose == pose && classicPropHandoff.Steady && tickTimer.Interval == DenseMotionTickSpan &&
                    sprite.Source == frames[track.RowAt(7),track.Column(7)], "work enters held loop without a duplicate entry");
                at += TrackRangeMs(track, 7, 15) + 1;
                TickAt(at, noon);
                AssertCase(sprite.Source == frames[track.RowAt(7),track.Column(7)],
                    "steady work loops through held prop instead of returning to empty hands");
                sessions["prop-test"].State = "idle"; toolUntil = 0;
                at += step;
                for (int i = 7; i >= 0; i--, at += step)
                {
                    TickAt(at, noon);
                    AssertCase(sprite.Source == frames[track.RowAt(i),track.Column(i)], "ordinary exit stows prop pose " + i);
                }
                TickAt(at, noon);
                AssertCase(classicPropHandoff.Row == -1 && actionFrame == null,
                    "return releases work action layer and residual prop");
            }
            if (skin == Program.CasualSprite)
            {
                ResetMotionResult(); lastTickMs = 0;
                sessions.Add("approval-test", new Session { State = "waiting" });
                Anim approval = V3Track("approval");
                AssertCase(approval != null && approval.Dur.Length == 16, "casual skin has dedicated approval artwork");
                TickAt(0, noon);
                AssertCase(workPose == WorkPose.Approval && tickTimer.Interval == DenseMotionTickSpan &&
                    sprite.Source == frames[approval.RowAt(0), approval.Column(0)], "real approval starts immediately");
                int hold = TrackRangeMs(approval, 0, 11);
                TickAt(hold, noon);
                AssertCase(sprite.Source == frames[approval.RowAt(12), approval.Column(12)], "approval settles into patient hold");
                TickAt(hold + TrackRangeMs(approval, 12, 15), noon);
                AssertCase(sprite.Source == frames[approval.RowAt(12), approval.Column(12)] &&
                    !DenseMotionVisible(hold) && tickTimer.Interval != DenseMotionTickSpan,
                    "approval repeats only its quiet hold, not its request gesture");
            }
            ResetMotionResult(); lastTickMs = 0; curAnim = "idle"; frameIdx = 0; curFrameDur = frameElapsed = 0;
        }

        static void CheckBundledMotion48(string temp, string assetsDir, string skin)
        {
            string savedApp = Program.AppDir;
            var pet = new PetWindow(temp);
            try
            {
                Program.AppDir = IOPath.GetDirectoryName(IOPath.GetFullPath(assetsDir));
                var bitmap = TryLoadValidSheet(ResolveAssetPath(skin, Program.AppDir));
                var prepared = PrepareSkin(bitmap, skin);
                var pixels = new byte[CellW * CellH * 4];
                var scan = new byte[CellW * 4];
                foreach (string key in MotionV3Tracks)
                {
                    AssertCase(prepared.Tracks.ContainsKey(key) && IsMotion48(prepared.Tracks[key]),
                        "all 48 authored frames pass real per-track validation: " + skin + "/" + key);
                    var track = prepared.Tracks[key];
                    AssertCase(track.Dur.Min() >= DenseMotionTickMs,
                        "no requested display step shorter than dispatcher target: " + key);
                    for (int i = 0; i < Motion48Count; i++)
                        AssertCase(prepared.Frames[track.RowAt(i), track.Column(i)].IsFrozen,
                            "selected skin independent immutable frame " + key + "/" + i);
                }
                AssertCase(prepared.WorkBridgeValid.All(x => x) &&
                    prepared.WorkBridgeAnchor.All(x => x == 15), "both 16-cell prop handoffs match steady anchor");
                var read = prepared.Tracks["read"]; var jump = prepared.Tracks["jump"];
                AssertCase(prepared.WorkBridgeExit[prepared.Frames[read.RowAt(15),read.Column(15)]] == 15,
                    "exact work anchor maps to late entry pose");
                var group = LoadV4Companion(skin, "-motion48-0", Motion48GroupRows, pixels);
                var idle = prepared.Tracks["idle"];
                var neutral = prepared.Frames[idle.RowAt(0),idle.Column(0)];
                group[0, 1] = null;
                AssertCase(!ReadMotion48Track(group, 0, "idle", neutral, pixels, scan) &&
                    ReadMotion48Track(group, 6, "think", neutral, pixels, scan),
                    "missing frame rejects only malformed track, sibling remains valid");
                // Check the renderer's actual range selection and approved single-hop timing.
                pet.ApplyPreparedSkin(prepared);
                pet.cfg.RichMotion = true;
                pet.cfg.LifeEnabled = true; pet.v4IdleEligible = true;
                pet.actionFrame = null;
                AssertCase(!pet.UsesV4Frame, "layered V4 idle yields to visible dense idle");
                var seat = prepared.Tracks["seat"];
                AssertCase(IsMotion48(seat) && seat.TotalMs == 2030 && pet.CanV4Seat("idle"),
                    "dense same-skin seat loop is selected and retains its original duration");
                for (int i = 0, age = 0; i < Motion48Count; age += seat.Dur[i++])
                    AssertCase(pet.V4SeatFrame(age) == pet.frames[seat.RowAt(i),seat.Column(i)],
                        "actual V4 seat renderer selects dense frame " + i);
                pet.v4SeatActive = false;
                if (skin == Program.DefaultSprite)
                {
                    for (int m = 0; m < 2; m++)
                    {
                        string key = pet.Moment48Key(m);
                        Anim moment = prepared.Tracks[key];
                        AssertCase(IsMotion48(moment) && pet.HasV4Moment(m) &&
                            pet.V4MomentMs(m) == (m == 0 ? 2020 : 1960),
                            "classic rare moment has validated dense frames and original timing");
                        pet.v4Moment = m; pet.v4MomentSince = 0;
                        for (int i = 0, age = 0; i < Motion48Count; age += moment.Dur[i++])
                        {
                            pet.v4Now = age;
                            AssertCase(pet.V4Frame(neutral) == pet.frames[moment.RowAt(i),moment.Column(i)],
                                "actual V4 moment renderer selects dense frame " + i);
                        }
                    }
                    pet.v4Moment = -1;
                }
                AssertCase(pet.RestHoldStep(pet.ActiveAnimation("rest")) == 47 &&
                    pet.ActiveAnimation("wake").Dur.Length == 48 && pet.modernHeadFollow,
                    "rest reaches held pose, reverse wake and original gaze remain available");
                pet.actionSheetKey = pet.frames[0,0];
                for (int i = 15, age = 0; i < Motion48Count; age += read.Dur[i++])
                {
                    pet.UseActionRange(read, 15, 47, age, true);
                    AssertCase(pet.actionFrame == pet.frames[read.RowAt(i),read.Column(i)],
                        "actual work loop selects every authored held-prop frame: " + i);
                }
                foreach (string name in new[] { "idle", "jumping", "waving", "pat", "play", "subagent", "running-right", "running-left" })
                    AssertCase(IsMotion48(pet.ActiveAnimation(name)), "base/overlay resolves dense track: " + name);
                AssertCase(pet.lightweightJump && pet.MeasureCelebrationMs() == jump.TotalMs + LightCelebrateHoldMs &&
                    pet.ActiveCelebrationCell(jump.TotalMs, false) == jump.CellAt(47),
                    "same-skin success uses exactly one 48-frame hop with landed hold; no extra celebration");
                var handoff = new ClassicPropHandoff();
                int entered;
                for (int i = 0; i <= 15; i++)
                    AssertCase(handoff.Select(0, i*30, out entered, 15, 15, 30) && handoff.Cell == i,
                        "new prop approach advances every cell: " + i);
                AssertCase(!handoff.Select(0, 480, out entered, 15, 15, 30) && entered == 0,
                    "prop steady entry starts once at authored held anchor");
                AssertCase(handoff.Select(1, 490, out entered, 14, 15, 30) && handoff.Cell == 14,
                    "new tool reverses current prop at nearest authored exit");
                // Exercise the real physics before Show creates an HWND. For example,
                // 170 DIP is 212.5 device pixels at 125%, so a live Left can round.
                AssertCase(new System.Windows.Interop.WindowInteropHelper(pet).Handle == IntPtr.Zero && pet.scale == .7,
                    "wander fixture has an exact DIP origin and the approved scale");
                pet.cfg.Spritesheet = skin;
                pet.cfg.Wander = true;
                pet.curLevel = Growth.WanderLevel;
                DateTime noon = DateTime.Today.AddHours(12);
                pet.walking = true; pet.Left = 100; pet.walkTarget = 600;
                pet.UpdateWander(noon, 1000, "idle");
                AssertCase(pet.walking && Math.Abs(pet.Left - 170) < .001,
                    "all outfits match the approved casual ordinary wander speed: " + skin + " at " + pet.Left);
                pet.Left = 100;
                for (int i = 0; i < 50; i++) pet.UpdateWander(noon, DenseMotionTickMs, "idle");
                AssertCase(Math.Abs(pet.Left - 170) < .001, "50 dense ticks also cover 70 DIP: " + skin);
                pet.Left = 100; pet.walkTarget = 600; pet.ballOn = true;
                pet.UpdateWander(noon, 1000, "idle");
                AssertCase(Math.Abs(pet.Left - 324) < .001, "free ball chase speed remains 70 × 3.2");
                pet.Left = 100; pet.walkTarget = 600; pet.ballOn = false; pet.dodging = true;
                pet.UpdateWander(noon, 1000, "idle");
                AssertCase(Math.Abs(pet.Left - 324) < .001, "physical dodge keeps original speed");
                pet.dodging = false;
                pet.focusUntilUtc = DateTime.UtcNow.AddMinutes(1);
                pet.Left = 100; pet.walkTarget = 600;
                pet.UpdateWander(noon, 1000, "idle");
                AssertCase(Math.Abs(pet.Left - 170) < .001, "focus quiet keeps existing ordinary walk speed");
                pet.focusUntilUtc = DateTime.MinValue;
                var legacy = PrepareSkin(bitmap, skin, false);
                pet.ApplyPreparedSkin(legacy);
                AssertCase(!IsMotion48(pet.ActiveAnimation("jumping")) && pet.modernHeadFollow &&
                    !IsMotion48(pet.ActiveAnimation("idle")), "legacy motion and discrete gaze survive opt-out");
                pet.Left = 100; pet.walkTarget = 600;
                pet.UpdateWander(noon, 1000, "idle");
                AssertCase(Math.Abs(pet.Left - 170) < .001, "legacy fallback keeps ordinary walk speed");
                pet.walking = false;
                pet.ApplyPreparedSkin(prepared);
                pet.CheckBundledLife48(skin);
                pet.CheckNativeWander(noon);
                pet.CheckDenseAwayAndWake();
                pet.CheckFeatPriority();
                pet.CheckUnsupportedCelebration(prepared);
            }
            finally { pet.CloseFloats(); pet.Close(); Program.AppDir = savedApp; }
        }

        void CheckBundledLife48(string skin)
        {
            ShowInTaskbar = ShowActivated = false;
            Left = Top = -10000;
            Show();
            cfg.Spritesheet = skin; cfg.RichMotion = cfg.LifeEnabled = true;
            cfg.Wander = cfg.LookAtCursor = cfg.Perch = false;
            actionFrame = null; actionVisible = false; v4IdleEligible = false; v4Moment = -1;
            curAnim = "idle"; frameIdx = 0; curFrameDur = frameElapsed = 0;
            int draws = 0;
            Func<int, int> zero = n => { draws++; AssertCase(n == 12, "SAM is one-in-twelve"); return 0; };
            AssertCase(!RollSam(false, 0, 0, zero) && !RollSam(true, 89000, 90000, zero) && draws == 0,
                "ineligible/cooldown requests consume no random draw");
            AssertCase(RollSam(true, 90000, 90000, zero) && draws == 1, "cooldown release allows one deterministic draw");
            foreach (string key in new[] { "sam", "snack", "rehearse" })
            {
                Anim a = ActiveAnimation(key);
                AssertCase(IsMotion48(a) && HasMotion48(key) && a.Dur.Min() >= DenseMotionTickMs,
                    "authored optional life clip selected: " + skin + "/" + key);
                AssertCase(a.TotalMs >= 2400 && a.TotalMs <= 3000, "finite life clip duration: " + key);
                Overlay(key, 1); curAnim = key; frameIdx = 0; frameElapsed = curFrameDur = 0;
                Advance(0);
                for (int j = 0; j < 48; j++)
                {
                    AssertCase(sprite.Source == frames[a.RowAt(j),a.Column(j)],
                        "actual animation renderer displays life clip frame " + key + "/" + j);
                    Advance(a.Dur[j]);
                }
                AssertCase(!overlay.HasValue && overlays.Count == 0 && curAnim == "idle",
                    "life clip returns exactly once to idle with no pending cosmetic gesture");
            }
            long xp = stats.Xp;
            long pats = stats.Pats;
            PreviewSam();
            AssertCase(overlay.HasValue && overlay.Value.Key == "sam" && stats.Xp == xp && stats.Pats == pats &&
                nextSamAt > clock.Elapsed.TotalMilliseconds + 89000, "preview starts actual SAM without granting rewards");
            UpdateLife48(clock.Elapsed.TotalMilliseconds, "waiting");
            AssertCase(!overlay.HasValue, "genuine approval immediately cancels SAM");
            AssertCase(!TryIdleClickMotion(0, "running", true), "real work cannot roll or start SAM");
            // Cooldown ensures the ordinary click takes the newly approved 48-frame hop.
            curAnim = "idle"; frameIdx = 0; nextSamAt = double.MaxValue;
            stats.TodayPats = 0; pokes.Clear();
            PrepareInteractionJump("pat");
            OnClick();
            AssertCase(stats.Pats == pats + 1 && stats.Xp == xp + Growth.XpPat &&
                overlay.HasValue && overlay.Value.Key == "jumping" && overlay.Value.Value == 1 &&
                overlays.Count == 0 && jumpPreparation == null,
                "ordinary standing click keeps exact pat rewards and adopts one gentle hop, not a queued second pat");
            RemoveVisualOverlays(name => true);
            curAnim = "idle"; frameIdx = 0; curFrameDur = frameElapsed = 0;
            ClearBubbleQueue(); ExpireBubble(); ClearPatHearts(); squashOn = false; bubbleAlpha = 0;
            Advance(0); // restore the exact same-skin neutral in the real renderer
            nextIdleEggAt = -1;
            UpdateLife48(1, "idle");
            AssertCase(nextIdleEggAt >= 30001 && nextIdleEggAt <= 65001 && !overlay.HasValue,
                "idle performance is scheduled after randomized quiet interval");
            nextIdleEggAt = 50000;
            UpdateLife48(50000, "idle");
            AssertCase(overlay.HasValue && IsIdleLifeEgg(overlay.Value.Key) && overlays.Count == 0,
                "automatic egg starts only from exact neutral hold without queue");
            UpdateLife48(50020, "running");
            AssertCase(!overlay.HasValue && nextIdleEggAt < 0,
                "new actual work cancels autonomous performance and clears its schedule");
            // Turning rich/life off or showing a real action continues original behavior.
            cfg.LifeEnabled = false;
            AssertCase(!CanStartSam(100000, "idle"), "life toggle suppresses rare SAM only");
            UpdateLife48(100000, "idle");
            AssertCase(!overlay.HasValue, "life toggle disables autonomous eggs");
            cfg.LifeEnabled = true;
            AssertCase(!CanStartSam(100000, "waiting"), "manual preview never interrupts genuine approval");
            foreach (string key in new[] { "sam", "snack", "rehearse" })
            {
                Overlay(key, 1);
                curAnim = key;
                frameIdx = 0;
                frameElapsed = curFrameDur = 0;
                Advance(0);
                Advance(ActiveAnimation(key).Dur[0]);
                AssertCase(frameIdx == 1 && overlay.Value.Key == key, "hide interrupts a moving " + key);
                Hide();
                AssertCase(!overlay.HasValue && curAnim == "idle" && nextIdleEggAt < 0 &&
                    sprite.Source == frames[ActiveAnimation("idle").Row,0], "hide clears the displayed " + key);
                Show();
            }
            nextIdleEggAt = 2000;
            Hide();
            AssertCase(nextIdleEggAt < 0 && nextSamAt == double.MaxValue,
                "hiding between clips discards only the standing deadline");
            Show();
            UpdateLife48(120000, "idle");
            AssertCase(!overlay.HasValue && nextIdleEggAt >= 150000 && nextIdleEggAt <= 185000,
                "hidden time cannot satisfy the next visible quiet interval");
        }

        void CheckNativeWander(DateTime noon)
        {
            double pixel = PresentationSource.FromVisual(this).CompositionTarget.TransformFromDevice.M11;
            cfg.Wander = true;
            curLevel = Growth.WanderLevel;
            foreach (string mode in new[] { "wander", "chase", "dodge" })
            {
                ballOn = mode == "chase";
                dodging = mode == "dodge";
                walking = true; Left = 100; walkTarget = 600;
                double start = Left;
                for (int i = 0; i < 50; i++) UpdateWander(noon, DenseMotionTickMs, "idle");
                double distance = mode == "wander" ? 70 : 224;
                AssertCase(walking && Math.Abs(walkDipLeft - start - distance) < .001 &&
                    Math.Abs(Left - start - distance) <= pixel / 2 + .001,
                    mode + " accumulates subpixel steps with at most one final rounding error");
            }
            walking = ballOn = dodging = cfg.Wander = false;
            Left = -10000;
        }

        void CheckPausedAwayGreeting(BitmapSource[,] sheet)
        {
            // Reuse synthetic cells with the real 48-frame timing. No wall-clock waits.
            frames = sheet;
            v3Tracks["wave"] = new Anim(0, true, Motion48Timing("wave"));
            cfg.LookAtCursor = cfg.Wander = cfg.Perch = false;
            ShowInTaskbar = ShowActivated = false;
            Left = Top = -10000;
            clock.Reset();
            tickTimer = new DispatcherTimer { Interval = AwayTickSpan };
            try
            {
                Show();
                DateTime noon = DateTime.Today.AddHours(12);
                away = true;
                lastIdleSeconds = AwaySeconds;
                SessionWave(2);
                TickAt(0, noon);
                TickAt(250, noon);
                AssertCase(ThrottledOverlay && frameIdx == 7 && frameElapsed == 12, "away greeting advances a full 250 ms");
                Hide();
                AssertCase(!tickTimer.IsEnabled, "hidden greeting has no render ticks");
                lastTickMs = clock.Elapsed.TotalMilliseconds - 60000;
                Show();
                AssertCase(tickTimer.IsEnabled && lastTickMs == clock.Elapsed.TotalMilliseconds,
                    "show rebases the render clock after a hidden minute");
                TickAt(20, noon.AddMinutes(1));
                AssertCase(ThrottledOverlay && overlay.Value.Value == 2 && frameIdx == 7 && frameElapsed == 32,
                    "the first visible tick charges only 20 ms to the paused greeting");
                TickAt(270, noon.AddMinutes(1));
                AssertCase(frameIdx == 15 && frameElapsed == 10, "subsequent away ticks still catch up fully");
            }
            finally { tickTimer.Stop(); CloseFloats(); Close(); }
        }

        void CheckDenseAwayAndWake()
        {
            clock.Reset();
            cfg.Bubbles = "off"; SyncBubbleMode();
            tickTimer = new DispatcherTimer { Interval = ActiveTickSpan };
            DateTime noon = DateTime.Today.AddHours(12);
            SessionWave(2);
            TickAt(0, noon);
            TickAt(180, noon);
            AssertCase(frameIdx == 1 && tickTimer.Interval == DenseMotionTickSpan,
                "a late active render retains the next dense pose");
            RemoveVisualOverlays(name => true);
            curAnim = "idle";
            UpdateAway(AwaySeconds);
            lastIdleSeconds = AwaySeconds;
            SessionWave(2);
            TickAt(200, noon);
            UpdateTickInterval(noon, lastIdleSeconds, "idle");
            AssertCase(tickTimer.Interval == AwayTickSpan && !DenseMotionVisible(200),
                "away greeting uses the throttled dispatcher");
            for (int age = 250; age <= 3250; age += 250)
            {
                TickAt(200 + age, noon);
                AssertCase(curAnim == "waving" && frameIdx == age / 34 % 48 && frameElapsed == age % 34,
                    "away greeting retains elapsed time at " + age);
            }
            TickAt(3464, noon);
            AssertCase(!overlay.HasValue && curAnim == "rest" && frameIdx == 0 && tickTimer.Interval == ActiveTickSpan,
                "two 1632 ms loops release the sprite to rest on time");

            Anim rest = ActiveAnimation("rest");
            foreach (int pose in new[] { 0, 19, 47 })
            {
                UpdateAway(AwaySeconds);
                lastIdleSeconds = AwaySeconds;
                TickAt(lastTickMs + 20, noon);
                for (int i = frameIdx; i < pose; i++) Advance(rest.Dur[i]);
                AssertCase(curAnim == "rest" && frameIdx == pose, "reached rest pose " + pose);
                var visible = sprite.Source;
                lastIdleSeconds = 0;
                UpdateAway(0);
                TickAt(lastTickMs + 20, noon);
                AssertCase(curAnim == "wake" && frameIdx == 47 - pose && sprite.Source == visible,
                    "wake starts on the exact visible rest bitmap " + pose);
                for (int i = pose; i >= 0; i--)
                {
                    AssertCase(sprite.Source == frames[rest.RowAt(i),rest.Column(i)], "reverse rest pose " + i);
                    Advance(32);
                }
                AssertCase(curAnim == "waving" && overlay.Value.Value == 2,
                    "wake releases directly to the return greeting");
                RemoveVisualOverlays(name => true);
            }
        }

        void CheckHiddenFailureAnnouncements()
        {
            retryStatsAt = DateTime.MaxValue; // Keep the fixture's maintenance polls off disk.
            cfg.Bubbles = "all";
            SendCase("PostToolUseFailure", "hidden", "");
            AssertCase(!IsVisible && HasFailureOverlay() && BaseState() == "running",
                "a live hidden failure leaves a paused overlay");
            SendCase("SessionEnd", "hidden", "");
            Unlock("first_task", true);
            announce.Enqueue("collection");
            AssertCase(BaseState() == "idle" && HasFailureOverlay() && featQueue.Count > 0 && !QuietNow(),
                "idle hidden window still has a paused failure and pending announcements");

            // Only the maintenance poll runs while hidden. Expire speech without advancing animation.
            bubbleUntil = DateTime.MinValue;
            CheckStale(DateTime.Now);
            AssertCase(featQueue.Count == 0 && announce.Count == 1, "paused failure allows the achievement to drain");
            Say("queued notice", 2, 3000);
            AssertCase(bubbleQueue.Count == 1, "important speech queues behind the achievement");
            bubbleUntil = DateTime.MinValue;
            CheckStale(DateTime.Now);
            AssertCase(bubbleQueue.Count == 0 && bubbleText.Text == "queued notice", "hidden poll advances queued speech");
            bubbleUntil = DateTime.MinValue;
            CheckStale(DateTime.Now);
            AssertCase(announce.Count == 0 && bubbleText.Text == "collection", "collection drains on the next free poll");
            bubbleUntil = DateTime.MinValue;
            AssertCase(QuietNow(), "idle hidden window permits upgrades and recovery without an animation tick");
        }

        void CheckFeatPriority()
        {
            clock.Reset();
            cfg.Bubbles = "off"; SyncBubbleMode();
            ResetMotionResult();
            featQueue.Clear();
            announce.Clear();
            SendCase("UserPromptSubmit", "first", "one");
            SendCase("Stop", "first", "one");
            resultSince = -1000;
            AnnounceFeats();
            UpdateActions(0, 0, BaseState());
            AssertCase(featQueue.Any(f => f.Id == "first_task") && !overlay.HasValue &&
                workPose == WorkPose.Celebrate && actionFrame != null,
                "with bubbles off the first completion retains its result at the one-second poll");
            resultSince = -ActiveCelebrationMs();
            AnnounceFeats();
            AssertCase(featQueue.Count == 0 && overlay.Value.Key == "celebrate" && overlays.Count == 0,
                "the achievement flushes after the result");
            FinishOverlay();
            ExpireBubble(); // The forced achievement bubble outlasts the gesture even in "off" mode.
            AnnounceFeats();
            AssertCase(!overlay.HasValue, "no repeated achievement gesture");

            announce.Enqueue("collection");
            ActionResult(true);
            AnnounceFeats();
            AssertCase(announce.Count == 1 && !overlay.HasValue, "failure rally keeps pending announcements");
            ActionResult(false);
            resultSince = -ActiveRallyMs();
            AnnounceFeats();
            AssertCase(celebrateAfterRally && announce.Count == 1 && !overlay.HasValue,
                "deferred success still owns the gap after a rally");
            ResetMotionResult();
            Overlay("waving", 1);
            Overlay("failed", 1);
            AnnounceFeats();
            FinishOverlay();
            AnnounceFeats();
            AssertCase(announce.Count == 1 && overlay.Value.Key == "failed" && overlays.Count == 0,
                "both queued and visible failure gestures defer announcements");
            FinishOverlay();
            AnnounceFeats();
            AssertCase(announce.Count == 0 && overlay.Value.Key == "celebrate",
                "collection gesture flushes once the failure clears");
        }

        void CheckUnsupportedCelebration(PreparedSkin prepared)
        {
            RemoveVisualOverlays(name => true);
            Overlay("celebrate", 1);
            curAnim = "celebrate";
            Overlay("waving", 1);
            Overlay("celebrate", 1);
            Overlay("failed", 1);
            ApplyPreparedSkin(prepared);
            AssertCase(overlay.Value.Key == "celebrate" && overlays.Count == 3,
                "a supported track survives the swap");
            ApplyPreparedSkin(new PreparedSkin { Name = CustomSkin, Frames = prepared.Frames });
            AssertCase(curAnim == "waving" && overlay.Value.Key == "waving" &&
                overlays.Count == 1 && overlays.Peek().Key == "failed" && lastOverlayKey == "failed",
                "skin without celebrate drops active and queued gestures, keeping other overlays in order");
        }

        static void CheckBundledPat(string temp, string assetsDir, string skin)
        {
            string bin = IOPath.GetDirectoryName(IOPath.GetFullPath(assetsDir));
            var pet = new PetWindow(temp);
            try
            {
                Program.AppDir = bin;
                var bitmap = TryLoadValidSheet(ResolveAssetPath(skin, Program.AppDir));
                AssertCase(bitmap != null, "bundled skin opens: " + skin);
                PreparedSkin prepared = PrepareSkin(bitmap, skin, false);
                if (skin != Program.DefaultSprite) CheckBundledLookArtwork(prepared, 130);
                pet.ApplyPreparedSkin(prepared);
                pet.cfg.Spritesheet = skin;
                pet.cfg.RichMotion = true; pet.cfg.LifeEnabled = true; pet.cfg.PatHearts = false;
                pet.cfg.Wander = pet.cfg.Perch = pet.cfg.LookAtCursor = false;
                pet.ShowInTaskbar = pet.ShowActivated = false;
                pet.Left = pet.Top = -10000;
                pet.Show();
                pet.clock.Reset(); pet.lastTickMs = 0;
                // The fixture constructor intentionally does not start production timers.
                // Install an inert real DispatcherTimer to observe policy without scheduling.
                pet.tickTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = IdleTickSpan };
                pet.stats.TodayPats = 0; pet.pokes.Clear();
                pet.CheckBundledLightJump(prepared, skin);
                if (skin == Program.CasualSprite) pet.CheckCelebrationSkinSwitch(prepared);
                pet.CheckWardrobeTrackFallback(prepared);
                pet.CheckWardrobePropTracks(skin);
                pet.curAnim = "look"; pet.looking = true;
                // Direct Advance bypasses TickAt's idle-to-look arbitration.
                pet.UpdateV4Visual(pet.lastTickMs, pet.BaseState(), pet.curAnim);
                AssertCase(!pet.v4IdleEligible && !pet.UsesV4Frame, "layered idle yields to cursor look on " + skin);
                foreach (int direction in new[] { 0, 4, 8, 12, 15, 0, 1 })
                {
                    pet.lookIdx = direction; pet.Advance(0);
                    AssertCase(pet.sprite.Source == pet.frames[9+direction/8,direction%8],
                        "real renderer selects same-skin head turn " + skin + "/" + direction);
                }
                pet.curAnim = "idle"; pet.looking = false; pet.lookIdx = -1;
                Anim pat = pet.V3Track("pat");
                AssertCase(pat != null && pat.Dur.Length == (skin == Program.DefaultSprite ? 12 : 16),
                    "bundled skin has its own complete pat track with extra wardrobe poses: " + skin);
                byte[] p0 = new byte[CellW * CellH * 4], p1 = new byte[p0.Length];
                pet.frames[pat.RowAt(0), pat.Column(0)].CopyPixels(p0, CellW * 4, 0);
                bool anyMotion = false;
                for (int i = 1; i < pat.Dur.Length; i++)
                {
                    pet.frames[pat.RowAt(i), pat.Column(i)].CopyPixels(p1, CellW * 4, 0);
                    if (!p0.SequenceEqual(p1)) anyMotion = true;
                }
                AssertCase(anyMotion, "pat must not be repeated neutral bitmap: " + skin);
                pet.CheckResultPats(skin);
                long xp = pet.stats.Xp, pats = pet.stats.Pats;
                pet.OnEnter(null, null);
                pet.OnClick();
                pet.TickAt(33, DateTime.Today.AddHours(12));
                AssertCase(pet.curAnim == "pat" && pet.frameIdx == 0 &&
                    pet.sprite.Source == pet.frames[pat.Row, 0] && pet.actionBody.Matrix.IsIdentity &&
                    pet.stats.Xp == xp + Growth.XpPat && pet.stats.Pats == pats + 1 &&
                    pet.lifePatEnd == 0,
                    "real click immediately shows same-skin pat with hearts off and one XP award: " + skin);
                pet.RemoveVisualOverlays(name => true);
                pet.CheckPerchedPat(skin, pat);
                pet.cfg.RichMotion = false;
                pet.OnClick();
                pet.TickAt(66, DateTime.Today.AddHours(12));
                Anim simple = pet.ActiveAnimation("jumping");
                AssertCase(pet.curAnim == "jumping" && !pet.squashOn &&
                    pet.sprite.Source == pet.frames[simple.RowAt(0), simple.Column(0)],
                    "rich-motion disabled click still shows authored hop without extra squash: " + skin);
                pet.frames[simple.RowAt(0), simple.Column(0)].CopyPixels(p0, CellW * 4, 0);
                bool simpleMotion = false;
                for (int i = 1; i < simple.Dur.Length; i++)
                {
                    pet.frames[simple.RowAt(i), simple.Column(i)].CopyPixels(p1, CellW * 4, 0);
                    if (!p0.SequenceEqual(p1)) simpleMotion = true;
                }
                AssertCase(simpleMotion, "simple reaction is not a static pose: " + skin);
            }
            finally { pet.CloseFloats(); if (!pet.isClosed) pet.Close(); Program.AppDir = Program.DataDir = temp; }
        }

        static void CheckMotionRelease(string temp)
        {
            string dir = IOPath.Combine(temp, "motion"), art = IOPath.Combine(dir, "assets");
            Directory.CreateDirectory(art);
            try
            {
                WriteMotionFixture(art, CustomSkin, 11, 1);
                WriteMotionFixture(art, Program.CasualSprite, 11, 30);
                WriteMotionFixture(art, "firefly-casual-rig.png", 2, 31);
                WriteMotionFixture(art, Program.MilitarySprite, 11, 60);
                WriteMotionFixture(art, "firefly-military-rig.png", 2, 61);
                WriteMotionFixture(art, Program.DefaultSprite, 16, 10);
                WriteMotionFixture(art, "firefly-classic-rig.png", 2, 150);
                WriteMotionFixture(art, "firefly-classic-transitions.png", 3, 170);
                WriteMotionFixture(art, "firefly-classic-moments.png", 2, 200);
                WriteMotionFixture(art, "firefly-classic-work-transitions.png", 2, 220);
                foreach (string name in new[] { "broken.png", "Z-last.png", "firefly-spritesheet.png",
                    "firefly-motion-v3.png", "firefly-v3-casual-rig.png" })
                    File.WriteAllBytes(IOPath.Combine(art, name), new byte[] { 1, 2, 3 });
                var pet = new PetWindow(dir);
                try
                {
                    pet.CheckSkinPreparation();
                    new PetWindow(dir).CheckPausedAwayGreeting(pet.frames);
                    pet.ShowInTaskbar = pet.ShowActivated = false;
                    pet.Left = pet.Top = -10000;
                    pet.Show();
                    pet.CheckMotionSequences();
                    var current = pet.frames;
                    string saved = File.ReadAllText(pet.configFile);
                    AssertCase(pet.SwitchSkin(CustomSkin), "queue a choice just before closing");
                    pet.Close();
                    pet.WaitForSkinLoad();
                    AssertCase(pet.isClosed && pet.frames == current && File.ReadAllText(pet.configFile) == saved &&
                        !pet.SwitchSkin(Program.DefaultSprite), "closed window ignores queued and new switches");
                }
                finally { pet.CloseFloats(); if (!pet.isClosed) pet.Close(); }
            }
            finally
            {
                Program.AppDir = Program.DataDir = temp;
                foreach (string file in Directory.GetFiles(art)) File.Delete(file);
                Directory.Delete(art);
                foreach (string file in Directory.GetFiles(dir)) File.Delete(file);
                Directory.Delete(dir);
            }
        }

        void CheckRelease()
        {
            CheckV4();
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
            File.WriteAllText(configFile, "{\"PetName\":\"保留名字\",\"CustomKey\":42,\"Spritesheet\":\"firefly-spritesheet.png\"}");
            cfg.HasPos = true; cfg.Left = 123;
            SaveConfig();
            string saved = File.ReadAllText(configFile);
            AssertCase(saved.Contains("保留名字") && saved.Contains("CustomKey") && Json.Load<Config>(configFile).Left == 123 &&
                saved.Contains("\"firefly-classic.png\""), "position merge migrates the old sprite and retains external settings");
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
            CheckGestureTiming();
            CheckWorkMotion();
            CheckPatHearts();
            CheckExpandedMotionRows();
            CheckV3MotionRouting();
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

        void CheckGestureTiming()
        {
            Anim idle = Anims["idle"], waving = Anims["waving"];
            AssertCase(Enumerable.Range(0, idle.Dur.Length).Select(i => idle.Column(i)).SequenceEqual(
                new[] { 0, 1, 2, 3, 2, 4, 5 }), "blink reopens through half-open pose");
            AssertCase(IsIdleHoldFrame(0) && IsIdleHoldFrame(6) && !IsIdleHoldFrame(2) && !IsIdleHoldFrame(4),
                "only neutral holds can reduce idle refresh");
            AssertCase(waving.Dur.Sum() == WaveMs && FrameColumnAt(waving, 270) == 2 &&
                FrameColumnAt(waving, 540) == 1 && FrameColumnAt(waving, 690) == 3,
                "wave smile and independent release pose");
            AssertCase(CelebrateEnds.Last() == CelebrateMs && RallyEnds.Last() == RallyMs &&
                CelebrateCells.Length == CelebrateEnds.Length, "choreography completes on its declared deadline");
            for (int i = 0; i < CelebrateEnds.Length; i++)
            {
                double first = i == 0 ? 0 : CelebrateEnds[i - 1];
                AssertCase(CelebrationCell(first, false) == CelebrateCells[i] &&
                    CelebrationCell(CelebrateEnds[i] - 0.01, false) == CelebrateCells[i],
                    "celebration includes each pose " + i);
            }
            AssertCase(CelebrationCell(315, false) == 34 && CelebrationCell(900, false) == 26 &&
                CelebrationCell(315, true) / 8 == 3 && CelebrationCell(900, true) == 26,
                "real jump apex and happy greeting, seated greeting never jumps");
            AssertCase(CelebrationLift(0) == 0 && CelebrationLift(315) == 6 &&
                CelebrationLift(510) == 0 && LandingAccent(510) == 0 &&
                Math.Abs(LandingAccent(580) - 1) < 0.00001 && LandingAccent(650) == 0,
                "jump settles at original ground");
            AssertCase(IdleGlanceCell(0, true) == 0 && IdleGlanceCell(400, true) == 74 &&
                IdleGlanceCell(400, false) == 86 && IdleGlanceCell(IdleGlanceMs, false) == 0,
                "occasional gaze returns to neutral in both directions");

            var savedFrames = frames;
            var savedSource = sprite.Source;
            var savedShown = shown;
            var savedTimer = tickTimer;
            var savedOverlay = overlay;
            var savedActionFrame = actionFrame;
            string savedAnim = curAnim;
            int savedIndex = frameIdx;
            double savedElapsed = frameElapsed, savedDur = curFrameDur, savedIdle = lastIdleSeconds;
            bool savedRich = cfg.RichMotion;
            try
            {
                // 用独立的 1×1 位图验证真实 Advance/SetFrame，完全不接触用户皮肤文件。
                frames = new BitmapSource[11, 8];
                for (int r = 0; r < 11; r++)
                    for (int c = 0; c < 8; c++)
                        frames[r, c] = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32,
                            null, new byte[] { (byte)r, (byte)c, 0, 255 }, 4);
                actionFrame = null;
                cfg.RichMotion = false;
                overlay = null;
                curAnim = "idle"; frameIdx = 0; curFrameDur = 1900; frameElapsed = 1890;
                lastIdleSeconds = 0;
                tickTimer = new System.Windows.Threading.DispatcherTimer { Interval = IdleTickSpan };
                Advance(120);
                AssertCase(frameIdx == 1 && frameElapsed == 0 && tickTimer.Interval == ActiveTickSpan &&
                    sprite.Source == frames[0, 1], "slow tick wakes before short eye poses");
                Advance(180); Advance(85); Advance(105);
                AssertCase(frameIdx == 4 && sprite.Source == frames[0, 2], "half-open recovery displays mapped cell");
                cfg.RichMotion = true;
                double sy = spriteH / CellH;
                for (int ms = 0; ms <= CelebrateMs; ms += 17)
                {
                    DrawActionPose(WorkPose.Celebrate, ms, false, false, 0, sy);
                    AssertCase(actionBody.Matrix.M11 >= 1 && actionBody.Matrix.M11 <= 1.023 &&
                        actionBody.Matrix.M22 >= 0.969 && actionBody.Matrix.M22 <= 1 &&
                        actionBody.Matrix.M12 == 0 && actionBody.Matrix.M21 == 0,
                        "celebration never flips or tilts body " + ms);
                    AssertCase(actionFrame == frames[CelebrationCell(ms, false) / 8, CelebrationCell(ms, false) % 8],
                        "actual celebration frame " + ms);
                }
                for (int ms = 0; ms < RallyMs; ms += 17)
                {
                    DrawActionPose(WorkPose.Rally, ms, false, false, 0, sy);
                    AssertCase(actionFrame == frames[5, ChoreographyCell(null, RallyEnds, ms)],
                        "actual full recovery frame " + ms);
                }
                overlay = new KeyValuePair<string, int>("waving", 1);
                actionFrame = null;
                DrawActionPose(WorkPose.Celebrate, 300, false, false, 0, sy);
                AssertCase(actionFrame == null && actionBody.Matrix.IsIdentity,
                    "celebration does not overwrite a different overlay");
            }
            finally
            {
                frames = savedFrames; sprite.Source = savedSource; shown = savedShown; tickTimer = savedTimer;
                overlay = savedOverlay; actionFrame = savedActionFrame; curAnim = savedAnim;
                frameIdx = savedIndex; frameElapsed = savedElapsed; curFrameDur = savedDur; lastIdleSeconds = savedIdle;
                cfg.RichMotion = savedRich;
                ResetIdleGlance();
            }
        }

        void CheckExpandedMotionRows()
        {
            var savedFrames = frames;
            var savedOverlay = overlay;
            var savedQueue = overlays.ToArray();
            var savedLast = lastOverlayKey;
            string savedAnim = curAnim;
            int savedIndex = frameIdx;
            double savedElapsed = frameElapsed, savedDur = curFrameDur;
            bool savedLoaded = loadedMotionV2, savedJump = motionV2Jump, savedWave = motionV2Wave, savedCelebrate = motionV2Celebrate;
            try
            {
                var pixels = new byte[CellW * CellH * 4];
                for (int x = 0; x < 12; x++) pixels[(48 * CellW + x) * 4 + 3] = 255;
                var ink = BitmapSource.Create(CellW, CellH, 96, 96, PixelFormats.Pbgra32, null, pixels, CellW * 4);
                var empty = BitmapSource.Create(CellW, CellH, 96, 96, PixelFormats.Pbgra32, null,
                    new byte[pixels.Length], CellW * 4);
                ink.Freeze(); empty.Freeze();
                var expanded = new BitmapSource[15, 8];
                for (int r = 0; r < 15; r++)
                    for (int c = 0; c < 8; c++)
                        expanded[r, c] = r == MotionJumpRow || r == MotionWaveRow ? ink : empty;

                ConfigureMotionRows("older-custom-skin.png", expanded);
                AssertCase(!motionV2Jump && !motionV2Wave && ActiveAnimation("jumping").Row == 4,
                    "unrelated old custom skin cannot opt into extended motion by size alone");
                ConfigureMotionRows(MotionV2Skin, new BitmapSource[12, 8]);
                AssertCase(!motionV2Jump && !motionV2Wave && ActiveAnimation("waving").Row == 3,
                    "11/12-row fallback remains compatible");
                ConfigureMotionRows(MotionV2Skin, expanded);
                frames = expanded;
                AssertCase(motionV2Jump && motionV2Wave && !motionV2Celebrate &&
                    ActiveAnimation("jumping").Row == MotionJumpRow && ActiveAnimation("waving").Row == MotionWaveRow,
                    "only complete named extension rows are selected");
                AssertCase(MotionJumpAnim.Dur.Sum() == MotionJumpMs && MotionWaveAnim.Dur.Sum() == MotionWaveMs &&
                    MotionCelebrateAnim.Dur.Sum() == MotionCelebrateMs && ActiveCelebrationMs() == MotionJumpMs + MotionWaveMs &&
                    ActiveCelebrationCell(MotionJumpMs - 1, false) == MotionJumpRow * 8 + 7 &&
                    ActiveCelebrationCell(MotionJumpMs, false) == MotionWaveRow * 8 &&
                    ActiveCelebrationCell(ActiveCelebrationMs() - 1, false) == MotionWaveRow * 8 + 7,
                    "jump recovery transitions exactly into dedicated wave cells");
                for (int ms = 0; ms < ActiveCelebrationMs(); ms += 33)
                    AssertCase(ActiveCelebrationCell(ms, true) / 8 == MotionWaveRow,
                        "expanded seated reaction never uses airborne frames " + ms);

                for (int c = 0; c < 8; c++) expanded[MotionCelebrateRow, c] = ink;
                ConfigureMotionRows(MotionV2Skin, expanded);
                AssertCase(motionV2Celebrate && ActiveCelebrationMs() == MotionJumpMs + MotionCelebrateMs &&
                    ActiveCelebrationCell(MotionJumpMs - 1, false) == MotionJumpRow * 8 + 7 &&
                    ActiveCelebrationCell(MotionJumpMs, false) == MotionCelebrateRow * 8 &&
                    ActiveCelebrationCell(ActiveCelebrationMs() - 1, false) == MotionCelebrateRow * 8 + 7 &&
                    ActiveCelebrationCell(MotionJumpMs, true) / 8 == MotionWaveRow,
                    "dedicated celebration takes over after jump; seated reaction stays on wave");

                // 模拟独立的授权招手到达，过时跳跃必须立即让位。其它动作照原队列。
                overlay = new KeyValuePair<string, int>("jumping", 1);
                overlays.Clear();
                overlays.Enqueue(new KeyValuePair<string, int>("waving", 1));
                overlays.Enqueue(new KeyValuePair<string, int>("jumping", 1));
                overlays.Enqueue(new KeyValuePair<string, int>("failed", 1));
                curAnim = "jumping"; frameIdx = 7; frameElapsed = 60; curFrameDur = 100;
                InterruptExpandedJumpForWait();
                AssertCase(overlay.HasValue && overlay.Value.Key == "waving" && overlays.Count == 1 &&
                    overlays.Peek().Key == "failed" && frameIdx == 0 && frameElapsed == 0 && curFrameDur == 0,
                    "new authorization interrupts obsolete jump, preserves other overlays");

                expanded[MotionJumpRow, 7] = empty;
                ConfigureMotionRows(MotionV2Skin, expanded);
                AssertCase(!motionV2Jump && motionV2Wave && motionV2Celebrate && ActiveAnimation("jumping").Row == 4,
                    "partially empty extension only disables its own track");
                frameIdx = 7; frameElapsed = 90; curFrameDur = 120;
                ConfigureMotionRows(CustomSkin, new BitmapSource[11, 8]);
                AssertCase(!motionV2Jump && !motionV2Wave && !motionV2Celebrate && frameIdx == 0 && frameElapsed == 0 &&
                    curFrameDur == 0 && ActiveAnimation("jumping").Dur.Length == 5,
                    "hot switching cannot retain an out-of-range extended frame");
            }
            finally
            {
                frames = savedFrames; overlay = savedOverlay;
                overlays.Clear(); foreach (var o in savedQueue) overlays.Enqueue(o);
                lastOverlayKey = savedLast; curAnim = savedAnim; frameIdx = savedIndex;
                frameElapsed = savedElapsed; curFrameDur = savedDur;
                loadedMotionV2 = savedLoaded; motionV2Jump = savedJump; motionV2Wave = savedWave; motionV2Celebrate = savedCelebrate;
            }
        }

        void CheckV3MotionRouting()
        {
            var savedFrames = frames; var savedOverlay = overlay; var savedQueue = overlays.ToArray();
            var savedAction = actionFrame; var savedSheet = actionSheetKey;
            var savedTracks = v3Tracks.ToArray();
            string savedAnim = curAnim, savedSkin = cfg.Spritesheet, savedLast = lastOverlayKey;
            int savedIndex = frameIdx; double savedElapsed = frameElapsed, savedDur = curFrameDur;
            bool savedV2 = loadedMotionV2, savedJump = motionV2Jump, savedWave = motionV2Wave,
                savedCelebrate = motionV2Celebrate, savedV3 = loadedMotionV3, savedWardrobe = wardrobeV3, savedCasual = casualV3;
            bool savedRunning = workRunning, savedQueued = celebrateAfterRally, savedIdea = celebrateWithIdea;
            WorkPose savedResult = resultPose, savedNext = nextWork, savedPose = workPose;
            double savedResultSince = resultSince, savedReady = readyUntil, savedTool = toolUntil;
            long xp = stats.Xp;
            try
            {
                var pixels = new byte[CellW * CellH * 4];
                for (int x = 0; x < 12; x++) pixels[(48 * CellW + x) * 4 + 3] = 255;
                var ink = BitmapSource.Create(CellW, CellH, 96, 96, PixelFormats.Pbgra32, null, pixels, CellW * 4);
                pixels[(48 * CellW + 1) * 4] = 42;
                var second = BitmapSource.Create(CellW, CellH, 96, 96, PixelFormats.Pbgra32, null, pixels, CellW * 4);
                ink.Freeze(); second.Freeze();
                var atlas = new BitmapSource[45, 8];
                var counts = new Dictionary<string, int> { { "think", 12 }, { "read", 12 }, { "type", 12 },
                    { "approval", 12 }, { "fail", 12 }, { "pat", 12 }, { "rest", 12 }, { "play", 12 },
                    { "subagent", 12 }, { "jump", 16 }, { "run-right", 12 }, { "run-left", 12 }, { "idle", 8 } };
                foreach (var item in counts)
                {
                    int row = MotionV3FirstRow + 2 * Array.IndexOf(MotionV3Tracks, item.Key);
                    for (int i = 0; i < item.Value; i++) atlas[row + i / 8, i % 8] = i == 8 ? second : ink;
                }
                ConfigureMotionRows("unrelated-custom.png", atlas);
                AssertCase(v3Tracks.Count == 0 && ActiveAnimation("jumping").Dur.Length == 5,
                    "unrelated skin cannot activate optional tracks");
                ConfigureMotionRows(Program.DefaultSprite, atlas); frames = atlas; cfg.Spritesheet = Program.DefaultSprite;
                AssertCase(v3Tracks.Count == counts.Count && ActiveAnimation("jumping").Dur.Length == 16 &&
                    ActiveAnimation("running-right").Row == V3Track("run-right").Row &&
                    ActiveAnimation("running-left").Row == V3Track("run-left").Row &&
                    ActiveAnimation("running-right").Dur.Length == 12 &&
                    ActiveAnimation("running-right").TotalMs == 720 &&
                    ActiveAnimation("running-right").RowAt(8) == V3Track("run-right").Row + 1 &&
                    ActiveAnimation("running-left").Dur.Length == 12 &&
                    ActiveAnimation("running-left").RowAt(8) == V3Track("run-left").Row + 1 &&
                    ActiveAnimation("jumping").RowAt(8) == ActiveAnimation("jumping").Row + 1 &&
                    ActiveAnimation("jumping").Column(8) == 0, "classic 16-frame and directional tracks map across rows");
                Anim read = V3Track("read"), type = V3Track("type"), think = V3Track("think"), approval = V3Track("approval");
                AssertCase(FrameCellAt(read, TrackRangeMs(read, 0, 7)) == (read.Row + 1) * 8,
                    "12-frame work track reaches second row");
                overlay = null; overlays.Clear();
                DrawActionPose(WorkPose.Read, TrackRangeMs(read, 0, 7), false, false, 0, spriteH / CellH);
                AssertCase(actionFrame == second && book.Visibility == Visibility.Hidden && actionBody.Matrix.IsIdentity,
                    "actual reading uses drawn page frame and does not double-render book");
                DrawActionPose(WorkPose.Type, TrackRangeMs(type, 0, 7), false, false, 0, spriteH / CellH);
                AssertCase(actionFrame == second && keyboard.Visibility == Visibility.Hidden && actionBody.Matrix.IsIdentity,
                    "actual typing uses drawn terminal and keeps body stable");
                int activeThink = TrackRangeStep(think, 3, 7, 100000, true);
                AssertCase(activeThink >= 3 && activeThink <= 7, "active thought never uses reserved idea-success frames");
                celebrateWithIdea = true;
                AssertCase(ThinkExitMs() == TrackRangeMs(think, 8, 11) &&
                    ActiveCelebrationCell(0, false) == think.CellAt(8),
                    "actual result can use thought exit before jump");
                AssertCase(ChooseAction(0, "waiting") == WorkPose.Approval && !celebrateWithIdea &&
                    ChooseAction(1, "running") != WorkPose.Approval, "real waiting only selects approval pose");
                DrawActionPose(WorkPose.Approval, TrackRangeMs(approval, 0, 7), false, false, 0, spriteH / CellH);
                AssertCase(actionFrame == second && actionBody.Matrix.IsIdentity, "actual approval uses independent 12-frame track");
                overlay = new KeyValuePair<string, int>("play", 1);
                overlays.Enqueue(new KeyValuePair<string, int>("pat", 1));
                overlays.Enqueue(new KeyValuePair<string, int>("waving", 1));
                InterruptExpandedJumpForWait();
                AssertCase(overlay.HasValue && overlay.Value.Key == "waving" && overlays.Count == 0 &&
                    stats.Xp == xp, "waiting cancels cosmetic plays without touching XP");
                var savedSessions = sessions.ToArray();
                sessions.Clear();
                try
                {
                    overlay = new KeyValuePair<string, int>("subagent", 1);
                    overlays.Enqueue(new KeyValuePair<string, int>("play", 1));
                    InterruptV3CosmeticsForResult();
                    AssertCase(!overlay.HasValue && overlays.Count == 0 && stats.Xp == xp,
                        "definitive result preempts pending cosmetic tracks");
                }
                finally { foreach (var item in savedSessions) sessions.Add(item.Key, item.Value); }
                Anim rest = V3Track("rest");
                overlay = null; curAnim = "rest"; frameIdx = rest.Dur.Length - 1;
                frameElapsed = 0; curFrameDur = 50; actionFrame = null; Advance(1000);
                AssertCase(frameIdx == rest.Dur.Length - 1, "away-rest holds final sleep instead of repeating entry");
                ConfigureMotionRows(Program.CasualSprite, atlas);
                rest = V3Track("rest");
                AssertCase(wardrobeV3 && casualV3 && RestHoldStep(rest) == 7 && HasV3Track("wake") &&
                    ActiveAnimation("wake").Row == rest.Row + 1, "casual sleep holds asleep then separate once-only wake tail");
                double sy = spriteH / CellH;
                foreach (string key in new[] { "pat", "play", "subagent", "wake" })
                {
                    overlay = new KeyValuePair<string, int>(key, 1);
                    DrawActionPose(WorkPose.Rest, 0, true, false, 1, sy);
                    AssertCase(Math.Abs(203 * sy + actionBody.Matrix.OffsetY - SeatPivot * sy) < 0.001,
                        "standing overlay stays on the window edge: " + key);
                    DrawActionPose(WorkPose.Rest, 0, true, true, 1, sy);
                    AssertCase(actionBody.Matrix.IsIdentity, "custom seat keeps its own alignment: " + key);
                }
                overlay = null;
                int readRow = MotionV3FirstRow + 2 * Array.IndexOf(MotionV3Tracks, "read");
                atlas[readRow, 3] = null;
                ConfigureMotionRows(Program.MilitarySprite, atlas); cfg.Spritesheet = Program.MilitarySprite;
                AssertCase(!HasV3Track("read") && WorkTrackForPose(WorkPose.Read) == V3Track("think") &&
                    !HasV3Track("wake"), "malformed track rejected independently, wardrobe read shares only its own think");
                ConfigureMotionRows(CustomSkin, new BitmapSource[11, 8]);
                AssertCase(v3Tracks.Count == 0 && !wardrobeV3 && frameIdx == 0 && ActiveAnimation("jumping").Row == 4 &&
                    stats.Xp == xp, "an 11-row custom skin clears tracks and preserves statistics");
            }
            finally
            {
                frames = savedFrames; overlay = savedOverlay; overlays.Clear(); foreach (var o in savedQueue) overlays.Enqueue(o);
                curAnim = savedAnim; cfg.Spritesheet = savedSkin; lastOverlayKey = savedLast; frameIdx = savedIndex;
                frameElapsed = savedElapsed; curFrameDur = savedDur; actionFrame = savedAction; actionSheetKey = savedSheet;
                v3Tracks.Clear(); foreach (var kv in savedTracks) v3Tracks.Add(kv.Key, kv.Value);
                loadedMotionV2 = savedV2; motionV2Jump = savedJump; motionV2Wave = savedWave; motionV2Celebrate = savedCelebrate;
                loadedMotionV3 = savedV3; wardrobeV3 = savedWardrobe; casualV3 = savedCasual;
                workRunning = savedRunning; celebrateAfterRally = savedQueued; celebrateWithIdea = savedIdea;
                resultPose = savedResult; nextWork = savedNext; workPose = savedPose;
                resultSince = savedResultSince; readyUntil = savedReady; toolUntil = savedTool;
            }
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
                    DrawActionPose(WorkPose.Celebrate, 270, sitting, custom, 1, sy);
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

        static RenderTargetBitmap RenderHitSurface(Grid surface)
        {
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(surface.ActualWidth),
                (int)Math.Ceiling(surface.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(surface);
            bitmap.Freeze();
            return bitmap;
        }

        static bool PaintedAt(BitmapSource surface, Point p)
        {
            var pixel = new byte[4];
            surface.CopyPixels(new Int32Rect((int)p.X, (int)p.Y, 1, 1), pixel, 4, 0);
            return pixel[3] != 0;
        }

        void CheckSceneryMargin(Point margin)
        {
            // The level-gated night glow belongs to the front window. The rear
            // palette depends on the action, so exercise both washes at every hour.
            int savedHour = Program.TestHour;
            try
            {
                for (int hour = 0; hour < 24; hour++)
                {
                    Program.TestHour = hour;
                    UpdateGlow(new DateTime(2026, 1, 1, hour, 0, 0), 250);
                    AssertCase(nightGlow.Visibility == Visibility.Collapsed && !PaintedAt(RenderHitSurface(root), margin),
                        "level-one sprite margin stays transparent at hour " + hour + ", scale " + scale);
                    foreach (var kind in new[] { AtmosphereKind.Focus, AtmosphereKind.Dream })
                    {
                        RenderAtmosphere(kind, 0, 1);
                        RenderAtmosphere(kind, 2700, 1); // minimum of the 3600 ms pulse
                        atmosphereRoot.UpdateLayout();
                        AssertCase(PaintedAt(RenderHitSurface(atmosphereRoot), margin),
                            "rear wash must paint the sprite margin at hour " + hour + ", " + kind + ", scale " + scale);
                    }
                }
            }
            finally { Program.TestHour = savedHour; }
        }

        void CheckSceneryClicks()
        {
            // A central opaque sprite with a wide transparent margin inside the wash.
            var pixels = new byte[CellW * CellH * 4];
            for (int y = 64; y < 144; y++)
                for (int x = 64; x < 128; x++) pixels[(y * CellW + x) * 4 + 3] = 255;
            var image = BitmapSource.Create(CellW, CellH, 96, 96, PixelFormats.Pbgra32, null, pixels, CellW * 4);
            image.Freeze();
            sprite.Source = image;
            bubbleText.Text = "Approve";
            SetBubbleAlpha(1);
            chipText.Text = "2";
            chip.Background = ChipNormalBg;
            chip.Visibility = Visibility.Visible;
            foreach (double size in new[] { .7, 1.25 })
            {
                ApplyScale(size, false);
                UpdateLayout();
                RenderAtmosphere(AtmosphereKind.Focus, 0, 1);
                // Drain pending native resize and WPF layout work for both HWNDs
                // before comparing pixels at the same client coordinates.
                Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    UpdateLayout();
                    atmosphereWindow.UpdateLayout();
                }));
                AssertCase(atmosphereWindow.IsVisible &&
                    Math.Abs(root.ActualWidth - atmosphereRoot.ActualWidth) <= 1 &&
                    Math.Abs(root.ActualHeight - atmosphereRoot.ActualHeight) <= 1,
                    "scene and pet have matching client sizes at scale " + size);
                const int transparent = 0x20, layered = 0x80000;
                int sceneStyle = GetWindowLong(new System.Windows.Interop.WindowInteropHelper(atmosphereWindow).Handle, GWL_EXSTYLE);
                int petStyle = GetWindowLong(new System.Windows.Interop.WindowInteropHelper(this).Handle, GWL_EXSTYLE);
                AssertCase((sceneStyle & (layered | transparent)) == (layered | transparent) &&
                    (petStyle & (layered | transparent)) == layered,
                    "only the separate native scenery surface passes clicks through to other applications");
                var front = RenderHitSurface(root);
                Point margin = sprite.TranslatePoint(new Point(spriteW * .2, spriteH * .5), root);
                Point center = sprite.TranslatePoint(new Point(spriteW * .5, spriteH * .5), root);
                AssertCase(PaintedAt(RenderHitSurface(atmosphereRoot), margin), "initial focus wash paints the margin at scale " + size);
                AssertCase(!PaintedAt(front, margin), "interactive HWND must stay transparent at the sprite margin at scale " + size);
                CheckSceneryMargin(margin);
                AssertCase(PaintedAt(front, center) && root.InputHitTest(center) == sprite && sprite.ContextMenu != null,
                    "painted sprite pixels retain mouse, capture and context-menu routing");
                foreach (FrameworkElement item in new FrameworkElement[] { bubble, badge, chip })
                {
                    Point point = item.TranslatePoint(new Point(item.ActualWidth / 2, item.ActualHeight / 2), root);
                    var hit = root.InputHitTest(point) as DependencyObject;
                    AssertCase(PaintedAt(front, point) && hit != null && (hit == item || item.IsAncestorOf(hit)),
                        "speech and session controls stay interactive on the front HWND");
                }
            }
            Hide();
            AssertCase(!atmosphereWindow.IsVisible, "hiding the pet hides its scenery immediately");
            Show();
            SetBubbleAlpha(0);
        }

        void CheckAtmosphere()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            ShowInTaskbar = ShowActivated = false;
            Left = Top = -10000;
            Show();
            try
            {
                AssertCase(new Config().AtmosphereEffects, "old/default config has subtle atmosphere enabled");
                AssertCase(!root.IsAncestorOf(atmosphereLayer) && atmosphereRoot.IsAncestorOf(atmosphereLayer) &&
                    !atmosphereLayer.IsHitTestVisible && atmosphereLayer.Background == null &&
                    atmosphereLayer.Children.Count == 18 && atmosphereLayer.Opacity == 1,
                    "transparent noninteractive scenery behind character, eighteen pooled shapes");
                cfg.RichMotion = cfg.AtmosphereEffects = true;
                CheckSceneryClicks();
                double strength;
                AssertCase(ChooseAtmosphere(0, "running", out strength) == AtmosphereKind.Off,
                    "passive running permission check does not display approval");
                AssertCase(ChooseAtmosphere(0, "waiting", out strength) == AtmosphereKind.Approval,
                    "real waiting shows explicit subtle approval cue");
                actionVisible = true;
                workPose = WorkPose.Think;
                AssertCase(ChooseAtmosphere(0, "running", out strength) == AtmosphereKind.Focus,
                    "actual thinking shows focus cue");
                workPose = resultPose = WorkPose.Celebrate;
                resultSince = 0; celebrationDurationMs = 1400;
                AssertCase(ChooseAtmosphere(325, "idle", out strength) == AtmosphereKind.Success && strength > .99,
                    "success scenery peaks at authored jump midpoint");
                AssertCase(ChooseAtmosphere(651, "idle", out strength) == AtmosphereKind.Off,
                    "no lingering second gesture or background after standing hop");
                AssertCase(ChooseAtmosphere(325, "waiting", out strength) == AtmosphereKind.Approval,
                    "genuine approval takes priority over stale success scenery");
                resultPose = WorkPose.Rest; actionVisible = false;
                curAnim = "rest"; lifeNapping = true;
                AssertCase(ChooseAtmosphere(1000, "idle", out strength) == AtmosphereKind.Dream,
                    "quiet sleeping pose selected separately");
                lifeNapping = false;
                curAnim = "idle"; dragging = true;
                AssertCase(ChooseAtmosphere(1000, "waiting", out strength) == AtmosphereKind.Off,
                    "no scenery during physical drag");
                dragging = false;
                cfg.AtmosphereEffects = false;
                UpdateAtmosphere(2000, "waiting");
                AssertCase(atmosphereLayer.Visibility == Visibility.Hidden, "toggle suppresses background only");
                cfg.AtmosphereEffects = true;
                focusUntilUtc = DateTime.UtcNow.AddMinutes(1);
                AssertCase(ChooseAtmosphere(2000, "waiting", out strength) == AtmosphereKind.Off,
                    "focus mode suppresses purely decorative approval ambience");
                focusUntilUtc = DateTime.MinValue;
                var original = atmosphereLayer.Children.Cast<UIElement>().ToArray();
                for (int i = 0; i < 240; i++)
                    RenderAtmosphere((AtmosphereKind)(1+i%8), i*20, .85);
                AssertCase(atmosphereLayer.Children.Cast<UIElement>().SequenceEqual(original) &&
                    atmosphereLayer.Children.Cast<System.Windows.Shapes.Shape>().All(e => e.Opacity == 1 &&
                        (e.Fill == null || e.Fill.IsFrozen) && (e.Stroke == null || e.Stroke.IsFrozen)),
                    "repeated updates allocate no new shapes or mutable brushes and never alpha-blend element opacity");
                ApplyScale(1.25, false);
                AssertCase(Math.Abs(atmosphereUnits.Matrix.M11 - spriteW/CellW) < .0001 &&
                    Math.Abs(atmosphereUnits.Matrix.OffsetY + spriteH/2) < .0001,
                    "atmosphere remains native-space registered on size change");
            }
            finally { Close(); }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            string temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ff-check-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                if (args.Length > 0)
                {
                    new PetWindow(temp).CheckBundledClassicIdle(args[0]);
                    CheckBundledClassicWork(temp, args[0]);
                    foreach (string skin in Program.BuiltInSprites)
                    {
                        CheckBundledPat(temp, args[0], skin);
                        CheckBundledMotion48(temp, args[0], skin);
                    }
                }
                CheckMotionRelease(temp);
                new PetWindow(temp).CheckAtmosphere();
                var w = new PetWindow(temp);
                w.CheckRelease();
                new PetWindow(temp).CheckHiddenFailureAnnouncements();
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
