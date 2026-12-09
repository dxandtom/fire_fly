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

        void UpdateWander(DateTime t, double dt, string baseState)
        {
            bool free = dodging || ballOn;
            bool allowed = free ? !dragging && !throwing && !perched
                : cfg.Wander && curLevel >= Growth.WanderLevel && !dragging && !throwing && !perched && baseState == "idle" && !overlay.HasValue && !gameOn;
            if (walking)
            {
                if (!allowed) { walking = false; dodging = false; SavePos(); return; }
                double step = 70 * dt / 1000 * Math.Max(scale, 0.6) / 0.7 * (free ? 3.2 : 1);
                double d = walkTarget - Left;
                if (Math.Abs(d) <= step) { Left = walkTarget; walking = false; dodging = false; if (!ballOn) SavePos(); nextWander = t.AddSeconds(25 + rnd.Next(40)); }
                else Left += Math.Sign(d) * step;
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
            WakeFrameRate();
            pressed = true; dragging = false;
            dragTrail.Clear(); throwing = false; throwGrounded = false; perchReturning = false;
            pressCursor = CursorDip();
            pressWin = new Point(Left, Top);
            dragPrevX = pressCursor.X;
            sprite.CaptureMouse();
            e.Handled = true;
        }

        void OnMove(object sender, MouseEventArgs e)
        {
            if (!pressed) return;
            Point c = CursorDip();
            if (!dragging && (c - pressCursor).Length > 4) { dragging = true; walking = false; WakeFrameRate(); }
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
            sprite.ReleaseMouseCapture();
            if (dragging)
            {
                dragging = false; dragDir = 0;
                if (perched) { perchSkip = perchWnd; perched = false; } // 从窗口上拖下来：不再坐这个窗口
                if (gameOn || !TryThrow()) SavePos(); // 小游戏里拖着她接萤火，松手不甩出去
            }
            else OnClick();
            e.Handled = true;
        }

        void OnEnter(object sender, MouseEventArgs e)
        {
            WakeFrameRate();
            if (pressed || DateTime.Now < hoverCooldown) return;
            hoverCooldown = DateTime.Now.AddSeconds(6);
            string b = BaseState();
            if ((b == "idle" || b == "review") && !overlay.HasValue) Overlay("jumping", 1);
            if (!bubbleSticky && !bubbleHover && bubbleQueue.Count == 0 && DateTime.Now >= bubbleUntil) Say(StatusLine(), 0, 2500, true); // 每日总结只在点她时说，悬停不抢
        }

        void OnClick()
        {
            WakeFrameRate();
            string b = BaseState();
            if (b == "review" || b == "waiting")
            {
                Session target = TargetSession(b) ?? TargetSession(null);
                string app = target != null ? target.App : "";
                string proj = target != null ? target.Project : "";
                string appName = AppDisplayName(app);
                int r = Desk.FocusNotFound;
                try { r = Desk.FocusApp(app, proj); } catch (Exception e) { Program.Log("切换到 " + appName + " 失败: " + e.Message); }
                bool jumped = r == Desk.FocusOk;
                if (b == "review" && target != null && target.State == "review") target.State = "idle";
                Overlay("waving", 1);
                bubbleSticky = false; stickySid = ""; // 你已经点过来了，"需要你确认"的常驻气泡可以收起
                if (r == Desk.FocusFlashed) Say("任务栏里闪的那个就是 " + appName + "，点它过去吧～", 1, 4000, true);
                else if (b == "review") Say(jumped ? "带你回去看看～" : "嗯，交给你检查啦～", 1, 2500, true);
                else Say(jumped ? "就在这里，等你确认～" : "那边在等你确认哦～", 1, 2500, true);
                return;
            }
            if ((DateTime.Now - breakNagAt).TotalSeconds < 60) // 刚提醒过休息，点她表示"知道啦"
            {
                breakNagAt = DateTime.MinValue; activeSince = DateTime.Now;
                Overlay("waving", 1);
                Say("去吧～这边有我盯着。", 1, 3000, true);
                return;
            }
            if (CheckPoke()) return;
            stats.Pats++;
            if (stats.TodayPats < Growth.PatsPerDay) { stats.TodayPats++; GainXp(Growth.XpPat, true); }
            statsDirty = true;
            TriggerSquash(1.12, 0.88, 200);
            Overlay("jumping", 1);
            if (!MaybeSummary()) Say(MyLine("摸头", Growth.RandomLine(curLevel, rnd)), 1, 3000, true);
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
            Say(MyLine("连戳", PokeLines[rnd.Next(PokeLines.Length)]), 1, 2500, true);
            if (perched || throwing || gameOn || ballOn) { Overlay("failed", 1); return true; }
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

        bool TryComputePerchPos(Rect r, out double left, out double top)
        {
            int px = (int)Math.Round(r.Left + r.Width / 2), py = (int)Math.Round(r.Top + 10);
            double k = DipScale();
            var wa = WorkAreaAt(px, py);
            double side = (Width - spriteW) / 2;
            top = r.Top * k - (BubbleArea + spriteH * 0.96);
            left = r.Right * k - Width - 160; // 让开右上角的最小化 / 关闭按钮
            left = Math.Max(Math.Max(r.Left * k - side, wa.Left - side), Math.Min(left, wa.Right - Width + side));
            return top >= wa.Top - BubbleArea * 0.6;
        }

        void StartPerchReturn()
        {
            perched = false; perchWnd = IntPtr.Zero;
            if (!cfg.HasPos) return;
            double dx = cfg.Left - Left, dy = cfg.Top - Top;
            if (dx * dx + dy * dy < 4) { Left = cfg.Left; Top = cfg.Top; return; }
            perchReturning = true;
            perchRetStart = clock.Elapsed.TotalMilliseconds;
            perchRetDur = 260;
            perchRetX0 = Left; perchRetY0 = Top;
            perchRetX1 = cfg.Left; perchRetY1 = cfg.Top;
            Overlay("jumping", 1);
        }

        void UpdatePerch(DateTime t)
        {
            if (perchReturning)
            {
                if (pressed || dragging || throwing || ballOn || gameOn) { perchReturning = false; return; }
                double p = (clock.Elapsed.TotalMilliseconds - perchRetStart) / perchRetDur;
                if (p >= 1)
                {
                    Left = perchRetX1; Top = perchRetY1;
                    perchReturning = false;
                    TriggerSquash(1.10, 0.90, 180);
                }
                else
                {
                    double e = 1.0 - Math.Pow(1.0 - p, 3);
                    double arc = Math.Sin(p * Math.PI) * Math.Min(48, Math.Max(18, Math.Abs(perchRetX1 - perchRetX0) * 0.08));
                    Left = perchRetX0 + (perchRetX1 - perchRetX0) * e;
                    Top = perchRetY0 + (perchRetY1 - perchRetY0) * e - arc;
                }
                return;
            }

            bool allowed = cfg.Perch && curLevel >= Growth.PerchLevel && IsVisible && !pressed && !dragging && !throwing && !ballOn && !gameOn && !dodging;
            bool due = (t - lastPerchCheck).TotalMilliseconds >= 200;

            // 已停靠在有效窗口上：在 33ms Tick 中轻量同步窗口移动，实现 30fps 丝滑粘滞跟随
            if (!due)
            {
                if (allowed && perched && perchWnd != IntPtr.Zero)
                {
                    Rect tr;
                    if (Desk.TryWindowRect(perchWnd, out tr))
                    {
                        double tl, tt;
                        if (TryComputePerchPos(tr, out tl, out tt))
                        {
                            bool moved = false;
                            if (Math.Abs(Left - tl) > 0.5) { Left = tl; moved = true; }
                            if (Math.Abs(Top - tt) > 0.5) { Top = tt; moved = true; }
                            if (moved) { lastPerchMoveMs = clock.Elapsed.TotalMilliseconds; WakeFrameRate(); }
                            return;
                        }
                    }
                    // 目标窗口已最小化/关闭/移出可见顶边，不等 200ms 立即走完整检测
                }
                else return;
            }

            lastPerchCheck = t;
            IntPtr fg = IntPtr.Zero;
            Rect r = Rect.Empty;
            int kind = 0;
            if (allowed)
            {
                try { kind = Desk.PerchTarget(new WindowInteropHelper(this).Handle, out fg, out r); }
                catch (Exception e) { kind = 0; cfg.Perch = false; Program.Log("坐窗口检测失败，已关闭: " + e.Message); }
            }
            if (kind == 2) return; // 前台是成长手册之类自己的窗口，原地不动
            if (kind == 1)
            {
                if (fg == perchSkip) { perched = false; perchWnd = IntPtr.Zero; return; } // 你把她从这个窗口上拖开了
                perchSkip = IntPtr.Zero;
                double left, top;
                if (TryComputePerchPos(r, out left, out top))
                {
                    bool newlyPerched = !perched || fg != perchWnd;
                    if (newlyPerched) { walking = false; Overlay("jumping", 1); }
                    perched = true; perchWnd = fg;
                    bool moved = newlyPerched;
                    if (Math.Abs(Left - left) > 0.5) { Left = left; moved = true; }
                    if (Math.Abs(Top - top) > 0.5) { Top = top; moved = true; }
                    if (moved) { lastPerchMoveMs = clock.Elapsed.TotalMilliseconds; WakeFrameRate(); }
                    return;
                }
            }
            if (perched) StartPerchReturn(); // 没地方坐了，平滑跳回原位
        }
    }
}
