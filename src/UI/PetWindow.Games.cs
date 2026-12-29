// 桌宠小游戏：扔光球与接萤火小游戏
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
        static Brush GlowBall(Color core, Color mid)
        {
            var g = new RadialGradientBrush();
            g.GradientStops.Add(new GradientStop(core, 0));
            g.GradientStops.Add(new GradientStop(mid, 0.45));
            g.GradientStops.Add(new GradientStop(Color.FromArgb(0, mid.R, mid.G, mid.B), 1));
            g.Freeze();
            return g;
        }
        static readonly Brush BallInk = GlowBall(Color.FromRgb(0xFF, 0xFB, 0xE6), Color.FromRgb(0xFF, 0xD5, 0x6A));
        static readonly Brush BugInk = GlowBall(Color.FromRgb(0xFF, 0xE0, 0xE0), Color.FromRgb(0xFF, 0x4D, 0x4D));

        double PetCenterX { get { return Left + Width / 2; } }
        double FeetY { get { return Top + BubbleArea + spriteH * 0.92; } }

        // ------------------------------------------------------------ 扔光球：她跑过去接；你也可以拖着光球甩出去

        FloatWin ball;
        bool ballOn, ballHeld;
        double bx, by, bvx, bvy, ballFloor, ballAge; // ballAge：这一扔过了多少毫秒
        int ballChaseDir;
        double ballDirFlipAt;
        readonly Queue<KeyValuePair<double, Point>> ballTrail = new Queue<KeyValuePair<double, Point>>();
        const double BallSize = 22;

        bool RewardsPaused()
        {
            if (!stats.LoadPending && !stats.FromFallback) return false;
            if (!ReadingImportant(DateTime.Now)) Say("存档同步中，稍后再一起玩吧～", 1, 2500, true);
            return true;
        }

        void ThrowBall()
        {
            if (RewardsPaused() || !IsVisible || perched || gameOn) return;
            if (perchReturning) FinishPerchReturn(false);
            var wa = MyWorkArea();
            if (ball == null)
            {
                ball = new FloatWin(new Ellipse { Width = BallSize, Height = BallSize, Fill = BallInk }, BallSize, false) { Cursor = Cursors.Hand };
                ball.MouseLeftButtonDown += (s, e) => { ballTrail.Clear(); ballHeld = ball.CaptureMouse(); e.Handled = true; };
                ball.LostMouseCapture += (s, e) =>
                {
                    if (!ballHeld) return;
                    ballHeld = false;
                    ballTrail.Clear(); // 捕获被打断，原地松开，不沿用拖动速度
                    FlingBall();
                };
                ball.MouseMove += (s, e) =>
                {
                    if (!ballHeld) return;
                    var c = CursorDip();
                    bx = c.X; by = c.Y;
                    ballTrail.Enqueue(new KeyValuePair<double, Point>(clock.Elapsed.TotalMilliseconds, c));
                    while (ballTrail.Count > 6) ballTrail.Dequeue();
                    PlaceBall();
                };
                ball.MouseLeftButtonUp += (s, e) => { if (ballHeld) { ballHeld = false; ball.ReleaseMouseCapture(); FlingBall(); } e.Handled = true; };
            }
            bx = PetCenterX; by = Top + BubbleArea + spriteH * 0.2;
            double dir = rnd.Next(2) == 0 ? -1 : 1;
            if (bx - wa.Left < 320) dir = 1; else if (wa.Right - bx < 320) dir = -1; // 往宽敞的一边扔
            bvx = dir * (0.25 + rnd.NextDouble() * 0.2); bvy = -(0.75 + rnd.NextDouble() * 0.3);
            ballFloor = Math.Min(FeetY, wa.Bottom) - BallSize / 2;
            ballOn = true; ballHeld = false; ballAge = 0; ballChaseDir = 0; ballDirFlipAt = 0;
            PlaceBall();
            if (!ball.IsVisible) ball.Show();
            PrepareInteractionJump("play");
            Say("接球啦——", 1, 1500, true);
        }

        void PlaceBall() { ball.Left = bx - BallSize / 2; ball.Top = by - BallSize / 2; }

        void FlingBall()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            var pts = ballTrail.Where(x => now - x.Key < 120).ToList();
            bvx = bvy = 0;
            if (pts.Count >= 2 && pts[pts.Count - 1].Key - pts[0].Key >= 15)
            {
                double dtm = pts[pts.Count - 1].Key - pts[0].Key;
                bvx = (pts[pts.Count - 1].Value.X - pts[0].Value.X) / dtm; bvy = (pts[pts.Count - 1].Value.Y - pts[0].Value.Y) / dtm;
                double sp = Math.Sqrt(bvx * bvx + bvy * bvy);
                if (sp > 2.5) { bvx *= 2.5 / sp; bvy *= 2.5 / sp; }
            }
            ballFloor = Math.Min(FeetY, MyWorkArea().Bottom) - BallSize / 2;
            if (by > ballFloor) by = ballFloor;
            ballAge = 0;
        }

        void UpdateBall(double dt)
        {
            if (!ballOn) return;
            var wa = MyWorkArea();
            ballFloor = Math.Min(FeetY, wa.Bottom) - BallSize / 2; // 随当前位置与屏幕动态更新地面高度
            double minX = wa.Left + spriteW * 0.5, maxX = wa.Right - spriteW * 0.5; // 光球不滚到她够不着的屏幕边
            if (!ballHeld)
            {
                ballAge += dt;
                bvy += 0.0025 * dt;
                bx += bvx * dt; by += bvy * dt;
                if (bx < minX) { bx = minX; bvx = Math.Abs(bvx) * 0.7; }
                if (bx > maxX) { bx = maxX; bvx = -Math.Abs(bvx) * 0.7; }
                if (by < wa.Top + BallSize) { by = wa.Top + BallSize; bvy = Math.Abs(bvy) * 0.5; }
                if (by >= ballFloor)
                {
                    by = ballFloor;
                    if (bvy > 0.25) { bvy = -bvy * 0.6; bvx *= 0.85; } // 落地弹起
                    else { bvy = 0; bvx *= Math.Pow(0.996, dt); if (Math.Abs(bvx) < 0.01) bvx = 0; } // 滚着慢下来
                }
                PlaceBall();
            }
            if (!dragging && !throwing)
            {
                double dx = bx - PetCenterX;
                double dead = spriteW * 0.18; // 水平死区 + 方向切换防抖，避免在球下左右抽搐
                if (Math.Abs(dx) > dead)
                {
                    int dir = dx > 0 ? 1 : -1;
                    double nowMs = clock.Elapsed.TotalMilliseconds;
                    if (ballChaseDir == 0 || dir == ballChaseDir || nowMs - ballDirFlipAt >= 160)
                    {
                        if (dir != ballChaseDir) { ballChaseDir = dir; ballDirFlipAt = nowMs; }
                        walkTarget = bx - Width / 2;
                        walking = true;
                    }
                }
                else if (walking)
                {
                    walking = false;
                    ballChaseDir = 0;
                }
            }
            bool low = by > Top + BubbleArea + spriteH * 0.3 && by < FeetY + BallSize;
            if (!ballHeld && !dragging && Math.Abs(PetCenterX - bx) < spriteW * 0.22 && low && ballAge > 400) { CatchBall(); return; }
            if (!ballHeld && ballAge > 25000) { EndBall(); Say("光球跑丢了…再扔一个？", 1, 2500, true); }
        }

        void CatchBall()
        {
            EndBall();
            if (RewardsPaused()) return;
            stats.Balls++;
            MarkStatsDirty();
            string[] got = { "接到啦！", "好球～", "嘿嘿，再来一个？", "稳稳接住！" };
            int xp = PlayXp(1);
            if (!OptionalOverlay("play"))
            {
                TriggerSquash(1.15, 0.86, 200);
                Overlay("jumping", 1);
            }
            Firework(spriteW / 2, spriteH * 0.45, GlowGold, 8, 0);
            Say(got[rnd.Next(got.Length)] + (xp > 0 ? "  +" + xp + " XP" : ""), 1, 2500, true);
        }

        void EndBall()
        {
            if (!ballOn) return;
            ballOn = false; ballHeld = false; walking = false; ballChaseDir = 0;
            if (ball != null) { ball.ReleaseMouseCapture(); ball.Hide(); }
            SavePos();
        }

        // 玩耍得的经验每天最多 Growth.PlayXpPerDay 点
        int PlayXp(int n)
        {
            if (RewardsPaused()) return 0;
            RollDay();
            n = Math.Max(0, Math.Min(n, Growth.PlayXpPerDay - stats.TodayPlayXp));
            if (n > 0) { stats.TodayPlayXp += n; GainXp(n, true); }
            MarkStatsDirty();
            return n;
        }

        // ------------------------------------------------------------ 接萤火小游戏：萤火从屏幕上方落下，拖着她左右接；红色的是 bug，别接

        class Mote { public FloatWin W; public double X, Y, Vy; public bool Bug; }
        readonly List<Mote> motes = new List<Mote>();
        readonly Stack<FloatWin> motePool = new Stack<FloatWin>(), bugPool = new Stack<FloatWin>();
        bool gameOn;
        string pendingAutoGameText;
        double gameStart, nextMote, gamePoolReleaseAt, gameBugUntil;
        int gameScore, lastGameSec = -1;
        const double GameMs = 30000, MoteSize = 18;

        void StartGame()
        {
            if (RewardsPaused() || gameOn || !IsVisible || perched) return;
            pendingAutoGameText = null;
            if (perchReturning) FinishPerchReturn(false);
            EndBall();
            gamePoolReleaseAt = gameBugUntil = 0;
            gameOn = true; gameScore = 0; lastGameSec = -1; walking = false;
            gameStart = clock.Elapsed.TotalMilliseconds + 2500; nextMote = gameStart;
            Overlay("waving", 1);
            ShowGameBubble("接萤火！按住我左右拖：金色 +1，红色是 bug，-2。准备…", 2500);
        }

        void ShowGameScore(double now, int secs)
        {
            // 秒表和碰撞只更新游戏自己的气泡。关键通知显示完毕后再恢复计分。
            DateTime deadline = bubbleUntil;
            bool waiting = bubbleQueue.Any(item => item.Importance >= 2);
            if (bubbleSticky || (!bubbleIsGame && (bubbleHover || DateTime.Now < deadline)) ||
                (waiting && DateTime.Now >= deadline)) return;
            string prefix = now < gameBugUntil ? "呀，是 bug！" : "";
            ShowGameBubble(prefix + gameScore + " 分 · 还剩 " + secs + " 秒", 1500);
            // 开局前已经排队的关键消息不能因倒计时不断续期而饿死。
            if (waiting && bubbleUntil > deadline) bubbleUntil = deadline;
        }

        void UpdateGame(double dt)
        {
            if (!gameOn) return;
            double now = clock.Elapsed.TotalMilliseconds;
            if (now < gameStart) return;
            double el = now - gameStart;
            if (el >= GameMs) { FinishGame(true, true); return; }
            int secs = (int)Math.Ceiling((GameMs - el) / 1000.0);
            if (secs != lastGameSec)
            {
                lastGameSec = secs;
                ShowGameScore(now, secs);
            }
            var wa = MyWorkArea();
            if (now >= nextMote && motes.Count < 10)
            {
                bool bug = el > 4000 && rnd.NextDouble() < 0.2;
                double x = Math.Max(wa.Left + 20, Math.Min(wa.Right - 20, PetCenterX + (rnd.NextDouble() * 2 - 1) * 380));
                if (bug)
                {
                    Mote lastGold = null;
                    for (int k = motes.Count - 1; k >= 0; k--)
                        if (!motes[k].Bug) { lastGold = motes[k]; break; }
                    if (lastGold != null && Math.Abs(x - lastGold.X) < 40)
                    {
                        double alt = x >= lastGold.X ? lastGold.X + 52 : lastGold.X - 52;
                        if (alt < wa.Left + 20 || alt > wa.Right - 20)
                            alt = x >= lastGold.X ? lastGold.X - 52 : lastGold.X + 52;
                        x = Math.Max(wa.Left + 20, Math.Min(wa.Right - 20, alt));
                    }
                }
                var m = new Mote { X = x, Y = wa.Top + MoteSize, Vy = 0.15 + el / GameMs * 0.17 + rnd.NextDouble() * 0.08, Bug = bug };
                var pool = bug ? bugPool : motePool;
                m.W = pool.Count > 0 ? pool.Pop() : new FloatWin(new Ellipse { Width = MoteSize, Height = MoteSize, Fill = bug ? BugInk : BallInk }, MoteSize, true);
                m.W.Left = m.X - MoteSize / 2; m.W.Top = m.Y - MoteSize / 2;
                m.W.Show();
                motes.Add(m);
                nextMote = now + Math.Max(380, 850 - el / GameMs * 450) * (0.7 + rnd.NextDouble() * 0.6);
            }
            double l = Left + (Width - spriteW) / 2, top = Top + BubbleArea, pad = MoteSize / 2;
            var box = new Rect(l + spriteW * 0.15 - pad, top + spriteH * 0.1 - pad, spriteW * 0.7 + MoteSize, spriteH * 0.75 + MoteSize);
            for (int i = motes.Count - 1; i >= 0; i--)
            {
                var m = motes[i];
                m.Y += m.Vy * dt;
                if (box.Contains(m.X, m.Y))
                {
                    gameScore = Math.Max(0, gameScore + (m.Bug ? -2 : 1));
                    gameBugUntil = m.Bug ? now + 1000 : 0;
                    if (m.Bug) Overlay("failed", 1);
                    else
                    {
                        double k = Math.Max(scale, 0.6), px = m.X - l, py = Math.Max(spriteH * 0.1, m.Y - top);
                        Particle(Dot(7 * k), GlowGold, px, py, px, py - 30 * k, 500, 0, true);
                    }
                    ShowGameScore(now, secs);
                    RecycleMote(i);
                    continue;
                }
                if (m.Y > wa.Bottom + MoteSize) { RecycleMote(i); continue; }
                m.W.Top = m.Y - MoteSize / 2;
            }
        }

        void RecycleMote(int i)
        {
            var m = motes[i];
            m.W.Hide();
            (m.Bug ? bugPool : motePool).Push(m.W);
            motes.RemoveAt(i);
        }

        void EndGame(bool finished)
        {
            FinishGame(finished, false);
        }

        void FinishGame(bool finished, bool automatic)
        {
            if (!gameOn) return;
            gameOn = false; lastGameSec = -1;
            for (int i = motes.Count - 1; i >= 0; i--) RecycleMote(i);
            gamePoolReleaseAt = clock.Elapsed.TotalMilliseconds + 5000; // 5 秒内未开新局则释放隐藏透明窗体
            SavePos();
            if (!finished || RewardsPaused()) return;
            bool record = gameScore > stats.GameBest;
            if (record) stats.GameBest = gameScore;
            MarkStatsDirty();
            int before = curLevel;
            int xp = PlayXp(gameScore / 3);
            Overlay("jumping", 1);
            if (record) FireworkShow();
            string result = "时间到！得了 " + gameScore + " 分" + (record ? "，新纪录！" : "（最高 " + stats.GameBest + " 分）") + (xp > 0 ? "  +" + xp + " XP" : "");
            // 自动结算（包括发奖触发升级）独占一个待显槽，不能挤掉任务通知。
            if ((automatic || curLevel > before) && ((!bubbleIsGame && ReadingImportant(DateTime.Now)) ||
                bubbleQueue.Any(item => item.Importance >= 2)))
                pendingAutoGameText = result;
            else ShowGameBubble(result, 5000);
        }

        void ReleaseGamePools()
        {
            gamePoolReleaseAt = 0;
            if (gameOn) return;
            while (motePool.Count > 0) motePool.Pop().Close();
            while (bugPool.Count > 0) bugPool.Pop().Close();
        }

        void CloseFloats()
        {
            gamePoolReleaseAt = 0;
            foreach (var m in motes) m.W.Close();
            motes.Clear();
            foreach (var w in motePool.Concat(bugPool)) w.Close();
            motePool.Clear(); bugPool.Clear();
            if (ball != null) { ball.Close(); ball = null; }
        }
    }
}
