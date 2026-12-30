// Subtle native-space scenery behind the sprite: no image/opaque rectangle, no hit target,
// no new timers. Reuse a tiny frozen brush/shape pool and the existing animation cadence.
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FireflyPet
{
    public partial class PetWindow
    {
        enum AtmosphereKind { Off, Focus, Approval, Success, Friendly, Dream, Recovery }
        enum AtmosphereTone { Mint, Gold, Dream }

        Canvas atmosphereLayer;
        Ellipse atmosphereHalo, atmosphereRing;
        readonly Ellipse[] atmosphereFlies = new Ellipse[4];
        readonly TranslateTransform[] atmosphereDrift = new TranslateTransform[4];
        readonly MatrixTransform atmosphereUnits = new MatrixTransform();
        AtmosphereKind atmosphereKind;
        double atmosphereSince;

        // Alpha comes from frozen gradient stops / solid color, never element Opacity.
        // A soft broad halo fades to true transparent, even over a light window.
        static Brush[] AtmosphereGradient(Color color, bool dot)
        {
            return Steps(a =>
            {
                var b = new RadialGradientBrush();
                b.GradientStops.Add(new GradientStop(Fade(color, a), 0));
                b.GradientStops.Add(new GradientStop(Fade(color, a * (dot ? .68 : .52)), dot ? .22 : .43));
                b.GradientStops.Add(new GradientStop(Fade(color, 0), 1));
                return b;
            });
        }

        static readonly Brush[][] AtmosphereHalos = {
            AtmosphereGradient(Color.FromArgb(82, 113, 232, 184), false),
            AtmosphereGradient(Color.FromArgb(74, 255, 210, 117), false),
            AtmosphereGradient(Color.FromArgb(68, 160, 169, 238), false)
        };
        static readonly Brush[][] AtmosphereDots = {
            AtmosphereGradient(Color.FromArgb(220, 155, 253, 202), true),
            AtmosphereGradient(Color.FromArgb(230, 255, 222, 142), true),
            AtmosphereGradient(Color.FromArgb(180, 205, 208, 251), true)
        };
        static readonly Brush[][] AtmosphereLines = {
            SolidSteps(Color.FromArgb(104, 155, 253, 202)),
            SolidSteps(Color.FromArgb(110, 255, 220, 150)),
            SolidSteps(Color.FromArgb(88, 199, 205, 248))
        };
        static readonly double[] AtmosphereX = { 30, 152, 25, 156 };
        static readonly double[] AtmosphereY = { 58, 66, 126, 118 };

        static Ellipse AtmosphereEllipse(Canvas layer, double x, double y, double w, double h)
        {
            var e = new Ellipse { Width = w, Height = h, IsHitTestVisible = false };
            Canvas.SetLeft(e, x); Canvas.SetTop(e, y);
            layer.Children.Add(e);
            return e;
        }

        void BuildAtmosphereLayer(Grid spriteHost)
        {
            atmosphereLayer = new Canvas
            {
                Width = 0, Height = 0, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Hidden,
                IsHitTestVisible = false, RenderTransform = atmosphereUnits, ClipToBounds = false
            };
            // Build before the sprite/body: the transparent pet silhouette occludes these lights.
            // Remains under all foreground action marks, bubbles and life effects.
            spriteHost.Children.Add(atmosphereLayer);
            atmosphereHalo = AtmosphereEllipse(atmosphereLayer, 9, 16, 174, 178);
            atmosphereRing = AtmosphereEllipse(atmosphereLayer, 20, 43, 152, 126);
            atmosphereRing.StrokeThickness = 0.9;
            for (int i = 0; i < atmosphereFlies.Length; i++)
            {
                var e = AtmosphereEllipse(atmosphereLayer, AtmosphereX[i], AtmosphereY[i], i < 2 ? 12 : 9, i < 2 ? 12 : 9);
                atmosphereDrift[i] = new TranslateTransform();
                e.RenderTransform = atmosphereDrift[i];
                atmosphereFlies[i] = e;
            }
        }

        void UpdateAtmosphereScale()
        {
            atmosphereUnits.Matrix = new Matrix(spriteW / CellW, 0, 0, spriteH / CellH, -spriteW / 2, -spriteH / 2);
        }

        AtmosphereKind ChooseAtmosphere(double now, string baseState, out double strength)
        {
            strength = 1;
            if (!cfg.AtmosphereEffects || !cfg.RichMotion || !IsVisible || FocusQuiet || away ||
                lastIdleSeconds >= AwaySeconds || dragging || throwing || walking || perchArriving || perchReturning ||
                pressed || dodging)
                return AtmosphereKind.Off;

            // "waiting" is the actual BaseState for genuine human approval; passive permission
            // checks never enter it. It wins over optional scenery from any stale action.
            if (baseState == "waiting") return AtmosphereKind.Approval;

            if (actionVisible && ResultActive(now))
            {
                if (workPose == WorkPose.Celebrate)
                {
                    // Only illuminate the actual hop, not the prop stow, idea exit or landed hold.
                    double hopAge = now - resultSince - (perched ? 0 : ClassicSuccessRecoveryMs + V4SuccessBridgeMs - V4JumpEntryOffset + ThinkExitMs());
                    double hopMs = perched ? ActiveWaveMs() : CelebrationJumpMs();
                    if (hopMs <= 0 || hopAge < 0 || hopAge >= hopMs) return AtmosphereKind.Off;
                    strength = Math.Sin(Math.PI * hopAge / hopMs);
                    return AtmosphereKind.Success;
                }
                if (workPose == WorkPose.Rally)
                {
                    strength = Math.Sin(Math.PI * Math.Min(1, Math.Max(0, (now - resultSince) / Math.Max(1, ActiveRallyMs()))));
                    return AtmosphereKind.Recovery;
                }
            }

            if (overlay.HasValue && overlay.Value.Key == curAnim)
            {
                string key = overlay.Value.Key;
                if (key == "pat" || key == "play" || key == "subagent" || key == "waving" ||
                    key == "jumping" || key == "celebrate")
                {
                    Anim a = ActiveAnimation(curAnim);
                    int index = Math.Max(0, Math.Min(frameIdx, a.Dur.Length - 1));
                    double elapsed = frameElapsed + (index > 0 ? TrackRangeMs(a, 0, index - 1) : 0);
                    strength = Math.Sin(Math.PI * Math.Min(1, Math.Max(0, elapsed / Math.Max(1, a.TotalMs))));
                    return AtmosphereKind.Friendly;
                }
            }
            if (ballOn || gameOn) return AtmosphereKind.Off;
            if (cfg.LifeEnabled && (lifeNapping || lifePeeking || curAnim == "rest" || (perched && baseState == "idle")))
                return AtmosphereKind.Dream;
            if (classicPropHandoff.Active || (actionVisible &&
                (workPose == WorkPose.Start || workPose == WorkPose.Think || workPose == WorkPose.Read || workPose == WorkPose.Type)))
                return AtmosphereKind.Focus;
            return AtmosphereKind.Off;
        }

        void RenderAtmosphere(AtmosphereKind kind, double now, double strength)
        {
            if (atmosphereLayer == null) return;
            if (kind != atmosphereKind) { atmosphereKind = kind; atmosphereSince = now; }
            if (kind == AtmosphereKind.Off)
            {
                atmosphereLayer.Visibility = Visibility.Hidden;
                return;
            }

            double t = Math.Max(0, now - atmosphereSince);
            double pulse = .88 + .12 * Math.Sin(t * FullTurn / 3600);
            int tone = (int)(kind == AtmosphereKind.Approval ? AtmosphereTone.Gold :
                kind == AtmosphereKind.Dream || kind == AtmosphereKind.Recovery ? AtmosphereTone.Dream : AtmosphereTone.Mint);
            double level = (kind == AtmosphereKind.Success ? .92 : kind == AtmosphereKind.Approval ? .6 :
                kind == AtmosphereKind.Friendly ? .68 : kind == AtmosphereKind.Dream ? .44 : .46) * pulse * strength;
            atmosphereHalo.Fill = Step(AtmosphereHalos[tone], level);

            bool showRing = kind == AtmosphereKind.Success || kind == AtmosphereKind.Approval;
            atmosphereRing.Visibility = showRing ? Visibility.Visible : Visibility.Hidden;
            if (showRing) atmosphereRing.Stroke = Step(AtmosphereLines[kind == AtmosphereKind.Success ? (int)AtmosphereTone.Gold : tone], level * .72);
            int count = kind == AtmosphereKind.Success ? 4 : kind == AtmosphereKind.Friendly ? 3 : 2;
            for (int i = 0; i < atmosphereFlies.Length; i++)
            {
                Ellipse e = atmosphereFlies[i];
                e.Visibility = i < count ? Visibility.Visible : Visibility.Hidden;
                if (i >= count) continue;
                // Tiny side lights, not foreground confetti. Keep entire halo within pet cell.
                double phase = t * FullTurn / (kind == AtmosphereKind.Dream ? 4600 : 2500) + i * 2.1;
                double shimmer = .62 + .38 * Math.Sin(phase);
                int dotTone = (kind == AtmosphereKind.Success || kind == AtmosphereKind.Friendly) && i % 2 == 1 ?
                    (int)AtmosphereTone.Gold : tone;
                e.Fill = Step(AtmosphereDots[dotTone], level * shimmer);
                atmosphereDrift[i].X = Math.Sin(phase) * 3;
                atmosphereDrift[i].Y = Math.Cos(phase * .7) * (kind == AtmosphereKind.Success ? 6 : 3);
            }
            atmosphereLayer.Visibility = Visibility.Visible;
        }

        void UpdateAtmosphere(double now, string state)
        {
            double strength;
            var kind = ChooseAtmosphere(now, state, out strength);
            RenderAtmosphere(kind, now, strength);
        }
    }
}
