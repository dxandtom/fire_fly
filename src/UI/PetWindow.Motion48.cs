// Motion48: fixed optional, independently validated authored tracks.
// Only the selected skin is retained. All bitmap frames are frozen on preparation.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;

namespace FireflyPet
{
    public partial class PetWindow
    {
        const int Motion48Count = 48, Motion48TrackRows = 6, Motion48GroupRows = 18, Motion48Groups = 5;
        static readonly string[] Motion48ExtraTracks = { "seat", "moment-0", "moment-1" };
        static bool IsMotion48(Anim a) { return a != null && a.Dur.Length == Motion48Count; }
        bool HasMotion48(string key) { return IsMotion48(V3Track(key)); }

        int EntryFrame(string next)
        {
            // Only the dense wake track aliases the rest frames in reverse order.
            if (curAnim == "rest" && next == "wake" && HasMotion48("rest") && HasMotion48("wake"))
                return Motion48Count - 1 - Math.Max(0, Math.Min(frameIdx, Motion48Count - 1));
            return 0;
        }

        static int[] Motion48Timing(string key)
        {
            // All 48 poses can be displayed at a 20 ms dispatcher target. Long holds
            // occur only on authored endpoints, never by replaying an entry pose.
            var d = Enumerable.Repeat(30, Motion48Count).ToArray();
            for (int i = 0; i < d.Length; i++)
            {
                switch (key)
                {
                    case "idle": d[i] = 42; break;
                    // Match V4 duration without another permanent 50 Hz idle timer.
                    case "seat": d[i] = i < 14 ? 43 : 42; break;
                    case "moment-0": d[i] = i < 4 ? 43 : 42; break;
                    case "moment-1": d[i] = i < 40 ? 41 : 40; break;
                    case "run-right": case "run-left": d[i] = 24; break;
                    case "read": d[i] = i < 15 ? 30 : 55; break;
                    case "type": d[i] = i < 15 ? 30 : 32; break;
                    case "think": d[i] = i < 12 || i >= 32 ? 38 : 140; break;
                    case "approval": d[i] = i < 32 ? 35 : 160; break;
                    case "rest": d[i] = i < 32 ? 38 : 120; break;
                    case "jump": d[i] = 24; break;
                    case "sam": d[i] = i >= 18 && i < 31 ? 72 : 52; break; // 2.756s
                    case "snack": d[i] = i >= 18 && i < 30 ? 70 : 45; break; // 2.460s
                    case "rehearse": d[i] = 54; break; // 2.592s
                    default: d[i] = 34; break;
                }
            }
            if (key == "jump") { d[22] = 35; d[23] = 35; d[24] = 35; d[47] = 40; }
            if (key == "rest") d[47] = 3400;
            return d;
        }

        static bool ReadMotion48Track(BitmapSource[,] source, int row, string key,
            BitmapSource neutral, byte[] pixels, byte[] scan)
        {
            if (source == null || neutral == null) return false;
            var baseline = new byte[pixels.Length];
            neutral.CopyPixels(baseline, CellW * 4, 0);
            bool startsNeutral = key != "run-right" && key != "run-left" && !Motion48ExtraTracks.Contains(key);
            bool endsNeutral = key == "jump" || key == "wave" || key == "pat" || key == "play" ||
                key == "subagent" || key == "fail" || key == "celebrate" || IsLife48Egg(key);
            var hashes = new HashSet<string>(StringComparer.Ordinal);
            int ground = key == "jump" ? VisibleBottom(baseline) : -1;
            bool airborne = false;
            using (var sha = SHA256.Create())
            {
                for (int i = 0; i < Motion48Count; i++)
                {
                    BitmapSource frame = source[row+i/8, i%8];
                    if (!HasV3Ink(frame, scan)) return false;
                    frame.CopyPixels(pixels, CellW * 4, 0);
                    if ((startsNeutral && i == 0 || endsNeutral && i == 47) &&
                        !pixels.SequenceEqual(baseline)) return false;
                    if (key == "jump")
                    {
                        int floor = VisibleBottom(pixels);
                        if (floor < ground - MaxLightJumpLift || floor > ground + 4) return false;
                        airborne |= floor <= ground - 3;
                    }
                    hashes.Add(Convert.ToBase64String(sha.ComputeHash(pixels)));
                }
            }
            return hashes.Count >= 40 && (key != "jump" || airborne);
        }

        static void LoadMotion48Companions(PreparedSkin next, byte[] pixels, byte[] scan)
        {
            var original = next.Frames;
            if (original == null || original.GetLength(1) != 8) return;
            // At most 864 new independent frames (132 MiB decoded Pbgra32).
            // Leave existing rows in place for legacy renderers, and store wake references only.
            var expanded = new BitmapSource[original.GetLength(0) + (Motion48Groups + 1) * Motion48GroupRows + Motion48TrackRows, 8];
            for (int r = 0; r < original.GetLength(0); r++)
                for (int c = 0; c < 8; c++) expanded[r,c] = original[r,c];
            Anim idle;
            BitmapSource neutral = next.Tracks.TryGetValue("idle", out idle) ?
                original[idle.RowAt(0), idle.Column(0)] : original[0,0];
            bool any = false;
            for (int group = 0; group <= Motion48Groups; group++)
            {
                bool extra = group == Motion48Groups;
                var sheet = LoadV4Companion(next.Name, extra ? "-motion48-extra" : "-motion48-" + group, Motion48GroupRows, pixels);
                if (sheet == null) continue;
                for (int local = 0; local < 3; local++)
                {
                    string key = extra ? Motion48ExtraTracks[local] : MotionV3Tracks[group * 3 + local];
                    int src = local * Motion48TrackRows;
                    if (!ReadMotion48Track(sheet, src, key, neutral, pixels, scan)) continue;
                    int dest = original.GetLength(0) + group * Motion48GroupRows + src;
                    for (int r = 0; r < Motion48TrackRows; r++)
                        for (int c = 0; c < 8; c++) expanded[dest+r,c] = sheet[src+r,c];
                    next.Tracks[key] = new Anim(dest, true, Motion48Timing(key));
                    if (key == "jump") next.LightJump = true;
                    if (key == "rest")
                    {
                        // Reverse the same authored descent rather than jump from bed to standing.
                        int wake = original.GetLength(0) + (Motion48Groups + 1) * Motion48GroupRows;
                        for (int i = 0; i < Motion48Count; i++)
                            expanded[wake+i/8, i%8] = sheet[src+(47-i)/8, (47-i)%8];
                        next.Tracks["wake"] = new Anim(wake, true, Enumerable.Repeat(32, Motion48Count).ToArray());
                    }
                    any = true;
                }
            }
            if (any) next.Frames = expanded;
        }

        // The life clips are separately optional; a rejected SAM must not disable
        // snack/rehearse or any V5 movement. Retain only the selected outfit.
        static void LoadLife48Companions(PreparedSkin next, byte[] pixels, byte[] scan)
        {
            var original = next.Frames;
            if (original == null || original.GetLength(1) != 8) return;
            Anim idle;
            BitmapSource neutral = next.Tracks.TryGetValue("idle", out idle) ?
                original[idle.RowAt(0), idle.Column(0)] : original[0,0];
            var expanded = new BitmapSource[original.GetLength(0) + Motion48GroupRows, 8];
            for (int r = 0; r < original.GetLength(0); r++)
                for (int c = 0; c < 8; c++) expanded[r,c] = original[r,c];
            string[] keys = { "sam", "snack", "rehearse" };
            bool any = false;
            for (int group = 0; group < 2; group++)
            {
                int rows = group == 0 ? 6 : 12;
                var sheet = LoadV4Companion(next.Name, "-life48-" + group, rows, pixels);
                if (sheet == null) continue;
                for (int local = 0; local < rows / 6; local++)
                {
                    int index = group == 0 ? 0 : local + 1;
                    string key = keys[index];
                    int src = local * Motion48TrackRows;
                    if (!ReadMotion48Track(sheet, src, key, neutral, pixels, scan)) continue;
                    int dest = original.GetLength(0) + index * Motion48TrackRows;
                    for (int r = 0; r < Motion48TrackRows; r++)
                        for (int c = 0; c < 8; c++) expanded[dest+r,c] = sheet[src+r,c];
                    next.Tracks[key] = new Anim(dest, true, Motion48Timing(key));
                    any = true;
                }
            }
            if (any) next.Frames = expanded;
        }
    }
}
