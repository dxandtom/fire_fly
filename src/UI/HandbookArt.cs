using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FireflyPet
{
    // 手册里所有徽章和小礼物共用 48 × 48 的矢量坐标，不依赖字体图标或外部素材。
    internal static class HandbookArt
    {
        static readonly Brush[] ColorsByRarity = { ColorBrush(0x147363), ColorBrush(0x53599F), ColorBrush(0x985821) };
        static readonly Brush[] Tints = { ColorBrush(0xF0FAF6), ColorBrush(0xF5F4FF), ColorBrush(0xFFFAEC) };
        static readonly Brush Mint = ColorBrush(0x6DD5B1), Gold = ColorBrush(0xFFD37A), Coral = ColorBrush(0xF69277);
        static readonly Brush Sky = ColorBrush(0x91BFF2), Lilac = ColorBrush(0xB7A8EC), Gray = ColorBrush(0x839699);
        static readonly Brush Mist = ColorBrush(0xE5ECEE), Paper = Brushes.White;

        static Brush ColorBrush(int rgb)
        {
            return Growth.Frozen(Color.FromRgb((byte)(rgb >> 16), (byte)((rgb >> 8) & 255), (byte)(rgb & 255)));
        }

        public static Brush Rarity(int index) { return ColorsByRarity[index]; }
        public static Brush Tint(int index) { return Tints[index]; }

        static Canvas CanvasOf()
        {
            return new Canvas { Width = 48, Height = 48, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        }

        static void Draw(Canvas panel, string path, Brush fill, Brush outline = null)
        {
            var data = Geometry.Parse(path);
            data.Freeze();
            panel.Children.Add(new Path { Data = data, Fill = fill, Stroke = outline, StrokeThickness = 1.5,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        }

        static void Circle(Canvas panel, double x, double y, double radius, Brush fill, Brush outline = null)
        {
            var shape = new Ellipse { Width = 2 * radius, Height = 2 * radius, Fill = fill, Stroke = outline, StrokeThickness = 1.5 };
            Canvas.SetLeft(shape, x - radius);
            Canvas.SetTop(shape, y - radius);
            panel.Children.Add(shape);
        }

        public static Canvas Medal(string id, bool earned)
        {
            var c = CanvasOf();
            var rim = earned ? Rarity(2) : Gray;
            var ribbon = earned ? Mint : Mist;
            var ink = earned ? Rarity(0) : Gray;
            Draw(c, "M14 26 L8 46 17 41 22 46 26 27 Z M34 26 L40 46 31 41 26 46 22 27 Z", ribbon, ink);
            Circle(c, 24, 20, 18, earned ? Gold : Mist, rim);
            Circle(c, 24, 20, 14, earned ? Tint(2) : Paper, rim);
            switch (id)
            {
                case "tasks_100":
                case "tasks_1000":
                case "streak_3":
                case "streak_7":
                case "streak_30":
                case "day_20":
                    string number = id.Substring(id.IndexOf('_') + 1);
                    var label = new TextBlock { Width = 28, Text = number, FontWeight = FontWeights.Bold,
                        FontSize = number.Length == 4 ? 10 : number.Length == 3 ? 12 : 14,
                        Foreground = ink, TextAlignment = TextAlignment.Center };
                    Canvas.SetLeft(label, 10);
                    Canvas.SetTop(label, 20 - label.FontSize * 0.73);
                    c.Children.Add(label);
                    break;
                case "tools_1000":
                    Draw(c, "M14 27 L23 18 Q21 11 29 10 L26 15 29 18 34 15 Q34 23 27 22 L18 30 Z", ribbon, ink);
                    break;
                case "pats_100":
                    Draw(c, "M24 29 C2 14 21 9 24 16 C27 9 46 14 24 29 Z", earned ? Coral : Mist, rim);
                    break;
                case "night_owl":
                    Draw(c, "M26 10 C9 12 14 35 32 25 Q19 24 26 10 Z", ribbon, ink);
                    Circle(c, 31, 15, 2, rim);
                    break;
                case "early_bird":
                    Draw(c, "M16 23 C16 12 32 12 32 23 Z M14 23 H34 M24 10 V13 M15 13 L18 16 M33 13 L30 16 M20 27 H28", ribbon, ink);
                    break;
                case "marathon":
                    Circle(c, 24, 21, 8, ribbon, ink);
                    Draw(c, "M24 17 V21 L28 23 M21 10 H27 M24 10 V13", null, ink);
                    break;
                default:
                    Draw(c, "M24 9 L27 16 35 17 29 22 31 30 24 26 17 30 19 22 13 17 21 16 Z", ribbon, ink);
                    break;
            }
            return c;
        }

        public static Canvas Gift(string id, int rarity, bool owned)
        {
            var c = CanvasOf();
            var ink = Rarity(rarity);
            if (!owned)
            {
                Circle(c, 24, 24, 17, Mist);
                Draw(c, "M18 22 V18 C18 9 30 9 30 18 V22", null, Gray);
                Draw(c, "M15 21 H33 V34 H15 Z", Paper, Gray);
                Circle(c, 24, 26, 2, Gray);
                Draw(c, "M24 26 V30", null, Gray);
                return c;
            }
            switch (id)
            {
                case "shard":
                    Draw(c, "M27 4 L37 17 21 44 11 25 Z", Mint, ink);
                    Draw(c, "M27 5 L22 23 12 25 Z", Paper);
                    Draw(c, "M11 25 L22 23 37 17 M22 23 L21 43", null, ink);
                    Circle(c, 10, 13, 3, Gold);
                    break;
                case "mint":
                    Draw(c, "M16 25 L4 24 8 30 5 37 18 33 Z M30 15 L43 11 40 18 44 24 32 23 Z", Mint, ink);
                    Circle(c, 24, 24, 12, Paper, ink);
                    Draw(c, "M14 20 Q23 21 24 35 M20 14 Q30 18 31 32", null, ink);
                    break;
                case "crane":
                    Draw(c, "M4 13 L19 36 33 31 44 6 24 22 Z", Paper, ink);
                    Draw(c, "M19 36 L16 24 9 18 3 20 9 14 24 23 44 6 28 33 Z", Mint, ink);
                    Draw(c, "M19 36 L24 23 28 33", null, ink);
                    break;
                case "marble":
                    Circle(c, 24, 24, 17, Lilac, ink);
                    Draw(c, "M9 22 Q22 35 39 18 Q39 32 25 39 Q10 38 9 22 Z", Coral);
                    Draw(c, "M12 28 Q20 36 35 27 Q29 38 22 37 Z", Gold);
                    Circle(c, 18, 16, 4, Paper);
                    Circle(c, 26, 13, 1.5, Paper);
                    break;
                case "dandelion":
                    Draw(c, "M17 43 Q27 35 21 17 M21 36 Q21 29 33 29 Q29 36 21 36 Z", Mint, ink);
                    Draw(c, "M21 17 L12 9 M21 17 L23 5 M21 17 L10 19 M21 17 L29 22 M21 17 L15 26 M34 14 L40 8", null, ink);
                    foreach (var p in new[] { new Point(12,9), new Point(23,5), new Point(10,19), new Point(29,22), new Point(15,26), new Point(40,8) })
                        Circle(c, p.X, p.Y, 3, Gold);
                    Circle(c, 21, 17, 4, Coral);
                    break;
                case "ticket":
                    Draw(c, "M4 12 H44 V20 Q36 24 44 28 V36 H4 V28 Q12 24 4 20 Z", Gold, ink);
                    Draw(c, "M30 13 V17 M30 21 V26 M30 30 V35 M12 28 H24 M15 20 H22", null, ink);
                    break;
                case "bell":
                    Draw(c, "M24 4 V42 M17 30 L31 33 28 45 16 42 Z", Lilac, ink);
                    Draw(c, "M8 25 Q13 22 13 17 C13 2 35 2 35 17 Q35 22 40 25 Z", Sky, ink);
                    Draw(c, "M18 16 Q18 12 23 11", null, Paper);
                    Circle(c, 24, 26, 3, Gold, ink);
                    break;
                case "letter":
                    Draw(c, "M5 18 L24 5 43 18 V40 H5 Z", Lilac, ink);
                    Draw(c, "M5 18 L24 31 43 18 V40 H5 Z", Paper, ink);
                    Draw(c, "M5 40 L19 28 M43 40 L29 28", null, ink);
                    Circle(c, 24, 29, 4, Gold, ink);
                    break;
                case "lamp":
                    Circle(c, 24, 22, 19, Gold);
                    Draw(c, "M14 39 H34 L30 34 H18 Z M24 34 V25 M16 12 Q24 2 32 12", Paper, ink);
                    Draw(c, "M17 12 H31 L38 26 H10 Z", Paper, ink);
                    Draw(c, "M18 14 H29 L32 24 H16 Z", Coral);
                    break;
                case "ribbon":
                    Draw(c, "M21 23 L13 44 21 39 26 44 29 23 Z", Sky, ink);
                    Draw(c, "M24 22 C0 0 2 37 24 25 C45 42 51 3 24 22 Z", Lilac, ink);
                    Draw(c, "M12 18 L23 24 37 22", null, Paper);
                    Circle(c, 24, 24, 5, Mint, ink);
                    break;
                case "meteor":
                    Draw(c, "M5 30 L28 7 26 15 44 4 29 34 15 42 Z", Coral, ink);
                    Draw(c, "M7 32 L12 22 26 25 29 34 16 42 Z", Gold, ink);
                    Draw(c, "M7 32 L17 29 26 25 M17 29 L16 42 M34 13 L27 22", null, ink);
                    break;
                case "summer":
                    Circle(c, 24, 24, 20, Gold, ink);
                    Circle(c, 24, 18, 9, Coral);
                    Draw(c, "M6 27 Q15 20 24 26 T42 27 Q38 42 24 43 Q8 40 6 27 Z", Mint);
                    Draw(c, "M10 30 Q18 26 24 31 T38 31 M21 38 H28", null, Paper);
                    break;
            }
            return c;
        }
    }
}
