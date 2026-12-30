// 桌宠动画与视觉效果：帧推进、Overlay、眼神跟随、弹性、粒子、夜光与子代理轨道
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
        // 兼容原 8×11 精灵表和第12行自定义坐姿。只有加载内置皮肤或兼容的 V2 皮肤，
        // 且对应扩展行的每个格子都有可见像素，才使用新增动作；互不依赖。
        const string MotionV2Skin = "firefly-motion-v2.png";
        const int MotionJumpRow = 12, MotionWaveRow = 13, MotionCelebrateRow = 14;
        const int MotionJumpMs = 910, MotionWaveMs = 985, MotionCelebrateMs = 1230;
        static readonly Anim MotionJumpAnim = new Anim(MotionJumpRow, 130, 65, 80, 135, 100, 70, 140, 190);
        static readonly Anim MotionWaveAnim = new Anim(MotionWaveRow, 140, 100, 100, 95, 110, 100, 120, 220);
        static readonly Anim MotionCelebrateAnim = new Anim(MotionCelebrateRow, 110, 120, 150, 160, 140, 150, 220, 180);
        bool loadedMotionV2, motionV2Jump, motionV2Wave, motionV2Celebrate, basicJumpMoves;

        // 仅三套内置皮肤使用固定的扩展动作行，不执行外部脚本。
        // 每轨最多16格，占2行；8/12格允许尾部留空，中间缺格则整轨回退。不同皮肤不共享位图。
        const int MotionV3FirstRow = 15;
        static readonly string[] MotionV3Tracks = { "idle", "think", "read", "type", "wave", "approval", "fail", "pat",
            "rest", "play", "subagent", "celebrate", "jump", "run-right", "run-left" };
        Dictionary<string, Anim> v3Tracks = new Dictionary<string, Anim>(StringComparer.Ordinal);
        bool loadedMotionV3, wardrobeV3, casualV3, modernHeadFollow, lightweightJump;
        const int ClassicLongJumpRow = 45, MaxLightJumpLift = 32;

        static bool IsBuiltInSkin(string name)
        {
            return Program.BuiltInSprites.Contains(name, StringComparer.OrdinalIgnoreCase);
        }

        static int[] TrackTiming(string key, int count)
        {
            // 新绘12格的关键节拍按资产分镜设定；8/16格使用下面的通用规则。
            if ((key == "run-right" || key == "run-left") && count == 12)
                return new[] { 60, 60, 60, 60, 60, 60, 60, 60, 60, 60, 60, 60 };
            if (key == "jump" && count == 16)
                return new[] { 90, 60, 60, 90, 55, 55, 60, 100, 80, 60, 60, 60, 100, 75, 90, 150 };
            if (key == "pat" && count == 16)
                return new[] { 65, 55, 55, 50, 55, 70, 80, 110, 130, 110, 80, 70, 60, 60, 70, 135 };
            if ((key == "read" || key == "type") && count == 16)
                // Seven finite approach poses; the held prop at step 7 starts the steady loop.
                return new[] { 48, 48, 48, 48, 48, 48, 48, 130, 105, 90, 120, 150, 95, 100, 115, 140 };
            if (key == "approval" && count == 16)
                // Ask once, then patiently hold small expressions instead of repeating the gesture.
                return new[] { 70, 55, 55, 65, 70, 75, 90, 90, 105, 105, 110, 120, 280, 240, 280, 450 };
            if (key == "pat" && count == 8)
                return new[] { 140, 100, 125, 130, 150, 180, 110, 180 };
            if (count == 12)
            {
                if (key == "read") return new[] { 180, 130, 500, 420, 180, 130, 130, 220, 450, 100, 360, 450 };
                if (key == "type") return new[] { 180, 120, 90, 100, 100, 90, 160, 90, 130, 100, 90, 170 };
                if (key == "pat") return new[] { 100, 110, 130, 160, 150, 160, 135, 125, 140, 130, 130, 150 };
                if (key == "think") return new[] { 100, 120, 150, 240, 180, 200, 240, 220, 150, 170, 110, 180 };
                if (key == "approval") return new[] { 150, 160, 130, 120, 180, 220, 160, 220, 130, 180, 130, 1000 };
                if (key == "play") return new[] { 130, 115, 140, 105, 105, 150, 175, 140, 140, 130, 120, 150 };
                if (key == "rest") return new[] { 170, 140, 220, 150, 140, 140, 175, 175, 220, 240, 400, 600 };
            }
            // 按行为类型设计时序，不统一帧延迟；首尾关键姿势保留停顿。
            var dur = new int[count];
            int baseMs = key == "type" ? 95 : key == "read" ? 165 : key == "think" ? 145 :
                key == "rest" ? 320 : key == "run-left" || key == "run-right" ? 90 :
                key == "jump" ? 90 : key == "idle" ? 140 : 110;
            for (int i = 0; i < count; i++) dur[i] = baseMs;
            if (key == "rest") { dur[0] = 480; dur[count - 1] = 3400; }
            else if (key == "idle") { dur[0] = 1700; dur[count - 1] = 1300; }
            else if (key == "run-left" || key == "run-right") { /* 方向循环不留长停顿 */ }
            else if (key == "jump") { dur[0] = 140; dur[count - 2] = 150; dur[count - 1] = 200; }
            else if (key == "approval") { dur[0] = 160; dur[count - 2] = 160; dur[count - 1] = 320; }
            else if (key == "fail") { dur[0] = 140; dur[count / 2] = 240; dur[count - 1] = 320; }
            else if (key == "think" || key == "read" || key == "type")
            { dur[0] = baseMs + 55; dur[count - 1] = baseMs + 100; }
            else { dur[0] = 140; dur[count - 2] = 140; dur[count - 1] = 220; }
            return dur;
        }

        static bool HasV3Ink(BitmapSource frame, byte[] scan)
        {
            if (frame == null || frame.PixelWidth != CellW || frame.PixelHeight != CellH) return false;
            // 休息可能是低位睡姿，不能只扫描站姿胸部。
            for (int y = 16; y < CellH; y += 16)
            {
                frame.CopyPixels(new Int32Rect(0, y, CellW, 1), scan, scan.Length, 0);
                int count = 0;
                for (int i = 3; i < scan.Length; i += 4)
                    if (scan[i] >= 64 && ++count >= 8) return true;
            }
            return false;
        }

        static Anim ReadV3Track(BitmapSource[,] source, string key, int row, byte[] scan)
        {
            if (source == null || source.GetLength(1) != 8 || source.GetLength(0) <= row) return null;
            int count = 0;
            bool gap = false;
            for (int i = 0; i < 16; i++)
            {
                int r = row + i / 8;
                BitmapSource f = r < source.GetLength(0) ? source[r, i % 8] : null;
                bool ink = HasV3Ink(f, scan);
                if (!ink) { gap = true; continue; }
                if (gap) return null;
                count++;
            }
            return count == 8 || count == 12 || count == 16 ? new Anim(row, true, TrackTiming(key, count)) : null;
        }

        static int[] LightJumpTiming(int count)
        {
            // Preserve the quick spring and delighted hands-at-cheeks peak.
            // After landing, lower both hands calmly and return to neutral;
            // shorten the recovery rather than holding extra gesture poses.
            // Every authored pose remains visible at the 20ms dispatch target.
            return count == 24 ?
                new[] { 42, 34, 38, 38, 42, 32, 32, 34, 35, 40, 72, 58, 58, 36, 33, 34, 42, 43, 41, 40, 40, 40, 38, 44 } :
                new[] { 42, 40, 48, 45, 34, 36, 42, 105, 40, 36, 44, 60, 65, 50, 45, 45 };
        }

        static int VisibleBottom(byte[] pixels)
        {
            for (int y = CellH - 1; y >= 0; y--)
                for (int x = 0; x < CellW; x++)
                    if (pixels[(y * CellW + x) * 4 + 3] >= 64) return y;
            return -1;
        }

        // The new optional 24-cell track is isolated from the old 16-cell slot. Both
        // must start/end on the identical same-skin neutral, contain actual unique
        // interiors, and keep the flight shallow. Do this only during skin preparation.
        static Anim ReadLightJump(BitmapSource[,] source, int row, int count, byte[] scan)
        {
            if (source == null || source.GetLength(1) != 8 || source.GetLength(0) < row + count / 8 ||
                (count != 16 && count != 24) || !HasV3Ink(source[0,0], scan)) return null;
            var neutral = new byte[CellW * CellH * 4];
            var pixels = new byte[neutral.Length];
            source[0,0].CopyPixels(neutral, CellW * 4, 0);
            int ground = VisibleBottom(neutral);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool airborne = false;
            using (var sha = SHA256.Create())
            {
                for (int i = 0; i < count; i++)
                {
                    BitmapSource frame = source[row + i/8, i%8];
                    if (!HasV3Ink(frame, scan)) return null;
                    frame.CopyPixels(pixels, CellW * 4, 0);
                    int floor = VisibleBottom(pixels);
                    if (floor < ground - MaxLightJumpLift || floor > ground + 4) return null;
                    airborne |= floor <= ground - 3;
                    if (i == 0 || i == count - 1)
                    {
                        if (!neutral.SequenceEqual(pixels)) return null;
                        if (i == count - 1) continue; // exact neutral intentionally repeats at end
                    }
                    if (!seen.Add(Convert.ToBase64String(sha.ComputeHash(pixels)))) return null;
                }
            }
            return airborne ? new Anim(row, true, LightJumpTiming(count)) : null;
        }

        Anim V3Track(string key)
        {
            Anim a;
            return v3Tracks.TryGetValue(key, out a) ? a : null;
        }
        bool HasV3Track(string key) { return V3Track(key) != null; }
        static string V3AnimationKey(string name)
        {
            if (name == "jumping") return "jump";
            if (name == "waving") return "wave";
            if (name == "failed") return "fail";
            if (name == "running-right") return "run-right";
            if (name == "running-left") return "run-left";
            return name;
        }

        bool CanUseAnimation(string name)
        {
            return Anims.ContainsKey(name) || HasV3Track(V3AnimationKey(name));
        }

        // 预备跳跃只能占用当前空位，不排到失败或其他动作之后。投球可接管悬停预备。
        string jumpPreparation;
        void PrepareInteractionJump(string followUp)
        {
            if (!cfg.RichMotion || !HasV3Track(followUp))
            {
                Overlay("jumping", 1);
                return;
            }
            if (ResultActive(clock.Elapsed.TotalMilliseconds) || (overlay.HasValue && jumpPreparation == null)) return;
            if (!overlay.HasValue) Overlay("jumping", 1);
            jumpPreparation = followUp;
        }

        bool CanGreetSubagent()
        {
            if (FocusQuiet || ResultOwnsSprite()) return false;
            string state = BaseState();
            return state != "waiting" && state != "failed";
        }

        bool OptionalOverlay(string name)
        {
            if (!cfg.RichMotion || !HasV3Track(name)) return false;
            // 摸头已记账，结果展示期间不排队，也不触发调用方的弹跳回退。
            if (name == "pat" && ResultActive(clock.Elapsed.TotalMilliseconds)) return true;
            if (name == "subagent" && !CanGreetSubagent()) return false;
            if (jumpPreparation == name && overlay.HasValue && overlay.Value.Key == "jumping")
                FinishOverlay();
            // 低优先级手势不能挤掉已排队的任务反馈。
            if (overlays.Count >= MaxOverlayQueue) return true;
            Overlay(name, 1);
            return true;
        }

        static bool HasMotionRow(BitmapSource[,] source, int row, byte[] scan)
        {
            if (source == null || source.GetLength(1) != 8 || source.GetLength(0) <= row) return false;
            for (int col = 0; col < 8; col++)
            {
                BitmapSource f = source[row, col];
                if (f == null || f.PixelWidth != CellW || f.PixelHeight != CellH || !HasSitInk(f, scan)) return false;
            }
            return true;
        }

        static bool HasBasicJumpMotion(BitmapSource[,] source, byte[] scan)
        {
            if (source == null || source.GetLength(0) <= 4 || source.GetLength(1) < 5) return false;
            byte[] first = new byte[CellW * CellH * 4], current = new byte[first.Length];
            bool different = false;
            for (int c = 0; c < 5; c++)
            {
                BitmapSource f = source[4, c];
                if (!HasV3Ink(f, scan)) return false;
                f.CopyPixels(c == 0 ? first : current, CellW * 4, 0);
                if (c > 0 && !first.SequenceEqual(current)) different = true;
            }
            return different;
        }

        static int VisibleLookDifference(byte[] a, byte[] b)
        {
            int changed = 0;
            for (int i = 0; i < a.Length; i += 4)
                if (Math.Abs(a[i] - b[i]) + Math.Abs(a[i+1] - b[i+1]) +
                    Math.Abs(a[i+2] - b[i+2]) + Math.Abs(a[i+3] - b[i+3]) > 32) changed++;
            return changed;
        }

        static bool HasHeadFollowArt(BitmapSource[,] source, byte[] scan)
        {
            if (source == null || source.GetLength(0) < 11 || source.GetLength(1) < 8) return false;
            BitmapSource neutral = source[0,0];
            if (!HasV3Ink(neutral, scan)) return false;
            // A real head turn changes hundreds of upper-body pixels, not just a few iris pixels.
            // This one-time check keeps old/static wardrobe sheets on the legacy convention.
            var area = new Int32Rect(0, 0, CellW, 100);
            var basePixels = new byte[CellW * 100 * 4];
            neutral.CopyPixels(area, basePixels, CellW * 4, 0);
            var prior = new List<byte[]>();
            for (int i = 0; i < 16; i++)
            {
                BitmapSource f = source[9+i/8,i%8];
                if (!HasV3Ink(f, scan)) return false;
                if (i != 4 && i != 8 && i != 12) continue;
                var current = new byte[basePixels.Length];
                f.CopyPixels(area, current, CellW * 4, 0);
                if (VisibleLookDifference(basePixels, current) < 256 ||
                    prior.Any(p => VisibleLookDifference(p, current) < 256)) return false;
                prior.Add(current);
            }
            return true;
        }

        static PreparedSkin PrepareMotionRows(string loadedName, BitmapSource[,] source, byte[] scan)
        {
            var next = new PreparedSkin { Name = loadedName, Frames = source };
            bool builtIn = IsBuiltInSkin(loadedName);
            if (builtIn)
            {
                next.BasicJumpMoves = HasBasicJumpMotion(source, scan);
                next.HeadFollow = HasHeadFollowArt(source, scan);
                for (int i = 0; i < MotionV3Tracks.Length; i++)
                {
                    string key = MotionV3Tracks[i];
                    Anim track = ReadV3Track(source, key, MotionV3FirstRow + 2 * i, scan);
                    if (track != null) next.Tracks.Add(key, track);
                }
                Anim light = string.Equals(loadedName, Program.DefaultSprite, StringComparison.OrdinalIgnoreCase) ?
                    ReadLightJump(source, ClassicLongJumpRow, 24, scan) : null;
                if (light == null)
                    light = ReadLightJump(source, MotionV3FirstRow + 2 * Array.IndexOf(MotionV3Tracks, "jump"), 16, scan);
                if (light != null)
                {
                    next.Tracks["jump"] = light;
                    next.LightJump = true;
                }
                Anim rest;
                if (string.Equals(loadedName, Program.CasualSprite, StringComparison.OrdinalIgnoreCase) &&
                    next.Tracks.TryGetValue("rest", out rest) && rest.Dur.Length == 12)
                    next.Tracks.Add("wake", new Anim(rest.RowAt(8), false, rest.Dur.Skip(8).Take(4).ToArray()));
            }
            if (builtIn || string.Equals(loadedName, MotionV2Skin, StringComparison.OrdinalIgnoreCase))
            {
                next.Jump = HasMotionRow(source, MotionJumpRow, scan);
                next.Wave = HasMotionRow(source, MotionWaveRow, scan);
                next.Celebrate = HasMotionRow(source, MotionCelebrateRow, scan);
            }
            return next;
        }

        void ConfigureMotionRows(string loadedName, BitmapSource[,] source)
        {
            ApplyMotionRows(PrepareMotionRows(loadedName, source, sitScan));
        }

        void ApplyMotionRows(PreparedSkin next)
        {
            string loadedName = next.Name;
            loadedMotionV3 = IsBuiltInSkin(loadedName);
            wardrobeV3 = loadedMotionV3 && !string.Equals(loadedName, Program.DefaultSprite, StringComparison.OrdinalIgnoreCase);
            casualV3 = string.Equals(loadedName, Program.CasualSprite, StringComparison.OrdinalIgnoreCase);
            loadedMotionV2 = loadedMotionV3 || string.Equals(loadedName, MotionV2Skin, StringComparison.OrdinalIgnoreCase);
            v3Tracks = next.Tracks;
            motionV2Jump = next.Jump;
            motionV2Wave = next.Wave;
            motionV2Celebrate = next.Celebrate;
            basicJumpMoves = next.BasicJumpMoves;
            modernHeadFollow = next.HeadFollow;
            lightweightJump = next.LightJump;
            // 皮肤热切换时动画可能恰在第8帧；回退五帧皮肤不得保留越界索引。
            frameIdx = 0;
            frameElapsed = curFrameDur = 0;
            actionFrame = actionSheetKey = null;
            sitColumns = -1;
            ResetIdleGlance();
            ResetClassicWorkBridges();
            if (actionTorso != null) ResetActionLayer();
        }

        Anim ActiveAnimation(string name)
        {
            Anim a = V3Track(V3AnimationKey(name));
            if (a != null) return a;
            // A queued interaction may outlive a skin switch. Re-resolve its same-skin
            // fallback, rather than indexing a repeated neutral base row on a wardrobe.
            if (name == "pat" || name == "play") name = "jumping";
            else if (name == "subagent") name = "running";
            else if (name == "rest" || name == "wake") name = "idle";
            a = V3Track(V3AnimationKey(name));
            if (a != null) return a;
            if (name == "jumping")
            {
                if (motionV2Jump) return MotionJumpAnim;
                // A malformed/static legacy jump should not swallow feedback. Its real
                // same-outfit greeting is a visible acknowledgement, not a fake success.
                if (loadedMotionV3 && !basicJumpMoves && (a = V3Track("wave")) != null) return a;
            }
            if (name == "waving" && motionV2Wave) return MotionWaveAnim;
            return Anims.TryGetValue(name, out a) ? a : Anims["idle"];
        }

        bool CosmeticBeforeApproval(string name)
        {
            return name == "jumping" || IsLife48Egg(name) || (loadedMotionV3 && (name == "pat" || name == "play" || name == "subagent" || name == "wake" || name == "celebrate"));
        }

        void InterruptExpandedJumpForWait()
        {
            // 新动作不能延迟真正的授权招手。只清理视觉上的过时动作；
            // 不碰会话、气泡、经验及其他等待播放的动作。
            if (!loadedMotionV3 && !motionV2Jump && !motionV2Celebrate) return;
            RemoveVisualOverlays(CosmeticBeforeApproval);
        }

        void InterruptV3CosmeticsForResult()
        {
            if (!loadedMotionV3 || BaseState() == "waiting") return;
            // 确定的任务结果接管视觉，避免在接球或子代理提示期间消耗庆祝时序。
            RemoveVisualOverlays(name => CosmeticBeforeApproval(name) || name == "waving" ||
                name == "failed" || name == "rest" || name == "running-right" || name == "running-left");
        }

        void RemoveVisualOverlays(Predicate<string> remove)
        {
            if ((!overlay.HasValue || !remove(overlay.Value.Key)) &&
                !overlays.Any(item => remove(item.Key))) return;
            int count = overlays.Count;
            for (int i = 0; i < count; i++)
            {
                var pending = overlays.Dequeue();
                if (!remove(pending.Key)) overlays.Enqueue(pending);
            }
            if (overlay.HasValue && remove(overlay.Value.Key)) FinishOverlay();
            lastOverlayKey = overlays.Count > 0 ? overlays.Last().Key : null;
        }

        void FinishOverlay()
        {
            jumpPreparation = null;
            overlay = overlays.Count > 0 ? (KeyValuePair<string, int>?)overlays.Dequeue() : null;
            if (overlays.Count == 0) lastOverlayKey = null;
            frameIdx = 0;
            frameElapsed = curFrameDur = 0;
        }

        bool IsIdleHoldFrame(int step)
        {
            Anim idle = ActiveAnimation("idle");
            if (step < 0 || step >= idle.Dur.Length) return false;
            if (HasV3Track("idle")) return step == 0 || step == idle.Dur.Length - 1;
            return idle.Column(step) == 0 || idle.Column(step) == 5;
        }

        // 供矢量动作同步使用：到达末帧后保持，不重新从第一格开始。
        static int FrameStepAt(Anim anim, double age)
        {
            for (int i = 0; i < anim.Dur.Length - 1; i++)
            {
                if (age < anim.Dur[i]) return i;
                age -= anim.Dur[i];
            }
            return anim.Dur.Length - 1;
        }
        static int FrameColumnAt(Anim anim, double age) { return anim.Column(FrameStepAt(anim, age)); }
        static int FrameCellAt(Anim anim, double age) { return anim.CellAt(FrameStepAt(anim, age)); }

        static int TrackRangeMs(Anim anim, int first, int last)
        {
            int ms = 0; for (int i = first; i <= last; i++) ms += anim.Dur[i]; return ms;
        }
        static int TrackRangeStep(Anim anim, int first, int last, double age, bool loop)
        {
            if (loop) age %= TrackRangeMs(anim, first, last);
            for (int i = first; i < last; i++)
            {
                if (age < anim.Dur[i]) return i;
                age -= anim.Dur[i];
            }
            return last;
        }
        void UseActionRange(Anim anim, int first, int last, double age, bool loop)
        {
            if (frames == null || anim == null) return;
            int step = TrackRangeStep(anim, first, last, age, loop);
            actionFrame = frames[anim.RowAt(step), anim.Column(step)];
        }

        void UseActionTrack(Anim anim, double age, bool loop)
        {
            if (frames == null || anim == null) return;
            int step = FrameStepAt(anim, loop ? age % anim.TotalMs : age);
            actionFrame = frames[anim.RowAt(step), anim.Column(step)];
        }

        double FrameDur(string animName, int idx)
        {
            Anim a = ActiveAnimation(animName);
            if (animName == "idle" && IsIdleHoldFrame(idx))
                return idx == 0 ? 1450 + rnd.Next(1401) : 700 + rnd.Next(751);
            return a.Dur[idx];
        }

        void TriggerSquash(double sx, double sy, double durMs)
        {
            squashOn = true;
            WakeFrameRate();
            squashStart = clock.Elapsed.TotalMilliseconds;
            squashDur = durMs;
            squashSx = sx;
            squashSy = sy;
            if (squashTx == null) squashTx = new ScaleTransform(1, 1);
            sprite.RenderTransformOrigin = new Point(0.5, 1.0);
            if (sprite.RenderTransform != squashTx) sprite.RenderTransform = squashTx;
        }

        void UpdateSquash()
        {
            if (!squashOn) return;
            double p = (clock.Elapsed.TotalMilliseconds - squashStart) / squashDur;
            if (p >= 1)
            {
                squashOn = false;
                sprite.RenderTransform = null; // 结束立即置回 null，保持软件渲染零额外开销
                return;
            }
            double env = Math.Exp(-4.5 * p) * Math.Cos(p * Math.PI * 1.5);
            squashTx.ScaleX = 1.0 + (squashSx - 1.0) * env;
            squashTx.ScaleY = 1.0 + (squashSy - 1.0) * env;
        }

        // 偶尔自主瞥一眼，复用已绘制的 16 个视线方向，不拉伸身体、不依赖鼠标移动。
        const double IdleGlanceMs = 1130;
        double idleGlanceStart = -1, nextIdleGlance = -1;
        bool idleGlanceRight;

        static int IdleGlanceCell(double age, bool right)
        {
            if (age < 110 || age >= 970) return 0;
            if (age < 260 || age >= 820) return right ? 73 : 87;
            return right ? 74 : 86;
        }

        void ResetIdleGlance()
        {
            idleGlanceStart = nextIdleGlance = -1;
        }

        int IdleGlance()
        {
            if (curAnim != "idle" || !cfg.RichMotion || !cfg.LifeEnabled || FocusQuiet ||
                wardrobeV3 ||
                overlay.HasValue || overlays.Count > 0 ||
                pressed || dragging || throwing || walking || perched || perchArriving || perchReturning ||
                gameOn || ballOn || looking || lifeNapping || lifePeeking || away ||
                lastIdleSeconds >= AwaySeconds || actionFrame != null)
            {
                ResetIdleGlance();
                return -1;
            }
            double now = clock.Elapsed.TotalMilliseconds;
            if (idleGlanceStart >= 0)
            {
                double age = now - idleGlanceStart;
                if (age < IdleGlanceMs) return IdleGlanceCell(age, idleGlanceRight);
                ResetIdleGlance();
            }
            if (nextIdleGlance < 0) nextIdleGlance = now + 9000 + rnd.Next(8001);
            if (now < nextIdleGlance || !IsIdleHoldFrame(frameIdx) || curFrameDur - frameElapsed < IdleGlanceMs)
                return -1;
            idleGlanceStart = now;
            idleGlanceRight = rnd.Next(2) == 0;
            WakeFrameRate();
            return IdleGlanceCell(0, idleGlanceRight);
        }

        int RestHoldStep(Anim anim)
        {
            return casualV3 && anim.Dur.Length == 12 ? 7 : anim.Dur.Length - 1;
        }

        // Only finite overlays can spend a full away tick. Keep the normal time
        // limit for physics, looping base animations and the idle-to-blink transition.
        bool ThrottledOverlay
        {
            get
            {
                return overlay.HasValue && overlay.Value.Key == curAnim && !walking && !dragging &&
                    (away || lastIdleSeconds >= AwaySeconds || (tickTimer != null && tickTimer.Interval == AwayTickSpan)) &&
                    HasMotion48(V3AnimationKey(curAnim));
            }
        }

        void Advance(double dt)
        {
            // TickAt 先更新视线再更新生活姿势。入睡当帧也要直接回到待机，跳过转头过渡帧。
            if (lifeNapping && curAnim == "look")
            {
                ResetCursorLook();
                curAnim = "idle";
                frameIdx = 0;
                frameElapsed = curFrameDur = 0;
                dt = 0;
            }
            if (curAnim != "idle") ResetIdleGlance();
            if (curAnim == "look")
            {
                int li = lookIdx < 0 ? 0 : lookIdx;
                int r = li < 8 ? 9 : 10, c = li % 8;
                SetFrame(r, c);
                return;
            }
            Anim a = ActiveAnimation(curAnim);
            // A scheduled V4 personal moment begins at an idle hold and owns its
            // render until completion; do not silently consume the dense idle sequence.
            if (curAnim == "idle" && IsMotion48(a) && v4Moment >= 0 && UsesV4Frame)
            {
                SetFrame(a.RowAt(frameIdx), a.Column(frameIdx));
                return;
            }
            if (curFrameDur <= 0) curFrameDur = FrameDur(curAnim, frameIdx);
            frameElapsed += dt;
            while (frameElapsed >= curFrameDur)
            {
                frameElapsed -= curFrameDur;
                frameIdx++;
                if (curAnim == "rest" && !overlay.HasValue && frameIdx > RestHoldStep(a))
                {
                    frameIdx = RestHoldStep(a);
                    frameElapsed = 0;
                    curFrameDur = FrameDur(curAnim, frameIdx);
                    break;
                }
                if (frameIdx >= a.Dur.Length)
                {
                    if (overlay.HasValue && overlay.Value.Key == curAnim && !dragging && !walking)
                    {
                        int left = overlay.Value.Value - 1;
                        if (left > 0)
                        {
                            overlay = new KeyValuePair<string, int>(curAnim, left);
                        }
                        else
                        {
                            FinishOverlay();
                            if (overlay.HasValue)
                            {
                                curAnim = overlay.Value.Key;
                            }
                            else
                            {
                                string next = BaseState();
                                if (ShouldRestAway(next)) { next = "rest"; WakeFrameRate(); }
                                if (next == "idle" && looking)
                                {
                                    curAnim = "look";
                                    frameIdx = 0; frameElapsed = 0; curFrameDur = 0;
                                    int li = lookIdx < 0 ? 0 : lookIdx;
                                    SetFrame(li < 8 ? 9 : 10, li % 8);
                                    return;
                                }
                                curAnim = next;
                            }
                            a = ActiveAnimation(curAnim);
                            frameIdx = 0; frameElapsed = 0;
                            curFrameDur = FrameDur(curAnim, 0);
                            break;
                        }
                    }
                    frameIdx = 0;
                }
                curFrameDur = FrameDur(curAnim, frameIdx);
                // 长时间待机保持原有节电节奏，仅在眼睛动作进入时临时提到 33ms。
                // 丢掉来自慢速 Tick 的余量，让第一个短帧不会被 120ms 的旧 Tick 吃掉。
                if (curAnim == "idle" && !UsesV4Frame && !IsIdleHoldFrame(frameIdx) &&
                    lastIdleSeconds < AwaySeconds && tickTimer != null && tickTimer.Interval >= IdleTickSpan)
                {
                    frameElapsed = 0;
                    WakeFrameRate();
                    break;
                }
                // Dense authored tracks prefer preserving the next pose across a slow tick.
                if (IsMotion48(a) && frameElapsed >= curFrameDur && !ThrottledOverlay)
                {
                    frameElapsed = 0;
                    break;
                }
            }
            // When a valid V4 rig owns autonomous idle expressions, don't advance an invisible
            // legacy glance state. Cursor-directed Look still uses the original look atlas.
            bool layeredIdle = UsesV4Frame;
            if (layeredIdle) ResetIdleGlance();
            int glance = curAnim == "idle" && !layeredIdle ? IdleGlance() : -1;
            if (glance >= 0) SetFrame(glance / 8, glance % 8);
            else SetFrame(a.RowAt(frameIdx), a.Column(frameIdx));
        }

        BitmapSource shown;
        void SetFrame(int r, int c)
        {
            // 动作只替换本次显示帧，原动画的计时、队列和眨眼照常推进。换肤时立即丢弃旧帧。
            var f = actionFrame != null && actionSheetKey == frames[0, 0] ? actionFrame : frames[r, c];
            f = V4Frame(f);
            if (f != shown) { shown = f; sprite.Source = f; }
        }

        void Overlay(string name, int loops)
        {
            if (!CanUseAnimation(name) || loops <= 0) return;
            // A real interaction never queues behind a spontaneous idle performance.
            if (!IsLife48Egg(name) && overlay.HasValue && IsIdleLifeEgg(overlay.Value.Key)) CancelIdleLifeEgg();
            WakeFrameRate();
            if (!overlay.HasValue)
            {
                jumpPreparation = null;
                overlay = new KeyValuePair<string, int>(name, loops);
                return;
            }
            if (overlays.Count == 0 && overlay.Value.Key == name)
            {
                jumpPreparation = null; // 已与另一个独立跳跃合并，不能再作为预备动作撤销。
                overlay = new KeyValuePair<string, int>(name, Math.Min(Math.Max(overlay.Value.Value, loops), 3));
                return;
            }
            if (overlays.Count > 0 && lastOverlayKey == name) return;
            while (overlays.Count >= MaxOverlayQueue) overlays.Dequeue();
            overlays.Enqueue(new KeyValuePair<string, int>(name, loops));
            lastOverlayKey = name;
        }

        string BaseState()
        {
            string best = "idle";
            foreach (var s in sessions.Values)
                if (Priority[s.State] > Priority[best]) best = s.State;
            return best;
        }

        const int StuckMinutes = 10;

        static int StepLook(int cur, int target, int maxStep)
        {
            int diff = (target - cur + 16) % 16;
            if (diff > 8) diff -= 16;
            if (Math.Abs(diff) <= maxStep) return target;
            return (cur + Math.Sign(diff) * maxStep + 16) % 16;
        }

        static bool CursorLookAllowed(bool enabled, bool dragging, bool walking, string state)
        {
            return enabled && !dragging && !walking && state == "idle";
        }
        static bool CursorLookSuspended(double dx, double dy, double width, double stationarySeconds, bool hovered)
        {
            double dist = Math.Sqrt(dx * dx + dy * dy);
            return stationarySeconds > 3 || dist < width * 0.4 || dist > 1100 || hovered;
        }
        static int CursorLookSector(double dx, double dy, int previous)
        {
            double ang = (Math.Atan2(dx, -dy) * 180 / Math.PI + 360) % 360; // 0=上，4=右，8=下，12=左
            int target = (int)Math.Round(ang / 22.5) % 16;
            if (previous >= 0 && previous != target)
            {
                double center = previous * 22.5;
                if (Math.Abs(((ang - center) + 540) % 360 - 180) < 14) target = previous;
            }
            return target;
        }
        static int SideLookBridge(int direction)
        {
            // One less-turned, same-side diagonal for pronounced yaw. Up/down
            // need no lateral detour; all other directions return directly.
            if (direction >= 3 && direction <= 5) return direction <= 4 ? 2 : 6;
            if (direction >= 11 && direction <= 13) return direction <= 11 ? 10 : 14;
            return -1;
        }
        static int AdvanceCursorLook(int current, int target, bool explicitNeutral)
        {
            // For the newly drawn classic set, sector 0 is a real upward head pose,
            // not the frontal resting body. Enter toward the cursor, using a bounded
            // same-side intermediate only for an extreme lateral pose.
            if (current < 0)
            {
                if (!explicitNeutral) return StepLook(0, target, 2);
                int bridge = SideLookBridge(target);
                return bridge >= 0 ? bridge : target;
            }
            int ringDiff = (target - current + 16) % 16;
            if (ringDiff > 8) ringDiff -= 16;
            return StepLook(current, target, Math.Abs(ringDiff) >= 4 ? 2 : 1);
        }
        static int ReturnCursorLook(int current, bool explicitNeutral)
        {
            // Returning a downward pose via a half-circle of unrelated left/right/up
            // head directions looks like chasing another cursor. The modern resting
            // pose lives in the idle track; use at most one same-side bridge pose. Custom sheets
            // retain their original neutral-at-zero convention.
            return explicitNeutral ? SideLookBridge(current) : current <= 0 ? -1 : StepLook(current, 0, 2);
        }

        void ResetCursorLook()
        {
            looking = false;
            lookIdx = -1;
        }

        void UpdateLook(DateTime t, string baseState)
        {
            if (!CursorLookAllowed(cfg.LookAtCursor, dragging, walking, baseState))
            {
                ResetCursorLook();
                return;
            }
            Point c = CursorDip();
            if ((c - lastCursor).Length > 2) { lastCursor = c; lastCursorMove = t; }
            // Sampling continues while a modern authored action owns the sprite, but do
            // not turn its invisible head. Otherwise pat/recovery ending could cut straight
            // to an extreme 90-degree pose; the next visible look starts from the neutral.
            // TickAt 先更新视线，再由 UpdateActions 把持物稳态切到收起第一帧。
            bool hiddenByProp = classicPropHandoff.Row >= 0 || ClassicSuccessRecoveryActive(lastTickMs);
            bool hiddenClassicLook = loadedMotionV3 && (!wardrobeV3 || lightweightJump) && modernHeadFollow &&
                (overlay.HasValue || (actionVisible && !perched && workPose != WorkPose.Rest));
            // 午睡只暂停转头，醒来时仍按光标实际静止时长判断。
            if (lifeNapping || hiddenByProp || hiddenClassicLook)
            {
                ResetCursorLook();
                return;
            }
            double fx0 = Left + Width / 2, fy0 = Top + BubbleArea + spriteH * 0.32;
            double dx = c.X - fx0, dy = c.Y - fy0;
            bool explicitNeutral = modernHeadFollow;
            if (CursorLookSuspended(dx, dy, spriteW, (t - lastCursorMove).TotalSeconds, sprite.IsMouseOver))
            {
                int next = looking ? ReturnCursorLook(lookIdx, explicitNeutral) : -1;
                if (lookIdx != next) WakeFrameRate();
                lookIdx = next; looking = next >= 0;
                return;
            }
            int targetIdx = CursorLookSector(dx, dy, lookIdx);
            if (lookIdx != targetIdx)
            {
                WakeFrameRate();
                lookIdx = AdvanceCursorLook(lookIdx, targetIdx, explicitNeutral);
            }
            looking = true;
        }

        // ------------------------------------------------------------ 特效

        static readonly Brush[] GlowSteps = Steps(MakeGlow);
        static Brush MakeGlow(double a)
        {
            var b = new RadialGradientBrush();
            b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xD8), a), 0));
            b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0xE0, 0xD8, 0xFF, 0x7A), a), 0.35));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x9A, 0xF5, 0x6A), 1));
            return b;
        }

        // 飞出去的萤火与特效粒子：完全由 30fps Tick 纯数学插值驱动（无 DoubleAnimation 时钟，不用 Opacity 动画）
        class Spark
        {
            public FrameworkElement E;
            public Brush[] Steps;
            public double Start, Dur;
            public double X0, Y0, X1, Y1;
            public bool EaseOutX, EaseOutY;
            public double SwayAmp, SwayFreq, SwayPhase;
            public double Gravity;
        }
        readonly List<Spark> sparks = new List<Spark>();

        void UpdateSparks()
        {
            if (sparks.Count == 0) return;
            double now = clock.Elapsed.TotalMilliseconds;
            for (int i = sparks.Count - 1; i >= 0; i--)
            {
                var sp = sparks[i];
                double p = (now - sp.Start) / sp.Dur;
                if (p >= 1) { fx.Children.Remove(sp.E); sparks.RemoveAt(i); continue; }
                if (p <= 0)
                {
                    if (sp.E.Visibility != Visibility.Hidden) sp.E.Visibility = Visibility.Hidden;
                    continue;
                }
                double tx = sp.EaseOutX ? 1.0 - (1.0 - p) * (1.0 - p) : p;
                double ty = sp.EaseOutY ? 1.0 - (1.0 - p) * (1.0 - p) : p;
                double x = sp.X0 + (sp.X1 - sp.X0) * tx;
                if (sp.SwayAmp != 0) x += Math.Sin(p * sp.SwayFreq + sp.SwayPhase) * sp.SwayAmp;
                double y = sp.Y0 + (sp.Y1 - sp.Y0) * ty + sp.Gravity * p * p;
                Canvas.SetLeft(sp.E, x);
                Canvas.SetTop(sp.E, y);

                double a = p < 0.25 ? p / 0.25 : p < 0.55 ? 1 - 0.3 * (p - 0.25) / 0.3 : 0.7 * (1 - (p - 0.55) / 0.45);
                Brush b = Step(sp.Steps ?? GlowSteps, a);
                var sh = sp.E as Shape;
                if (sh != null) { if (sh.Fill != b) sh.Fill = b; }
                else { var tb = (TextBlock)sp.E; if (tb.Foreground != b) tb.Foreground = b; }
                var vis = a > 0 ? Visibility.Visible : Visibility.Hidden;
                if (sp.E.Visibility != vis) sp.E.Visibility = vis;
            }
        }

        void Fireflies(int n)
        {
            if (n > 0) WakeFrameRate();
            double now = clock.Elapsed.TotalMilliseconds;
            double k = Math.Max(scale, 0.6);
            for (int i = 0; i < n; i++)
            {
                double size = 9 * k;
                var e = new Ellipse { Width = size, Height = size, Fill = GlowSteps[0], Visibility = Visibility.Hidden, IsHitTestVisible = false };
                double x0 = spriteW * (0.15 + 0.7 * rnd.NextDouble()), y0 = spriteH * (0.45 + 0.45 * rnd.NextDouble());
                double x1 = x0 + (rnd.NextDouble() - 0.5) * 50 * scale;
                double y1 = y0 - spriteH * (0.45 + 0.35 * rnd.NextDouble());
                Canvas.SetLeft(e, x0); Canvas.SetTop(e, y0);
                fx.Children.Add(e);
                sparks.Add(new Spark
                {
                    E = e,
                    Start = now + i * 110,
                    Dur = 1500 + rnd.Next(900),
                    X0 = x0, Y0 = y0, X1 = x1, Y1 = y1,
                    EaseOutX = false, EaseOutY = true,
                    SwayAmp = 4 * k, SwayFreq = 2 * Math.PI, SwayPhase = rnd.NextDouble() * 2 * Math.PI,
                });
            }
        }

        // ------------------------------------------------------------ 打节拍、测试结果、离开打盹、节日

        static readonly FontFamily SymbolFont = new FontFamily("Segoe UI Symbol");
        static Brush[] GlowOf(Color c)
        {
            return Steps(a =>
            {
                var b = new RadialGradientBrush();
                b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0xFF, (byte)((c.R + 255) / 2), (byte)((c.G + 255) / 2), (byte)((c.B + 255) / 2)), a), 0));
                b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0xE8, c.R, c.G, c.B), a), 0.4));
                b.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1));
                return b;
            });
        }
        static readonly Brush[] GlowGold = GlowOf(Color.FromRgb(0xFF, 0xC8, 0x3A)), GlowRed = GlowOf(Color.FromRgb(0xFF, 0x4D, 0x4D)),
            GlowPink = GlowOf(Color.FromRgb(0xFF, 0x6F, 0xB0)), GlowBlue = GlowOf(Color.FromRgb(0x4F, 0xB6, 0xFF)),
            GlowPurple = GlowOf(Color.FromRgb(0xA8, 0x6B, 0xFF)), GlowOrange = GlowOf(Color.FromRgb(0xFF, 0x8C, 0x2E)),
            GlowGreen = GlowOf(Color.FromRgb(0x5C, 0xD6, 0x5C));
        static readonly Brush[][] Colorful = { GlowRed, GlowGold, GlowPink, GlowBlue, GlowPurple, GlowGreen };
        static readonly Brush[] HeartInk = SolidSteps(Color.FromRgb(0xFF, 0x5E, 0x9C)), SnowInk = SolidSteps(Color.FromRgb(0x8E, 0xC8, 0xF2)),
            ZInk = SolidSteps(Color.FromRgb(0x6F, 0x8F, 0xBF));

        static Ellipse Dot(double size) { return new Ellipse { Width = size, Height = size }; }
        static TextBlock Glyph(string text, double size) { return new TextBlock { Text = text, FontSize = size, FontWeight = FontWeights.Bold, FontFamily = SymbolFont }; }

        // 一个从 (x0,y0) 飘到 (x1,y1) 的小东西；完全由 30fps UpdateSparks 驱动（无 DoubleAnimation，不用 Opacity）
        void Particle(FrameworkElement e, Brush[] steps, double x0, double y0, double x1, double y1, double dur, double delay, bool easeOut, double swayAmp = 0, double gravity = 0)
        {
            if (!away) WakeFrameRate();
            e.IsHitTestVisible = false;
            e.Visibility = Visibility.Hidden;
            Canvas.SetLeft(e, x0); Canvas.SetTop(e, y0);
            fx.Children.Add(e);
            sparks.Add(new Spark
            {
                E = e,
                Steps = steps,
                Start = clock.Elapsed.TotalMilliseconds + delay,
                Dur = dur,
                X0 = x0, Y0 = y0, X1 = x1, Y1 = y1,
                EaseOutX = easeOut, EaseOutY = easeOut,
                SwayAmp = swayAmp, SwayFreq = 2.5 * Math.PI, SwayPhase = rnd.NextDouble() * 2 * Math.PI,
                Gravity = gravity,
            });
        }

        void Firework(double x, double y, Brush[] steps, int n, double delay)
        {
            double k = Math.Max(scale, 0.6);
            for (int i = 0; i < n; i++)
            {
                double ang = 2 * Math.PI * i / n + rnd.NextDouble() * 0.3, r = (36 + rnd.Next(16)) * k;
                Particle(Dot(7 * k), steps, x, y, x + Math.Cos(ang) * r, y + Math.Sin(ang) * r, 900 + rnd.Next(300), delay, true, 0, 16 * k);
            }
        }

        void FireworkShow()
        {
            for (int j = 0; j < 3; j++)
                Firework(spriteW * (0.2 + 0.6 * rnd.NextDouble()), spriteH * (0.05 + 0.25 * rnd.NextDouble()), Colorful[rnd.Next(Colorful.Length)], 12, j * 380);
        }

        void Confetti(int n)
        {
            double k = Math.Max(scale, 0.6), x0 = spriteW * 0.5, y0 = spriteH * 0.5;
            for (int i = 0; i < n; i++)
                Particle(Dot(7 * k), Colorful[i % Colorful.Length], x0, y0, x0 + (rnd.NextDouble() - 0.5) * spriteW * 0.9, y0 - spriteH * (0.3 + 0.4 * rnd.NextDouble()), 1000 + rnd.Next(400), i * 30, true, 6 * k, 24 * k);
        }

        // 跟着工具调用打节拍：工作动作立刻换到下一帧，手边蹦出一颗小光点
        double lastBeat;
        void Beat()
        {
            // 丰富模式由 ActionBeat 合并工具节奏，避免连发时同时创建粒子和快进原动作。
            if (cfg.RichMotion) return;
            double now = clock.Elapsed.TotalMilliseconds;
            if (now - lastBeat < 150 || !IsVisible) return;
            lastBeat = now;
            Anim a;
            if (!overlay.HasValue && !dragging && !walking && Anims.TryGetValue(curAnim, out a))
            {
                a = ActiveAnimation(curAnim);
                if (frameIdx < a.Dur.Length)
                    frameElapsed = Math.Max(frameElapsed, curFrameDur > 0 ? curFrameDur : a.Dur[frameIdx]);
            }
            double k = Math.Max(scale, 0.6), x = spriteW * (0.35 + 0.3 * rnd.NextDouble()), y = spriteH * 0.58;
            Particle(Dot(6 * k), GlowGold, x, y, x + (rnd.NextDouble() - 0.5) * 24 * k, y - 26 * k, 600, 0, true);
        }

        // 测试/编译命令跑完：通过就撒彩色萤火，没过就着急一下
        DateTime passCooldown = DateTime.MinValue;
        void ToolResult(string kind, bool fail)
        {
            string what = kind == "test" ? "测试" : "编译";
            if (fail)
            {
                if (DateTime.Now < failOverlayCooldown) return;
                failOverlayCooldown = DateTime.Now.AddSeconds(10);
                Overlay("failed", 1);
                Say(what + "没过…别急，一起看看哪里不对。", 2, 3500);
                return;
            }
            if (DateTime.Now < passCooldown) return;
            passCooldown = DateTime.Now.AddSeconds(20);
            // 丰富模式由事件入口的 ActionResult 统一播放，冷却只约束萤火、台词和基础跳跃。
            if (!cfg.RichMotion) Overlay("jumping", 1);
            Confetti(14);
            Say(kind == "test" ? "测试全过啦！" : "编译通过～", 1, 3000);
        }

        // 每帧看一眼：打盹时冒 Zzz，节日里飘雪、飘爱心、放烟花
        double nextAmbient;
        int zCount;
        void UpdateAmbient(string baseState)
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (now < nextAmbient || dragging || throwing) return;
            double k = Math.Max(scale, 0.6), W = spriteW, H = spriteH;
            if (away && baseState == "idle" && !walking)
            {
                int z = zCount++ % 3;
                Particle(Glyph(z == 2 ? "Z" : "z", (10 + 4 * z) * k), ZInk, W * 0.6, H * 0.3, W * 0.6 + 26 * k, H * 0.3 - 44 * k, 2600, 0, true);
                nextAmbient = now + (z == 2 ? 2600 : 900);
                return;
            }
            nextAmbient = now + 1000;
            if (festKind == null) return;
            double x = W * rnd.NextDouble();
            switch (festKind)
            {
                case "snow":
                    Particle(Glyph("❄", (9 + rnd.Next(6)) * k), SnowInk, x, -0.2 * H, x + (rnd.NextDouble() - 0.5) * 30 * k, 0.95 * H, 4000 + rnd.Next(1500), 0, false, 12 * k);
                    nextAmbient = now + 700;
                    break;
                case "hearts":
                    x = W * (0.3 + 0.4 * rnd.NextDouble());
                    Particle(Glyph("♥", (12 + rnd.Next(6)) * k), HeartInk, x, 0.45 * H, x + (rnd.NextDouble() - 0.5) * 40 * k, -0.2 * H, 2400, 0, true, 5 * k);
                    nextAmbient = now + 2500;
                    break;
                case "lanterns":
                case "moon":
                    Particle(Dot((10 + rnd.Next(5)) * k), festKind == "moon" ? GlowGold : (rnd.Next(2) == 0 ? GlowOrange : GlowRed), x, 0.85 * H, x + (rnd.NextDouble() - 0.5) * 30 * k, -0.2 * H, 4200, 0, false, 4 * k);
                    nextAmbient = now + 2200;
                    break;
                case "spooky":
                    Particle(Dot(8 * k), rnd.Next(2) == 0 ? GlowPurple : GlowOrange, x, 0.7 * H, x + (rnd.NextDouble() - 0.5) * 80 * k, 0.1 * H, 2600, 0, true);
                    nextAmbient = now + 1800;
                    break;
                case "leaves":
                    Particle(Dot(8 * k), GlowGreen, x, 0.8 * H, x + (rnd.NextDouble() - 0.5) * 50 * k, 0.05 * H, 3000, 0, true, 8 * k);
                    nextAmbient = now + 2000;
                    break;
                case "fireworks":
                    FireworkShow();
                    nextAmbient = now + 15000;
                    break;
                case "birthday":
                    if (rnd.Next(2) == 0) FireworkShow(); else Confetti(14);
                    nextAmbient = now + 12000;
                    break;
            }
        }

        // ------------------------------------------------------------ 子代理萤火、夜光

        // 有子代理在跑时，身边绕着几颗小萤火（最多 6 颗）
        void UpdateOrbit()
        {
            int n = 0;
            foreach (var s in sessions.Values) n += s.Subagents;
            if (n > 6) n = 6;
            if (n == 0 && orbiters.Count == 0) return;
            while (orbiters.Count < n)
            {
                double size = 7 * Math.Max(scale, 0.6);
                var e = new Ellipse { Width = size, Height = size, Fill = GlowSteps[AlphaSteps], IsHitTestVisible = false };
                orbiters.Add(e);
                fx.Children.Add(e);
            }
            while (orbiters.Count > n) { fx.Children.Remove(orbiters[orbiters.Count - 1]); orbiters.RemoveAt(orbiters.Count - 1); }
            if (n == 0) return;
            double sec = clock.Elapsed.TotalSeconds;
            for (int i = 0; i < n; i++)
            {
                double a = sec * 1.6 + i * 2 * Math.PI / n;
                var e = orbiters[i];
                Canvas.SetLeft(e, spriteW / 2 + Math.Cos(a) * spriteW * 0.42 - e.Width / 2);
                Canvas.SetTop(e, spriteH * 0.58 + Math.Sin(a) * spriteH * 0.08 - e.Height / 2);
                Brush b = Step(GlowSteps, (Math.Sin(a) < 0 ? 0.35 : 0.9) * (0.75 + 0.25 * Math.Sin(sec * 4 + i))); // 转到身后时暗一些
                if (e.Fill != b) e.Fill = b;
            }
        }

        // Lv.20 夜光：晚上 7 点到早上 6 点，身后亮起柔和的萤光（帧率无关指数平滑）
        double NightGlowTarget(DateTime t)
        {
            int h = Program.TestHour >= 0 ? Program.TestHour : t.Hour;
            if ((h < 19 && h >= 6) || curLevel < Growth.GlowLevel) return 0;
            return 0.7 + 0.3 * Math.Sin(clock.Elapsed.TotalSeconds * 1.3);
        }

        void UpdateGlow(DateTime t, double dt)
        {
            double target = NightGlowTarget(t);
            if (nightAlpha <= 0.001 && target == 0) return;
            if (Math.Abs(nightAlpha - target) <= 0.003) return;
            double k = 1.0 - Math.Exp(-Math.Max(dt, 0) / 500.0);
            nightAlpha = target == 0 && nightAlpha < 0.02 ? 0 : nightAlpha + (target - nightAlpha) * k;
            Brush b = Step(NightSteps, nightAlpha);
            if (nightGlow.Fill != b) nightGlow.Fill = b;
            nightGlow.Visibility = nightAlpha > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        double nightAlpha;
        static readonly Brush[] NightSteps = Steps(MakeNightGlow);
        static Brush MakeNightGlow(double a)
        {
            var b = new RadialGradientBrush();
            b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0x55, 0x9E, 0xFF, 0xD8), a), 0));
            b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0x22, 0x7F, 0xE6, 0xC8), a), 0.55));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x7F, 0xE6, 0xC8), 1));
            return b;
        }

        // waiting 态脚下徽章琥珀色呼吸边框：预冻结 12 档 SolidColorBrush（透明 → #F59E0B / #FBBF24），不使用 Opacity 动画
        static readonly SolidColorBrush[] WaitRingBrushes = MakeWaitRingBrushes();
        const double WaitRingPeriodMs = 1400.0;
        int lastWaitRingIdx = -1;

        static SolidColorBrush[] MakeWaitRingBrushes()
        {
            var arr = new SolidColorBrush[12];
            for (int i = 0; i < arr.Length; i++)
            {
                double t = (double)i / (arr.Length - 1);
                byte a = (byte)Math.Round(255.0 * t);
                byte r = (byte)Math.Round(0xF5 + (0xFB - 0xF5) * t);
                byte g = (byte)Math.Round(0x9E + (0xBF - 0x9E) * t);
                byte b = (byte)Math.Round(0x0B + (0x24 - 0x0B) * t);
                arr[i] = Growth.Frozen(Color.FromArgb(a, r, g, b));
            }
            return arr;
        }

        void UpdateWaitRing(string baseState)
        {
            if (badge == null) return;
            if (baseState == "waiting")
            {
                double phase = (clock.Elapsed.TotalMilliseconds % WaitRingPeriodMs) / WaitRingPeriodMs;
                double wave = 0.5 + 0.5 * Math.Sin(phase * Math.PI * 2.0);
                int idx = (int)Math.Round(wave * (WaitRingBrushes.Length - 1));
                if (idx < 0) idx = 0;
                else if (idx >= WaitRingBrushes.Length) idx = WaitRingBrushes.Length - 1;
                if (idx != lastWaitRingIdx)
                {
                    lastWaitRingIdx = idx;
                    badge.BorderBrush = WaitRingBrushes[idx];
                }
            }
            else if (lastWaitRingIdx != -1)
            {
                lastWaitRingIdx = -1;
                badge.BorderBrush = BadgeBorderDefault;
            }
        }
    }
}
