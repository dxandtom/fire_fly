// Original native-space vector vignettes inspired by Firefly's angular jade wings, golden
// firefly lights, warm Spring Missive, and twilight hideout imagery. No external pixels.
// Transparent, behind the body, no hit target, no new timer or per-element alpha compositing.
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FireflyPet
{
    public partial class PetWindow
    {
        enum AtmosphereKind { Off, Focus, Approval, Success, Friendly, Dream, Recovery, Transform, Sunlit }
        enum AtmosphereTone { Mint, Gold, Dusk }

        Canvas atmosphereLayer;
        Grid atmosphereRoot;
        FloatWin atmosphereWindow;
        Ellipse atmosphereWash;
        readonly Path[] atmosphereWings = new Path[4];
        readonly Path[] atmosphereSweeps = new Path[2];
        readonly Path[] atmosphereScenery = new Path[3];
        readonly Ellipse[] atmosphereFlies = new Ellipse[8];
        readonly TranslateTransform[] atmosphereDrift = new TranslateTransform[8];
        readonly MatrixTransform atmosphereUnits = new MatrixTransform();
        AtmosphereKind atmosphereKind;
        double atmosphereSince;

        // Alpha comes from frozen color stops / solid colors, never element Opacity.
        static Brush[] AtmosphereGradient(Color color, bool dot)
        {
            return Steps(a =>
            {
                var b = new RadialGradientBrush();
                b.GradientStops.Add(new GradientStop(Fade(color, a), 0));
                b.GradientStops.Add(new GradientStop(Fade(color, a * (dot ? .68 : .52)), dot ? .20 : .38));
                b.GradientStops.Add(new GradientStop(Fade(color, 0), 1));
                return b;
            });
        }

        static Brush[] AtmosphereWingBrush(Color root, Color tip)
        {
            return Steps(a =>
            {
                var b = new LinearGradientBrush { StartPoint = new Point(.5, 1), EndPoint = new Point(.5, 0) };
                b.GradientStops.Add(new GradientStop(Fade(root, a * .18), 0));
                b.GradientStops.Add(new GradientStop(Fade(root, a), .38));
                b.GradientStops.Add(new GradientStop(Fade(tip, a), .83));
                b.GradientStops.Add(new GradientStop(Fade(tip, 0), 1));
                return b;
            });
        }

        static readonly Brush[][] AtmosphereWashes = {
            AtmosphereGradient(Color.FromArgb(87, 10, 68, 78), false),
            AtmosphereGradient(Color.FromArgb(100, 255, 219, 128), false),
            AtmosphereGradient(Color.FromArgb(100, 26, 51, 79), false)
        };
        static readonly Brush[][] AtmosphereDots = {
            AtmosphereGradient(Color.FromArgb(242, 123, 255, 204), true),
            AtmosphereGradient(Color.FromArgb(249, 255, 218, 101), true),
            AtmosphereGradient(Color.FromArgb(180, 122, 206, 200), true)
        };
        static readonly Brush[][] AtmosphereLines = {
            SolidSteps(Color.FromArgb(205, 84, 231, 183)),
            SolidSteps(Color.FromArgb(215, 239, 183, 75)),
            SolidSteps(Color.FromArgb(148, 57, 104, 121))
        };
        static readonly Brush[] AtmosphereWingFill = AtmosphereWingBrush(
            Color.FromArgb(115, 20, 112, 117), Color.FromArgb(164, 128, 255, 189));
        static readonly Brush[] AtmosphereLeafFill = AtmosphereWingBrush(
            Color.FromArgb(132, 98, 137, 79), Color.FromArgb(112, 235, 200, 93));
        static readonly Brush[] AtmosphereSunBeam = AtmosphereWingBrush(
            Color.FromArgb(8, 255, 199, 104), Color.FromArgb(68, 255, 222, 125));
        static readonly Brush[] AtmosphereRoof = SolidSteps(Color.FromArgb(125, 23, 55, 75));
        static readonly Brush[] AtmosphereWindows = SolidSteps(Color.FromArgb(202, 255, 199, 91));

        static Geometry AtmosphereGeometry(string data)
        {
            var g = Geometry.Parse(data); g.Freeze(); return g;
        }

        // Two long swept forewings and two smaller hindwings, all angular, translucent,
        // deliberately original geometry rather than a reproduction of the official emblem.
        static readonly Geometry[] AtmosphereWingGeometry = {
            AtmosphereGeometry("M 87,112 L 49,42 9,24 17,69 52,92 Z M 17,69 L 38,59 87,112"),
            AtmosphereGeometry("M 105,112 L 143,42 183,24 175,69 140,92 Z M 175,69 L 154,59 105,112"),
            AtmosphereGeometry("M 78,121 L 41,99 14,95 29,128 57,141 Z M 29,128 L 44,119 57,141"),
            AtmosphereGeometry("M 114,121 L 151,99 178,95 163,128 135,141 Z M 163,128 L 148,119 135,141")
        };
        // Asymmetric gold strokes imitate the direction of drifting firefly light, not a ring.
        static readonly Geometry[] AtmosphereSweepGeometry = {
            AtmosphereGeometry("M 9,148 Q 26,176 53,186 Q 29,182 9,148 Z M 12,40 L 23,48 13,44 Z"),
            AtmosphereGeometry("M 183,148 Q 166,176 139,186 Q 163,182 183,148 Z M 180,40 L 169,48 179,44 Z")
        };
        static readonly Geometry AtmosphereApprovalSignal = AtmosphereGeometry(
            "M 26,66 L 15,66 15,49 32,32 M 166,66 L 177,66 177,49 160,32 M 15,83 L 15,95 25,105 M 177,83 L 177,95 167,105");
        static readonly Geometry AtmosphereApprovalBeacon = AtmosphereGeometry(
            "M 20,49 L 25,54 20,59 15,54 Z M 172,49 L 177,54 172,59 167,54 Z");
        // Split skyline with open negative space. Narrow bottom silhouettes and small lit windows;
        // no panel covering the user's desktop. Coordinates sit behind the perched/nap pose.
        static readonly Geometry AtmosphereRoofline = AtmosphereGeometry(
            "M 5,185 L 5,171 11,171 11,159 20,159 20,148 32,148 32,167 39,167 39,160 49,160 49,181 62,181 62,190 5,190 Z " +
            "M 130,190 L 130,181 141,181 141,164 151,164 151,173 160,173 160,148 174,148 174,161 183,161 183,177 187,177 187,190 Z");
        static readonly Geometry AtmosphereRooftopRails = AtmosphereGeometry(
            "M 5,180 L 43,180 58,186 M 187,180 L 149,180 134,186 M 20,148 L 20,139 27,139");
        static readonly Geometry AtmosphereRoofWindows = AtmosphereGeometry(
            "M 14,166 h 3 v 4 h -3 Z M 23,155 h 3 v 4 h -3 Z M 23,164 h 3 v 4 h -3 Z M 43,167 h 3 v 4 h -3 Z " +
            "M 144,169 h 3 v 4 h -3 Z M 165,154 h 3 v 4 h -3 Z M 165,164 h 3 v 4 h -3 Z M 178,167 h 3 v 4 h -3 Z");
        static readonly Geometry AtmosphereLeaves = AtmosphereGeometry(
            "M 5,22 Q 22,8 39,16 Q 26,30 5,22 Z M 26,13 Q 37,2 47,7 Q 44,19 26,13 Z " +
            "M 8,40 Q 22,26 31,33 Q 27,48 8,40 Z M 183,20 Q 167,7 153,16 Q 165,30 183,20 Z " +
            "M 170,13 Q 159,2 150,8 Q 154,18 170,13 Z M 187,39 Q 175,28 162,33 Q 168,47 187,39 Z");
        static readonly Geometry AtmosphereSunRays = AtmosphereGeometry(
            "M 15,9 L 39,9 91,180 69,180 Z M 156,9 L 176,9 123,177 104,177 Z");
        static readonly Geometry AtmosphereLeafGlints = AtmosphereGeometry(
            "M 7,22 Q 21,18 33,16 M 10,40 Q 22,37 27,34 M 183,20 Q 170,18 158,16 M 183,39 L 166,34");

        static readonly double[] AtmosphereX = { 15, 164, 30, 152, 12, 169, 40, 145 };
        static readonly double[] AtmosphereY = { 55, 63, 117, 111, 153, 145, 29, 34 };

        static Ellipse AtmosphereEllipse(Canvas layer, double x, double y, double w, double h)
        {
            var e = new Ellipse { Width = w, Height = h, IsHitTestVisible = false };
            Canvas.SetLeft(e, x); Canvas.SetTop(e, y); layer.Children.Add(e);
            return e;
        }

        static Path AtmospherePath(Canvas layer, Geometry data)
        {
            var p = new Path { Data = data, Stretch = Stretch.None, StrokeThickness = .7, IsHitTestVisible = false };
            layer.Children.Add(p); return p;
        }

        void BuildAtmosphereLayer()
        {
            atmosphereLayer = new Canvas
            {
                Width = 0, Height = 0, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Hidden,
                IsHitTestVisible = false, RenderTransform = atmosphereUnits, ClipToBounds = false
            };
            // Keep every scenery pixel off the interactive layered HWND. FloatWin
            // supplies WS_EX_TRANSPARENT even for clicks into a different process.
            atmosphereRoot = new Grid { IsHitTestVisible = false };
            atmosphereLayer.Margin = new Thickness(0, BubbleArea, 0, BadgeArea);
            atmosphereRoot.Children.Add(atmosphereLayer);
            LocationChanged += delegate { PositionAtmosphere(); };
            SizeChanged += delegate { PositionAtmosphere(); };
            atmosphereWash = AtmosphereEllipse(atmosphereLayer, 3, 9, 186, 186);
            for (int i = 0; i < atmosphereScenery.Length; i++) atmosphereScenery[i] = AtmospherePath(atmosphereLayer, null);
            for (int i = 0; i < atmosphereWings.Length; i++) atmosphereWings[i] = AtmospherePath(atmosphereLayer, AtmosphereWingGeometry[i]);
            for (int i = 0; i < atmosphereSweeps.Length; i++) atmosphereSweeps[i] = AtmospherePath(atmosphereLayer, AtmosphereSweepGeometry[i]);
            for (int i = 0; i < atmosphereFlies.Length; i++)
            {
                var e = AtmosphereEllipse(atmosphereLayer, AtmosphereX[i], AtmosphereY[i], i < 2 ? 13 : 8, i < 2 ? 13 : 8);
                atmosphereDrift[i] = new TranslateTransform(); e.RenderTransform = atmosphereDrift[i]; atmosphereFlies[i] = e;
            }
        }

        void UpdateAtmosphereScale()
        {
            atmosphereUnits.Matrix = new Matrix(spriteW / CellW, 0, 0, spriteH / CellH, -spriteW / 2, -spriteH / 2);
        }

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);

        void PositionAtmosphere()
        {
            if (atmosphereWindow == null || !atmosphereWindow.IsVisible || !IsVisible ||
                root.ActualWidth <= 0 || root.ActualHeight <= 0 || PresentationSource.FromVisual(root) == null) return;
            // Map both corners through the current presentation source, including
            // fractional DPI and negative monitor origins. Insert directly behind the pet.
            Point start = root.PointToScreen(new Point());
            Point end = root.PointToScreen(new Point(root.ActualWidth, root.ActualHeight));
            const uint noActivate = 0x0010, noOwnerZOrder = 0x0200;
            if (!SetWindowPos(new WindowInteropHelper(atmosphereWindow).Handle, new WindowInteropHelper(this).Handle,
                (int)Math.Round(start.X), (int)Math.Round(start.Y), (int)Math.Round(end.X - start.X),
                (int)Math.Round(end.Y - start.Y), noActivate | noOwnerZOrder))
                atmosphereWindow.Hide();
        }

        void ShowAtmosphere()
        {
            if (!IsVisible || isClosed) return;
            if (atmosphereWindow == null)
            {
                atmosphereWindow = new FloatWin(atmosphereRoot, Width, true)
                {
                    Height = this.Height, Left = this.Left, Top = this.Top, UseLayoutRounding = this.UseLayoutRounding
                };
            }
            if (atmosphereWindow.IsVisible) return;
            atmosphereWindow.Show();
            PositionAtmosphere();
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
                    key == "jumping" || key == "celebrate" || key == "sam" ||
                    key == "snack" || key == "rehearse")
                {
                    Anim a = ActiveAnimation(curAnim);
                    int index = Math.Max(0, Math.Min(frameIdx, a.Dur.Length - 1));
                    double elapsed = frameElapsed + (index > 0 ? TrackRangeMs(a, 0, index - 1) : 0);
                    strength = Math.Sin(Math.PI * Math.Min(1, Math.Max(0, elapsed / Math.Max(1, a.TotalMs))));
                    return key == "sam" ? AtmosphereKind.Transform :
                        key == "snack" || key == "rehearse" ? AtmosphereKind.Sunlit : AtmosphereKind.Friendly;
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

        static void AtmospherePathStyle(Path path, Geometry geometry, Brush fill, Brush stroke)
        {
            path.Data = geometry; path.Fill = fill; path.Stroke = stroke;
            path.Visibility = geometry == null ? Visibility.Hidden : Visibility.Visible;
        }

        void RenderAtmosphere(AtmosphereKind kind, double now, double strength)
        {
            if (atmosphereLayer == null) return;
            if (kind != atmosphereKind) { atmosphereKind = kind; atmosphereSince = now; }
            if (kind == AtmosphereKind.Off)
            {
                atmosphereLayer.Visibility = Visibility.Hidden;
                if (atmosphereWindow != null && atmosphereWindow.IsVisible) atmosphereWindow.Hide();
                return;
            }

            double t = Math.Max(0, now - atmosphereSince);
            double pulse = .90 + .10 * Math.Sin(t * FullTurn / 3600);
            bool transform = kind == AtmosphereKind.Transform;
            bool winged = transform || kind == AtmosphereKind.Focus || kind == AtmosphereKind.Success || kind == AtmosphereKind.Recovery;
            bool gold = kind == AtmosphereKind.Approval || kind == AtmosphereKind.Sunlit || kind == AtmosphereKind.Friendly;
            bool twilight = kind == AtmosphereKind.Dream;
            int tone = (int)(gold ? AtmosphereTone.Gold : twilight ? AtmosphereTone.Dusk : AtmosphereTone.Mint);
            double level = (transform ? 1.0 : kind == AtmosphereKind.Success ? .94 : kind == AtmosphereKind.Approval ? .76 :
                kind == AtmosphereKind.Friendly ? .70 : twilight ? .73 : kind == AtmosphereKind.Sunlit ? .85 : .58) * pulse * strength;

            atmosphereWash.Fill = Step(AtmosphereWashes[tone], level);
            for (int i = 0; i < atmosphereWings.Length; i++)
            {
                Path p = atmosphereWings[i];
                p.Visibility = winged ? Visibility.Visible : Visibility.Hidden;
                if (!winged) continue;
                double intensity = level * (i < 2 ? 1 : .8);
                p.Fill = Step(AtmosphereWingFill, intensity);
                p.Stroke = Step(AtmosphereLines[(int)AtmosphereTone.Mint], intensity * .85);
            }

            bool sweep = transform || kind == AtmosphereKind.Success || kind == AtmosphereKind.Friendly;
            for (int i = 0; i < atmosphereSweeps.Length; i++)
            {
                Path p = atmosphereSweeps[i]; p.Visibility = sweep ? Visibility.Visible : Visibility.Hidden;
                if (sweep) p.Fill = Step(AtmosphereLines[(int)AtmosphereTone.Gold], level * .84);
            }
            if (kind == AtmosphereKind.Approval)
            {
                AtmospherePathStyle(atmosphereScenery[0], AtmosphereApprovalSignal, null, Step(AtmosphereLines[(int)AtmosphereTone.Gold], level));
                AtmospherePathStyle(atmosphereScenery[1], AtmosphereApprovalBeacon, Step(AtmosphereLines[(int)AtmosphereTone.Gold], level), null);
                AtmospherePathStyle(atmosphereScenery[2], null, null, null);
            }
            else if (twilight)
            {
                AtmospherePathStyle(atmosphereScenery[0], AtmosphereRoofline, Step(AtmosphereRoof, level), null);
                AtmospherePathStyle(atmosphereScenery[1], AtmosphereRooftopRails, null, Step(AtmosphereLines[(int)AtmosphereTone.Dusk], level));
                AtmospherePathStyle(atmosphereScenery[2], AtmosphereRoofWindows, Step(AtmosphereWindows, level), null);
            }
            else if (kind == AtmosphereKind.Sunlit)
            {
                AtmospherePathStyle(atmosphereScenery[0], AtmosphereSunRays, Step(AtmosphereSunBeam, level), null);
                AtmospherePathStyle(atmosphereScenery[1], AtmosphereLeaves, Step(AtmosphereLeafFill, level), null);
                AtmospherePathStyle(atmosphereScenery[2], AtmosphereLeafGlints, null, Step(AtmosphereLines[(int)AtmosphereTone.Gold], level * .72));
            }
            else
                for (int i = 0; i < atmosphereScenery.Length; i++) AtmospherePathStyle(atmosphereScenery[i], null, null, null);

            int count = transform ? 8 : kind == AtmosphereKind.Success || kind == AtmosphereKind.Sunlit ? 6 :
                kind == AtmosphereKind.Friendly ? 4 : twilight ? 4 : 2;
            for (int i = 0; i < atmosphereFlies.Length; i++)
            {
                Ellipse e = atmosphereFlies[i]; e.Visibility = i < count ? Visibility.Visible : Visibility.Hidden;
                if (i >= count) continue;
                double phase = t * FullTurn / (twilight ? 4600 : 2500) + i * 2.1;
                double shimmer = .6 + .4 * Math.Sin(phase);
                int dotTone = transform || winged || twilight ? (i % 3 == 0 ? (int)AtmosphereTone.Mint : (int)AtmosphereTone.Gold) : tone;
                e.Fill = Step(AtmosphereDots[dotTone], level * shimmer);
                atmosphereDrift[i].X = Math.Sin(phase) * (transform ? 5 : 3);
                atmosphereDrift[i].Y = Math.Cos(phase * .7) * (transform ? 7 : kind == AtmosphereKind.Success ? 6 : 3);
            }
            atmosphereLayer.Visibility = Visibility.Visible;
            ShowAtmosphere();
        }

        void UpdateAtmosphere(double now, string state)
        {
            double strength;
            var kind = ChooseAtmosphere(now, state, out strength);
            RenderAtmosphere(kind, now, strength);
        }
    }
}
