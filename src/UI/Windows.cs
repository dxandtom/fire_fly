// 辅助窗口：陪伴报告、成长手册、会话一览与光球/萤火悬浮窗
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
    // ---------------------------------------------------------------- 陪伴报告：今天 / 本周 / 本月 / 今年，随时打开看

    public class ReportWindow : Window
    {
        static readonly Brush Ink = Growth.Frozen(Color.FromRgb(0x2B, 0x33, 0x3A));
        static readonly Brush Muted = Growth.Frozen(Color.FromRgb(0x59, 0x6E, 0x73));
        static readonly Brush Accent = Growth.Frozen(Color.FromRgb(0x10, 0x76, 0x68));
        static readonly Brush Line = Growth.Frozen(Color.FromRgb(0xE3, 0xEA, 0xE8));
        static readonly Brush PageBg = Growth.Frozen(Color.FromRgb(0xF4, 0xF8, 0xF7));
        static readonly string[] Wk = { "日", "一", "二", "三", "四", "五", "六" };

        readonly Stats stats;
        readonly WrapPanel tabs = new WrapPanel();
        readonly ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 8, 0, 0) };
        public readonly StackPanel Body = new StackPanel();
        string period;

        public ReportWindow(Stats st, string name, string initial)
        {
            stats = st;
            Title = name + "陪伴报告";
            Width = 618; Height = Math.Min(740, SystemParameters.WorkArea.Height);
            MinWidth = 540; MinHeight = 320;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = PageBg;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            Foreground = Ink;
            var root = new DockPanel { Margin = new Thickness(22, 16, 22, 20) };
            DockPanel.SetDock(tabs, Dock.Top);
            root.Children.Add(tabs);
            scroll.Content = Body;
            root.Children.Add(scroll);
            Content = root;
            ShowPeriod(initial);
        }

        public void ShowPeriod(string p)
        {
            if (p == "last7") p = "recent7";
            period = p == "week" || p == "recent7" || p == "month" || p == "year" ? p : "day";
            Refresh();
            scroll.ScrollToTop();
        }

        // 返回区间内有依据的记录，保留旧入口供其他调用者读取按端计数。
        public static List<DayStat> Days(Stats st, DateTime from, DateTime to)
        {
            return new ReportHistory(st).Range(from, to);
        }

        static void MergeAppMap(Dictionary<string, int> dst, Dictionary<string, int> src)
        {
            if (dst == null || src == null) return;
            foreach (var kv in src)
                Stats.AddAppCount(ref dst, kv.Key, kv.Value);
        }

        static string AppLabel(string key)
        {
            if (key == "antigravity") return "Antigravity";
            if (key == "codex") return "Codex";
            if (key == "claude") return "Claude";
            return key;
        }

        internal static string FormatByAppLine(Dictionary<string, int> completes, Dictionary<string, int> tools)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (completes != null) foreach (var kv in completes) if (kv.Value > 0) keys.Add(kv.Key);
            if (tools != null) foreach (var kv in tools) if (kv.Value > 0) keys.Add(kv.Key);
            if (keys.Count == 0) return "";
            var ordered = keys
                .OrderByDescending(k => completes != null && completes.ContainsKey(k) ? completes[k] : 0)
                .ThenByDescending(k => tools != null && tools.ContainsKey(k) ? tools[k] : 0)
                .ThenBy(k => k, StringComparer.Ordinal)
                .ToList();
            var parts = new List<string>(ordered.Count);
            foreach (var k in ordered)
            {
                int c = completes != null && completes.ContainsKey(k) ? completes[k] : 0;
                int t = tools != null && tools.ContainsKey(k) ? tools[k] : 0;
                parts.Add(AppLabel(k) + " " + c + " 任务 / " + t + " 工具");
            }
            return "按端分布：" + string.Join(" · ", parts.ToArray());
        }

        static DateTime D(DayStat x) { return DateTime.ParseExact(x.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture); }
        internal static Border Link(string label, bool selected, Action action)
        {
            var b = new Border
            {
                Background = selected ? Accent : Brushes.White, BorderBrush = selected ? Accent : Line,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Focusable = true,
                Padding = new Thickness(13, 4, 13, 5), Margin = new Thickness(0, 0, 7, 4), Cursor = Cursors.Hand,
                Child = Text(label, 13, FontWeights.SemiBold, selected ? Brushes.White : Ink)
            };
            b.MouseEnter += (s, e) => b.BorderBrush = Accent;
            b.MouseLeave += (s, e) => b.BorderBrush = selected || b.IsKeyboardFocused ? Accent : Line;
            b.GotKeyboardFocus += (s, e) => b.BorderBrush = Accent;
            b.LostKeyboardFocus += (s, e) => b.BorderBrush = selected || b.IsMouseOver ? Accent : Line;
            b.MouseLeftButtonUp += (s, e) => action();
            b.KeyDown += (s, e) => { if (e.Key == Key.Enter || e.Key == Key.Space) { e.Handled = true; action(); } };
            return b;
        }

        public void Refresh()
        {
            tabs.Children.Clear();
            foreach (var t in new[] { new[] { "day", "今天" }, new[] { "recent7", "最近 7 天" },
                new[] { "week", "本周" }, new[] { "month", "本月" }, new[] { "year", "今年" } })
            {
                string key = t[0];
                tabs.Children.Add(Link(t[1], key == period, () => ShowPeriod(key)));
            }

            Body.Children.Clear();
            var history = new ReportHistory(stats);
            DateTime today = history.Today, from, prevFrom, prevTo;
            string title, prevName;
            if (period == "recent7")
            {
                from = today.AddDays(-6);
                prevFrom = from.AddDays(-7); prevTo = from.AddDays(-1); prevName = "前 7 天";
                title = "最近 7 天 · " + RangeLabel(from, today) + "（含今天）";
            }
            else if (period == "week")
            {
                from = today.AddDays(-(((int)today.DayOfWeek + 6) % 7)); // 周一开始
                prevFrom = from.AddDays(-7); prevTo = today.AddDays(-7); prevName = "上周同期";
                title = "本周 · " + RangeLabel(from, from.AddDays(6)) + "（自然周，周一起）";
            }
            else if (period == "month")
            {
                from = new DateTime(today.Year, today.Month, 1);
                prevFrom = from.AddMonths(-1); prevTo = today.AddMonths(-1); prevName = "上月同期";
                title = "本月 · " + today.ToString("yyyy年M月");
            }
            else if (period == "year")
            {
                from = new DateTime(today.Year, 1, 1);
                prevFrom = from.AddYears(-1); prevTo = today.AddYears(-1); prevName = "去年同期";
                title = "今年 · " + today.Year + " 年";
            }
            else
            {
                from = today; prevFrom = today.AddDays(-1); prevTo = prevFrom; prevName = "昨天";
                title = "今天 · " + today.ToString("M月d日") + " 周" + Wk[(int)today.DayOfWeek];
            }
            var days = history.Range(from, today);
            int span = (today - from).Days + 1;
            long done = days.Sum(x => (long)x.Completes);
            int act = days.Count(ReportHistory.Active);

            Body.Children.Add(Text(title, 18, FontWeights.Bold, Ink));
            if (days.Count < span)
                Body.Children.Add(Text("仅汇总有记录的 " + days.Count + " / " + span + " 天，缺失日期不计入统计。", 12, FontWeights.Normal, Muted, 4));
            else if (period != "day")
                Body.Children.Add(Text("统计至今天 · " + RangeLabel(from, today), 12, FontWeights.Normal, Muted, 4));

            // 四个大数字
            var g = new UniformGrid { Columns = 4 };
            g.Children.Add(Big(days.Count > 0 ? (long?)done : null, "完成任务"));
            g.Children.Add(Big(days.Count > 0 ? (long?)days.Sum(x => (long)x.Prompts) : null, "发出消息"));
            g.Children.Add(Big(days.Count > 0 ? (long?)days.Sum(x => (long)x.Tools) : null, "调用工具"));
            if (period == "day") g.Children.Add(Big(stats.CurrentStreak(), "连续陪伴(天)"));
            else g.Children.Add(Big(days.Count > 0 ? (long?)act : null, "一起工作(天)"));
            Body.Children.Add(Card(g));

            // 对比与亮点
            var sp = new StackPanel();
            sp.Children.Add(Text(days.Count == 0 ? "这段时间还没有可用的记录。" :
                "一起工作了 " + Growth.Duration(days.Sum(x => (long)x.ClaudeSeconds)), 13, FontWeights.SemiBold, Accent));
            // 不能用首条活动日期推断覆盖范围。旧档没有可信起点时仅展示留存的事实。
            if (history.Covers(from, today) && history.Covers(prevFrom, prevTo))
            {
                var prev = history.Range(prevFrom, prevTo);
                long prevDone = prev.Sum(x => (long)x.Completes);
                long diff = done - prevDone;
                string change = diff == 0 ? "任务数持平" : (diff > 0 ? "本期多 " : "本期少 ") + Math.Abs(diff) + " 个任务";
                sp.Children.Add(Text(prevName + "（" + RangeLabel(prevFrom, prevTo) + "）完成 " + prevDone +
                    " 个任务，工作 " + Growth.Duration(prev.Sum(x => (long)x.ClaudeSeconds)) + " · " + change, 12.5, FontWeights.Normal, Ink, 4));
            }
            if (period != "day")
            {
                var best = days.OrderByDescending(x => x.Completes).FirstOrDefault();
                if (best != null && best.Completes > 0)
                {
                    var bd = D(best);
                    sp.Children.Add(Text("最忙的一天：" + bd.ToString("M月d日") + " 周" + Wk[(int)bd.DayOfWeek] + "，完成了 " + best.Completes + " 个任务", 12.5, FontWeights.Normal, Ink, 4));
                }
                if (act > 0) sp.Children.Add(Text("一起工作的日子里，平均每天完成 " + (done / (double)act).ToString("0.#") + " 个任务", 12.5, FontWeights.Normal, Ink, 4));
            }
            else if (stats.Today == today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            {
                sp.Children.Add(Text("今天摸了她 " + stats.TodayPats + " 次 · 最长连续陪伴 " + stats.BestStreak + " 天", 12.5, FontWeights.Normal, Ink, 4));
                sp.Children.Add(Text(done == 0 ? "今天还没有完成的任务，慢慢来～" : done >= 10 ? "今天超级努力！记得早点休息～" : "今天也辛苦啦～", 12.5, FontWeights.SemiBold, Accent, 6));
            }
            var appDone = new Dictionary<string, int>(StringComparer.Ordinal);
            var appTools = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var d in days)
            {
                MergeAppMap(appDone, d.ByAppCompletes);
                MergeAppMap(appTools, d.ByAppTools);
            }
            string byApp = FormatByAppLine(appDone, appTools);
            if (byApp.Length > 0) sp.Children.Add(Text(byApp, 12, FontWeights.Normal, Muted, 4));
            Body.Children.Add(Card(sp));

            if (period == "week" || period == "recent7" || period == "month")
            {
                int length = period == "month" ? DateTime.DaysInMonth(today.Year, today.Month) : 7;
                Body.Children.Add(Heading("每天完成的任务"));
                Body.Children.Add(Card(DailyChart(history, from, length)));
                Body.Children.Add(Text("悬停任意一列查看当天详情。短横线表示缺少记录，留白的日期还没到。", 11.5, FontWeights.Normal, Muted, 6));
            }
            else if (period == "year")
            {
                Body.Children.Add(Heading("年度陪伴日历"));
                Body.Children.Add(Card(YearCalendar(history)));
                var months = new List<Column>();
                for (int m = 1; m <= 12; m++)
                {
                    var mf = new DateTime(today.Year, m, 1);
                    var rows = days.Where(x => D(x).Month == m).ToList();
                    bool future = mf > today;
                    int elapsed = m == today.Month ? today.Day : DateTime.DaysInMonth(today.Year, m);
                    long? count = rows.Count == 0 ? null : (long?)rows.Sum(x => (long)x.Completes);
                    string detail = future ? "尚未到来" : !count.HasValue ? "暂无记录" :
                        "完成 " + count + " 个任务 · 有记录 " + rows.Count + " / " + elapsed + " 天";
                    months.Add(new Column { Label = m + "月", Count = count, Future = future,
                        Tip = mf.ToString("yyyy年M月") + " · " + detail, Partial = rows.Count > 0 && rows.Count < elapsed });
                }
                Body.Children.Add(Heading("每月完成的任务"));
                Body.Children.Add(Card(Bars(months, true)));
                if (months.Any(m => m.Partial))
                    Body.Children.Add(Text("* 该月仅汇总留存的记录，悬停查看覆盖天数。", 11.5, FontWeights.Normal, Muted, 5));
                var tot = new StackPanel();
                string met = ReportHistory.Parse(stats.FirstMet).HasValue ? "从 " + stats.FirstMet + " 认识到现在，" : "";
                tot.Children.Add(Text(met + "一共完成 " + stats.Completes + " 个任务、发出 " + stats.Prompts + " 条消息、调用 " + stats.Tools + " 次工具、摸头 " + stats.Pats + " 次，一起工作了 " + Growth.Duration(stats.ClaudeSeconds), 12.5, FontWeights.Normal, Ink));
                string totalByApp = FormatByAppLine(Stats.CloneAppMap(stats.ByAppCompletes), Stats.CloneAppMap(stats.ByAppTools));
                if (totalByApp.Length > 0) tot.Children.Add(Text(totalByApp, 12, FontWeights.Normal, Muted, 4));
                Body.Children.Add(Heading("认识以来"));
                Body.Children.Add(Card(tot));
            }

            string coverage = history.HistoryFrom.HasValue ? "连续记录始于 " + history.HistoryFrom.Value.ToString("yyyy-MM-dd") + "。" : "早期记录可能不完整。";
            Body.Children.Add(Text(coverage + "仅在两段记录都完整时显示对比。一起工作时长统计电脑使用期间桌面端在前台，或终端、编辑器在前台且助手 3 分钟内有活动的时间，不读取聊天内容。", 11.5, FontWeights.Normal, Muted, 14));
        }

        static string RangeLabel(DateTime first, DateTime last)
        {
            var fmt = first.Year == last.Year ? "M月d日" : "yyyy年M月d日";
            return first.ToString(fmt) + (first == last ? "" : " – " + last.ToString(fmt));
        }

        static string Detail(DateTime day, DayStat row, DateTime today)
        {
            string date = day.ToString("yyyy年M月d日", CultureInfo.InvariantCulture) + " 周" + Wk[(int)day.DayOfWeek];
            if (day > today) return date + " · 尚未到来";
            if (row == null) return date + " · 暂无记录";
            return date + "\n完成 " + row.Completes + " 个任务 · " + row.Prompts + " 条消息 · " +
                row.Tools + " 次工具\n一起工作 " + Growth.Duration(row.ClaudeSeconds);
        }

        sealed class Column
        {
            public string Label, Tip;
            public long? Count;
            public bool Future, Partial;
        }

        internal static UIElement DailyChart(ReportHistory history, DateTime from, int length)
        {
            var columns = new List<Column>();
            for (int i = 0; i < length; i++)
            {
                var date = from.AddDays(i);
                var row = history.At(date);
                string label = length == 7 ? (date == history.Today ? "今天" : "周" + Wk[(int)date.DayOfWeek])
                    : date.Day == 1 || date.Day % 5 == 0 ? date.Day.ToString() : "";
                columns.Add(new Column { Label = label, Count = row == null ? null : (long?)row.Completes,
                    Tip = Detail(date, row, history.Today), Future = date > history.Today });
            }
            return Bars(columns, length == 7);
        }

        static UIElement Bars(List<Column> items, bool showNum)
        {
            long max = Math.Max(1L, items.Max(x => x.Count ?? 0));
            var g = new Grid { Height = 110 };
            for (int i = 0; i < items.Count; i++)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition());
                var it = items[i];
                // 整列参与命中测试，柱顶留白、零值和横轴标签也能显示提示。
                var col = new DockPanel { Background = Brushes.Transparent, ToolTip = it.Tip };
                ToolTipService.SetInitialShowDelay(col, 160);
                var label = Text(it.Label, 10.5, FontWeights.Normal, Muted);
                label.Height = 18;
                label.TextWrapping = TextWrapping.NoWrap;
                label.HorizontalAlignment = HorizontalAlignment.Center;
                DockPanel.SetDock(label, Dock.Bottom);
                col.Children.Add(label);
                var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
                if (it.Count.HasValue)
                {
                    long value = it.Count.Value;
                    if (showNum)
                    {
                        var num = Text(value.ToString() + (it.Partial ? "*" : ""), 10.5, FontWeights.SemiBold, value > 0 ? Ink : Muted);
                        num.HorizontalAlignment = HorizontalAlignment.Center;
                        num.TextWrapping = TextWrapping.NoWrap;
                        stack.Children.Add(new Viewbox { Height = 17, StretchDirection = StretchDirection.DownOnly, Child = num });
                    }
                    double pad = items.Count > 12 ? 1 : 5;
                    stack.Children.Add(new Border
                    {
                        Height = Math.Max(2, 66.0 * value / max), Background = value > 0 ? Accent : Line,
                        CornerRadius = new CornerRadius(3, 3, 0, 0), Margin = new Thickness(pad, 0, pad, 0)
                    });
                }
                else if (!it.Future)
                    stack.Children.Add(new TextBlock { Text = "–", Foreground = Muted, HorizontalAlignment = HorizontalAlignment.Center });
                col.Children.Add(stack);
                Grid.SetColumn(col, i);
                g.Children.Add(col);
            }
            return g;
        }

        static readonly Brush[] Heat =
        {
            Growth.Frozen(Color.FromRgb(0xFF, 0xEE, 0xDD)), Growth.Frozen(Color.FromRgb(0xEE, 0xF2, 0xF4)),
            Growth.Frozen(Color.FromRgb(0xD7, 0xF4, 0xE8)), Growth.Frozen(Color.FromRgb(0x94, 0xE1, 0xC5)),
            Growth.Frozen(Color.FromRgb(0x4F, 0xBF, 0xA6)), Accent
        };
        static readonly Brush TodayRing = Growth.Frozen(Color.FromRgb(0xC8, 0x77, 0x11));

        static UIElement YearCalendar(ReportHistory history)
        {
            var panel = new StackPanel();
            var legend = new WrapPanel();
            string[] keys = { "缺记录", "休息", "有活动", "1–4", "5–9", "10+ 任务" };
            for (int i = 0; i < keys.Length; i++)
            {
                legend.Children.Add(new Border { Width = 11, Height = 11, Background = Heat[i], CornerRadius = new CornerRadius(3) });
                legend.Children.Add(new TextBlock { Text = keys[i], Foreground = Muted, FontSize = 11.5, Margin = new Thickness(4, 0, 10, 0) });
            }
            panel.Children.Add(legend);
            panel.Children.Add(Text("金框是今天，未来日期留白。把鼠标停在某一天，看看那天一起做了什么。", 11.5, FontWeights.Normal, Muted, 5));
            var months = new UniformGrid { Columns = 3 };
            for (int m = 1; m <= 12; m++)
            {
                var month = new StackPanel { Margin = new Thickness(5, 12, 5, 0) };
                var first = new DateTime(history.Today.Year, m, 1);
                month.Children.Add(Text(m + " 月", 12.5, FontWeights.Bold, m == history.Today.Month ? Accent : Ink));
                var grid = new UniformGrid { Columns = 7, Rows = 7, Height = 140 };
                for (int i = 1; i <= 7; i++)
                    grid.Children.Add(new TextBlock { Text = Wk[i % 7], FontSize = 10, Foreground = Muted, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                for (int i = 0; i < ((int)first.DayOfWeek + 6) % 7; i++) grid.Children.Add(new Border());
                int length = DateTime.DaysInMonth(first.Year, m);
                for (int i = 0; i < length; i++)
                {
                    var date = first.AddDays(i);
                    var row = history.At(date);
                    int shade = row == null ? 0 : row.Completes >= 10 ? 5 : row.Completes >= 5 ? 4 :
                        row.Completes > 0 ? 3 : ReportHistory.Active(row) ? 2 : 1;
                    bool future = date > history.Today;
                    var cell = new Border
                    {
                        Background = future ? Brushes.Transparent : Heat[shade],
                        BorderBrush = date == history.Today ? TodayRing : Brushes.Transparent, BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4), Margin = new Thickness(1), ToolTip = Detail(date, row, history.Today),
                        Child = new TextBlock { Text = date.Day.ToString(), TextAlignment = TextAlignment.Center,
                            FontSize = 10, Foreground = future ? Muted : shade == 5 ? Brushes.White : Ink,
                            VerticalAlignment = VerticalAlignment.Center }
                    };
                    ToolTipService.SetInitialShowDelay(cell, 160);
                    grid.Children.Add(cell);
                }
                month.Children.Add(grid);
                months.Children.Add(month);
            }
            panel.Children.Add(months);
            return panel;
        }

        static UIElement Big(long? n, string what)
        {
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var a = Text(n.HasValue ? n.ToString() : "–", 22, FontWeights.Bold, Accent); a.HorizontalAlignment = HorizontalAlignment.Center;
            var b = Text(what, 11, FontWeights.Normal, Muted); b.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(a); sp.Children.Add(b);
            return sp;
        }

        static TextBlock Text(string s, double size, FontWeight w, Brush fg, double top = 0)
        {
            return new TextBlock { Text = s, FontSize = size, FontWeight = w, Foreground = fg, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
        }

        static TextBlock Heading(string s) { return Text(s, 14, FontWeights.Bold, Ink, 18); }

        static Border Card(UIElement child)
        {
            return new Border { Child = child, Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 8, 0, 0) };
        }
    }

    // ---------------------------------------------------------------- 成长手册

    // 等级、解锁内容、经验来源的说明窗口。右键菜单 / 托盘菜单 / 点击脚下徽章打开
    public class HandbookWindow : Window
    {
        static readonly Brush Ink = Growth.Frozen(Color.FromRgb(0x2B, 0x33, 0x3A));
        static readonly Brush Muted = Growth.Frozen(Color.FromRgb(0x59, 0x6E, 0x73));
        static readonly Brush Accent = Growth.Frozen(Color.FromRgb(0x10, 0x76, 0x68));
        static readonly Brush Card = Brushes.White;
        static readonly Brush Line = Growth.Frozen(Color.FromRgb(0xE3, 0xEA, 0xE8));
        static readonly Brush PageBg = Growth.Frozen(Color.FromRgb(0xF4, 0xF8, 0xF7));
        static readonly Brush ChipOpenBg = Growth.Frozen(Color.FromRgb(0xDD, 0xF5, 0xEE));
        static readonly Brush ChipLockedBg = Growth.Frozen(Color.FromRgb(0xEE, 0xF1, 0xF2));
        static readonly Brush BadgeBg = Growth.Frozen(Color.FromArgb(0xE0, 0x1E, 0x26, 0x2C));

        readonly Stats stats;
        readonly string petName;
        readonly WrapPanel sections = new WrapPanel { Margin = new Thickness(22, 14, 10, 4) };
        readonly ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        public readonly StackPanel Body;
        public Action<string> OpenReport;

        public HandbookWindow(Stats st, string name)
        {
            stats = st; petName = name;
            Title = name + "成长手册";
            Width = 618; Height = Math.Min(740, SystemParameters.WorkArea.Height);
            MinWidth = 540; MinHeight = 320;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = PageBg;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            Foreground = Ink;
            Body = new StackPanel { Margin = new Thickness(22, 8, 22, 22) };
            var root = new DockPanel();
            DockPanel.SetDock(sections, Dock.Top);
            root.Children.Add(sections);
            scroll.Content = Body;
            root.Children.Add(scroll);
            Content = root;
            Refresh();
        }

        void Section(string label, string heading)
        {
            var target = Heading(heading);
            Body.Children.Add(target);
            sections.Children.Add(ReportWindow.Link(label, false, () =>
                scroll.ScrollToVerticalOffset(target.TranslatePoint(new Point(), Body).Y)));
        }

        public void Refresh()
        {
            Body.Children.Clear();
            sections.Children.Clear();
            sections.Children.Add(ReportWindow.Link("概览", false, () => scroll.ScrollToTop()));
            long into, need;
            int lv = Growth.Level(stats.Xp, out into, out need);
            var history = new ReportHistory(stats);

            // 当前进度
            Body.Children.Add(Text(petName + " · Lv." + lv + "「" + Growth.Title(lv) + "」", 18, FontWeights.Bold, Ink));
            Body.Children.Add(Text("本级 " + into + " / " + need + " 经验 · 累计 " + stats.Xp + " 经验", 12, FontWeights.Normal, Muted, 2));
            Body.Children.Add(Bar(into, need));
            int nx = Growth.NextPerkLevel(lv);
            Body.Children.Add(nx == 0
                ? Text("所有内容都已解锁，谢谢你一直陪着她～", 13, FontWeights.Normal, Accent, 8)
                : Text("下一个解锁：Lv." + nx + " —— " + Growth.PerkNames(nx) + "（还差 " + (Growth.TotalXp(nx) - stats.Xp) + " 经验）", 13, FontWeights.SemiBold, Accent, 8));

            Body.Children.Add(Heading("最近 7 天"));
            Body.Children.Add(CardOf(WeekChart(history)));
            var links = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var item in new[] { new[] { "recent7", "最近 7 天报告 ›" }, new[] { "week", "本周（自然周）›" }, new[] { "year", "年度陪伴日历 ›" } })
            {
                string key = item[0];
                links.Children.Add(ReportWindow.Link(item[1], false, () => { if (OpenReport != null) OpenReport(key); }));
            }
            Body.Children.Add(links);

            Section("收藏品", "收藏品图鉴 · 展示柜");
            Collection(lv);
            Section("成就", "成就徽章");
            Achievements();
            Section("时间轴", "成长时间轴");
            Timeline(history, lv);

            // 经验来源
            Section("升级指南", "怎么获得经验");
            var xp = new StackPanel();
            xp.Children.Add(XpRow("完成一次回复", "+" + Growth.XpComplete));
            xp.Children.Add(XpRow("你发一条消息", "+" + Growth.XpPrompt));
            xp.Children.Add(XpRow("子代理（subagent）完成一次", "+" + Growth.XpSubagent));
            xp.Children.Add(XpRow("工具调用成功一次", "+" + Growth.XpTool));
            xp.Children.Add(XpRow("摸头（点她一下）", "+" + Growth.XpPat + "，每天最多 " + Growth.PatsPerDay + " 次"));
            xp.Children.Add(XpRow("玩耍（接光球、接萤火小游戏）", "接住光球 +1，小游戏每 3 分 +1，每天最多 " + Growth.PlayXpPerDay));
            xp.Children.Add(XpRow("一起工作 " + Growth.ClaudeXpMinutes + " 分钟（桌面端或终端/编辑器活动时）", "+" + Growth.XpClaudeTime + "，每天最多 " + Growth.ClaudeXpMinutes * Growth.ClaudeXpPerDay / 60 + " 小时"));
            xp.Children.Add(Text("出错、等你授权、开会话不加经验。桌宠没开时发生的事件会在下次启动时补算。", 11.5, FontWeights.Normal, Muted, 6));
            Body.Children.Add(CardOf(xp));

            // 等级与解锁
            Body.Children.Add(Heading("等级与解锁"));
            foreach (int level in Growth.AllPerks().Select(p => p.Level).Distinct())
                Body.Children.Add(LevelCard(level, lv));

            // 徽章
            Body.Children.Add(Heading("脚下的等级徽章"));
            var bp = new StackPanel();
            bp.Children.Add(Text("就是她脚下写着「Lv.x」的小标签，下面的细条是本级经验进度；点它也能打开这本手册。颜色随等级变化：", 12, FontWeights.Normal, Ink));
            var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var t in new[] { new KeyValuePair<int, string>(1, "Lv.1–4"), new KeyValuePair<int, string>(5, "Lv.5–9"), new KeyValuePair<int, string>(10, "Lv.10–19"), new KeyValuePair<int, string>(20, "Lv.20+") })
                row.Children.Add(Badge(t.Key, t.Value));
            bp.Children.Add(row);
            Body.Children.Add(CardOf(bp));
        }

        UIElement WeekChart(ReportHistory history)
        {
            var from = history.Today.AddDays(-6);
            var days = history.Range(from, history.Today);
            var sp = new StackPanel();
            string lead = days.Count == 7 ? "这 7 天" : "有记录的 " + days.Count + " 天";
            sp.Children.Add(Text(days.Count == 0 ? "这 7 天还没有可用的记录。" : lead + "一起完成了 " +
                days.Sum(x => (long)x.Completes) + " 个任务、调用了 " + days.Sum(x => (long)x.Tools) + " 次工具", 12.5, FontWeights.SemiBold, Ink));
            sp.Children.Add(ReportWindow.DailyChart(history, from, 7));
            sp.Children.Add(Text("柱子表示每天完成的任务数，短横线表示缺少记录。", 11.5, FontWeights.Normal, Muted, 4));
            return sp;
        }

        int Copies(string id)
        {
            int n;
            return stats.Treasures != null && stats.Treasures.TryGetValue(id, out n) && n > 0 ? n : 0;
        }

        bool Earned(string id) { return stats.Achievements != null && stats.Achievements.Contains(id); }

        DateTime? Milestone(string key)
        {
            string value;
            return stats.MilestoneDates != null && stats.MilestoneDates.TryGetValue(key, out value)
                ? ReportHistory.Parse(value) : null;
        }

        void Collection(int level)
        {
            int owned = Treasures.All.Count(t => Copies(t.Id) > 0);
            long total = Treasures.All.Sum(t => (long)Copies(t.Id));
            Body.Children.Add(Text("已收集 " + owned + " / " + Treasures.All.Count + " 种 · 共 " + total + " 件", 12.5, FontWeights.SemiBold, Accent, 4));
            string unlock = level < Growth.TreasureLevel ? "Lv." + Growth.TreasureLevel + " 解锁收藏品。" : "";
            Body.Children.Add(Text(unlock + "完成任务后，她有机会送你一件小礼物。任务用时越久，收到礼物的机会越大。", 11.5, FontWeights.Normal, Muted, 3));
            var shelf = new UniformGrid { Columns = 3, Margin = new Thickness(-4, 4, -4, 0) };
            foreach (var t in Treasures.All)
            {
                int n = Copies(t.Id);
                var slot = new StackPanel();
                var color = HandbookArt.Rarity(t.Rarity);
                string rarity = Treasures.RarityNames[t.Rarity];
                var label = Text(rarity + (n > 0 ? "  ×" + n : " · 未收到"), 11.5, FontWeights.SemiBold, n > 0 ? color : Muted);
                label.HorizontalAlignment = HorizontalAlignment.Center;
                slot.Children.Add(label);
                slot.Children.Add(HandbookArt.Gift(t.Id, t.Rarity, n > 0));
                var title = Text(n > 0 ? t.Name : "？？？", 13, FontWeights.Bold, n > 0 ? Ink : Muted);
                title.HorizontalAlignment = HorizontalAlignment.Center;
                slot.Children.Add(title);
                if (n > 0)
                {
                    var desc = Text(t.Desc, 11.5, FontWeights.Normal, Muted, 4);
                    desc.TextAlignment = TextAlignment.Center;
                    slot.Children.Add(desc);
                }
                var card = CardOf(slot);
                card.Margin = new Thickness(4);
                card.Background = n > 0 ? HandbookArt.Tint(t.Rarity) : Card;
                card.BorderBrush = n > 0 ? color : Line;
                var date = Milestone("treasure:" + t.Id);
                if (n > 0) card.ToolTip = t.Name + " · " + (date.HasValue ? "首次收到 " + date.Value.ToString("yyyy-MM-dd") : "首次收到日期未知");
                shelf.Children.Add(card);
            }
            Body.Children.Add(shelf);
        }

        void Achievements()
        {
            Body.Children.Add(Text("已解锁 " + Feats.All.Count(x => Earned(x.Id)) + " / " + Feats.All.Count + " 个成就", 12.5, FontWeights.SemiBold, Accent, 4));
            Body.Children.Add(Text("连续一起工作 " + stats.CurrentStreak() + " 天 · 最长 " + stats.BestStreak + " 天 · 今天完成 " + stats.TodayCompletes +
                " 个任务、调用 " + stats.TodayTools + " 次工具", 12, FontWeights.Normal, Ink, 3));
            var badges = new UniformGrid { Columns = 2, Margin = new Thickness(-4, 4, -4, 0) };
            foreach (var feat in Feats.All)
            {
                bool got = Earned(feat.Id);
                var row = new DockPanel();
                var medal = HandbookArt.Medal(feat.Id, got);
                DockPanel.SetDock(medal, Dock.Left);
                row.Children.Add(medal);
                var content = new StackPanel { Margin = new Thickness(9, 0, 0, 0) };
                content.Children.Add(Text(feat.Name, 13, FontWeights.Bold, got ? Ink : Muted));
                content.Children.Add(Text(feat.Desc, 11.5, FontWeights.Normal, Muted, 3));
                var date = Milestone("feat:" + feat.Id);
                string state = !got ? "未达成" : date.HasValue ? "已达成 · " + date.Value.ToString("yyyy-MM-dd") : "已达成 · 日期未知";
                content.Children.Add(Text(state, 11, FontWeights.SemiBold, got ? Accent : Muted, 4));
                row.Children.Add(content);
                var card = CardOf(row);
                card.Margin = new Thickness(4);
                if (got) card.Background = HandbookArt.Tint(0);
                badges.Children.Add(card);
            }
            Body.Children.Add(badges);
            Body.Children.Add(Text("晚上 6 点后第一次摸头，她会说说今天一起做了什么。也可以右键打开「陪伴报告」。", 11.5, FontWeights.Normal, Muted, 6));
        }

        void Timeline(ReportHistory history, int level)
        {
            var entries = new List<KeyValuePair<DateTime?, string>>();
            Action<DateTime?, string> add = (date, title) => entries.Add(new KeyValuePair<DateTime?, string>(date, title));
            add(ReportHistory.Parse(stats.FirstMet), "与" + petName + "初次相遇");
            var first = history.FirstActivity();
            if (first.HasValue) add(first, "最早留存的工作记录 · 完成 " + history.At(first.Value).Completes + " 个任务");

            // 旧档按等级、成就和藏品还原已达成的事实，不用相遇日或第一条活动代替解锁日。
            var levels = new SortedSet<int>(Growth.AllPerks().Select(p => p.Level).Where(n => n > 1 && n <= level));
            if (level > 1) levels.Add(level);
            if (stats.MilestoneDates != null)
                foreach (var key in stats.MilestoneDates.Keys)
                {
                    int n;
                    if (key.StartsWith("lv", StringComparison.Ordinal) &&
                        int.TryParse(key.Substring(2), NumberStyles.None, CultureInfo.InvariantCulture, out n) &&
                        n >= 1 && n <= level) levels.Add(n);
                }
            foreach (int n in levels)
                add(Milestone("lv" + n), "升到 Lv." + n + " · " + Growth.Title(n));
            foreach (var feat in Feats.All)
                if (Earned(feat.Id)) add(Milestone("feat:" + feat.Id), "点亮成就 · " + feat.Name);
            foreach (var t in Treasures.All)
                if (Copies(t.Id) > 0) add(Milestone("treasure:" + t.Id), "第一次收到 · " + t.Name);

            var list = new StackPanel();
            foreach (var group in entries.GroupBy(x => x.Key).OrderByDescending(g => g.Key))
            {
                bool known = group.Key.HasValue;
                var row = new DockPanel();
                var rail = new Grid { Width = 18, Margin = new Thickness(0, 0, 9, 0) };
                rail.Children.Add(new Border { Width = 2, Background = Line });
                rail.Children.Add(new Ellipse { Width = 11, Height = 11, StrokeThickness = 2,
                    Fill = known ? Accent : Card, Stroke = known ? Accent : Muted,
                    VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 0, 0) });
                row.Children.Add(rail);
                var block = new StackPanel { Margin = new Thickness(0, 2, 0, 12) };
                block.Children.Add(Text(known ? group.Key.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "日期未知",
                    12.5, FontWeights.Bold, known ? Accent : Muted));
                foreach (var item in group) block.Children.Add(Text(item.Value, 12.5, FontWeights.Normal, Ink, 3));
                row.Children.Add(block);
                list.Children.Add(row);
            }
            Body.Children.Add(CardOf(list));
        }

        UIElement LevelCard(int level, int cur)
        {
            bool open = cur >= level;
            var sp = new StackPanel();
            var head = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 4) };
            var lvText = Text("Lv." + level, 15, FontWeights.Bold, open ? Ink : Muted);
            var total = Text("  累计 " + Growth.TotalXp(level) + " 经验", 11.5, FontWeights.Normal, Muted);
            total.VerticalAlignment = VerticalAlignment.Bottom;
            total.Margin = new Thickness(0, 0, 0, 2);
            DockPanel.SetDock(lvText, Dock.Left); DockPanel.SetDock(total, Dock.Left);
            head.Children.Add(lvText); head.Children.Add(total);
            var chip = new Border
            {
                CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 2),
                Background = open ? ChipOpenBg : ChipLockedBg,
                Child = Text(open ? "✓ 已解锁" : "还差 " + (Growth.TotalXp(level) - stats.Xp) + " 经验", 11.5, FontWeights.SemiBold, open ? Accent : Muted),
            };
            DockPanel.SetDock(chip, Dock.Right);
            head.Children.Add(chip);
            sp.Children.Add(head);
            foreach (var p in Growth.PerksAt(level))
            {
                var name = Text("· " + p.Name, 13, p.IsTitle ? FontWeights.Normal : FontWeights.SemiBold, open ? Ink : Muted, 2);
                sp.Children.Add(name);
                if (p.Desc != "") sp.Children.Add(Text(p.Desc, 11.5, FontWeights.Normal, Muted, 0, 12));
            }
            var c = CardOf(sp);
            if (!open) c.Opacity = 0.85;
            return c;
        }

        static TextBlock Text(string s, double size, FontWeight w, Brush fg, double top = 0, double left = 0)
        {
            return new TextBlock { Text = s, FontSize = size, FontWeight = w, Foreground = fg, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(left, top, 0, 0) };
        }

        static TextBlock Heading(string s) { return Text(s, 14, FontWeights.Bold, Ink, 20); }

        static Border CardOf(UIElement child)
        {
            return new Border { Child = child, Background = Card, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 12, 10), Margin = new Thickness(0, 8, 0, 0) };
        }

        static UIElement XpRow(string what, string amount)
        {
            var g = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var a = Text(amount, 13, FontWeights.Bold, Accent);
            DockPanel.SetDock(a, Dock.Right);
            g.Children.Add(a);
            g.Children.Add(Text(what, 13, FontWeights.Normal, Ink));
            return g;
        }

        static UIElement Bar(long into, long need)
        {
            var g = new Grid { Height = 6, Margin = new Thickness(0, 6, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(into, 0.001), GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(need - into, 0.001), GridUnitType.Star) });
            var bg = new Border { Background = Line, CornerRadius = new CornerRadius(3) };
            Grid.SetColumnSpan(bg, 2);
            g.Children.Add(bg);
            g.Children.Add(new Border { Background = Accent, CornerRadius = new CornerRadius(3) });
            return g;
        }

        // 和桌宠脚下一样的徽章样式
        static UIElement Badge(int lv, string label)
        {
            var col = Growth.TierBrush(lv);
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = col, HorizontalAlignment = HorizontalAlignment.Center });
            sp.Children.Add(new Border { Height = 2.5, Width = 44, Background = col, Margin = new Thickness(0, 1, 0, 1) });
            return new Border { Child = sp, Background = BadgeBg, CornerRadius = new CornerRadius(7), Padding = new Thickness(8, 1, 8, 2), Margin = new Thickness(0, 0, 8, 0) };
        }
    }

    // ---------------------------------------------------------------- 会话一览窗口

    public class SessionsWindow : Window
    {
        static readonly Brush Ink = Growth.Frozen(Color.FromRgb(0x2B, 0x33, 0x3A));
        static readonly Brush Muted = Growth.Frozen(Color.FromRgb(0x7A, 0x86, 0x8C));
        static readonly Brush PageBg = Growth.Frozen(Color.FromRgb(0xF4, 0xF8, 0xF7));
        static readonly Brush DotWait = Growth.Frozen(Color.FromRgb(0xF0, 0x9A, 0x3E));
        static readonly Brush DotFail = Growth.Frozen(Color.FromRgb(0xE5, 0x73, 0x73));
        static readonly Brush DotReview = Growth.Frozen(Color.FromRgb(0x3F, 0xB8, 0x9C));
        static readonly Brush DotRun = Growth.Frozen(Color.FromRgb(0x64, 0xB5, 0xF6));
        static readonly Brush DotIdle = Growth.Frozen(Color.FromRgb(0xB0, 0xBE, 0xC5));
        readonly Func<List<string[]>> rows;
        readonly StackPanel list = new StackPanel();
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        bool done;

        public SessionsWindow(Func<List<string[]>> rows)
        {
            this.rows = rows;
            Title = "会话一览";
            WindowStyle = WindowStyle.ToolWindow;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Topmost = true;
            ShowInTaskbar = false;
            Background = PageBg;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            Foreground = Ink;
            Content = new Border { Padding = new Thickness(14, 10, 14, 12), MinWidth = 280, Child = list };
            timer.Tick += (s, e) => Fill();
            timer.Start();
            Closing += (s, e) => done = true; // 关闭途中会再触发 Deactivated，不能再调 Close
            Closed += (s, e) => { done = true; timer.Stop(); };
            Deactivated += (s, e) => Done(); // 点别处就收起
            Fill();
        }

        void Done() { if (done) return; done = true; Close(); }

        void Fill()
        {
            list.Children.Clear();
            var data = rows();
            if (data.Count == 0)
                list.Children.Add(new TextBlock { Text = "现在没有进行中的会话～", Foreground = Muted, FontSize = 13 });
            foreach (var r in data)
            {
                var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4), Background = Brushes.Transparent, Cursor = Cursors.Hand };
                var dot = new Ellipse { Width = 9, Height = 9, Fill = StateBrush(r[3]), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                var time = new TextBlock { Text = r[2], Foreground = Muted, FontSize = 12, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(dot, Dock.Left);
                DockPanel.SetDock(time, Dock.Right);
                row.Children.Add(dot);
                row.Children.Add(time);
                var name = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
                name.Inlines.Add(new System.Windows.Documents.Run(r[0]) { FontWeight = FontWeights.SemiBold });
                name.Inlines.Add(new System.Windows.Documents.Run("  " + r[1]) { Foreground = Muted });
                row.Children.Add(name);
                // 每秒会重建列表，用按下而不是抬起，免得点到一半行被换掉
                string app = r.Length > 4 ? r[4] : "";
                string proj = r.Length > 5 ? r[5] : r[0];
                row.MouseLeftButtonDown += (s, e) => { try { Desk.FocusApp(app, proj); } catch { } Done(); };
                list.Children.Add(row);
            }
            list.Children.Add(new TextBlock { Text = "点一行切回对应窗口", Foreground = Muted, FontSize = 11, Margin = new Thickness(0, 6, 0, 0) });
        }

        static Brush StateBrush(string st)
        {
            switch (st)
            {
                case "waiting": return DotWait;
                case "failed": return DotFail;
                case "review": return DotReview;
                case "running": return DotRun;
                default: return DotIdle;
            }
        }
    }

    // ------------------------------------------------------------ 小窗口：光球和下落的萤火各是一个很小的透明窗口，只挪位置不重画

    class FloatWin : Window
    {
        public FloatWin(UIElement content, double size, bool clickThrough)
        {
            WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
            Topmost = true; ShowInTaskbar = false; ResizeMode = ResizeMode.NoResize; ShowActivated = false;
            Width = size; Height = size; Content = content;
            SourceInitialized += (s, e) =>
            {
                var h = new WindowInteropHelper(this).Handle;
                int ex = PetWindow.GetWindowLong(h, PetWindow.GWL_EXSTYLE) | PetWindow.WS_EX_TOOLWINDOW | PetWindow.WS_EX_NOACTIVATE;
                if (clickThrough) ex |= 0x20; // WS_EX_TRANSPARENT：鼠标穿过去
                PetWindow.SetWindowLong(h, PetWindow.GWL_EXSTYLE, ex);
            };
        }
    }
}
