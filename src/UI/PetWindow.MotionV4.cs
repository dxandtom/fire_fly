// V4: fixed-name, selected-skin optional art; independent sparse RGBA layers.
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace FireflyPet
{
    public partial class PetWindow
    {
        BitmapSource[,] v4Rig, v4Bridges, v4Moments;
        byte[][] v4LayerPixels;
        readonly bool[,] v4BridgeValid = new bool[3,2];
        readonly bool[] v4MomentValid = new bool[2];
        bool v4SeatValid;
        readonly Dictionary<int, BitmapSource> v4Composed = new Dictionary<int, BitmapSource>();
        int v4BridgeRow = -1, v4BridgeColumn, v4WalkDir, v4Moment = -1;
        double v4BridgeSince, v4MomentSince, v4NextMoment, v4Now;
        bool v4SuccessBridge, v4IdleEligible, v4SeatActive;
        static readonly int[] V4BridgeDur = { 70, 85, 100, 125 };
        const int V4BridgeMs = 380;
        static readonly int[][] V4MomentDur = {
            new[] { 200,180,180,260,400,220,230,350 },
            new[] { 170,160,210,250,310,190,320,350 }
        };
        static int V4MomentMs(int row) { return row == 0 ? 2020 : 1960; }
        static readonly int[] V4SeatDur = { 700,430,400,500 };
        static readonly int[] V4SeatOrder = { 0,1,0,2 };
        bool V4MotionInProgress { get { return v4BridgeRow >= 0 || v4Moment >= 0; } }

        BitmapSource[,] LoadV4Companion(string skin, string suffix, int rows)
        {
            if (!IsV3Skin(skin)) return null;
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
                    var outFrames = new BitmapSource[rows, 8];
                    for (int r = 0; r < rows; r++) for (int c = 0; c < 8; c++)
                    {
                        var crop = new CroppedBitmap(bmp, new Int32Rect(c * CellW, r * CellH, CellW, CellH));
                        var pbgra = new FormatConvertedBitmap(crop, PixelFormats.Pbgra32, null, 0);
                        byte[] pixels = new byte[CellW * CellH * 4];
                        pbgra.CopyPixels(pixels, CellW * 4, 0);
                        bool ink = false;
                        for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] >= 32) { ink = true; break; }
                        if (!ink) continue;
                        var cell = BitmapSource.Create(CellW, CellH, 96, 96, PixelFormats.Pbgra32, null, pixels, CellW * 4);
                        cell.Freeze(); outFrames[r, c] = cell;
                    }
                    return outFrames;
                }
            }
            catch (Exception e) { Program.Log("V4 可选动作素材无效：" + name + " " + e.Message); return null; }
        }

        void LoadV4Companions(string skin)
        {
            v4Rig = LoadV4Companion(skin, "-rig", 2);
            v4Bridges = LoadV4Companion(skin, "-transitions", 3);
            v4Moments = LoadV4Companion(skin, "-moments", 2);
            for (int r = 0; r < 3; r++) for (int group = 0; group < 2; group++)
            {
                bool valid = v4Bridges != null;
                for (int i = 0; valid && i < 4; i++) valid &= HasV3Ink(v4Bridges[r,group*4+i]);
                v4BridgeValid[r,group] = valid;
            }
            for (int r = 0; r < 2; r++)
            {
                bool valid = v4Moments != null;
                for (int i = 0; valid && i < 8; i++) valid &= HasV3Ink(v4Moments[r,i]);
                v4MomentValid[r] = valid;
            }
            v4SeatValid = v4Rig != null && HasV3Ink(v4Rig[1,0]) &&
                HasV3Ink(v4Rig[1,1]) && HasV3Ink(v4Rig[1,2]);
            v4Composed.Clear(); v4LayerPixels = null;
            v4BridgeRow = v4Moment = -1; v4WalkDir = 0;
            v4SuccessBridge = v4IdleEligible = v4SeatActive = false;
            v4NextMoment = clock.Elapsed.TotalMilliseconds + 18000;
            // A rig is usable only if the base and both detached layers are present.
            if (v4Rig == null || !HasV3Ink(v4Rig[0,0]) || v4Rig[0,5] == null || v4Rig[0,6] == null) return;
            v4LayerPixels = new byte[8][];
            for (int c = 0; c < 8; c++) if (v4Rig[0,c] != null)
            {
                var p = new byte[CellW * CellH * 4];
                v4Rig[0,c].CopyPixels(p, CellW * 4, 0);
                v4LayerPixels[c] = p;
            }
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
        double V4SuccessBridgeMs { get { return v4SuccessBridge && cfg.RichMotion && HasV4Bridge(2,0) ? V4BridgeMs : 0; } }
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
                state == "idle" && v4SeatValid);
        }
        BitmapSource V4SeatFrame(double age)
        {
            return v4Rig[1, V4SeatOrder[V4Step(V4SeatDur, age % 2030)]];
        }
        bool HasV4Moment(int row)
        {
            return v4MomentValid[row];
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
                !overlay.HasValue && !dragging && !throwing && !pressed && !ballOn && !gameOn &&
                !lifeNapping && !lifePeeking && !perched && !perchReturning && !perchArriving &&
                !away && lastIdleSeconds < AwaySeconds &&
                !(resultPose != WorkPose.Rest && now - resultSince < (resultPose == WorkPose.Rally ? ActiveRallyMs() : ActiveCelebrationMs()));
            v4IdleEligible = clean && cfg.LifeEnabled && !walking && want == "idle" && !looking && actionFrame == null;
            if (!perched || state != "idle" || !cfg.RichMotion || !cfg.LifeEnabled || FocusQuiet || away || overlay.HasValue) v4SeatActive = false;
            if (!clean) { CancelV4Moment(now); v4BridgeRow = -1; v4WalkDir = 0; return; }
            int dir = walking && !dodging ? (want == "running-right" ? 1 : -1) : 0;
            if (dir != v4WalkDir)
            {
                int request = V4BridgeRequest(clean, v4WalkDir, dir);
                int row = request < 0 ? 0 : request/2;
                int column = request < 0 ? 0 : request%2*4;
                v4BridgeRow = request >= 0 && HasV4Bridge(row, column) ? row : -1;
                v4BridgeColumn = column; v4BridgeSince = now;
                v4WalkDir = dir;
                if (v4BridgeRow >= 0) WakeFrameRate();
            }
            if (v4BridgeRow >= 0 && now - v4BridgeSince >= V4BridgeMs) v4BridgeRow = -1;
            if (!v4IdleEligible || v4BridgeRow >= 0) { CancelV4Moment(now); return; }
            if (v4Moment >= 0 && now - v4MomentSince >= V4MomentMs(v4Moment)) CancelV4Moment(now);
            if (v4Moment < 0 && now >= v4NextMoment)
            {
                int pick = rnd.Next(2);
                if (!HasV4Moment(pick)) pick = 1-pick;
                if (HasV4Moment(pick)) { v4Moment = pick; v4MomentSince = now; v4NextMoment = now + V4MomentMs(pick) + 23000 + rnd.Next(18000); WakeFrameRate(); }
                else v4NextMoment = now + 30000;
            }
        }
        void CancelV4Moment(double now)
        {
            if (v4Moment >= 0) v4NextMoment = Math.Max(v4NextMoment, now + 23000);
            v4Moment = -1;
        }
        BitmapSource V4Frame(BitmapSource fallback)
        {
            if (actionFrame != null || !cfg.RichMotion || FocusQuiet) return fallback;
            if (v4BridgeRow >= 0) return V4BridgeFrame(v4BridgeRow, v4BridgeColumn, v4Now-v4BridgeSince);
            if (v4Moment >= 0) return v4Moments[v4Moment, V4Step(V4MomentDur[v4Moment], v4Now-v4MomentSince)];
            if (!v4IdleEligible || v4LayerPixels == null) return fallback;
            int face = 1;
            double phase = v4Now % 5700;
            if (phase > 3900 && phase < 4080) face = 2;
            else if (phase > 4400 && phase < 4950) face = 3;
            else if (phase > 5100) face = 4;
            if (v4LayerPixels[face] == null) face = 1;
            int hair = (int)Math.Round(Math.Sin(v4Now * 2 * Math.PI / 1780));
            int hem = (int)Math.Round(Math.Sin(v4Now * 2 * Math.PI / 2470 + 0.8));
            return V4Compose(face, hair, hem);
        }
    }
}
