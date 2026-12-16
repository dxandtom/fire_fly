using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FireflyPet
{
    // 只在打开报告或切换时段时，根据当次的 ReportHistory 生成。
    public partial class ReportWindow
    {
        static readonly Brush TimeInk = Growth.Frozen(Color.FromRgb(0x51, 0x67, 0xAE));

        static string Worked(long seconds)
        {
            if (seconds < 60) return seconds + " 秒";
            return Growth.Duration(seconds) + (seconds % 60 == 0 ? "" : " " + (seconds % 60) + " 秒");
        }

        static UIElement TrendKey()
        {
            var key = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            key.Children.Add(Text("■ 任务（个）   ", 12, FontWeights.SemiBold, Accent));
            key.Children.Add(Text("■ 工作时长（分钟）   ", 12, FontWeights.SemiBold, TimeInk));
            key.Children.Add(Text("两组分别按各自峰值缩放", 11.5, FontWeights.Normal, Muted));
            return key;
        }

        static UIElement Bar(long value, long max, Brush color, double pad, string label)
        {
            var bar = new Border
            {
                Height = Math.Max(2, 66.0 * value / max), Background = value > 0 ? color : Line,
                CornerRadius = new CornerRadius(3, 3, 0, 0), Margin = new Thickness(pad, 0, pad, 0)
            };
            if (label == null) return bar;
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
            var num = Text(label, 10.5, FontWeights.SemiBold, value > 0 ? color : Muted);
            num.TextWrapping = TextWrapping.NoWrap;
            stack.Children.Add(new Viewbox { Height = 17, StretchDirection = StretchDirection.DownOnly, Child = num });
            stack.Children.Add(bar);
            return stack;
        }

        static FrameworkElement Share(long part, long total, Brush color)
        {
            var cell = new DockPanel { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            double fraction = total == 0 ? 0 : (double)part / total;
            string label = total == 0 ? "–" : (fraction * 100).ToString("0.#") + "%";
            if (part > 0 && label == "0%") label = "<0.1%";
            var number = Text(label, 11, FontWeights.Normal, Muted);
            number.Width = 46;
            number.TextAlignment = TextAlignment.Right;
            DockPanel.SetDock(number, Dock.Right);
            cell.Children.Add(number);
            cell.Children.Add(new Border { Background = Line, Height = 6, CornerRadius = new CornerRadius(3),
                Child = new Border { Background = color, CornerRadius = new CornerRadius(3),
                    RenderTransform = new ScaleTransform(fraction, 1) } });
            return cell;
        }

        static readonly string[] TokenUnits = { "", " 万", " 亿", " 万亿" };

        static TextBlock TokenFigure(string label, decimal value, double size, Brush color)
        {
            string exact = value.ToString("N0", CultureInfo.InvariantCulture);
            int unit = 0;
            while (unit + 1 < TokenUnits.Length && Math.Round(value, 2) >= 10000m)
            {
                value /= 10000m;
                unit++;
            }
            string number = value.ToString("#,0.##", CultureInfo.InvariantCulture) + TokenUnits[unit];
            var figure = Text(label + " " + number, size, FontWeights.SemiBold, color);
            figure.Margin = new Thickness(0, 2, 16, 2);
            figure.VerticalAlignment = VerticalAlignment.Center;
            figure.ToolTip = label + " " + exact + " Token";
            return figure;
        }

        void AddTokens(IEnumerable<DayStat> days, long done)
        {
            // 先累加再缩写。跨日合计及输入加输出都可能超过 long。
            decimal input = 0, output = 0, cached = 0;
            long tasks = 0, partial = 0;
            var byApp = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var day in days)
            {
                var usage = day.Tokens;
                if (usage == null || usage.Tasks <= 0) continue;
                tasks += usage.Tasks;
                partial += usage.Partial;
                input += usage.Input;
                output += usage.Output;
                cached += usage.Cached;
                if (usage.ByApp == null) continue;
                foreach (var entry in usage.ByApp)
                {
                    if (entry.Value <= 0) continue;
                    string key = Stats.NormalizeAppKey(entry.Key);
                    decimal previous;
                    byApp.TryGetValue(key, out previous);
                    byApp[key] = previous + entry.Value;
                }
            }

            if (tasks == 0)
            {
                Body.Children.Add(Text("Token 估算 · 这段时间暂无读数", 12, FontWeights.Normal, Muted, 14));
                return;
            }

            var panel = new StackPanel();
            var figures = new WrapPanel();
            figures.Children.Add(TokenFigure("合计", input + output, 16, Accent));
            figures.Children.Add(TokenFigure("输入", input, 13, Ink));
            figures.Children.Add(TokenFigure("输出", output, 13, TimeInk));
            if (cached > 0)
                figures.Children.Add(TokenFigure("输入已含缓存读取", cached, 12, Muted));
            panel.Children.Add(figures);

            string coverage = "覆盖 " + tasks + " / " + done + " 个已完成任务";
            if (partial > 0) coverage += "，其中 " + partial + " 个仅部分采样";
            panel.Children.Add(Text(coverage, 12, FontWeights.Normal, Muted, 4));
            if (byApp.Count > 1)
            {
                var sources = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
                sources.Children.Add(Text(byApp.Count > 3 ? "主要来源   " : "已知来源   ", 12, FontWeights.Normal, Muted, 2));
                foreach (var app in byApp.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal).Take(3))
                    sources.Children.Add(TokenFigure(AppLabel(app.Key), app.Value, 12, Ink));
                panel.Children.Add(sources);
            }
            Body.Children.Add(Heading("Token 估算"));
            Body.Children.Add(Card(panel));
        }

        void AddSources(IEnumerable<DayStat> days, long done, long tools)
        {
            var appDone = new Dictionary<string, int>(StringComparer.Ordinal);
            var appTools = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var d in days)
            {
                MergeAppMap(appDone, d.ByAppCompletes);
                MergeAppMap(appTools, d.ByAppTools);
            }
            var rows = AppRows(appDone, appTools);
            if (rows.Count == 0) return;
            long knownDone = rows.Sum(r => r.Tasks), knownTools = rows.Sum(r => r.Tools);
            // 旧版可能只有总数，不能把那部分工作分摊到已知来源。
            done = Math.Max(done, knownDone);
            tools = Math.Max(tools, knownTools);
            if (done > knownDone || tools > knownTools)
                rows.Add(new AppRow { Name = "来源未记录", Tasks = done - knownDone, Tools = tools - knownTools });

            var table = new Grid();
            foreach (int width in new[] { 2, 1, 1 })
                table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
            Action<FrameworkElement, FrameworkElement, FrameworkElement> add = (name, tasks, calls) =>
            {
                int row = table.RowDefinitions.Count;
                table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var cells = new[] { name, tasks, calls };
                for (int i = 0; i < cells.Length; i++)
                {
                    var cell = cells[i];
                    if (row > 0) cell.Margin = new Thickness(cell.Margin.Left, 6, 0, 0);
                    Grid.SetColumn(cell, i);
                    Grid.SetRow(cell, row);
                    table.Children.Add(cell);
                }
            };
            var taskLabel = Text("任务占比", 12, FontWeights.SemiBold, Accent);
            var toolLabel = Text("工具占比", 12, FontWeights.SemiBold, TimeInk);
            taskLabel.TextAlignment = toolLabel.TextAlignment = TextAlignment.Right;
            add(Text("按端分布：任务 / 工具", 12, FontWeights.SemiBold, Muted), taskLabel, toolLabel);
            foreach (var row in rows)
                add(Text(row.Label, 12, FontWeights.Normal, Ink), Share(row.Tasks, done, Accent),
                    Share(row.Tools, tools, TimeInk));
            Body.Children.Add(Heading(period == "day" ? "今日来源分布" : "来源分布"));
            Body.Children.Add(Card(table));
        }

        static string ClockRange(int hour)
        {
            return hour.ToString("00") + ":00–" + (hour + 1).ToString("00") + ":00";
        }

        void AddHours(IEnumerable<DayStat> days, long worked)
        {
            var hours = new long[24];
            foreach (var day in days)
            {
                var bins = day.HourSeconds;
                if (bins == null || bins.Length != 24) continue;
                for (int i = 0; i < hours.Length; i++)
                    if (bins[i] > 0) hours[i] += bins[i];
            }
            long total = hours.Sum();
            if (total == 0)
            {
                if (worked > 0) Body.Children.Add(Text("工作活跃时段 · 本期暂无分时记录。", 12, FontWeights.Normal, Muted, 12));
                return;
            }
            long peak = hours.Max();
            int ties = hours.Count(x => x == peak);
            var panel = new StackPanel();
            panel.Children.Add(Text(ClockRange(Array.IndexOf(hours, peak)) + "  工作最集中 · 累计 " +
                Worked(peak) + (ties > 1 ? "（共 " + ties + " 个时段并列）" : ""), 12.5, FontWeights.SemiBold, TimeInk));
            var columns = new List<Column>();
            for (int i = 0; i < hours.Length; i++)
                columns.Add(new Column { Label = i % 3 == 0 ? i.ToString("00") : "", Count = hours[i],
                    Tip = ClockRange(i) + (hours[i] > 0 ? " · 累计工作 " + Worked(hours[i]) : " · 未记录到工作时长") });
            panel.Children.Add(Bars(columns, false, false, TimeInk));
            panel.Children.Add(Text("按本地小时累计，悬停查看时长。" + (total == worked ? "" :
                "仅统计有分时记录的 " + Worked(total) + "。"), 11.5, FontWeights.Normal, Muted, 4));
            Body.Children.Add(Heading(period == "day" ? "今日工作活跃时段" : "工作活跃时段"));
            Body.Children.Add(Card(panel));
        }

        static DayStat Peak(IEnumerable<DayStat> days, Func<DayStat, int> metric)
        {
            DayStat best = null;
            int max = 0;
            foreach (var day in days)
            {
                int value = metric(day);
                if (value <= 0 || value < max) continue;
                if (value == max && string.CompareOrdinal(day.Day, best.Day) <= 0) continue;
                best = day;
                max = value;
            }
            return best;
        }

        void AddRecords(IEnumerable<DayStat> retained, DayStat tasks)
        {
            var items = new UniformGrid { Rows = 1 };
            Action<string, DayStat, Func<DayStat, string>> add = (title, day, format) =>
            {
                if (day == null) return;
                var item = new StackPanel { Margin = new Thickness(3, 0, 3, 0) };
                var label = Text(title, 12, FontWeights.Normal, Muted);
                var date = Text(day.Day, 11.5, FontWeights.Normal, Muted, 3);
                label.TextAlignment = date.TextAlignment = TextAlignment.Center;
                var value = Text(format(day), 16, FontWeights.SemiBold, Accent);
                value.TextWrapping = TextWrapping.NoWrap;
                item.Children.Add(label);
                item.Children.Add(new Viewbox { Height = 26, StretchDirection = StretchDirection.DownOnly, Child = value });
                item.Children.Add(date);
                items.Children.Add(item);
            };
            add("完成任务", tasks, d => d.Completes.ToString());
            add("发出消息", Peak(retained, d => d.Prompts), d => d.Prompts.ToString());
            add("调用工具", Peak(retained, d => d.Tools), d => d.Tools.ToString());
            add("工作时长", Peak(retained, d => d.ClaudeSeconds), d => Worked(d.ClaudeSeconds));
            if (items.Children.Count == 0) return;
            Body.Children.Add(Heading("保留期内单日纪录"));
            Body.Children.Add(Card(items));
            Body.Children.Add(Text("仅统计留存的日期，并列时显示最近一天。", 11.5, FontWeights.Normal, Muted, 5));
        }

        static string DailyAverage(int days, long tasks, long seconds)
        {
            double average = (double)seconds / days;
            string time = average > 0 && average < 1 ? "不足 1 秒" : Worked((long)Math.Round(average));
            return days + " 天 · 日均 " + ((double)tasks / days).ToString("0.##") + " 个任务，工作 " + time;
        }

        static void ComparePeriods(StackPanel panel, string name, DateTime first, DateTime last,
            List<DayStat> previous, int span, long done, long seconds)
        {
            long prevDone = previous.Sum(d => (long)d.Completes);
            long prevSeconds = previous.Sum(d => (long)d.ClaudeSeconds);
            string summary = name + "（" + RangeLabel(first, last) + "）完成 " + prevDone +
                " 个任务，工作 " + Worked(prevSeconds);
            if (span == previous.Count)
            {
                long diff = done - prevDone;
                summary += " · " + (diff == 0 ? "任务数持平" : (diff > 0 ? "本期多 " : "本期少 ") + Math.Abs(diff) + " 个任务");
            }
            panel.Children.Add(Text(summary, 12.5, FontWeights.Normal, Ink, 4));
            if (span != previous.Count)
            {
                panel.Children.Add(Text("本期 " + DailyAverage(span, done, seconds), 12.5, FontWeights.SemiBold, Accent, 6));
                panel.Children.Add(Text(name + " " + DailyAverage(previous.Count, prevDone, prevSeconds), 12.5, FontWeights.Normal, Muted, 3));
            }
        }

        void MonthSummary(StackPanel panel, DateTime from, DateTime today)
        {
            var entries = new List<KeyValuePair<DateTime, string>>();
            Action<DateTime?, string> add = (date, title) =>
            {
                if (date >= from && date <= today)
                    entries.Add(new KeyValuePair<DateTime, string>(date.Value, title));
            };
            ReportHistory.AddMilestones(stats, Growth.Level(stats.Xp), add);
            panel.Children.Add(Text(entries.Count == 0 ? "本月暂无标明日期的成长里程碑。" :
                "成长里程碑 · " + entries.Count + " 项", 12.5, FontWeights.SemiBold, Muted, 9));
            if (entries.Count == 0) return;
            var lines = entries.OrderByDescending(e => e.Key).Select(e =>
                e.Key.ToString("M月d日") + "   " + e.Value).ToList();
            foreach (string line in lines.Take(3))
                panel.Children.Add(Text(line, 12.5, FontWeights.Normal, Ink, 4));
            if (lines.Count > 3)
                panel.Children.Add(new Expander { Header = "另有 " + (lines.Count - 3) + " 项",
                    Margin = new Thickness(0, 5, 0, 0), Foreground = Accent,
                    Content = Text(string.Join("\n", lines.Skip(3)), 12.5, FontWeights.Normal, Ink, 4) });
        }
    }
}
