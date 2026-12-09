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
        static readonly Brush Muted = Growth.Frozen(Color.FromRgb(0x7A, 0x86, 0x8C));
        static readonly Brush Accent = Growth.Frozen(Color.FromRgb(0x3F, 0xB8, 0x9C));
        static readonly Brush Line = Growth.Frozen(Color.FromRgb(0xE3, 0xEA, 0xE8));
        static readonly Brush PageBg = Growth.Frozen(Color.FromRgb(0xF4, 0xF8, 0xF7));
        static readonly string[] Wk = { "日", "一", "二", "三", "四", "五", "六" };

        readonly Stats stats;
        readonly StackPanel tabs = new StackPanel { Orientation = Orientation.Horizontal };
        public readonly StackPanel Body = new StackPanel();
        string period;

        public ReportWindow(Stats st, string name, string initial)
        {
            stats = st; period = initial ?? "day";
            Title = name + "陪伴报告";
            Width = 470; Height = 600;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = PageBg;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            Foreground = Ink;
            var root = new DockPanel { Margin = new Thickness(22, 16, 22, 20) };
            DockPanel.SetDock(tabs, Dock.Top);
            root.Children.Add(tabs);
            root.Children.Add(new ScrollViewer { Content = Body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 12, 0, 0) });
            Content = root;
            Refresh();
        }

        public void ShowPeriod(string p) { period = p; Refresh(); }

        // from..to 每天一条；今天用实时数据，没有记录的日子记 0
        public static List<DayStat> Days(Stats st, DateTime from, DateTime to)
        {
            var hist = st.History ?? new List<DayStat>();
            var map = new Dictionary<string, DayStat>();
            foreach (var h in hist) if (h.Day != null) map[h.Day] = h;
            var list = new List<DayStat>();
            for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
            {
                string k = d.ToString("yyyy-MM-dd");
                DayStat x;
                if (k == st.Today) list.Add(new DayStat
                {
                    Day = k, Completes = st.TodayCompletes, Tools = st.TodayTools, Prompts = st.TodayPrompts, ClaudeSeconds = st.TodayClaudeSeconds,
                    ByAppCompletes = Stats.CloneAppMap(st.TodayByAppCompletes),
                    ByAppTools = Stats.CloneAppMap(st.TodayByAppTools)
                });
                else list.Add(map.TryGetValue(k, out x) ? x : new DayStat { Day = k });
            }
            return list;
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
        static bool Active(DayStat x) { return x.Completes > 0 || x.Prompts > 0 || x.Tools > 0 || x.ClaudeSeconds >= 60; }

        public void Refresh()
        {
            tabs.Children.Clear();
            foreach (var t in new[] { new[] { "day", "今天" }, new[] { "week", "本周" }, new[] { "month", "本月" }, new[] { "year", "今年" } })
            {
                string key = t[0];
                bool on = key == period;
                var b = new Border
                {
                    Background = on ? Accent : Brushes.White, BorderBrush = on ? Accent : Line, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 4, 16, 5), Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand,
                    Child = new TextBlock { Text = t[1], FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = on ? Brushes.White : Ink }
                };
                b.MouseLeftButtonUp += (s, e) => { if (period != key) { period = key; Refresh(); } };
                tabs.Children.Add(b);
            }

            Body.Children.Clear();
            DateTime today = Program.Today, from, prevFrom, prevTo;
            string title, prevName;
            if (period == "week")
            {
                from = today.AddDays(-(((int)today.DayOfWeek + 6) % 7)); // 周一开始
                prevFrom = from.AddDays(-7); prevTo = from.AddDays(-1); prevName = "上周";
                title = "本周 · " + from.ToString("M月d日") + " – " + from.AddDays(6).ToString("M月d日");
            }
            else if (period == "month")
            {
                from = new DateTime(today.Year, today.Month, 1);
                prevFrom = from.AddMonths(-1); prevTo = from.AddDays(-1); prevName = "上个月";
                title = "本月 · " + today.ToString("yyyy年M月");
            }
            else if (period == "year")
            {
                from = new DateTime(today.Year, 1, 1);
                prevFrom = from.AddYears(-1); prevTo = from.AddDays(-1); prevName = "去年";
                title = "今年 · " + today.Year + " 年";
            }
            else
            {
                from = today; prevFrom = today.AddDays(-1); prevTo = prevFrom; prevName = "昨天";
                title = "今天 · " + today.ToString("M月d日") + " 周" + Wk[(int)today.DayOfWeek];
            }
            var days = Days(stats, from, today);
            var prev = Days(stats, prevFrom, prevTo);
            int done = days.Sum(x => x.Completes), prevDone = prev.Sum(x => x.Completes);

            Body.Children.Add(Text(title, 18, FontWeights.Bold, Ink));

            // 四个大数字
            var g = new UniformGrid { Columns = 4, Margin = new Thickness(0, 10, 0, 0) };
            g.Children.Add(Big(done, "完成任务"));
            g.Children.Add(Big(days.Sum(x => x.Prompts), "发出消息"));
            g.Children.Add(Big(days.Sum(x => x.Tools), "调用工具"));
            if (period == "day") g.Children.Add(Big(stats.CurrentStreak(), "连续陪伴(天)"));
            else g.Children.Add(Big(days.Count(Active), "一起工作(天)"));
            Body.Children.Add(Card(g));

            // 对比与亮点
            var sp = new StackPanel();
            int diff = done - prevDone;
            sp.Children.Add(Text(prevName + "完成了 " + prevDone + " 个任务" +
                (diff > 0 ? "，" + title.Substring(0, 2) + "多了 " + diff + " 个" : diff < 0 ? (period == "day" ? "" : "，还差 " + (-diff) + " 个追平") : "，" + title.Substring(0, 2) + "一样多"), 12.5, FontWeights.Normal, Ink));
            if (period != "day")
            {
                var best = days.OrderByDescending(x => x.Completes).FirstOrDefault();
                if (best != null && best.Completes > 0)
                {
                    var bd = D(best);
                    sp.Children.Add(Text("最忙的一天：" + bd.ToString("M月d日") + " 周" + Wk[(int)bd.DayOfWeek] + "，完成了 " + best.Completes + " 个任务", 12.5, FontWeights.Normal, Ink, 4));
                }
                long secs = days.Sum(x => (long)x.ClaudeSeconds);
                sp.Children.Add(Text("一起工作了 " + Growth.Duration(secs) + "（" + prevName + " " + Growth.Duration(prev.Sum(x => (long)x.ClaudeSeconds)) + "）", 12.5, FontWeights.Normal, Ink, 4));
                int act = days.Count(Active);
                if (act > 0) sp.Children.Add(Text("一起工作的日子里，平均每天完成 " + (done / (double)act).ToString("0.#") + " 个任务", 12.5, FontWeights.Normal, Ink, 4));
            }
            else
            {
                sp.Children.Add(Text("一起工作了 " + Growth.Duration(stats.TodayClaudeSeconds) + "（昨天 " + Growth.Duration(prev.Sum(x => x.ClaudeSeconds)) + "）", 12.5, FontWeights.Normal, Ink, 4));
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

            // 图表：本周按天、本月按天、今年按月
            if (period == "week")
            {
                var all = Days(stats, from, from.AddDays(6));
                Body.Children.Add(Heading("每天完成的任务"));
                Body.Children.Add(Card(Bars(all.Select(x => Tuple.Create("周" + Wk[(int)D(x).DayOfWeek], D(x) > today ? -1 : x.Completes)).ToList(), true)));
            }
            else if (period == "month")
            {
                var all = Days(stats, from, from.AddMonths(1).AddDays(-1));
                Body.Children.Add(Heading("每天完成的任务"));
                Body.Children.Add(Card(Bars(all.Select(x => { int d = D(x).Day; return Tuple.Create(d == 1 || d % 5 == 0 ? d.ToString() : "", D(x) > today ? -1 : x.Completes); }).ToList(), false)));
            }
            else if (period == "year")
            {
                var months = new List<Tuple<string, int>>();
                for (int m = 1; m <= 12; m++)
                {
                    var mf = new DateTime(today.Year, m, 1);
                    months.Add(Tuple.Create(m + "月", mf > today ? -1 : Days(stats, mf, mf.AddMonths(1).AddDays(-1) > today ? today : mf.AddMonths(1).AddDays(-1)).Sum(x => x.Completes)));
                }
                Body.Children.Add(Heading("每月完成的任务"));
                Body.Children.Add(Card(Bars(months, true)));
                var tot = new StackPanel();
                tot.Children.Add(Text("从 " + (stats.FirstMet ?? "") + " 认识到现在：一共完成 " + stats.Completes + " 个任务、发出 " + stats.Prompts + " 条消息、调用 " + stats.Tools + " 次工具、摸头 " + stats.Pats + " 次，一起工作了 " + Growth.Duration(stats.ClaudeSeconds), 12.5, FontWeights.Normal, Ink));
                string totalByApp = FormatByAppLine(Stats.CloneAppMap(stats.ByAppCompletes), Stats.CloneAppMap(stats.ByAppTools));
                if (totalByApp.Length > 0) tot.Children.Add(Text(totalByApp, 12, FontWeights.Normal, Muted, 4));
                Body.Children.Add(Heading("认识以来"));
                Body.Children.Add(Card(tot));
            }

            string first = (stats.History ?? new List<DayStat>()).Select(x => x.Day).Where(x => x != null).OrderBy(x => x).FirstOrDefault() ?? stats.Today;
            Body.Children.Add(Text("按天的记录从 " + first + " 开始（v1.4.0 起才按天保存，更早的日子在这里记为 0）。" +
                "「一起工作了」是你在用电脑、并且桌面端在前台，或终端/编辑器在前台且助手 3 分钟内有动静的时间；不读任何聊天内容。v1.4.2 起统计桌面端，v1.4.3 起计入终端。", 11, FontWeights.Normal, Muted, 14));
        }

        // value 为 -1 表示还没到的日子，只画标签
        UIElement Bars(List<Tuple<string, int>> items, bool showNum)
        {
            int max = Math.Max(1, items.Max(x => x.Item2));
            var g = new Grid { Height = 110 };
            for (int i = 0; i < items.Count; i++)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition());
                var it = items[i];
                var col = new DockPanel { Margin = new Thickness(items.Count > 12 ? 0.8 : 4, 0, items.Count > 12 ? 0.8 : 4, 0) };
                var label = Text(it.Item1, 10.5, FontWeights.Normal, Muted);
                label.TextWrapping = TextWrapping.NoWrap;
                label.HorizontalAlignment = HorizontalAlignment.Center;
                DockPanel.SetDock(label, Dock.Bottom);
                col.Children.Add(label);
                var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
                if (it.Item2 >= 0)
                {
                    if (showNum)
                    {
                        var num = Text(it.Item2.ToString(), 10.5, FontWeights.SemiBold, it.Item2 > 0 ? Ink : Muted);
                        num.HorizontalAlignment = HorizontalAlignment.Center;
                        stack.Children.Add(num);
                    }
                    stack.Children.Add(new Border
                    {
                        Height = Math.Max(2, 66.0 * it.Item2 / max), Background = it.Item2 > 0 ? Accent : Line,
                        CornerRadius = new CornerRadius(2, 2, 0, 0), ToolTip = it.Item2 + " 个任务"
                    });
                }
                col.Children.Add(stack);
                Grid.SetColumn(col, i);
                g.Children.Add(col);
            }
            return g;
        }

        static UIElement Big(int n, string what)
        {
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var a = Text(n.ToString(), 22, FontWeights.Bold, Accent); a.HorizontalAlignment = HorizontalAlignment.Center;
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
        static readonly Brush Muted = Growth.Frozen(Color.FromRgb(0x7A, 0x86, 0x8C));
        static readonly Brush Accent = Growth.Frozen(Color.FromRgb(0x3F, 0xB8, 0x9C));
        static readonly Brush Card = Brushes.White;
        static readonly Brush Line = Growth.Frozen(Color.FromRgb(0xE3, 0xEA, 0xE8));
        static readonly Brush PageBg = Growth.Frozen(Color.FromRgb(0xF4, 0xF8, 0xF7));
        static readonly Brush ChipOpenBg = Growth.Frozen(Color.FromRgb(0xDD, 0xF5, 0xEE));
        static readonly Brush ChipLockedBg = Growth.Frozen(Color.FromRgb(0xEE, 0xF1, 0xF2));
        static readonly Brush BadgeBg = Growth.Frozen(Color.FromArgb(0xE0, 0x1E, 0x26, 0x2C));

        readonly Stats stats;
        readonly string petName;
        public readonly StackPanel Body;
        public Action<string> OpenReport;

        public HandbookWindow(Stats st, string name)
        {
            stats = st; petName = name;
            Title = name + "成长手册";
            Width = 500; Height = 680;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = PageBg;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            Foreground = Ink;
            Body = new StackPanel { Margin = new Thickness(22, 18, 22, 22) };
            Content = new ScrollViewer { Content = Body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Refresh();
        }

        public void Refresh()
        {
            Body.Children.Clear();
            long into, need;
            int lv = Growth.Level(stats.Xp, out into, out need);

            // 当前进度
            Body.Children.Add(Text(petName + " · Lv." + lv + "「" + Growth.Title(lv) + "」", 18, FontWeights.Bold, Ink));
            Body.Children.Add(Text("本级 " + into + " / " + need + " 经验 · 累计 " + stats.Xp + " 经验", 12, FontWeights.Normal, Muted, 2));
            Body.Children.Add(Bar(into, need));
            int nx = Growth.NextPerkLevel(lv);
            Body.Children.Add(nx == 0
                ? Text("所有内容都已解锁，谢谢你一直陪着她～", 13, FontWeights.Normal, Accent, 8)
                : Text("下一个解锁：Lv." + nx + " —— " + Growth.PerkNames(nx) + "（还差 " + (Growth.TotalXp(nx) - stats.Xp) + " 经验）", 13, FontWeights.SemiBold, Accent, 8));

            // 陪伴与成就
            Body.Children.Add(Heading("陪伴与成就"));
            var ach = new StackPanel();
            var got = stats.Achievements ?? new List<string>();
            ach.Children.Add(Text("连续一起工作 " + stats.CurrentStreak() + " 天 · 最长 " + stats.BestStreak + " 天 · 今天完成 " + stats.TodayCompletes + " 个任务、调用 " + stats.TodayTools + " 次工具", 12, FontWeights.Normal, Ink));
            ach.Children.Add(Text("已解锁 " + Feats.All.Count(x => got.Contains(x.Id)) + " / " + Feats.All.Count + " 个成就", 12, FontWeights.SemiBold, Accent, 4));
            foreach (var def in Feats.All)
                ach.Children.Add(XpRow((got.Contains(def.Id) ? "★ " : "☆ ") + def.Name + " —— " + def.Desc, got.Contains(def.Id) ? "已达成" : "未达成"));
            ach.Children.Add(Text("晚上 6 点后第一次摸头，她会说说今天一起做了什么；右键「陪伴报告」随时能看今天、本周、本月和今年。", 11.5, FontWeights.Normal, Muted, 6));
            Body.Children.Add(CardOf(ach));

            // 最近 7 天
            Body.Children.Add(Heading("最近 7 天"));
            Body.Children.Add(CardOf(WeekChart()));
            var more = Text("查看完整的日报、周报、月报、年报 ›", 12, FontWeights.SemiBold, Accent, 6);
            more.Cursor = Cursors.Hand;
            more.MouseLeftButtonUp += (s, e) => { if (OpenReport != null) OpenReport("week"); };
            Body.Children.Add(more);

            // 收藏品
            Body.Children.Add(Heading("收藏品"));
            var tr = new StackPanel();
            var have = stats.Treasures ?? new Dictionary<string, int>();
            if (lv < Growth.TreasureLevel)
                tr.Children.Add(Text("Lv." + Growth.TreasureLevel + " 解锁：之后每完成一个任务，都有机会收到一件小礼物（任务越久机会越大）。", 12, FontWeights.Normal, Muted));
            tr.Children.Add(Text("已收集 " + Treasures.All.Count(x => have.ContainsKey(x.Id)) + " / " + Treasures.All.Count + " 件", 12, FontWeights.SemiBold, Accent, 4));
            foreach (var t in Treasures.All)
            {
                int n;
                bool own = have.TryGetValue(t.Id, out n) && n > 0;
                string rare = "（" + Treasures.RarityNames[t.Rarity] + "）";
                tr.Children.Add(XpRow(own ? "◆ " + t.Name + rare + " —— " + t.Desc : "◇ ？？？" + rare, own ? "×" + n : "未收到"));
            }
            Body.Children.Add(CardOf(tr));

            // 经验来源
            Body.Children.Add(Heading("怎么获得经验"));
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

        // 最近 7 天每天完成的任务数（今天用实时数据）
        UIElement WeekChart()
        {
            var hist = stats.History ?? new List<DayStat>();
            var days = new List<DayStat>();
            for (int i = 6; i >= 0; i--)
            {
                string d = Program.Today.AddDays(-i).ToString("yyyy-MM-dd");
                days.Add(d == stats.Today
                    ? new DayStat { Day = d, Completes = stats.TodayCompletes, Tools = stats.TodayTools, Prompts = stats.TodayPrompts, ClaudeSeconds = stats.TodayClaudeSeconds }
                    : hist.FirstOrDefault(h => h.Day == d) ?? new DayStat { Day = d });
            }
            int max = Math.Max(1, days.Max(x => x.Completes));
            var sp = new StackPanel();
            sp.Children.Add(Text("这 7 天一起完成了 " + days.Sum(x => x.Completes) + " 个任务、调用了 " + days.Sum(x => x.Tools) + " 次工具", 12, FontWeights.Normal, Ink));
            var g = new Grid { Height = 96, Margin = new Thickness(0, 8, 0, 0) };
            string[] wk = { "日", "一", "二", "三", "四", "五", "六" };
            for (int i = 0; i < 7; i++)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition());
                var x = days[i];
                var dt = DateTime.ParseExact(x.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var col = new DockPanel { Margin = new Thickness(5, 0, 5, 0) };
                var label = Text(i == 6 ? "今天" : "周" + wk[(int)dt.DayOfWeek], 11, FontWeights.Normal, Muted);
                label.HorizontalAlignment = HorizontalAlignment.Center;
                DockPanel.SetDock(label, Dock.Bottom);
                col.Children.Add(label);
                var num = Text(x.Completes.ToString(), 11, FontWeights.SemiBold, x.Completes > 0 ? Ink : Muted);
                num.HorizontalAlignment = HorizontalAlignment.Center;
                var bar = new Border { Height = Math.Max(2, 56.0 * x.Completes / max), Background = x.Completes > 0 ? Accent : Line, CornerRadius = new CornerRadius(3, 3, 0, 0) };
                var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
                stack.Children.Add(num);
                stack.Children.Add(bar);
                col.Children.Add(stack);
                Grid.SetColumn(col, i);
                g.Children.Add(col);
            }
            sp.Children.Add(g);
            sp.Children.Add(Text("柱子是每天完成的任务数。从 v1.4.0 开始记录，更早的日子没有数据。", 11.5, FontWeights.Normal, Muted, 6));
            return sp;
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
