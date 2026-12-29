// 生活与换装。所有图案均用本地矢量绘制，日期、作息按本地日历与时钟判断。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FireflyPet
{
    public partial class PetWindow
    {
        // 节日收藏直接使用 Festival.Find 的 kind。同主题的节日共享一件饰品。
        static readonly string[,] LifeGifts = {
            { "fireworks", "迎新 · 如意结" }, { "lanterns", "元宵 · 小灯笼" },
            { "leaves", "端午 · 粽子包" }, { "hearts", "情人节 / 七夕 · 心结" },
            { "moon", "中秋 · 月牙星" }, { "spooky", "万圣节 · 魔女帽" },
            { "snow", "圣诞 · 雪绒帽" }, { "birthday", "生日 · 小皇冠" }
        };
        static readonly string[,] LifeSeasons = {
            { "rain", "春雨 · 薄荷伞" }, { "sun", "夏晴 · 遮阳帽" },
            { "autumn", "秋风 · 枫叶" }, { "winter", "冬日 · 暖围巾" }
        };

        bool lifeNapping, lifePeeking;
        Grid lifeFrame, lifeBody;
        Border lifeWeather, lifeGift, lifeMask, lifeRest, lifePat;
        string lifeRecord, lifeRecordedKind;
        DateTime lifeRecordedDate;
        double lifeQuietMs, lifePoseStart, lifeNextNap, lifeNextPeek, lifePatEnd;
        readonly Dictionary<string, Brush> lifePaint = new Dictionary<string, Brush>();

        static Border LifePanel(Grid parent)
        {
            var panel = new Border { IsHitTestVisible = false };
            parent.Children.Add(panel);
            return panel;
        }

        void BuildLifeLayer(Grid spriteHost)
        {
            // 仅包住精灵。两层 Grid 由原精灵撑开，外层裁切，内层位移。
            // 原有弹性变换、夜光、粒子、工作道具和窗口坐标都保持独立。
            lifeFrame = new Grid { HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center };
            lifeBody = new Grid { RenderTransformOrigin = new Point(0.5, 0.32) };
            var torso = sprite.Parent as Decorator;
            if (torso != null) // 动作层已包住精灵，保留它的转向和摆腿裁切
            {
                torso.Child = null;
                torso.Child = lifeFrame;
            }
            else
            {
                var parent = sprite.Parent as Panel ?? spriteHost;
                int index = parent.Children.IndexOf(sprite);
                if (index < 0) { lifeFrame = null; return; }
                parent.Children.RemoveAt(index);
                parent.Children.Insert(index, lifeFrame);
            }
            lifeFrame.Children.Add(lifeBody);
            lifeBody.Children.Add(sprite);
            lifeWeather = LifePanel(lifeBody);
            lifeGift = LifePanel(lifeBody);
            lifeMask = LifePanel(lifeBody);
            lifeRest = LifePanel(lifeFrame);
            lifePat = LifePanel(lifeFrame);
            SyncLifeRecord(); // 在首次 CheckFestival 可能覆盖上次记录前补收
        }

        void SyncLifeRecord()
        {
            if (stats.Accessories == null) stats.Accessories = new List<string>();
            if (lifeRecord == stats.FestivalDay) return;
            lifeRecord = stats.FestivalDay;
            lifeRecordedKind = null;
            if (!DateTime.TryParseExact(lifeRecord, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out lifeRecordedDate) || lifeRecordedDate >= DateTime.MaxValue.Date) return;
            string greeting;
            if (!Festival.Find(lifeRecordedDate, cfg.Birthday, out lifeRecordedKind, out greeting)) return;
            if (!stats.Accessories.Contains(lifeRecordedKind))
            {
                stats.Accessories.Add(lifeRecordedKind);
                MarkStatsDirty();
            }
        }

        static string LifeChoice(string[,] choices, string value)
        {
            if (value == "auto" || value == "none") return value;
            for (int i = 0; i < choices.GetLength(0); i++)
                if (choices[i, 0] == value) return value;
            return "auto";
        }

        string LifeSeason(int month)
        {
            string chosen = LifeChoice(LifeSeasons, cfg.Weather);
            // 从三月起，每三个月换一季。
            if (chosen == "auto") return LifeSeasons[(month + 9) % 12 / 3, 0];
            return chosen == "none" ? null : chosen;
        }

        string LifeAccessory(DateTime today)
        {
            string chosen = LifeChoice(LifeGifts, cfg.Outfit);
            if (chosen == "auto")
                return cfg.Festive && today == lifeRecordedDate ? lifeRecordedKind : null;
            return chosen != "none" && stats.Accessories.Contains(chosen) ? chosen : null;
        }

        MenuItem LifeOptions(bool gifts)
        {
            var menu = new MenuItem { Header = gifts ? "节日收藏" : "季节与天气" };
            string[,] choices = gifts ? LifeGifts : LifeSeasons;
            string current = LifeChoice(choices, gifts ? cfg.Outfit : cfg.Weather);
            for (int i = -2; i < choices.GetLength(0); i++)
            {
                string key = i == -2 ? "auto" : i == -1 ? "none" : choices[i, 0];
                string label = i == -2 ? (gifts ? "自动 · 当天收到的节日礼物" : "自动 · 按本地月份")
                    : i == -1 ? "不佩戴" : choices[i, 1];
                bool locked = gifts && i >= 0 && !stats.Accessories.Contains(key);
                var item = new MenuItem { Header = locked ? label + "（未收集）" : label,
                    IsEnabled = !locked, IsCheckable = true, IsChecked = !locked && key == current };
                item.Click += (s, e) =>
                {
                    if (gifts) cfg.Outfit = key;
                    else cfg.Weather = key;
                    WakeFrameRate();
                    SaveConfig();
                };
                menu.Items.Add(item);
                if (i == -1) menu.Items.Add(new Separator());
            }
            return menu;
        }

        string LifeBond
        {
            get { return stats.Pats < 10 ? "first" : stats.Pats < 50 ? "friends" : "bond"; }
        }

        MenuItem BuildLifeMenu()
        {
            SyncLifeRecord();
            var menu = new MenuItem { Header = "生活与换装" };
            var enabled = new MenuItem { Header = "开启生活与换装", IsCheckable = true, IsChecked = cfg.LifeEnabled,
                ToolTip = "开启丰富动作后，停靠时偶尔探头，午间 12 点到 16 点空闲时小憩。鼠标靠近就会醒来。" };
            enabled.Click += (s, e) =>
            {
                cfg.LifeEnabled = enabled.IsChecked;
                if (!cfg.LifeEnabled) ClearLife();
                WakeFrameRate();
                SaveConfig();
            };
            menu.Items.Add(enabled);
            var hearts = new MenuItem { Header = "摸头爱心", IsCheckable = true, IsChecked = cfg.PatHearts,
                ToolTip = "开启生活与换装和丰富动作后，摸头时会冒出爱心。累计摸头 10 次、50 次后爱心会增多。\n关闭不影响摸头经验和亲密度。" };
            hearts.Click += (s, e) =>
            {
                cfg.PatHearts = hearts.IsChecked;
                if (!cfg.PatHearts) ClearPatHearts();
                SaveConfig();
            };
            menu.Items.Add(hearts);
            menu.Items.Add(LifeOptions(true));
            menu.Items.Add(LifeOptions(false));
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "收到节日祝福后可永久佩戴对应饰品", IsEnabled = false });
            menu.Items.Add(new MenuItem { Header = "摸头 " + stats.Pats + " 次 · " +
                (LifeBond == "first" ? "初识" : LifeBond == "friends" ? "熟悉" : "亲密"), IsEnabled = false });
            return menu;
        }

        void PaintLife(Border panel, string key)
        {
            Brush brush = null;
            if (key != null && !lifePaint.TryGetValue(key, out brush))
            {
                brush = LifeArt.Draw(key);
                lifePaint.Add(key, brush);
            }
            if (panel.Background != brush) panel.Background = brush;
        }

        // 预先冻结少量关键帧，只有缩放变化时才需要重建。每帧只切换已有引用。
        Transform[] lifeNapFrames, lifePeekFrames, lifePatFrames;
        double lifeFrameW, lifeFrameH;

        void PrepareLifeFrames()
        {
            if (lifeFrameW == spriteW && lifeFrameH == spriteH && lifeNapFrames != null) return;
            lifeFrameW = spriteW;
            lifeFrameH = spriteH;
            lifeNapFrames = new Transform[21];
            lifePeekFrames = new Transform[41];
            lifePatFrames = new Transform[25];
            for (int i = 0; i < lifeNapFrames.Length; i++)
            {
                double p = i / 20.0;
                lifeNapFrames[i] = LifeTransform(-0.04 * p, 0.39 * p, -12 * p, 1 - 0.12 * p);
            }
            for (int i = 0; i < lifePeekFrames.Length; i++)
            {
                double p = i / 40.0;
                double dip = Math.Min(1, Math.Min(p, 1 - p) * 4);
                double lean = Math.Sin(2 * Math.PI * p) * dip;
                lifePeekFrames[i] = LifeTransform(0.065 * lean, dip * (0.47 - 0.09 * Math.Abs(lean)), 9 * lean, 1);
            }
            for (int i = 0; i < lifePatFrames.Length; i++)
            {
                double p = i / 24.0;
                lifePatFrames[i] = LifeTransform(0.035 * Math.Sin(2 * Math.PI * p), -0.19 * p, 0, 1);
            }
        }

        Transform LifeTransform(double x, double y, double angle, double height)
        {
            Matrix m = Matrix.Identity;
            m.Scale(1, height);
            m.Rotate(angle);
            m.Translate(spriteW * x, spriteH * y);
            var transform = new MatrixTransform(m);
            transform.Freeze();
            return transform;
        }

        void OnLifeEnter()
        {
            lifeQuietMs = 0;
            if (!lifeNapping && !lifePeeking) return;
            lifeNapping = lifePeeking = false;
            lifeBody.RenderTransform = Transform.Identity;
            lifeFrame.ClipToBounds = false;
            PaintLife(lifeMask, null);
            PaintLife(lifeRest, null);
            WakeFrameRate();
        }

        void ClearLife()
        {
            OnLifeEnter();
            if (lifeFrame == null) return;
            ClearPatHearts();
            PaintLife(lifeWeather, null);
            PaintLife(lifeGift, null);
        }

        void ClearPatHearts()
        {
            lifePatEnd = 0;
            PaintLife(lifePat, null);
        }

        const double LifePatMs = 960;
        void OnBondPat()
        {
            OnLifeEnter();
            if (!cfg.PatHearts || !cfg.LifeEnabled || !cfg.RichMotion || lifeFrame == null || BaseState() != "idle") return;
            PrepareLifeFrames();
            lifePatEnd = clock.Elapsed.TotalMilliseconds + LifePatMs;
            lifePat.RenderTransform = lifePatFrames[0];
            PaintLife(lifePat, LifeBond);
            WakeFrameRate();
        }

        bool LifeCursorNear()
        {
            Point c = CursorDip();
            return Math.Abs(c.X - (Left + Width / 2)) <= spriteW / 2 + 32 &&
                Math.Abs(c.Y - (Top + BubbleArea + spriteH / 2)) <= spriteH / 2 + 32;
        }

        const double LifeNapMs = 45000, LifePeekMs = 4000;
        void UpdateLifePose(double now, double dt, int hour)
        {
            bool afternoon = hour >= 12 && hour < 16;
            if ((lifeNapping && !afternoon) || (lifePeeking && (!perched || away)))
            {
                OnLifeEnter();
                return;
            }
            lifeQuietMs += dt;
            if (!lifeNapping && !lifePeeking)
            {
                bool nap = afternoon && lifeQuietMs >= 25000 && now >= lifeNextNap;
                bool peek = perched && !away && lifeQuietMs >= 16000 && now >= lifeNextPeek;
                if (!nap && !peek) return;
                if (LifeCursorNear()) { lifeQuietMs = 0; return; }
                lifeNapping = nap;
                lifePeeking = !nap;
                lifePoseStart = now;
                if (nap) lifeNextNap = now + 240000;
                else lifeNextPeek = now + 90000;
                lifeFrame.ClipToBounds = true;
                WakeFrameRate();
            }

            double elapsed = now - lifePoseStart;
            if (elapsed >= (lifeNapping ? LifeNapMs : LifePeekMs) || (elapsed > 0 && LifeCursorNear()))
            {
                OnLifeEnter();
                return;
            }
            PrepareLifeFrames();
            if (lifeNapping)
            {
                double t = Math.Min(elapsed, LifeNapMs - elapsed);
                double p = Math.Min(1, t / 720);
                if (t > 720) p -= 0.035 * (1 - Math.Cos((t - 720) * 0.0018));
                lifeBody.RenderTransform = lifeNapFrames[(int)Math.Round(20 * p)];
                PaintLife(lifeMask, p > 0.68 ? "mask" : null);
                PaintLife(lifeRest, p > 0.68 ? "pillow" : null);
            }
            else
            {
                double p = elapsed / LifePeekMs;
                lifeBody.RenderTransform = lifePeekFrames[(int)Math.Round(40 * p)];
                PaintLife(lifeRest, p >= 0.15 && p <= 0.85 ? "sill" : null);
            }
        }

        void UpdateLife(double now, double dt, string baseState)
        {
            SyncLifeRecord();
            if (lifeFrame == null) return;
            if (!cfg.LifeEnabled || !IsVisible || baseState != "idle" || pressed || dragging || walking ||
                throwing || gameOn || ballOn || perchArriving || perchReturning)
            {
                ClearLife();
                return;
            }

            // 独立休息素材优先于旧版整身缩放的午睡：只调整视觉，不改生活设置或奖励。
            if (away && cfg.RichMotion && !perched && HasV3Track("rest"))
            {
                ClearLife();
                return;
            }
            // 摸头爱心可以和跳跃叠加，衣饰只跟随站立或看向鼠标的帧。
            if (lifePatEnd > 0)
            {
                if (!cfg.PatHearts || !cfg.RichMotion || now >= lifePatEnd)
                    ClearPatHearts();
                else
                {
                    PrepareLifeFrames();
                    double progress = Math.Max(0, 1 - (lifePatEnd - now) / LifePatMs);
                    lifePat.RenderTransform = lifePatFrames[(int)(24 * progress)];
                }
            }
            bool expandedCelebrating = loadedMotionV2 && cfg.RichMotion && resultPose == WorkPose.Celebrate &&
                now - resultSince < ActiveCelebrationMs();
            bool still = !expandedCelebrating && !overlay.HasValue && !squashOn && (curAnim == "idle" || curAnim == "look");
            DateTime local = DateTime.Now;
            bool quiet = still && cfg.RichMotion && lifePatEnd == 0 && !sprite.IsMouseOver &&
                (sprite.ContextMenu == null || !sprite.ContextMenu.IsOpen) &&
                !bubbleSticky && !bubbleHover && bubbleQueue.Count == 0 && bubbleAlpha <= 0 && local >= bubbleUntil &&
                (!perched || now - lastPerchMoveMs > 500);
            if (quiet) UpdateLifePose(now, dt, local.Hour);
            else OnLifeEnter();

            DateTime day = Program.Today;
            PaintLife(lifeGift, still ? LifeAccessory(day) : null);
            PaintLife(lifeWeather, still && !lifeNapping ? LifeSeason(day.Month) : null);
        }

        // 使用精灵单元格的坐标。画刷只在首次佩戴时创建，之后由 WPF 随布局缩放。
        sealed class LifeArt
        {
            const uint Ink = 0x363653, Cream = 0xFFF5D9, Gold = 0xFFCF64, Coral = 0xF56363;
            const uint Rose = 0xBE385A, Pink = 0xFFA2B6, Mint = 0x8CEAD6, Sea = 0x258F98;
            const uint Sky = 0x94DEF8, Lilac = 0xAB91EE, Plum = 0x66518C, Leaf = 0x68B76B;
            readonly DrawingGroup drawing = new DrawingGroup();

            static Brush ColorBrush(uint rgb)
            {
                return rgb == 0 ? null : new SolidColorBrush(Color.FromRgb(
                    (byte)(rgb >> 16), (byte)((rgb >> 8) & 255), (byte)(rgb & 255)));
            }

            void Path(uint fill, string path, uint edge = Ink, double thickness = 2)
            {
                Pen pen = edge == 0 ? null : new Pen(ColorBrush(edge), thickness) {
                    LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
                };
                drawing.Children.Add(new GeometryDrawing(ColorBrush(fill), pen, Geometry.Parse(path)));
            }

            public static Brush Draw(string key)
            {
                var art = new LifeArt();
                art.Paint(key);
                var brush = new DrawingBrush(art.drawing) { ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(0, 0, CellW, CellH), Stretch = Stretch.Fill };
                brush.Freeze();
                return brush;
            }

            void Paint(string key)
            {
                switch (key)
                {
                    case "fireworks":
                        Path(Coral, "M143 46 L138 68 L146 64 L149 51 L150 70 L157 68 L154 45 Z");
                        Path(0, "M141 60 L146 61 M150 62 L155 62", Gold, 3);
                        Path(Rose, "M147 49 C118 48 127 27 146 38 C148 14 173 28 153 42 C176 39 164 60 151 48 Z");
                        Path(Gold, "M148 31 L159 42 L148 53 L137 42 Z");
                        Path(Coral, "M148 37 L153 42 L148 47 L143 42 Z", 0);
                        break;
                    case "lanterns":
                        Path(Gold, "M142 29 L154 29 L154 57 L142 57 Z M148 56 L153 70 L143 70 Z");
                        Path(Coral, "M148 33 C124 30 124 56 148 54 C171 56 171 30 148 33 Z");
                        Path(0, "M144 34 Q135 43 144 53 M152 34 Q161 43 152 53", Rose);
                        Path(Gold, "M148 36 L153 43 L148 50 L143 43 Z", 0);
                        break;
                    case "leaves":
                        Path(Leaf, "M145 36 Q139 16 126 24 Q130 35 145 36 Q158 17 165 26 Q157 36 145 36 Z");
                        Path(Cream, "M128 50 L141 32 Q145 27 150 32 L162 51 Q165 58 157 59 L132 59 Q123 58 128 50 Z");
                        Path(Leaf, "M134 42 Q146 55 157 43 L162 51 Q165 58 157 59 L132 59 Q123 58 128 50 Z");
                        Path(0, "M130 49 Q146 57 160 49 M145 49 L145 58", Gold, 3);
                        break;
                    case "hearts":
                        Path(Pink, "M145 43 Q117 13 126 51 Q123 61 145 49 Q166 65 165 48 Q172 26 145 43 Z");
                        Path(Coral, "M145 53 C121 35 141 29 145 39 C155 28 169 43 145 53 Z");
                        Path(0, "M138 40 L140 39", Cream, 3);
                        break;
                    case "moon":
                        Path(Gold, "M152 26 C126 22 119 59 148 61 Q162 61 166 45 C143 58 135 32 152 26 Z");
                        Path(Cream, "M159 25 L162 32 L169 35 L162 38 L159 45 L156 38 L149 35 L156 32 Z");
                        Path(0, "M135 38 Q132 43 136 48", Cream, 2.5);
                        break;
                    case "spooky":
                        Path(Plum, "M127 36 Q154 2 171 15 L158 21 L159 44 Z");
                        Path(Lilac, "M133 30 L158 37 L159 45 L127 37 Z");
                        Path(Gold, "M145 32 L150 40 L143 44 L139 37 Z");
                        Path(Plum, "M115 35 Q127 29 161 43 Q180 52 165 54 Q122 49 115 35 Z");
                        break;
                    case "snow":
                        Path(Coral, "M115 30 Q150 -7 167 21 L174 41 Q161 37 156 30 L150 48 Z");
                        Path(Cream, "M112 23 Q140 24 157 44 Q161 57 149 54 Q132 38 111 36 Q103 29 112 23 Z");
                        Path(Cream, "M173 34 C185 30 188 51 174 50 C163 51 161 34 173 34 Z");
                        break;
                    case "birthday":
                        Path(Gold, "M122 19 L136 29 L146 13 L150 33 L166 27 L155 48 Q138 39 125 38 Z");
                        Path(0, "M126 32 Q141 33 157 42", Cream, 3);
                        Path(Coral, "M144 24 L149 34 L141 38 L137 30 Z");
                        break;
                    default:
                        PaintSeasonOrPose(key);
                        break;
                }
            }

            void PaintSeasonOrPose(string key)
            {
                switch (key)
                {
                    case "rain":
                        Path(0, "M49 7 L28 106 Q23 124 13 114 Q10 111 12 106", Ink, 6);
                        Path(0, "M49 7 L28 106 Q23 124 13 114 Q10 111 12 106", Gold, 2.5);
                        Path(Mint, "M4 33 Q14 7 48 12 Q83 17 89 49 Q78 39 66 45 Q48 33 25 38 Q16 27 4 33 Z");
                        Path(Sea, "M25 38 Q32 15 48 12 Q62 22 66 45 Q48 33 25 38 Z");
                        Path(0, "M18 43 L14 51 M44 50 L40 59 M12 72 L8 80 M29 63 L25 71", Sky, 3);
                        break;
                    case "sun":
                        Path(Gold, "M35 45 Q75 18 128 24 Q144 32 96 42 Q54 56 35 45 Z");
                        Path(Gold, "M53 40 Q48 12 75 9 Q102 3 111 29 Z");
                        Path(Coral, "M53 32 Q79 30 107 20 L111 29 Q80 39 53 40 Z");
                        Path(0, "M65 20 Q73 14 82 15", Cream, 3);
                        Path(Cream, "M53 32 Q43 24 52 20 Q61 20 60 29 Q72 24 69 35 Q67 43 60 37 Q55 49 49 41 Q43 38 53 32 Z");
                        Path(Gold, "M56 29 C64 27 63 39 55 37 Q50 32 56 29 Z");
                        break;
                    case "autumn":
                        Path(0, "M6 72 Q12 65 22 69 M13 84 Q23 76 35 84 Q49 92 54 84", Cream, 2.5);
                        Path(Coral, "M33 64 L18 55 L25 54 L19 43 L32 48 L33 34 L40 48 L51 39 L48 51 L58 49 L48 62 L50 66 L35 64 Z");
                        Path(0, "M30 74 L37 56 M29 54 L35 61 L45 55", Gold, 2.5);
                        Path(Gold, "M37 96 Q49 89 56 104 Q40 109 37 96 Z");
                        break;
                    case "winter":
                        Path(Rose, "M63 104 Q68 125 36 144 L52 156 Q83 142 83 111 Z");
                        Path(0, "M43 138 L58 151 M51 132 L65 145", Cream, 3);
                        Path(Coral, "M53 96 Q96 112 138 96 Q148 103 138 115 Q93 131 52 114 Q44 102 53 96 Z");
                        Path(0, "M55 109 Q90 123 136 109", Rose, 3);
                        Path(0, "M73 104 L71 119 M81 105 L79 120", Cream, 3);
                        Path(Gold, "M124 99 L127 106 L134 108 L127 111 L124 118 L121 111 L114 108 L121 106 Z");
                        break;
                    case "mask":
                        Path(Mint, "M58 58 L63 45 L75 53 Q94 48 116 53 L127 45 L134 59 Q146 86 113 85 Q102 85 96 79 Q85 88 68 84 Q47 81 58 58 Z");
                        Path(0, "M67 66 Q75 77 84 66 M107 66 Q116 77 125 66", Ink, 3.5);
                        Path(0, "M65 74 L70 75 M122 75 L127 74", Pink, 3);
                        Path(Cream, "M96 53 L99 59 L104 61 L99 63 L96 69 L93 63 L88 61 L93 59 Z", 0);
                        break;
                    case "pillow":
                        Path(Mint, "M19 181 Q10 163 33 169 Q79 158 151 168 Q181 158 169 183 Q181 207 155 202 Q85 209 33 201 Q8 207 19 181 Z");
                        Path(0, "M27 187 Q76 204 162 188", Sea, 3);
                        Path(Cream, "M60 171 Q62 160 79 163 Q99 170 84 178 Q61 184 60 171 Z M106 172 Q108 160 124 165 Q141 173 129 180 Q107 182 106 172 Z");
                        Path(0, "M140 112 L150 110 L143 123 L154 121 M150 88 L166 85 L155 103 L171 100", Ink, 6);
                        Path(0, "M140 112 L150 110 L143 123 L154 121 M150 88 L166 85 L155 103 L171 100", Cream, 3);
                        break;
                    case "sill":
                        Path(Sea, "M19 197 L173 197 Q181 201 173 205 L19 205 Q11 201 19 197 Z");
                        Path(Cream, "M49 196 Q50 180 65 185 Q78 187 73 199 Q68 205 53 202 Z M119 197 Q117 183 133 184 Q147 185 145 199 Q138 206 123 202 Z");
                        Path(0, "M57 196 L57 201 M65 196 L65 201 M128 196 L128 201 M136 196 L136 201", Pink);
                        break;
                    case "bond":
                        Path(Gold, "M22 89 Q6 78 13 73 Q18 69 22 76 Q28 68 33 75 Q37 80 22 89 Z");
                        Path(Gold, "M169 91 L173 101 L183 104 L173 108 L169 118 L165 108 L155 104 L165 101 Z");
                        goto case "friends";
                    case "friends":
                        Path(Coral, "M156 82 C119 63 146 40 156 59 C167 34 198 63 156 82 Z");
                        Path(0, "M164 57 L167 55", Cream, 3);
                        goto case "first";
                    case "first":
                        Path(Pink, "M39 72 C5 49 26 35 39 50 C50 31 77 52 39 72 Z");
                        Path(0, "M28 51 L31 49", Cream, 3);
                        Path(Gold, "M60 75 L63 82 L70 85 L63 88 L60 95 L57 88 L50 85 L57 82 Z");
                        break;
                }
            }
        }
    }
}
