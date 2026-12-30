// V4: fixed-name, selected-skin optional art; independent sparse RGBA layers.
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace FireflyPet
{
    public partial class PetWindow
    {
        BitmapSource[,] v4Rig, v4Bridges, v4Moments;
        byte[][] v4LayerPixels;
        bool[,] v4BridgeValid = new bool[3,2];
        bool[] v4MomentValid = new bool[2];
        bool v4SeatValid;
        readonly Dictionary<int, BitmapSource> v4Composed = new Dictionary<int, BitmapSource>();
        int v4BridgeRow = -1, v4BridgeColumn, v4LastWalkDir, v4Moment = -1;
        bool v4Walking;
        double v4BridgeSince, v4MomentSince, v4NextMoment, v4Now;
        bool v4SuccessBridge, v4IdleEligible, v4SeatActive;
        int v4IdleFace = 1;
        double v4FaceUntil, v4NextBlink = -1, v4NextExpression = -1;
        // Only the short blink needs a fast tick. Gaze/smile are sparse held expressions.
        bool V4BlinkActive { get { return v4IdleEligible && v4IdleFace == 2 && !V4MotionInProgress; } }
        static readonly int[] V4BridgeDur = { 70, 85, 100, 125 };
        const int V4BridgeMs = 380;
        static readonly int[][] V4MomentDur = {
            new[] { 200,180,180,260,400,220,230,350 },
            new[] { 170,160,210,250,310,190,320,350 }
        };
        string Moment48Key(int row) { return row == 0 ? "moment-0" : "moment-1"; }
        int V4MomentMs(int row)
        {
            Anim track = V3Track(Moment48Key(row));
            return IsMotion48(track) ? track.TotalMs : row == 0 ? 2020 : 1960;
        }
        static readonly int[] V4SeatDur = { 700,430,400,500 };
        static readonly int[] V4SeatOrder = { 0,1,0,2 };
        bool V4MotionInProgress { get { return v4BridgeRow >= 0 || v4Moment >= 0; } }
        bool UsesV4Frame
        {
            get
            {
                return actionFrame == null && cfg.RichMotion && !FocusQuiet &&
                    (V4MotionInProgress || (v4IdleEligible && cfg.LifeEnabled && v4LayerPixels != null && !HasMotion48("idle")));
            }
        }

        static BitmapSource[,] LoadV4Companion(string skin, string suffix, int rows, byte[] pixels)
        {
            if (!IsBuiltInSkin(skin)) return null;
            string name = Path.GetFileNameWithoutExtension(skin) + suffix + ".png";
            if (Program.MotionCompanionRows(name) != rows) return null;
            string dir = Path.Combine(Program.AppDir, "assets"), path = ResolveAssetPath(name, Program.AppDir);
            if (!IsSafeFileUnderDir(path, dir)) return null;
            try
            {
                using (var fs = CheckedFile.OpenForRead(path))
                {
                    if (!Program.ValidMotionCompanion(fs, rows)) return null;
                    var bmp = new BitmapImage();
                    bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.StreamSource = fs; bmp.EndInit(); bmp.Freeze();
                    if (bmp.PixelWidth != CellW * 8 || bmp.PixelHeight != CellH * rows) return null;
                    return SliceSheet(bmp, pixels, false, true);
                }
            }
            catch (Exception e) { Program.Log("V4 可选动作素材无效：" + name + " " + e.Message); return null; }
        }

        static void LoadV4Companions(PreparedSkin next, byte[] pixels, byte[] scan)
        {
            next.Rig = LoadV4Companion(next.Name, "-rig", 2, pixels);
            next.Bridges = LoadV4Companion(next.Name, "-transitions", 3, pixels);
            next.Moments = LoadV4Companion(next.Name, "-moments", 2, pixels);
            for (int r = 0; r < 3; r++) for (int group = 0; group < 2; group++)
            {
                bool valid = next.Bridges != null;
                for (int i = 0; valid && i < 4; i++) valid = HasV3Ink(next.Bridges[r,group*4+i], scan);
                next.BridgeValid[r,group] = valid;
            }
            for (int r = 0; r < 2; r++)
            {
                bool valid = next.Moments != null;
                for (int i = 0; valid && i < 8; i++) valid = HasV3Ink(next.Moments[r,i], scan);
                next.MomentValid[r] = valid;
            }
            next.SeatValid = next.Rig != null && HasV3Ink(next.Rig[1,0], scan) &&
                HasV3Ink(next.Rig[1,1], scan) && HasV3Ink(next.Rig[1,2], scan);
            // A rig is usable only if the base and both detached layers are present.
            if (next.Rig == null || !HasV3Ink(next.Rig[0,0], scan) || next.Rig[0,5] == null || next.Rig[0,6] == null) return;
            next.Layers = new byte[8][];
            // These are retained compositing inputs, separate from the shared slicing buffer.
            for (int c = 0; c < 8; c++) if (next.Rig[0,c] != null)
            {
                var p = new byte[CellW * CellH * 4];
                next.Rig[0,c].CopyPixels(p, CellW * 4, 0);
                next.Layers[c] = p;
            }
        }

        void ApplyV4Companions(PreparedSkin next)
        {
            v4Rig = next.Rig; v4Bridges = next.Bridges; v4Moments = next.Moments;
            v4BridgeValid = next.BridgeValid; v4MomentValid = next.MomentValid;
            v4SeatValid = next.SeatValid; v4LayerPixels = next.Layers;
            v4Composed.Clear();
            v4BridgeRow = v4Moment = -1; v4LastWalkDir = 0;
            v4Walking = v4SuccessBridge = v4IdleEligible = v4SeatActive = false;
            v4NextMoment = clock.Elapsed.TotalMilliseconds + 18000;
            ResetV4IdleFace();
        }

        // Pbgra32 premultiplied source-over. All shifts are bounded to one native pixel.
        internal static void V4Blend(byte[] target, byte[] source, int dx, int dy)
        {
            if (source == null) return;
            for (int y = Math.Max(0, -dy); y < Math.Min(CellH, CellH - dy); y++)
                for (int x = Math.Max(0, -dx); x < Math.Min(CellW, CellW - dx); x++)
                {
                    int s = (y * CellW + x) * 4, d = ((y + dy) * CellW + x + dx) * 4;
                    int a = source[s+3]; if (a == 0) continue;
                    for (int c = 0; c < 4; c++) target[d+c] = (byte)Math.Min(255, source[s+c] + (target[d+c] * (255-a) + 127) / 255);
                }
        }

        BitmapSource V4Compose(int face, int hair, int hem)
        {
            int key = face * 9 + (hair + 1) * 3 + hem + 1;
            BitmapSource bmp;
            if (v4Composed.TryGetValue(key, out bmp)) return bmp;
            var p = (byte[])v4LayerPixels[0].Clone();
            V4Blend(p, v4LayerPixels[6], hem, 0);
            V4Blend(p, v4LayerPixels[5], hair, 0);
            V4Blend(p, v4LayerPixels[face], 0, 0);
            bmp = BitmapSource.Create(CellW, CellH, 96, 96, PixelFormats.Pbgra32, null, p, CellW * 4);
            bmp.Freeze(); v4Composed.Add(key, bmp);
            return bmp;
        }

        bool HasV4Bridge(int row, int first)
        {
            return v4BridgeValid[row, first/4];
        }
        static int V4Step(int[] duration, double age)
        {
            int i = 0;
            while (i < duration.Length - 1 && age >= duration[i]) { age -= duration[i]; i++; }
            return i;
        }
        BitmapSource V4BridgeFrame(int row, int first, double age)
        {
            return v4Bridges[row, first + V4Step(V4BridgeDur, age)];
        }
        double V4SuccessBridgeMs { get { return v4SuccessBridge && !lightweightJump && cfg.RichMotion && HasV4Bridge(2,0) ? V4BridgeMs : 0; } }
        // The classic bridge ends in a real crouch; enter the jump at its next crouched key pose,
        // not at the already-played upright neutral pose. Other outfits keep their own jump unchanged.
        double V4JumpEntryOffset
        {
            get
            {
                Anim jump = V3Track("jump");
                return V4SuccessBridgeMs > 0 && !wardrobeV3 && jump != null && jump.Dur.Length == 16 ?
                    jump.Dur[0] + jump.Dur[1] : 0;
            }
        }
        bool CanV4Seat(string state)
        {
            return (v4SeatActive = cfg.RichMotion && cfg.LifeEnabled && !FocusQuiet && !away && !overlay.HasValue &&
                state == "idle" && (v4SeatValid || HasMotion48("seat")));
        }
        BitmapSource V4SeatFrame(double age)
        {
            Anim track = V3Track("seat");
            if (IsMotion48(track))
            {
                int step = FrameStepAt(track, age % track.TotalMs);
                return frames[track.RowAt(step), track.Column(step)];
            }
            return v4Rig[1, V4SeatOrder[V4Step(V4SeatDur, age % 2030)]];
        }
        bool HasV4Moment(int row)
        {
            return v4MomentValid[row] || HasMotion48(Moment48Key(row));
        }
        // Visual-only dispatch, no queued old transitions. Ineligible state resets the direction.
        internal static int V4BridgeRequest(bool eligible, int previousDir, int nextDir)
        {
            if (!eligible || previousDir == 0 || previousDir == nextDir) return -1;
            return (nextDir == 0 ? 0 : 2) + (previousDir > 0 ? 0 : 1);
        }
        void UpdateV4Visual(double now, string state, string want)
        {
            v4Now = now;
            // Never interfere with actual confirmation/failure, work, physical play, throwing or dragging.
            bool clean = cfg.RichMotion && !FocusQuiet && IsVisible && state == "idle" &&
                !overlay.HasValue && !dragging && !throwing && !pressed && !ballOn && !gameOn && !dodging &&
                !lifeNapping && !lifePeeking && !perched && !perchReturning && !perchArriving &&
                !away && lastIdleSeconds < AwaySeconds &&
                !ResultActive(now);
            v4IdleEligible = clean && cfg.LifeEnabled && !walking && want == "idle" && !looking && actionFrame == null;
            if (!perched || state != "idle" || !cfg.RichMotion || !cfg.LifeEnabled || FocusQuiet || away || overlay.HasValue) v4SeatActive = false;
            if (!clean) { ResetV4IdleFace(); CancelV4Moment(now); v4BridgeRow = -1; v4Walking = false; v4LastWalkDir = 0; return; }
            int dir = walking ? (want == "running-right" ? 1 : -1) : 0;
            // 收步只触发一次。保留朝向，下一段自由散步仍可从静止转向。
            if (walking != v4Walking || (walking && dir != v4LastWalkDir))
            {
                int request = V4BridgeRequest(clean, v4LastWalkDir, dir);
                int row = request < 0 ? 0 : request/2;
                int column = request < 0 ? 0 : request%2*4;
                v4BridgeRow = request >= 0 && HasV4Bridge(row, column) ? row : -1;
                v4BridgeColumn = column; v4BridgeSince = now;
                v4Walking = walking;
                if (walking) v4LastWalkDir = dir;
                if (v4BridgeRow >= 0) WakeFrameRate();
            }
            if (v4BridgeRow >= 0 && now - v4BridgeSince >= V4BridgeMs) v4BridgeRow = -1;
            if (!v4IdleEligible || v4BridgeRow >= 0) { ResetV4IdleFace(); CancelV4Moment(now); return; }
            if (v4Moment >= 0 && now - v4MomentSince >= V4MomentMs(v4Moment)) CancelV4Moment(now);
            if (v4Moment < 0 && now >= v4NextMoment && (!HasMotion48("idle") || IsIdleHoldFrame(frameIdx)))
            {
                int pick = rnd.Next(2);
                if (!HasV4Moment(pick)) pick = 1-pick;
                if (HasV4Moment(pick)) { v4Moment = pick; v4MomentSince = now; v4NextMoment = now + V4MomentMs(pick) + 23000 + rnd.Next(18000); WakeFrameRate(); }
                else v4NextMoment = now + 30000;
            }
            if (v4Moment >= 0 || v4LayerPixels == null || HasMotion48("idle")) ResetV4IdleFace();
            else UpdateV4IdleFace(now);
        }
        void ResetV4IdleFace()
        {
            v4IdleFace = 1; v4FaceUntil = 0;
            v4NextBlink = v4NextExpression = -1;
        }
        void UpdateV4IdleFace(double now)
        {
            // First restore a neutral face after any action. Independent bounded intervals
            // then keep repeated idle motion from playing in lockstep with the app clock.
            if (v4NextBlink < 0)
            {
                v4NextBlink = now + 2200 + rnd.Next(3201);
                v4NextExpression = now + 6000 + rnd.Next(7001);
                return;
            }
            if (v4IdleFace != 1 && now < v4FaceUntil) return;
            bool wasBlinking = V4BlinkActive;
            v4IdleFace = 1;
            if (now >= v4NextBlink)
            {
                v4NextBlink = now + 2500 + rnd.Next(4001);
                if (v4LayerPixels[2] != null)
                {
                    v4IdleFace = 2; v4FaceUntil = now + 125 + rnd.Next(56);
                    WakeFrameRate();
                }
            }
            else if (now >= v4NextExpression)
            {
                v4NextExpression = now + 8000 + rnd.Next(9001);
                int pick = rnd.Next(2) == 0 ? 3 : 4;
                if (v4LayerPixels[pick] != null)
                {
                    v4IdleFace = pick; v4FaceUntil = now + 350 + rnd.Next(501);
                }
            }
            if (wasBlinking && !V4BlinkActive)
                UpdateTickInterval(DateTime.Now, lastIdleSeconds, BaseState());
        }
        void CancelV4Moment(double now)
        {
            if (v4Moment >= 0) v4NextMoment = Math.Max(v4NextMoment, now + 23000);
            v4Moment = -1;
        }
        BitmapSource V4Frame(BitmapSource fallback)
        {
            if (!UsesV4Frame) return fallback;
            if (v4BridgeRow >= 0) return V4BridgeFrame(v4BridgeRow, v4BridgeColumn, v4Now-v4BridgeSince);
            if (v4Moment >= 0)
            {
                Anim track = V3Track(Moment48Key(v4Moment));
                double age = v4Now - v4MomentSince;
                if (IsMotion48(track))
                {
                    int step = FrameStepAt(track, age);
                    return frames[track.RowAt(step), track.Column(step)];
                }
                return v4Moments[v4Moment, V4Step(V4MomentDur[v4Moment], age)];
            }
            int face = v4IdleFace;
            if (v4LayerPixels[face] == null) face = 1;
            int hair = (int)Math.Round(Math.Sin(v4Now * 2 * Math.PI / 1780));
            int hem = (int)Math.Round(Math.Sin(v4Now * 2 * Math.PI / 2470 + 0.8));
            return V4Compose(face, hair, hem);
        }
    }
}
