// 桌宠物理与交互：多屏高 DPI 坐标、散步、鼠标拖拽、连戳躲避、抛掷滑行与窗口停靠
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
        double ReadCachedDipX() { return Interlocked.CompareExchange(ref cachedDipScaleX, 0, 0); }
        double ReadCachedDipY() { return Interlocked.CompareExchange(ref cachedDipScaleY, 0, 0); }

        void RefreshDipScale()
        {
            var src = PresentationSource.FromVisual(this);
            if (src != null && src.CompositionTarget != null)
            {
                var m = src.CompositionTarget.TransformFromDevice;
                bool ok = false;
                if (m.M11 > 0 && !double.IsNaN(m.M11) && !double.IsInfinity(m.M11))
                {
                    Interlocked.Exchange(ref cachedDipScaleX, m.M11);
                    ok = true;
                }
                if (m.M22 > 0 && !double.IsNaN(m.M22) && !double.IsInfinity(m.M22))
                    Interlocked.Exchange(ref cachedDipScaleY, m.M22);
                if (ok) return;
            }
            IntPtr hdc = GetDC(IntPtr.Zero);
            if (hdc != IntPtr.Zero)
            {
                try
                {
                    int dpiX = GetDeviceCaps(hdc, LOGPIXELSX);
                    int dpiY = GetDeviceCaps(hdc, LOGPIXELSY);
                    if (dpiX > 0) Interlocked.Exchange(ref cachedDipScaleX, 96.0 / dpiX);
                    if (dpiY > 0) Interlocked.Exchange(ref cachedDipScaleY, 96.0 / dpiY);
                }
                finally { ReleaseDC(IntPtr.Zero, hdc); }
            }
        }

        Point CursorDip()
        {
            POINT p;
            GetCursorPos(out p);
            double kx = ReadCachedDipX();
            if (kx <= 0) { RefreshDipScale(); kx = ReadCachedDipX(); }
            double ky = ReadCachedDipY();
            if (kx <= 0) kx = 1;
            if (ky <= 0) ky = kx;
            return new Point(p.X * kx, p.Y * ky);
        }

        bool ShouldRestAway(string baseState)
        {
            return baseState == "idle" && away && cfg.RichMotion && cfg.LifeEnabled && !perched &&
                !lifeNapping && !lifePeeking && HasV3Track("rest");
        }

        // A live HWND rounds Left to device pixels. Continue from the requested
        // DIP position only while the window is still where this walk put it.
        double walkDipLeft, walkRenderedLeft = double.NaN;

        void UpdateWander(DateTime t, double dt, string baseState)
        {
            if (!walking || perched || perchReturning) walkRenderedLeft = double.NaN;
            if (perched || perchReturning) return; // 跳跃和停靠期间不能散步或保存途中坐标
            bool free = dodging || ballOn;
            bool allowed = free ? !dragging && !throwing
                : cfg.Wander && curLevel >= Growth.WanderLevel && !dragging && !throwing && baseState == "idle" &&
                    !overlay.HasValue && !gameOn && !lifeNapping && !ShouldRestAway(baseState) &&
                    // UpdateActions 稍后才从持物稳态切到收起首帧。成功回位也在结果播放期内。
                    classicPropHandoff.Row < 0 && !ResultActive(lastTickMs);
            if (walking)
            {
                if (!allowed) { walkRenderedLeft = double.NaN; walking = false; dodging = false; SavePos(); return; }
                // All outfits use the approved casual gait's ordinary displacement;
                // active chase or dodge keeps its existing multiplier.
                double step = 70 * dt / 1000 * Math.Max(scale, 0.6) / 0.7 * (free ? 3.2 : 1);
                double x = Left == walkRenderedLeft ? walkDipLeft : Left;
                double d = walkTarget - x;
                if (!free && HasV4Bridge(0, d > 0 ? 0 : 4) && cfg.RichMotion && !FocusQuiet)
                    step *= Math.Max(0.40, Math.Min(1, Math.Abs(d) / (18 * Math.Max(scale, 0.6))));
                if (Math.Abs(d) <= step || Left == walkTarget)
                {
                    Left = walkTarget;
                    walkRenderedLeft = double.NaN;
                    walking = dodging = false;
                    if (!ballOn) SavePos();
                    nextWander = t.AddSeconds(25 + rnd.Next(40));
                }
                else
                {
                    walkDipLeft = x + Math.Sign(d) * step;
                    Left = walkDipLeft;
                    walkRenderedLeft = Left;
                }
                return;
            }
            if (!allowed || looking || t < nextWander) return;
            var wa = MyWorkArea();
            double minX = wa.Left - (Width - spriteW) / 2, maxX = wa.Right - Width + (Width - spriteW) / 2;
            double dist = (120 + rnd.Next(220)) * (rnd.Next(2) == 0 ? -1 : 1);
            walkTarget = Math.Max(minX, Math.Min(maxX, Left + dist));
            if (Math.Abs(walkTarget - Left) < 30) { nextWander = t.AddSeconds(20); return; }
            walking = true;
            WakeFrameRate();
        }

        // ------------------------------------------------------------ 鼠标

        void OnDown(object sender, MouseButtonEventArgs e)
        {
            CancelIdleLifeEgg();
            WakeFrameRate();
            pressed = true; dragging = false;
            dragTrail.Clear(); throwing = false; throwGrounded = false;
            perchPressMs = clock.Elapsed.TotalMilliseconds;
            pressCursor = CursorDip();
            pressWin = new Point(Left, Top);
            dragPrevX = pressCursor.X;
            if (sprite.CaptureMouse()) sprite.LostMouseCapture += OnPetCaptureLost;
            else pressed = false;
            e.Handled = true;
        }

        void OnPetCaptureLost(object sender, MouseEventArgs e)
        {
            sprite.LostMouseCapture -= OnPetCaptureLost;
            if (!pressed) return;
            pressed = false;
            if (dragging)
            {
                dragging = false; dragDir = 0;
                SavePos();
            }
            else ResumePerchJump();
        }

        void OnMove(object sender, MouseEventArgs e)
        {
            if (!pressed) return;
            Point c = CursorDip();
            if (!dragging && (c - pressCursor).Length > 4)
            {
                // 在越过拖动阈值时记住窗口，长按期间不让轮询抢先清掉句柄。
                if (perched || perchReturning) perchSkip = perchWnd;
                perched = perchArriving = perchReturning = false;
                perchWnd = IntPtr.Zero;
                dragging = true; walking = false; WakeFrameRate();
            }
            if (!dragging) return;
            Left = pressWin.X + c.X - pressCursor.X;
            Top = pressWin.Y + c.Y - pressCursor.Y;
            if (c.X - dragPrevX > 1.5) { dragDir = 1; dragDirAt = DateTime.Now; }
            else if (c.X - dragPrevX < -1.5) { dragDir = -1; dragDirAt = DateTime.Now; }
            dragPrevX = c.X;
            dragTrail.Enqueue(new KeyValuePair<double, Point>(clock.Elapsed.TotalMilliseconds, new Point(Left, Top)));
            while (dragTrail.Count > 8) dragTrail.Dequeue();
        }

        void OnUp(object sender, MouseButtonEventArgs e)
        {
            if (!pressed) return;
            pressed = false;
            sprite.LostMouseCapture -= OnPetCaptureLost;
            sprite.ReleaseMouseCapture();
            if (dragging)
            {
                dragging = false; dragDir = 0;
                if (gameOn) SavePos();
                else if (!TryThrow()) { SnapAfterDrag(); SavePos(); }
            }
            else { ResumePerchJump(); OnClick(); }
            e.Handled = true;
        }

        void OnEnter(object sender, MouseEventArgs e)
        {
            CancelIdleLifeEgg();
            WakeFrameRate();
            if (pressed || DateTime.Now < hoverCooldown) return;
            hoverCooldown = DateTime.Now.AddSeconds(6);
            OnLifeEnter();
            string b = BaseState();
            if ((b == "idle" || b == "review") && !overlay.HasValue) PrepareInteractionJump("pat");
            if (!bubbleSticky && !bubbleHover && bubbleQueue.Count == 0 && DateTime.Now >= bubbleUntil) Say(StatusLine(), 0, 2500, true); // 每日总结只在点她时说，悬停不抢
        }

        void FocusPendingSession(string state)
        {
            string shownSid = bubbleSticky ? stickySid : null;
            string sid = shownSid;
            Session target;
            if (string.IsNullOrEmpty(sid) || !sessions.TryGetValue(sid, out target) || target.State != "waiting")
            {
                target = TargetSession(state);
                if (target == null) return;
                // 没有常驻提示指明目标时，不能靠最近活动时间替用户选一个验收。
                if (sessions.Values.Any(s => s != target && s.State == state))
                {
                    OpenSessions();
                    return;
                }
                sid = sessions.First(pair => pair.Value == target).Key;
            }

            string pending = target.State;
            long pendingTs = target.StateTs;
            int result = Desk.FocusNotFound;
            try { result = Desk.FocusApp(target.App, target.Project); }
            catch (Exception e) { Program.Log("切换到 " + AppDisplayName(target.App) + " 失败: " + e.Message); }
            if (result != Desk.FocusOk)
            {
                // 仅闪烁任务栏也不算跳转成功，不覆盖原来的提示。
                if (sessions.Values.Count(s => s.State == "waiting" || s.State == "review") > 1) OpenSessions();
                return;
            }

            FinishPendingFocus(sid, target, pending, pendingTs);
        }

        void FinishPendingFocus(string sid, Session target, string pending, long pendingTs)
        {
            Session current;
            if (!sessions.TryGetValue(sid, out current) || current != target ||
                current.State != pending || current.StateTs != pendingTs) return;
            if (pending == "review") target.State = "idle";
            Overlay("waving", 1);
            // 切回应用只做导航。授权仍需原会话确认，完成摘要也按原时长显示。
            if (pending == "review" && !ReadingImportant(DateTime.Now) && !RestorePendingWait(null))
                Say("带你回去看看～", 1, 2500, true);
        }

        void OnClick()
        {
            WakeFrameRate();
            string b = BaseState();
            if (b == "review" || b == "waiting")
            {
                CancelLife48Eggs();
                FocusPendingSession(b);
                return;
            }
            if ((DateTime.Now - breakNagAt).TotalSeconds < 60) // 刚提醒过休息，点她表示"知道啦"
            {
                breakNagAt = DateTime.MinValue; activeSince = DateTime.Now;
                Overlay("waving", 1);
                Say("去吧～这边有我盯着。", 1, 3000, true);
                return;
            }
            if (RewardsPaused() || CheckPoke()) return;
            CancelIdleLifeEgg();
            double now = clock.Elapsed.TotalMilliseconds;
            bool eligibleIdleHop = CanIdleClickPerformance(now, b);
            stats.Pats++;
            OnBondPat();
            bool lastReward = stats.TodayPats == Growth.PatsPerDay - 1;
            if (stats.TodayPats < Growth.PatsPerDay) { stats.TodayPats++; GainXp(Growth.XpPat, true); }
            MarkStatsDirty();
            if (!TryIdleClickMotion(now, b, eligibleIdleHop) && !OptionalOverlay("pat"))
            {
                // The newer low-hop poses already draw knee softness and rebound.
                if (!lightweightJump) TriggerSquash(1.12, 0.88, 200);
                Overlay("jumping", 1);
            }
            bool summary = MaybeSummary();
            if (lastReward && !FocusQuiet)
                SayTagged("今天的摸头经验拿满啦，明天再来吧～", 2, 3200, true, null, patLimit: true);
            else if (!summary && !ReadingImportant(DateTime.Now))
                Say(MyLine("摸头", Growth.RandomLine(curLevel, rnd)), 1, 3000, true);
            CheckFeats(true);
        }

        // ------------------------------------------------------------ 连戳：今天摸头的经验拿满以后，2.5 秒内点她 5 下，她嘟囔一句，往远离鼠标的方向跑开

        readonly Queue<DateTime> pokes = new Queue<DateTime>();
        bool dodging;
        DateTime pokeQuietUntil; // 连戳跑开后这段时间里再点她不理，免得新气泡盖掉"别戳啦"
        static readonly string[] PokeLines = { "别、别戳啦！", "哼，不理你了～", "好痒…我躲远一点！", "再戳我就跑啦！" };

        bool CheckPoke()
        {
            var now = DateTime.Now;
            if (dodging || now < pokeQuietUntil) return true; // 正在躲、或刚躲完气泡还没消失：这下点击不算摸头也不计数
            RollDay();
            if (stats.TodayPats < Growth.PatsPerDay) { pokes.Clear(); return false; } // 摸头还加经验时她乐意被摸，不躲
            pokes.Enqueue(now);
            while (pokes.Count > 0 && (now - pokes.Peek()).TotalSeconds > 2.5) pokes.Dequeue();
            if (pokes.Count < 5) return false;
            pokes.Clear();
            pokeQuietUntil = now.AddMilliseconds(2500);
            string line = MyLine("连戳", PokeLines[rnd.Next(PokeLines.Length)]);
            // 只接替同一段摸头互动的满额提示，保留其他关键提醒及排队顺序。
            if (showingPatLimit && !bubbleSticky && ReadingImportant(now))
                ShowBubbleNow(new BubbleItem(line, 1, 2500, null));
            else Say(line, 1, 2500, true);
            if (perched || perchReturning || throwing || gameOn || ballOn) { Overlay("failed", 1); return true; }
            var wa = MyWorkArea();
            double minX = wa.Left - (Width - spriteW) / 2, maxX = wa.Right - Width + (Width - spriteW) / 2;
            double dir = CursorDip().X < Left + Width / 2 ? 1 : -1;
            double dist = 170 + rnd.Next(90);
            double target = Math.Max(minX, Math.Min(maxX, Left + dir * dist));
            if (Math.Abs(target - Left) < 60) target = Math.Max(minX, Math.Min(maxX, Left - dir * dist)); // 那边是屏幕边，往另一边跑
            walkTarget = target; walking = true; dodging = true;
            WakeFrameRate();
            return true;
        }

        // ------------------------------------------------------------ 甩出去：松手时还在快速移动，就飞出去落到屏幕底部

        double DipScale()
        {
            double kx = ReadCachedDipX();
            if (kx <= 0) { RefreshDipScale(); kx = ReadCachedDipX(); }
            return kx > 0 ? kx : 1;
        }

        // 进程运行在 PROCESS_SYSTEM_DPI_AWARE (1)，全屏统一返回系统 DipScale()（保留原方法名兼容反射调用）
        double DipScaleAt(int px, int py)
        {
            return DipScale();
        }

        // 某个虚拟化屏幕像素点所在显示器的工作区（统一按系统 DipScale() 换算成 DIP）
        Rect WorkAreaAt(double px, double py)
        {
            int ix = (int)Math.Round(px), iy = (int)Math.Round(py);
            double k = DipScale();
            var wa = WF.Screen.FromPoint(new SD.Point(ix, iy)).WorkingArea;
            return new Rect(wa.Left * k, wa.Top * k, wa.Width * k, wa.Height * k);
        }

        Rect MyWorkArea() { double k = DipScale(); return WorkAreaAt((Left + Width / 2) / k, (Top + Height / 2) / k); }

        bool HasAdjacentScreen(double dipCx, double dipCy, int dir)
        {
            double k = DipScale();
            int px = (int)Math.Round(dipCx / k), py = (int)Math.Round(dipCy / k);
            var cur = WF.Screen.FromPoint(new SD.Point(px, py)).Bounds;
            int probeX = dir > 0 ? cur.Right + 10 : cur.Left - 10;
            int probeY = Math.Max(cur.Top + 10, Math.Min(cur.Bottom - 10, py));
            foreach (var s in WF.Screen.AllScreens)
                if (s.Bounds.Contains(probeX, probeY)) return true;
            return false;
        }

        bool TryThrow()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            var pts = dragTrail.Where(x => now - x.Key < 120).ToList();
            if (pts.Count < 2) return false;
            var a = pts[0];
            var b = pts[pts.Count - 1];
            double dtm = b.Key - a.Key;
            if (dtm < 15) return false;
            double vx = (b.Value.X - a.Value.X) / dtm, vy = (b.Value.Y - a.Value.Y) / dtm;
            double sp = Math.Sqrt(vx * vx + vy * vy);
            if (sp < 1.2) return false; // 每毫秒不到 1.2 DIP：算轻轻放下，原地不动
            double cap = Math.Min(1, 3 / sp);
            throwVx = vx * cap; throwVy = vy * cap;
            throwing = true; throwGrounded = false; throwStart = DateTime.Now; walking = false;
            WakeFrameRate();
            return true;
        }

        void UpdateThrow(double dt)
        {
            if (!throwing) return;
            var wa = MyWorkArea();
            double side = (Width - spriteW) / 2;
            double minX = wa.Left - side, maxX = wa.Right - Width + side;
            double floor = wa.Bottom - Height + 4, ceil = wa.Top - BubbleArea;
            if (!throwGrounded) throwVy += 0.0025 * dt; // 重力
            double x = Left + throwVx * dt, y = Top + throwVy * dt;
            double cx = Left + Width / 2, cy = Top + Height / 2;
            if (x < minX && !HasAdjacentScreen(cx, cy, -1)) { x = minX; throwVx = -throwVx * 0.5; }
            if (x > maxX && !HasAdjacentScreen(cx, cy, 1)) { x = maxX; throwVx = -throwVx * 0.5; }
            if (y < ceil) { y = ceil; throwVy = 0; }
            if (throwGrounded && y < floor - 2) throwGrounded = false; // 滑入更低邻屏时继续下落
            bool stopped = false;
            if (y >= floor)
            {
                y = floor;
                if (!throwGrounded && throwVy > 0.35)
                {
                    throwVy = -throwVy * 0.35;
                    throwVx *= 0.7; // 落地弹一下
                    TriggerSquash(1.16, 0.84, 180);
                }
                else
                {
                    if (!throwGrounded)
                    {
                        throwGrounded = true;
                        TriggerSquash(1.14, 0.86, 200);
                    }
                    throwVy = 0;
                    throwVx *= Math.Pow(0.985, dt); // 地面滑行指数摩擦
                    if (Math.Abs(throwVx) <= 0.05) { throwVx = 0; stopped = true; }
                }
            }
            Left = x; Top = y;
            bool timedOut = (DateTime.Now - throwStart).TotalSeconds > 5;
            if (stopped || timedOut)
            {
                if (timedOut && Top < floor) Top = floor; // 超时兜底直接落地，防浮空
                throwing = false; throwGrounded = false;
                if (stopped) Overlay("jumping", 1);
                SavePos();
            }
        }

        // ------------------------------------------------------------ 坐在窗口上（Lv.15）

        bool perchArriving;
        bool perchMissed;
        double perchPressMs, perchArcHeight, perchWidth, perchHeight;

        bool TryComputePerchPos(IntPtr wnd, Rect r, out double left, out double top)
        {
            int px = (int)Math.Round(r.Left + r.Width / 2), py = (int)Math.Round(r.Top + 10);
            double k = DipScale();
            var wa = WorkAreaAt(px, py);
            double side = (Width - spriteW) / 2;
            // 坐垫压住窗沿，让小腿垂在窗沿下方。关闭丰富动作时仍以脚底为落点。
            top = r.Top * k - (BubbleArea + spriteH * (cfg.RichMotion ? SeatPivot / CellH : 0.96));
            left = r.Right * k - Width - 160; // 让开右上角的最小化 / 关闭按钮
            left = Math.Max(Math.Max(r.Left * k - side, wa.Left - side), Math.Min(left, wa.Right - Width + side));
            // 顶边临界处留一点迟滞，避免窗口移动一两个像素就来回起跳。
            return top >= wa.Top - BubbleArea * 0.6 - (perched && wnd == perchWnd ? 4 : 0);
        }

        void ResumePerchJump()
        {
            if (perchArriving || perchReturning)
                perchRetStart += clock.Elapsed.TotalMilliseconds - Math.Max(perchPressMs, perchRetStart);
        }

        void BeginPerchJump(double x, double y)
        {
            walking = false;
            perchRetStart = clock.Elapsed.TotalMilliseconds;
            perchRetX0 = Left; perchRetY0 = Top;
            double distance = new Vector(x - Left, y - Top).Length;
            perchRetDur = perchReturning ? 260 : Math.Min(420, 270 + distance * 0.15);
            perchArcHeight = Math.Min(56, 22 + distance * 0.06);
            lastPerchMoveMs = perchRetStart;
            Overlay("jumping", 1);
            WakeFrameRate();
        }

        void StartPerchReturn()
        {
            if (!perched) return;
            perched = perchArriving = false;
            perchReturning = true;
            if (!IsVisible || new Vector(perchRetX1 - Left, perchRetY1 - Top).Length < 2)
                FinishPerchReturn(false);
            else BeginPerchJump(perchRetX1, perchRetY1);
        }

        void FinishPerchReturn(bool landed)
        {
            perched = perchArriving = perchReturning = false;
            perchWnd = IntPtr.Zero;
            Left = perchRetX1; Top = perchRetY1;
            if (landed) TriggerSquash(1.10, 0.90, 180);
        }

        void StepPerchJump(double x, double y)
        {
            double now = clock.Elapsed.TotalMilliseconds;
            lastPerchMoveMs = now;
            double p = Math.Max(0, (now - perchRetStart) / perchRetDur);
            if (p >= 1)
            {
                if (perchReturning) { FinishPerchReturn(true); return; }
                Left = x; Top = y;
                perchArriving = false;
                TriggerSquash(1.07, 0.93, 160);
                return;
            }
            // 起点与时钟固定，终点跟着窗口走。纵向也缓入缓出，便于看清起跳和落地。
            double u = p * p * (3 - 2 * p);
            Left = perchRetX0 + (x - perchRetX0) * u;
            Top = perchRetY0 + (y - perchRetY0) * u - 4 * perchArcHeight * p * (1 - p);
        }

        void FollowPerch(IntPtr wnd, double x, double y)
        {
            if (!perched || wnd != perchWnd)
            {
                if (!perched)
                {
                    // 只在第一次离开时记录原位，换窗口不把上一个落点当作家。
                    perchRetX1 = cfg.HasPos ? cfg.Left : Left;
                    perchRetY1 = cfg.HasPos ? cfg.Top : Top;
                    perchWidth = Width; perchHeight = Height;
                }
                perchWnd = wnd;
                perched = perchArriving = true;
                perchReturning = false;
                BeginPerchJump(x, y);
            }
            if (perchArriving) { StepPerchJump(x, y); return; }
            bool moveX = Math.Abs(Left - x) > 0.75, moveY = Math.Abs(Top - y) > 0.75;
            if (!moveX && !moveY) return;
            if (moveX) Left = x;
            if (moveY) Top = y;
            lastPerchMoveMs = clock.Elapsed.TotalMilliseconds;
            WakeFrameRate();
        }

        void SyncPerchSize()
        {
            if (Width == perchWidth && Height == perchHeight) return;
            // 与 ApplyScale 的脚底对齐位移一致，缩放不会重启跳跃。
            double dx = (perchWidth - Width) / 2, dy = perchHeight - Height;
            perchRetX0 += dx; perchRetY0 += dy;
            if (pressed) pressWin = new Point(pressWin.X + dx, pressWin.Y + dy);
            perchWidth = Width; perchHeight = Height;
        }

        bool FollowCurrentPerch()
        {
            Rect r;
            double x, y;
            if (!perched || !Desk.TryWindowRect(perchWnd, out r) || !TryComputePerchPos(perchWnd, r, out x, out y))
                return false;
            FollowPerch(perchWnd, x, y);
            return true;
        }

        void UpdatePerch(DateTime t)
        {
            if (!perched) perchArriving = false; // 外部重置位置
            if (perched || perchReturning)
            {
                SyncPerchSize();
                if (!IsVisible) { FinishPerchReturn(false); return; }
            }
            if (pressed || dragging || throwing || ballOn || gameOn || dodging || !IsVisible) return;
            if (perchReturning) { StepPerchJump(perchRetX1, perchRetY1); return; }
            if (!cfg.Perch || curLevel < Growth.PerchLevel)
            {
                if (perched) StartPerchReturn();
                return;
            }

            try
            {
                // 只限频前台查询。入场、跟随每帧都取新边界，旧窗口消失则立即重查。
                if (t >= lastPerchCheck && (t - lastPerchCheck).TotalMilliseconds < 200)
                {
                    if (!perched || FollowCurrentPerch()) return;
                }
                lastPerchCheck = t;
                IntPtr fg;
                Rect r;
                int kind = Desk.PerchTarget(new WindowInteropHelper(this).Handle, out fg, out r);
                if (kind == 1)
                {
                    double x, y;
                    if (fg != perchSkip && TryComputePerchPos(fg, r, out x, out y))
                    {
                        perchSkip = IntPtr.Zero;
                        perchMissed = false;
                        FollowPerch(fg, x, y);
                        return;
                    }
                }
                // 自家弹窗不打断跟随。短暂失焦容忍一次，但原窗口关闭、最小化时立即返回。
                else if ((kind == 2 || !perchMissed) && FollowCurrentPerch())
                {
                    perchMissed = kind != 2;
                    return;
                }
            }
            catch (Exception e)
            {
                cfg.Perch = false;
                Program.Log("坐窗口检测失败，已关闭: " + e.Message);
            }
            if (perched) StartPerchReturn();
        }
    }
}
