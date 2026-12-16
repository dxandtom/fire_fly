using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FireflyPet
{
    // 跨日只归档有活动的日子。可信区间内的空白是休息日，更早的空白则无法判断。
    internal sealed class ReportHistory
    {
        readonly Dictionary<DateTime, DayStat> records = new Dictionary<DateTime, DayStat>();
        // 只枚举实际留存且已按日期去重的记录，不补齐旧档的空白。
        public IEnumerable<DayStat> Retained { get { return records.Values; } }
        public readonly DateTime Today = Program.Today.Date;
        public readonly DateTime? HistoryFrom;
        readonly DateTime? through;
        const string DateFormat = "yyyy-MM-dd";

        public static DateTime? Parse(string value)
        {
            DateTime date;
            return DateTime.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out date) && date <= Program.Today.Date ? (DateTime?)date : null;
        }

        public ReportHistory(Stats stats)
        {
            HistoryFrom = Parse(stats.HistoryFrom);
            through = Parse(stats.Today);
            if (stats.History != null)
                foreach (var row in stats.History)
                {
                    var date = row == null ? null : Parse(row.Day);
                    if (date.HasValue) records[date.Value] = row;
                }
            // 日期刚切换或同日重复归档时，实时计数只属于它自己的日期，且优先使用。
            if (through.HasValue)
                records[through.Value] = new DayStat
                {
                    Day = stats.Today, Completes = stats.TodayCompletes, Tools = stats.TodayTools,
                    Prompts = stats.TodayPrompts, ClaudeSeconds = stats.TodayClaudeSeconds,
                    Tokens = stats.TodayTokens == null ? null : stats.TodayTokens.Copy(),
                    HourSeconds = stats.TodayHourSeconds == null ? null : (int[])stats.TodayHourSeconds.Clone(),
                    ByAppCompletes = Stats.CloneAppMap(stats.TodayByAppCompletes),
                    ByAppTools = Stats.CloneAppMap(stats.TodayByAppTools)
                };
        }

        public static bool Active(DayStat row)
        {
            return row.Completes > 0 || row.Prompts > 0 || row.Tools > 0 || row.ClaudeSeconds >= 60;
        }

        public DateTime? FirstActivity()
        {
            return records.Where(x => Active(x.Value)).Select(x => (DateTime?)x.Key).Min();
        }

        public DayStat At(DateTime day)
        {
            DayStat row;
            if (records.TryGetValue(day, out row)) return row;
            if (day >= HistoryFrom && day <= through)
                return new DayStat { Day = day.ToString(DateFormat, CultureInfo.InvariantCulture) };
            return null;
        }

        public List<DayStat> Range(DateTime from, DateTime to)
        {
            var result = new List<DayStat>();
            for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
            {
                var row = At(d);
                if (row != null) result.Add(row);
                if (d == to.Date) break;
            }
            return result;
        }

        public bool Covers(DateTime start, DateTime end)
        {
            return start >= HistoryFrom && end <= through;
        }

        public static DateTime? Milestone(Stats stats, string key)
        {
            string value;
            return stats.MilestoneDates != null && stats.MilestoneDates.TryGetValue(key, out value)
                ? Parse(value) : null;
        }

        // 手册保留日期未知的事实，月报只接收日期可核实且在当月的事件。
        public static void AddMilestones(Stats stats, int level, Action<DateTime?, string> add)
        {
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
                add(Milestone(stats, "lv" + n), "升到 Lv." + n + " · " + Growth.Title(n));
            if (stats.Achievements != null)
                foreach (var feat in Feats.All)
                    if (stats.Achievements.Contains(feat.Id))
                        add(Milestone(stats, "feat:" + feat.Id), "点亮成就 · " + feat.Name);
            if (stats.Treasures != null)
                foreach (var t in Treasures.All)
                {
                    int copies;
                    if (stats.Treasures.TryGetValue(t.Id, out copies) && copies > 0)
                        add(Milestone(stats, "treasure:" + t.Id), "第一次收到 · " + t.Name);
                }
        }
    }
}
