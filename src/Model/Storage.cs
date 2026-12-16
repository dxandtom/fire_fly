// 数据模型与持久化：配置、统计、成长等级、成就、收藏、节日与会话状态
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Media;

namespace FireflyPet
{
    // ---------------------------------------------------------------- 节日

    static class Festival
    {
        // 今天是不是节日：kind 决定特效，greet 是她当天第一次见到你时说的话；生日格式 MM-dd
        public static bool Find(DateTime d, string birthday, out string kind, out string greet)
        {
            kind = null; greet = null;
            string md = d.ToString("MM-dd", CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(birthday) && md == birthday) { kind = "birthday"; greet = "生日快乐！今天是你的生日，烟花是给你放的～"; return true; }
            int lm, ld, tm, td;
            bool leap, tleap;
            Lunar(d, out lm, out ld, out leap);
            Lunar(d.AddDays(1), out tm, out td, out tleap);
            if (tm == 1 && td == 1 && !tleap) { kind = "fireworks"; greet = "今天是除夕，一起守岁吧～新年快乐！"; return true; }
            if (!leap)
            {
                if (lm == 1 && ld <= 3) { kind = "fireworks"; greet = "新春快乐！新的一年也请多指教～"; return true; }
                if (lm == 1 && ld == 15) { kind = "lanterns"; greet = "元宵节快乐！今天吃汤圆了吗？"; return true; }
                if (lm == 5 && ld == 5) { kind = "leaves"; greet = "端午安康～记得吃粽子。"; return true; }
                if (lm == 7 && ld == 7) { kind = "hearts"; greet = "今天是七夕，萤火也想陪你看星星。"; return true; }
                if (lm == 8 && ld == 15) { kind = "moon"; greet = "中秋快乐！今晚的月亮一定很圆。"; return true; }
            }
            switch (md)
            {
                case "01-01": kind = "fireworks"; greet = "元旦快乐！新的一年，一起写出更好的代码吧～"; break;
                case "02-14": kind = "hearts"; greet = "情人节快乐～今天也有我陪着你。"; break;
                case "10-31": kind = "spooky"; greet = "万圣节快乐！不给糖就捣蛋～"; break;
                case "12-24": kind = "snow"; greet = "平安夜快乐，外面下雪了吗？"; break;
                case "12-25": kind = "snow"; greet = "圣诞快乐！今天也辛苦啦～"; break;
                case "12-31": kind = "fireworks"; greet = "今天是跨年夜，这一年辛苦啦！"; break;
            }
            return kind != null;
        }

        // 农历月日；闰月 leap = true（闰月不过节）
        static void Lunar(DateTime d, out int month, out int day, out bool leap)
        {
            var cal = new ChineseLunisolarCalendar();
            month = 0; day = 0; leap = false;
            if (d < cal.MinSupportedDateTime || d > cal.MaxSupportedDateTime) return;
            int y = cal.GetYear(d), m = cal.GetMonth(d), lp = cal.GetLeapMonth(y);
            day = cal.GetDayOfMonth(d);
            if (lp > 0 && m >= lp) { leap = m == lp; m--; }
            month = m;
        }
    }

    // ---------------------------------------------------------------- 持久化

    static class Json
    {
        public static readonly JavaScriptSerializer S = new JavaScriptSerializer();

        public static Dictionary<string, object> Parse(string s)
        {
            try { return S.DeserializeObject(s) as Dictionary<string, object>; } catch { return null; }
        }

        public static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return "";
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static long Num(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return 0;
            try { return (long)Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        // 读不出来时依次试 .bak（上一份好的）和 .tmp（写完但没来得及换上的），都不行才从空白开始；坏文件留一份 .broken 备查
        public static T Load<T>(string file) where T : new()
        {
            bool broken = false;
            foreach (string f in new[] { file, file + ".bak", file + ".tmp" })
            {
                if (!File.Exists(f)) continue;
                try
                {
                    T v = S.Deserialize<T>(File.ReadAllText(f, Encoding.UTF8));
                    if (v == null) throw new InvalidDataException("空内容");
                    if (f != file) Program.Log("从 " + System.IO.Path.GetFileName(f) + " 恢复了 " + System.IO.Path.GetFileName(file));
                    return v;
                }
                catch (Exception e)
                {
                    Program.Log("读取失败 " + f + ": " + e.Message);
                    if (f == file && !broken) { broken = true; try { File.Copy(file, file + ".broken", true); } catch { } }
                }
            }
            return new T();
        }

        // 先完整写进 .tmp 并刷到磁盘，再原子替换；旧的那份留作 .bak。任何时刻被打断，至少有一份完整的
        public static bool Save(string file, object o)
        {
            try { return SaveText(file, S.Serialize(o)); }
            catch (Exception e) { Program.Log("保存失败 " + file + ": " + e.Message); return false; }
        }

        public static bool SaveText(string file, string json)
        {
            try
            {
                string tmp = file + ".tmp";
                byte[] data = new UTF8Encoding(false).GetBytes(json);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    fs.Write(data, 0, data.Length);
                    fs.Flush(true);
                }
                if (!File.Exists(file)) File.Move(tmp, file);
                else File.Replace(tmp, file, file + ".bak", true);
                return true;
            }
            catch (Exception e) { Program.Log("保存失败 " + file + ": " + e.Message); return false; }
        }
    }

    public class Config
    {
        public double Scale { get; set; }
        public bool HasPos { get; set; }
        public double Left { get; set; }
        public double Top { get; set; }
        public bool AutoStart { get; set; }
        public bool FollowClaude { get; set; }   // 随 Claude 桌面端出现 / 退出
        public bool AutorunHintShown { get; set; }
        public string Bubbles { get; set; }      // all / brief / off
        public bool LookAtCursor { get; set; }
        public bool Wander { get; set; }
        public bool HideInFullscreen { get; set; } // 前台全屏（看视频、演示、游戏）时自动隐藏
        public bool PixelSharp { get; set; }       // 最近邻缩放，像素边缘更锐利
        public bool SystemNotify { get; set; }     // 看不到她（隐藏、全屏、人走开）时弹系统通知
        public bool BreakReminder { get; set; }    // 连续工作太久提醒休息、深夜提醒早点睡
        public bool Sound { get; set; }            // 等你确认时轻响一声
        public bool Perch { get; set; }            // Lv.15：坐在当前窗口的顶边上
        public bool Festive { get; set; }          // 节日特效
        public bool RichMotion { get; set; }
        public bool LifeEnabled { get; set; }
        public bool PatHearts { get; set; }       // 摸头爱心，旧配置未设置时也默认关闭
        public string Outfit { get; set; }
        public string Weather { get; set; }
        public string Birthday { get; set; }       // 你的生日 MM-dd，这天她放烟花
        public bool CtxBar { get; set; }           // 会话上下文快满时提醒（名字沿用旧版，保证旧配置能读）
        public string Spritesheet { get; set; }
        public string PetName { get; set; }
        public List<string> ExtraApps { get; set; } // 额外计入工作时长的进程名（不含 .exe）
        public long ContextWindow { get; set; }     // 上下文窗口上限（0 = 自动按模型/用量识别 200K 或 1M）
        public int BreakMinutes { get; set; }       // 连续工作提醒休息阈值（分钟，默认 50）
        public int StuckMinutes { get; set; }       // 运行中长时间无动静提醒阈值（分钟，默认 10）

        public Config()
        {
            Scale = 0.7; AutoStart = true; FollowClaude = true; Bubbles = "all"; LookAtCursor = true; HideInFullscreen = true; SystemNotify = true; BreakReminder = true; Festive = true;
            Spritesheet = "firefly-spritesheet.png"; PetName = "流萤"; CtxBar = true; ExtraApps = new List<string>();
            ContextWindow = 0; BreakMinutes = 50; StuckMinutes = 10;
            RichMotion = true; LifeEnabled = true; Outfit = "auto"; Weather = "auto";
        }

        static string StripControls(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
                if (!char.IsControl(s[i])) sb.Append(s[i]);
            return sb.ToString();
        }

        static readonly HashSet<string> ReservedDeviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        internal static bool IsReservedDeviceName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            int dot = name.IndexOf('.');
            string stem = (dot >= 0 ? name.Substring(0, dot) : name).TrimEnd(' ');
            return stem.Length > 0 && ReservedDeviceNames.Contains(stem);
        }

        public static string SafeTruncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s) || max <= 0) return "";
            if (s.Length <= max) return s;
            int len = max;
            if (char.IsHighSurrogate(s[len - 1])) len--;
            return len > 0 ? s.Substring(0, len) : "";
        }

        // 仅允许空字符串（使用默认皮肤）或单段 .png 文件名，拒绝路径穿越、分隔符、盘符、保留设备名与控制字符
        public static bool IsValidSpritesheetName(string name)
        {
            if (name == null) return false;
            if (name.Length == 0) return true;
            if (!string.Equals(name, name.Trim(), StringComparison.Ordinal)) return false;
            if (name.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
            if (name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0 || name.IndexOf(':') >= 0) return false;
            char[] invalid = System.IO.Path.GetInvalidFileNameChars();
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (char.IsControl(c) || Array.IndexOf(invalid, c) >= 0) return false;
            }
            if (System.IO.Path.IsPathRooted(name)) return false;
            if (name.Length <= 4 || !name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return false;
            if (IsReservedDeviceName(name)) return false;
            return string.Equals(System.IO.Path.GetFileName(name), name, StringComparison.Ordinal);
        }

        public void Sanitize()
        {
            if (double.IsNaN(Scale) || double.IsInfinity(Scale) || Scale <= 0) Scale = 0.7;
            else if (Scale < 0.3) Scale = 0.3;
            else if (Scale > 2.0) Scale = 2.0;

            if (double.IsNaN(Left) || double.IsInfinity(Left) || double.IsNaN(Top) || double.IsInfinity(Top))
            {
                HasPos = false;
                Left = 0;
                Top = 0;
            }

            if (BreakMinutes <= 0) BreakMinutes = 0;
            else if (BreakMinutes < 5) BreakMinutes = 5;
            else if (BreakMinutes > 480) BreakMinutes = 480;

            if (StuckMinutes <= 0) StuckMinutes = 0;
            else if (StuckMinutes < 2) StuckMinutes = 2;
            else if (StuckMinutes > 240) StuckMinutes = 240;

            if (ContextWindow <= 0) ContextWindow = 0;
            else if (ContextWindow < 10000) ContextWindow = 10000;
            else if (ContextWindow > 10000000) ContextWindow = 10000000;

            string bub = (Bubbles ?? "").Trim().ToLowerInvariant();
            Bubbles = (bub == "all" || bub == "brief" || bub == "off") ? bub : "all";
            if (string.IsNullOrWhiteSpace(Outfit) || Outfit.Length > 48) Outfit = "auto";
            if (string.IsNullOrWhiteSpace(Weather) || Weather.Length > 32) Weather = "auto";

            string name = StripControls(PetName ?? "").Trim();
            if (name.Length > 24) name = SafeTruncate(name, 24).Trim();
            PetName = name.Length > 0 ? name : "流萤";

            if (Spritesheet == null || !IsValidSpritesheetName(Spritesheet))
                Spritesheet = "firefly-spritesheet.png";

            var cleanedApps = new List<string>();
            if (ExtraApps != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < ExtraApps.Count && cleanedApps.Count < 64; i++)
                {
                    string raw = ExtraApps[i];
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string item = StripControls(raw).Trim();
                    if (item.Length > 64) item = SafeTruncate(item, 64).Trim();
                    if (item.Length == 0) continue;
                    if (seen.Add(item)) cleanedApps.Add(item);
                }
            }
            ExtraApps = cleanedApps;
        }
    }

    public class Stats
    {
        public long Xp { get; set; }
        public long Prompts { get; set; }
        public long Tools { get; set; }
        public long Completes { get; set; }
        public long Failures { get; set; }
        public long Pats { get; set; }
        public long Sessions { get; set; }
        public string FirstMet { get; set; }
        public string HistoryFrom { get; set; }
        public Dictionary<string, string> MilestoneDates { get; set; }
        public List<string> Accessories { get; set; }
        public List<string> RecentTurns { get; set; }
        public string Today { get; set; }
        public int TodayCompletes { get; set; }
        public int TodayPats { get; set; }
        public int TodayPrompts { get; set; }
        public int TodayTools { get; set; }
        public string LastActiveDay { get; set; }  // 最近一次一起工作的日期
        public int Streak { get; set; }            // 连续一起工作的天数
        public int BestStreak { get; set; }
        public long ClaudeSeconds { get; set; }       // 和 Claude 一起的时长（桌面端在前台，或终端里的 Claude Code 正在活动；你在用电脑）
        public int TodayClaudeSeconds { get; set; }
        public TokenUsage TodayTokens { get; set; } // 未采集为 null，不用 0 填补历史
        public int[] TodayHourSeconds { get; set; }  // 本地 0–23 时累计秒数，未采集时为 null
        public string SummaryDay { get; set; }     // 哪天已经做过每日总结
        public List<string> Achievements { get; set; }
        public List<DayStat> History { get; set; }            // 以前每天的数据，成长手册画最近 7 天
        public Dictionary<string, int> Treasures { get; set; } // 收藏品 → 收到几次
        public string FestivalDay { get; set; }    // 哪天已经说过节日祝福
        public int TodayPlayXp { get; set; }       // 今天玩耍（接光球、小游戏）得的经验
        public int Balls { get; set; }             // 一共接住几次光球
        public int GameBest { get; set; }          // 接萤火小游戏最高分
        public string NightCareDay { get; set; }   // 哪一晚已经提醒过早点睡
        public int AnniversaryShown { get; set; }  // 已经庆祝过的认识天数
        public Dictionary<string, int> ByAppCompletes { get; set; }
        public Dictionary<string, int> ByAppTools { get; set; }
        public Dictionary<string, int> TodayByAppCompletes { get; set; }
        public Dictionary<string, int> TodayByAppTools { get; set; }

        public Stats()
        {
            FirstMet = Program.Today.ToString("yyyy-MM-dd"); Today = FirstMet; LastActiveDay = ""; SummaryDay = ""; NightCareDay = "";
            Achievements = new List<string>(); History = new List<DayStat>(); Treasures = new Dictionary<string, int>();
            HistoryFrom = "";
            MilestoneDates = new Dictionary<string, string>();
            Accessories = new List<string>();
            RecentTurns = new List<string>();
            ByAppCompletes = new Dictionary<string, int>(); ByAppTools = new Dictionary<string, int>();
            TodayByAppCompletes = new Dictionary<string, int>(); TodayByAppTools = new Dictionary<string, int>();
        }

        // 应用标识归一：antigravity / codex / claude（默认），其余清洗为安全小写 ASCII 且 <= 20 字符
        public static string NormalizeAppKey(string app)
        {
            if (string.IsNullOrWhiteSpace(app)) return "claude";
            string lower = app.Trim().ToLowerInvariant();
            var sb = new StringBuilder(lower.Length);
            for (int i = 0; i < lower.Length; i++)
            {
                char c = lower[i];
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_')
                    sb.Append(c);
            }
            string clean = sb.ToString();
            if (clean.Length == 0 || clean == "claude" || clean == "claudecode" || clean == "claude-code" || clean == "claude_code")
                return "claude";
            if (clean == "antigravity" || clean == "agy")
                return "antigravity";
            if (clean == "codex")
                return "codex";
            return clean.Length > 20 ? clean.Substring(0, 20) : clean;
        }

        public const int MaxAppKeys = 32;

        static int SaturatingAdd(int cur, int delta)
        {
            if (cur < 0) cur = 0;
            return (int)Math.Min(int.MaxValue, (long)cur + delta);
        }

        public static void AddAppCount(ref Dictionary<string, int> map, string app, int delta)
        {
            if (delta <= 0) return;
            if (map == null) map = new Dictionary<string, int>();
            string key = NormalizeAppKey(app);
            if (!map.ContainsKey(key) && map.Count >= MaxAppKeys)
                key = "other";
            int cur;
            map.TryGetValue(key, out cur);
            map[key] = SaturatingAdd(cur, delta);
        }

        public static Dictionary<string, int> CloneAppMap(Dictionary<string, int> src)
        {
            if (src == null || src.Count == 0) return null;
            var copy = new Dictionary<string, int>();
            foreach (var kv in src)
                AddAppCount(ref copy, kv.Key, kv.Value);
            return copy.Count > 0 ? copy : null;
        }

        // 断了一天以上就不算连续了
        public int CurrentStreak()
        {
            DateTime d = Program.Today;
            string today = d.ToString("yyyy-MM-dd"), yesterday = d.AddDays(-1).ToString("yyyy-MM-dd");
            return LastActiveDay == today || LastActiveDay == yesterday ? Streak : 0;
        }
    }

    public class TokenUsage
    {
        public long Input { get; set; }
        public long Output { get; set; }
        public long Cached { get; set; } // 输入中已知的缓存读取量
        public int Tasks { get; set; }
        public int Partial { get; set; }
        public Dictionary<string, long> ByApp { get; set; }

        public TokenUsage Copy()
        {
            var copy = (TokenUsage)MemberwiseClone();
            if (ByApp != null) copy.ByApp = new Dictionary<string, long>(ByApp);
            return copy;
        }
    }

    public class DayStat
    {
        public string Day { get; set; }
        public TokenUsage Tokens { get; set; }
        public int ClaudeSeconds { get; set; }
        public int[] HourSeconds { get; set; }  // 旧版记录没有分时数据，保留 null
        public int Completes { get; set; }
        public int Tools { get; set; }
        public int Prompts { get; set; }
        public Dictionary<string, int> ByAppCompletes { get; set; }
        public Dictionary<string, int> ByAppTools { get; set; }
    }

    // ---------------------------------------------------------------- 成就

    static class Feats
    {
        public class Def
        {
            public string Id, Name, Desc;
            public Func<Stats, bool> Done; // null 表示由事件直接触发
            public Def(string id, string name, string desc, Func<Stats, bool> done) { Id = id; Name = name; Desc = desc; Done = done; }
        }

        public static readonly List<Def> All = new List<Def>
        {
            new Def("first_task", "初次合作", "一起完成第 1 个任务", x => x.Completes >= 1),
            new Def("tasks_100", "百事通", "累计完成 100 个任务", x => x.Completes >= 100),
            new Def("tasks_1000", "千锤百炼", "累计完成 1000 个任务", x => x.Completes >= 1000),
            new Def("tools_1000", "工具达人", "累计调用工具 1000 次", x => x.Tools >= 1000),
            new Def("day_20", "高效的一天", "一天之内完成 20 个任务", x => x.TodayCompletes >= 20),
            new Def("streak_3", "三日之约", "连续 3 天一起工作", x => x.BestStreak >= 3),
            new Def("streak_7", "一周相伴", "连续 7 天一起工作", x => x.BestStreak >= 7),
            new Def("streak_30", "月光常在", "连续 30 天一起工作", x => x.BestStreak >= 30),
            new Def("pats_100", "摸摸头", "摸头 100 次", x => x.Pats >= 100),
            new Def("night_owl", "夜猫子", "凌晨 0–5 点完成一个任务", null),
            new Def("early_bird", "早起的萤火", "早上 5–8 点完成一个任务", null),
            new Def("marathon", "马拉松", "一个任务连续做了 30 分钟以上", null),
        };
    }

    // ---------------------------------------------------------------- 收藏品（Lv.12 起，完成任务时有机会收到）

    static class Treasures
    {
        public class Def
        {
            public string Id, Name, Desc; public int Rarity; // 0 普通 1 稀有 2 珍贵
            public Def(string id, string name, int rarity, string desc) { Id = id; Name = name; Rarity = rarity; Desc = desc; }
        }

        public static readonly string[] RarityNames = { "普通", "稀有", "珍贵" };

        public static readonly List<Def> All = new List<Def>
        {
            new Def("shard", "萤火碎片", 0, "一小片还在微微发光的萤火。"),
            new Def("mint", "薄荷糖", 0, "熬夜写代码时提神用的。"),
            new Def("crane", "纸鹤", 0, "用写废的草稿纸折的。"),
            new Def("marble", "晚霞玻璃珠", 0, "对着光能看见一小片晚霞。"),
            new Def("dandelion", "蒲公英", 0, "吹一口气，愿望就飞走了。"),
            new Def("ticket", "旧车票", 0, "通往某个夏天的单程票。"),
            new Def("bell", "夏夜风铃", 1, "风一吹就叮叮作响。"),
            new Def("letter", "月光信笺", 1, "写满了没说出口的话。"),
            new Def("lamp", "小夜灯", 1, "深夜陪你加班的那一盏。"),
            new Def("ribbon", "极光丝带", 1, "颜色会随心情变化。"),
            new Def("meteor", "流星残片", 2, "据说握着它许的愿都会实现。"),
            new Def("summer", "永夏之梦", 2, "一个不会结束的夏天。"),
        };

        // 任务越长越容易收到：基础 15%，超过 10 分钟 +10%，超过 30 分钟再 +10%
        public static double Chance(TimeSpan took)
        {
            return 0.15 + (took.TotalMinutes >= 10 ? 0.10 : 0) + (took.TotalMinutes >= 30 ? 0.10 : 0);
        }

        // 普通 75%、稀有 21%、珍贵 4%
        public static Def Roll(Random rnd)
        {
            double r = rnd.NextDouble();
            int rarity = r < 0.04 ? 2 : r < 0.25 ? 1 : 0;
            var pool = All.Where(x => x.Rarity == rarity).ToList();
            return pool[rnd.Next(pool.Count)];
        }
    }

    // ---------------------------------------------------------------- 成长

    static class Growth
    {
        // 第 n 级升到 n+1 级需要的经验
        public static long Need(int level) { return 40 + 20L * (level - 1); }

        public static int Level(long xp, out long into, out long need)
        {
            int lv = 1;
            while (xp >= Need(lv)) { xp -= Need(lv); lv++; }
            into = xp; need = Need(lv);
            return lv;
        }

        public static int Level(long xp) { long a, b; return Level(xp, out a, out b); }

        // 到达第 n 级需要的累计经验
        public static long TotalXp(int level) { return 40L * (level - 1) + 10L * (level - 1) * (level - 2); }

        // 各行为给的经验（事件处理和成长手册共用）
        public const int XpComplete = 10, XpPrompt = 3, XpSubagent = 2, XpTool = 1, XpPat = 1, PatsPerDay = 20, PlayXpPerDay = 10;
        public const int XpClaudeTime = 2, ClaudeXpMinutes = 10, ClaudeXpPerDay = 12; // 一起待 10 分钟 +2，每天最多算 2 小时

        public static string Duration(long sec)
        {
            long m = sec / 60;
            if (m < 1) return "不到 1 分钟";
            return m < 60 ? m + " 分钟" : (m / 60) + " 小时" + (m % 60 > 0 ? " " + (m % 60) + " 分" : "");
        }

        static readonly int[] TitleAt = { 1, 3, 6, 10, 15, 20, 30 };
        static readonly string[] Titles = { "初遇的萤火", "小小同行者", "默契搭档", "可靠的伙伴", "萤火守望者", "燃烧的萤火", "永不熄灭的萤火" };

        public static string Title(int lv)
        {
            string t = Titles[0];
            for (int i = 0; i < TitleAt.Length; i++) if (lv >= TitleAt[i]) t = Titles[i];
            return t;
        }

        public const int WanderLevel = 5;
        public const int FirefliesLevel = 8;
        public const int TreasureLevel = 12, PerchLevel = 15, GlowLevel = 20;

        public class Perk
        {
            public int Level; public string Name, Desc; public bool IsTitle;
            public Perk(int lv, string name, string desc, bool title) { Level = lv; Name = name; Desc = desc; IsTitle = title; }
        }

        // 随等级到来的功能与外观；称号另见 Titles。升级气泡、右键菜单、成长手册都从这里取
        static readonly Perk[] Features =
        {
            new Perk(3, "更多悄悄话", "摸头时她会说的话变多。", false),
            new Perk(WanderLevel, "散步模式", "空闲时在屏幕底部左右溜达，有任务时自动停下。需在右键菜单勾选「散步模式」开启。", false),
            new Perk(WanderLevel, "青绿色徽章", "脚下的等级徽章变成青绿色。", false),
            new Perk(6, "更多悄悄话", "又多了一组台词。", false),
            new Perk(FirefliesLevel, "萤火特效", "每次完成任务时，身边飘起萤火。自动生效。", false),
            new Perk(10, "更多悄悄话", "最后一组台词。", false),
            new Perk(10, "金色徽章", "等级徽章变成金色。", false),
            new Perk(TreasureLevel, "收藏品", "完成任务时有机会送你一件小礼物（任务越久机会越大），在成长手册里收集。自动生效。", false),
            new Perk(PerchLevel, "坐在窗口上", "跳到你正在用的窗口顶边坐着，窗口移动她也跟着；把她拖开就不再坐那个窗口。需在右键菜单勾选「坐在窗口上」开启。", false),
            new Perk(GlowLevel, "夜光", "晚上 7 点到早上 6 点，她身后会亮起柔和的萤光。自动生效。", false),
            new Perk(20, "粉色徽章", "等级徽章变成粉色。", false),
        };

        public static List<Perk> AllPerks()
        {
            var all = new List<Perk>();
            for (int i = 0; i < TitleAt.Length; i++) all.Add(new Perk(TitleAt[i], "称号「" + Titles[i] + "」", "", true));
            all.AddRange(Features);
            return all.OrderBy(p => p.Level).ThenBy(p => p.IsTitle ? 0 : 1).ToList();
        }

        public static List<Perk> PerksAt(int lv) { return AllPerks().Where(p => p.Level == lv).ToList(); }

        // 当前等级之后、最近一个有新东西的等级；没有了返回 0
        public static int NextPerkLevel(int lv)
        {
            var next = AllPerks().Where(p => p.Level > lv).ToList();
            return next.Count == 0 ? 0 : next[0].Level;
        }

        public static string PerkNames(int lv) { return string.Join("、", PerksAt(lv).Select(p => p.Name).ToArray()); }

        // 升级气泡里的解锁提示（称号已在气泡第一行显示，这里只列功能）
        public static string Unlock(int lv)
        {
            var f = Features.Where(p => p.Level == lv).Select(p => p.Desc.Contains("右键菜单勾选") ? p.Name + "（右键开启）" : p.Name).ToArray();
            return f.Length == 0 ? null : "解锁：" + string.Join("、", f);
        }

        public static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        static readonly Brush TierBrush1 = Frozen(Color.FromRgb(0xDD, 0xE6, 0xE4));
        static readonly Brush TierBrush5 = Frozen(Color.FromRgb(0x7F, 0xE6, 0xC8));
        static readonly Brush TierBrush10 = Frozen(Color.FromRgb(0xFF, 0xD5, 0x6A));
        static readonly Brush TierBrush20 = Frozen(Color.FromRgb(0xFF, 0x9E, 0xD8));

        public static Color TierColor(int lv)
        {
            if (lv >= 20) return Color.FromRgb(0xFF, 0x9E, 0xD8);
            if (lv >= 10) return Color.FromRgb(0xFF, 0xD5, 0x6A);
            if (lv >= 5) return Color.FromRgb(0x7F, 0xE6, 0xC8);
            return Color.FromRgb(0xDD, 0xE6, 0xE4);
        }

        public static Brush TierBrush(int lv)
        {
            if (lv >= 20) return TierBrush20;
            if (lv >= 10) return TierBrush10;
            if (lv >= 5) return TierBrush5;
            return TierBrush1;
        }

        static readonly string[][] Lines =
        {
            new[] { "嗯？找我有事吗？", "我会一直在这里陪着你的。", "今天也要好好加油哦。", "写代码累了，就休息一下吧。" },
            new[] { "和你一起工作，时间过得好快。", "要不要喝口水？我等你。", "刚才那个改动，很漂亮呢。" },
            new[] { "我们已经是很默契的搭档了吧？", "只要有你在，bug 也没那么可怕。", "嘿嘿…被摸头了。" },
            new[] { "再难的问题，我们也能一起解决。", "我想把今天也好好记住。", "萤火虽小，也能照亮前路。" },
        };

        public static string RandomLine(int lv, Random rnd)
        {
            int tiers = lv >= 10 ? 4 : lv >= 6 ? 3 : lv >= 3 ? 2 : 1;
            var pool = new List<string>();
            for (int i = 0; i < tiers; i++) pool.AddRange(Lines[i]);
            return pool[rnd.Next(pool.Count)];
        }
    }

    // ---------------------------------------------------------------- 动画

    class Anim
    {
        public int Row;
        public int[] Dur;
        public Anim(int row, params int[] dur) { Row = row; Dur = dur; }
    }

    class Session
    {
        public string State = "idle";
        public string WaitMessage = "";
        public bool WaitVisited;
        public bool PermissionCheck;  // 只在内存里等 Codex 下一条进展，不是人工确认
        public string LastToastTitle = "";
        public DateTime LastToastAt;
        public string CurrentTurn = "";
        public bool TurnClosed;
        public long TurnStartTs;
        public DateTime Last;
        public long StateTs;            // 最近一次改动状态的事件时间（毫秒）；异步 hook 可能晚到，更早的事件不再改状态
        public DateTime? PromptAt;      // 这一轮任务开始的时间，用来算耗时
        public string Project = "";     // 项目文件夹名，多个会话同时进行时标在气泡前
        public string App = "";         // 来源应用："" / "claude" / "antigravity" / "codex"
        public string LastTool = "";    // 最近一次触发的工具名，用于识别长耗时后台任务
        public bool StuckWarned;        // 这次长时间没动静已经提醒过
        public HashSet<string> Files = new HashSet<string>(); // 这一轮改过的文件
        public int Commands;            // 这一轮跑过的命令
        public int Subagents;           // 正在跑的子代理（身边绕着的小萤火）
        public string Transcript = "";  // 会话记录文件，只用来读末尾的 token 数
        public long CtxTokens;          // 最近一次回复时上下文用了多少 token（0 = 还不知道）
        public long CtxLimit;           // 已识别的上下文窗口上限（0 = 自动按 200K/1M 判断）
        public int CtxGen;              // 压缩/清空代数，防止旧异步读取覆盖新状态
        public int CtxSeq;              // 每次 RefreshCtx 递增序号，防止乱序异步回写覆盖较新结果
        public TokenCursor TokenMark;   // 仅当前会话持有，不写入存档
        public bool CtxWarned;          // 这次快满已经提醒过
    }
}
