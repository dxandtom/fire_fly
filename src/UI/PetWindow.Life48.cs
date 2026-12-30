// Optional finite, same-outfit character performances. No new timer, no save data,
// no reward changes. Autonomous clips never queue and yield to existing work/inputs.
using System;

namespace FireflyPet
{
    public partial class PetWindow
    {
        const int SamCooldownMs = 90000;
        double nextSamAt, nextIdleEggAt = -1;

        static bool IsIdleLifeEgg(string key) { return key == "snack" || key == "rehearse"; }
        static bool IsLife48Egg(string key) { return key == "sam" || IsIdleLifeEgg(key); }

        bool StandingLifeContext(double now, string state)
        {
            return loadedMotionV3 && cfg.RichMotion && IsVisible && !FocusQuiet &&
                state == "idle" && now >= toolUntil && !workRunning && !ResultActive(now) && classicPropHandoff.Row < 0 &&
                !away && lastIdleSeconds < AwaySeconds && !dragging && !throwing && !walking &&
                !perched && !perchArriving && !perchReturning && !pressed && !gameOn && !ballOn &&
                !dodging && !lifeNapping && !lifePeeking;
        }

        bool CanIdleClickPerformance(double now, string state)
        {
            if (!StandingLifeContext(now, state) || overlays.Count != 0) return false;
            // A hover preparation, a current one-hop or SAM are already visible.
            return !overlay.HasValue || overlay.Value.Key == "sam" ||
                (overlay.Value.Key == "jumping" && overlay.Value.Value == 1);
        }

        bool CanIdleClickHop(double now, string state)
        {
            return CanIdleClickPerformance(now, state) && lightweightJump && HasMotion48("jump");
        }

        bool CanStartSam(double now, string state)
        {
            return cfg.LifeEnabled && HasMotion48("sam") && CanIdleClickPerformance(now, state) &&
                (!overlay.HasValue || (overlay.Value.Key == "jumping" && jumpPreparation == "pat"));
        }

        // Inject the draw for deterministic release tests. Ineligible/cooldown clicks
        // do not consume even one random value or change the cooldown.
        static bool RollSam(bool eligible, double now, double nextAllowed, Func<int, int> next)
        {
            return eligible && now >= nextAllowed && next(12) == 0;
        }

        void StartSam(double now)
        {
            if (overlay.HasValue && jumpPreparation == "pat") FinishOverlay();
            Overlay("sam", 1);
            nextSamAt = now + SamCooldownMs;
            nextIdleEggAt = -1;
        }

        bool TryIdleClickMotion(double now, string state, bool eligibleBeforeReward)
        {
            if (!eligibleBeforeReward || !CanIdleClickPerformance(now, state)) return false;
            if (overlay.HasValue && overlay.Value.Key == "sam") return true;
            if (RollSam(CanStartSam(now, state), now, nextSamAt, rnd.Next))
            {
                StartSam(now);
                return true;
            }
            if (!CanIdleClickHop(now, state)) return false;
            if (overlay.HasValue && overlay.Value.Key == "jumping")
            {
                // The hover hop becomes the actual click's single hop; do not queue a pat.
                jumpPreparation = null;
                return true;
            }
            Overlay("jumping", 1);
            return true;
        }

        void PreviewSam()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            CancelIdleLifeEgg();
            if (CanStartSam(now, BaseState())) StartSam(now);
        }

        void CancelIdleLifeEgg()
        {
            nextIdleEggAt = -1;
            RemoveVisualOverlays(IsIdleLifeEgg);
        }

        void CancelLife48Eggs()
        {
            nextIdleEggAt = -1;
            RemoveVisualOverlays(IsLife48Egg);
        }

        void ResetHiddenLife48()
        {
            // There is no hidden tick to expire the clip or its quiet-time deadline.
            CancelLife48Eggs();
            if (!IsLife48Egg(curAnim)) return;
            curAnim = overlay.HasValue ? overlay.Value.Key : BaseState();
            frameIdx = 0;
            frameElapsed = curFrameDur = 0;
            Advance(0);
        }

        bool QuietLifeEggContext(double now, string state)
        {
            return cfg.LifeEnabled && StandingLifeContext(now, state) && !looking &&
                !sprite.IsMouseOver && (sprite.ContextMenu == null || !sprite.ContextMenu.IsOpen) &&
                lifePatEnd == 0 &&
                !bubbleSticky && !bubbleHover && bubbleQueue.Count == 0 && bubbleAlpha <= 0 &&
                DateTime.Now >= bubbleUntil && !squashOn && !ClassicFastAction && actionFrame == null;
        }

        void UpdateLife48(double now, string state)
        {
            // Cancel an already-visible finite clip before selecting the next actual
            // animation. Do not consume a real task/approval or wait behind a costume change.
            if (overlay.HasValue && IsLife48Egg(overlay.Value.Key))
            {
                bool valid = cfg.LifeEnabled && StandingLifeContext(now, state) && HasMotion48(overlay.Value.Key);
                if (IsIdleLifeEgg(overlay.Value.Key)) valid &= QuietLifeEggContext(now, state);
                if (!valid) CancelLife48Eggs();
                else return;
            }
            bool snack = HasMotion48("snack"), rehearse = HasMotion48("rehearse");
            if ((!snack && !rehearse) || !QuietLifeEggContext(now, state) || overlay.HasValue ||
                overlays.Count > 0 || curAnim != "idle")
            {
                nextIdleEggAt = -1;
                return;
            }
            if (nextIdleEggAt < 0)
            {
                nextIdleEggAt = now + rnd.Next(30000, 65001);
                return;
            }
            // Start only at the exact standing neutral hold (never interrupt a blink or V4 moment).
            if (now < nextIdleEggAt || frameIdx != 0 || shown == null || V4MotionInProgress || idleGlanceStart >= 0) return;
            Anim idle = ActiveAnimation("idle");
            if (shown != frames[idle.RowAt(0), idle.Column(0)] &&
                // The older V4 fallback can compose its neutral face rather than
                // use the exact atlas reference. Allow that neutral hold, never a moment.
                (HasMotion48("idle") || !UsesV4Frame || v4IdleFace != 1)) return;
            string key = snack && rehearse ? (rnd.Next(2) == 0 ? "snack" : "rehearse") : snack ? "snack" : "rehearse";
            nextIdleEggAt = -1;
            Overlay(key, 1);
        }
    }
}
