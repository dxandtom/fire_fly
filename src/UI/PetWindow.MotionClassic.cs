// Work handoffs: classic companion or same-outfit authored 16-frame prop tracks.
// Logical states and result ownership are unchanged; this is bounded visual scheduling.
using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FireflyPet
{
    // Reversible finite path from neutral to a prop-ready pose. Never queues an old target.
    // A slow dispatcher advances at most one cell per render (no unseen skipped poses).
    internal sealed class ClassicPropHandoff
    {
        internal const int FrameMs = 48;
        internal const int Last = 7;
        internal int EndCell = Last, StepMs = FrameMs;
        internal int Row = -1, Cell;
        internal bool Steady;
        double next;
        internal bool Active { get { return Row >= 0 && !Steady; } }

        internal void Reset() { Row = -1; Cell = 0; Steady = false; next = 0; }

        internal bool Select(int want, double now, out int entered, int exitCell = Last, int endCell = Last, int stepMs = FrameMs)
        {
            entered = -1;
            if (Row < 0)
            {
                if (want < 0) return false;
                Row = want; EndCell = endCell; StepMs = stepMs; Cell = 0; next = now + StepMs; Steady = false;
                return true;
            }
            if (Steady)
            {
                if (want == Row) return false;
                // Start with the authored late-entry pose closest to the last visible
                // loop frame (never jump straight to an early empty-hands pose).
                Cell = Math.Max(EndCell - 2, Math.Min(EndCell, exitCell));
                Steady = false; next = now + StepMs;
                return true;
            }
            if (now < next) return true;
            if (want == Row && Cell == EndCell)
            {
                Steady = true; entered = Row;
                return false;
            }
            if (want != Row && Cell == 0)
            {
                if (want < 0) { Reset(); return false; }
                // Both rows share exactly the same neutral bitmap; don't hold it twice.
                Row = want; EndCell = endCell; StepMs = stepMs; Cell = 1;
            }
            else Cell += want == Row ? 1 : -1;
            // Preserve cadence under 33ms ticks, but never catch up by skipping a cell.
            next = Math.Max(next + StepMs, now + 1);
            return true;
        }
    }

    public partial class PetWindow
    {
        BitmapSource[,] classicWorkBridges;
        readonly bool[] classicWorkBridgeValid = new bool[2];
        readonly int[] workBridgeAnchor = new int[2];
        readonly Dictionary<BitmapSource, int> classicWorkExit = new Dictionary<BitmapSource, int>();
        readonly ClassicPropHandoff classicPropHandoff = new ClassicPropHandoff();
        int classicSuccessRow = -1, classicSuccessCell, classicSuccessStepMs = ClassicPropHandoff.FrameMs;
        static readonly string[] ClassicPropKeys = { "read", "type" };
        static readonly int[] ClassicPropAnchor = { 2, 1 };

        static bool SameClassicPixels(BitmapSource a, BitmapSource b, byte[] p, byte[] q)
        {
            if (a == null || b == null || a.PixelWidth != CellW || b.PixelWidth != CellW ||
                a.PixelHeight != CellH || b.PixelHeight != CellH) return false;
            a.CopyPixels(p, CellW * 4, 0); b.CopyPixels(q, CellW * 4, 0);
            return p.SequenceEqual(q);
        }

        static void LoadClassicWorkBridges(PreparedSkin next, byte[] pixels, byte[] scan)
        {
            Array.Clear(next.WorkBridgeValid, 0, next.WorkBridgeValid.Length);
            Array.Clear(next.WorkBridgeAnchor, 0, next.WorkBridgeAnchor.Length);
            next.WorkBridgeExit.Clear();
            if (!IsBuiltInSkin(next.Name)) return;
            bool classic = string.Equals(next.Name, Program.DefaultSprite, StringComparison.OrdinalIgnoreCase);
            // Alternate skins have real authored entry frames in the same 16-cell
            // work track. Reference these immutable frames directly, not another skin.
            var legacy = classic ? LoadV4Companion(next.Name, "-work-transitions", 2, pixels) : null;
            next.WorkBridges = new BitmapSource[2,16];
            bool hasNew = ClassicPropKeys.Any(k => next.Tracks.ContainsKey(k) && IsMotion48(next.Tracks[k]));
            if (classic && !hasNew) next.WorkBridges = legacy;
            else if (!classic && !hasNew) next.WorkBridges = new BitmapSource[2,8];
            if (next.WorkBridges == null) return;
            var compare = new byte[CellW * CellH * 4];
            for (int row = 0; row < 2; row++)
            {
                Anim track, idle;
                if (!next.Tracks.TryGetValue("idle", out idle) ||
                    !next.Tracks.TryGetValue(ClassicPropKeys[row], out track))
                    continue;
                bool motion48 = IsMotion48(track);
                if (!motion48 && track.Dur.Length != (classic ? 12 : 16)) continue;
                int end = motion48 ? 15 : ClassicPropHandoff.Last;
                int anchor = motion48 ? 15 : classic ? ClassicPropAnchor[row] : 7;
                for (int i = 0; i <= end; i++)
                    next.WorkBridges[row,i] = classic && !motion48 ? (legacy == null ? null : legacy[row,i]) :
                        next.Frames[track.RowAt(i), track.Column(i)];
                bool valid = true;
                for (int i = 0; valid && i <= end; i++)
                    valid = HasV3Ink(next.WorkBridges[row,i], scan);
                next.WorkBridgeValid[row] = valid &&
                    SameClassicPixels(next.WorkBridges[row, 0], next.Frames[idle.RowAt(0), idle.Column(0)], pixels, compare) &&
                    SameClassicPixels(next.WorkBridges[row, end],
                        next.Frames[track.RowAt(anchor), track.Column(anchor)], pixels, compare);
                if (next.WorkBridgeValid[row])
                {
                    next.WorkBridgeAnchor[row] = anchor;
                    MapClassicNearestExit(next, row, track, anchor, end, pixels);
                }
            }
            if (!classic && !next.WorkBridgeValid.Any(v => v)) next.WorkBridges = null;
        }

        // Compare small sampled premultiplied BGRA signatures only while preparing a skin.
        // Bounds 5–7 retain the prop; exact anchors have distance zero. Render ticks then
        // use one dictionary lookup, not image copies, blending or per-frame allocations.
        static void MapClassicNearestExit(PreparedSkin next, int row, Anim track, int anchor, int end, byte[] pixels)
        {
            var candidates = new byte[3][];
            for (int c = 0; c < candidates.Length; c++)
            {
                candidates[c] = new byte[CellW * CellH * 4];
                next.WorkBridges[row, c + end - 2].CopyPixels(candidates[c], CellW * 4, 0);
            }
            for (int i = anchor; i < track.Dur.Length; i++)
            {
                BitmapSource frame = next.Frames[track.RowAt(i), track.Column(i)];
                frame.CopyPixels(pixels, CellW * 4, 0);
                int best = 2, bestDistance = int.MaxValue;
                for (int c = 2; c >= 0; c--)
                {
                    int distance = 0;
                    for (int y = 0; y < CellH; y += 2)
                        for (int x = 0; x < CellW; x += 2)
                        {
                            int k = (y * CellW + x) * 4;
                            for (int channel = 0; channel < 4; channel++)
                                distance += Math.Abs(pixels[k+channel] - candidates[c][k+channel]);
                        }
                    if (distance < bestDistance) { bestDistance = distance; best = c; }
                }
                next.WorkBridgeExit[frame] = best + end - 2;
            }
        }

        void ResetClassicWorkBridges()
        {
            classicPropHandoff.Reset();
            classicSuccessRow = -1;
        }

        void ApplyClassicWorkBridges(PreparedSkin next)
        {
            classicWorkBridges = next.WorkBridges;
            for (int i = 0; i < 2; i++)
            {
                classicWorkBridgeValid[i] = next.WorkBridgeValid[i];
                workBridgeAnchor[i] = next.WorkBridgeAnchor[i];
            }
            classicWorkExit.Clear();
            foreach (var pair in next.WorkBridgeExit) classicWorkExit.Add(pair.Key, pair.Value);
            ResetClassicWorkBridges();
        }

        int ClassicPropRow(WorkPose pose)
        {
            int row = pose == WorkPose.Read ? 0 : pose == WorkPose.Type ? 1 : -1;
            return row >= 0 && classicWorkBridgeValid[row] ? row : -1;
        }

        // A result can be visible while BaseState is already idle. Do not let the
        // slow idle poll consume its 48–100ms authored frames. Quiet held Think,
        // Approval and actual seated idle retain their existing sparse cadence.
        bool ClassicFastAction
        {
            get
            {
                return loadedMotionV3 && !wardrobeV3 && cfg.RichMotion && !perched && !away &&
                    actionVisible && actionFrame != null &&
                    (workPose == WorkPose.Read || workPose == WorkPose.Type || workPose == WorkPose.Start ||
                     workPose == WorkPose.Rally || workPose == WorkPose.Celebrate);
            }
        }

        bool ClassicHandoffContext()
        {
            return loadedMotionV3 && classicWorkBridges != null && cfg.RichMotion &&
                !FocusQuiet && IsVisible && !away && lastIdleSeconds < AwaySeconds &&
                !lifeNapping && !lifePeeking && !dragging && !throwing && !walking &&
                !perched && !perchArriving && !perchReturning && !pressed && !ballOn && !gameOn && !dodging &&
                !overlay.HasValue;
        }

        int ClassicVisibleExitCell()
        {
            int found;
            return classicPropHandoff.Steady && shown != null && classicWorkExit.TryGetValue(shown, out found) ?
                found : classicPropHandoff.Cell;
        }

        // Draw a single authored frame; actionFrame overrides the base atlas with no opacity
        // blending, double outlines or changes to sprite size/position. Release the old work
        // props/marks before the first handoff cell. Task age begins at the actual steady entry.
        bool ShowClassicHandoff(double now, string baseState, WorkPose pose, out double entryOffset)
        {
            entryOffset = 0;
            bool ordinary = baseState == "idle" || baseState == "running" || baseState == "review";
            if (!ordinary || !ClassicHandoffContext() || pose == WorkPose.Approval ||
                pose == WorkPose.Wave || pose == WorkPose.Rally || pose == WorkPose.Celebrate)
            {
                classicPropHandoff.Reset();
                return false;
            }
            int entered, want = ClassicPropRow(pose);
            int exitCell = ClassicVisibleExitCell();
            bool motion48 = want >= 0 && HasMotion48(ClassicPropKeys[want]);
            if (!classicPropHandoff.Select(want, now, out entered, exitCell, motion48 ? 15 : ClassicPropHandoff.Last,
                motion48 ? 30 : ClassicPropHandoff.FrameMs))
            {
                if (entered >= 0)
                {
                    Anim track = V3Track(ClassicPropKeys[entered]);
                    entryOffset = TrackRangeMs(track, 0, workBridgeAnchor[entered] - 1);
                }
                return false;
            }
            ResetActionLayer();
            actionSheetKey = frames[0, 0];
            actionFrame = classicWorkBridges[classicPropHandoff.Row, classicPropHandoff.Cell];
            WakeFrameRate();
            return true;
        }

        // A definite success may release its current prop before the jump. Recovery belongs
        // to that result's own clock; failures and genuine approval always preempt immediately.
        void CaptureClassicSuccessRecovery(bool fail)
        {
            classicSuccessRow = -1;
            if (!fail && ClassicHandoffContext() && classicPropHandoff.Row >= 0 && classicPropHandoff.Cell > 0)
            {
                classicSuccessRow = classicPropHandoff.Row;
                classicSuccessCell = ClassicVisibleExitCell();
                classicSuccessStepMs = classicPropHandoff.StepMs;
            }
            classicPropHandoff.Reset();
        }

        int ClassicSuccessRecoveryMs
        {
            get
            {
                return classicSuccessRow >= 0 && cfg.RichMotion && classicWorkBridges != null ?
                    (classicSuccessCell + 1) * classicSuccessStepMs : 0;
            }
        }

        bool ClassicSuccessRecoveryActive(double now)
        {
            // 捕获的行号在回位后仍用于计算跳跃偏移，不能只看行号。
            double age = now - resultSince;
            return resultPose == WorkPose.Celebrate && !perched && age >= 0 && age < ClassicSuccessRecoveryMs;
        }

        BitmapSource ClassicSuccessRecoveryFrame(double age)
        {
            int cell = Math.Max(0, classicSuccessCell - (int)(age / classicSuccessStepMs));
            return classicWorkBridges[classicSuccessRow, cell];
        }
    }
}
