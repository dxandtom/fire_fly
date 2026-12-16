using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FireflyPet
{
    // 只在当前进程保留会话基线。统计文件里只有按日汇总的数字。
    sealed class TokenCursor
    {
        public string App;
        public long End;
        public TokenUsage Cumulative;
        public string LastMessage;
    }

    public partial class PetWindow
    {
        // 与上下文提醒共用一次末尾读取。只统计本次新出现的用量，不把上下文占比当累计消耗。
        sealed class TokenScan
        {
            static readonly Regex Message = MakeRx("\"message\"\\s*:\\s*\\{", RegexOptions.Compiled);
            static readonly Regex MessageId = MakeRx("\"id\"\\s*:\\s*\"([A-Za-z0-9_.:-]{1,160})\"", RegexOptions.Compiled);
            static readonly Regex Timestamp = MakeRx("\"timestamp\"\\s*:\\s*\"([0-9TtZz:+.-]{10,40})\"", RegexOptions.Compiled);
            static readonly Regex Total = MakeRx("\"total_token_usage\"\\s*:\\s*\\{", RegexOptions.Compiled);
            static readonly Regex Cache = MakeRx("\"cached_input_tokens\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
            static readonly Regex Payload = MakeRx("\"payload\"\\s*:\\s*\\{", RegexOptions.Compiled);
            static readonly Regex Info = MakeRx("\"info\"\\s*:\\s*\\{", RegexOptions.Compiled);
            public readonly string Day, App;
            public readonly TokenCursor Before;
            public readonly TokenCursor Next;
            public readonly TokenUsage Result = new TokenUsage();
            readonly DateTime? prompt;

            public TokenScan(Session s, string day)
            {
                Day = day;
                App = Stats.NormalizeAppKey(s.App);
                Before = s.TokenMark;
                Next = new TokenCursor { App = App };
                prompt = s.PromptAt;
            }

            static string ObjectAt(string row, Regex rx)
            {
                var m = FindJsonMatch(row, rx, 1, false);
                return m == null ? null : ExtractJsonBlock(row, m.Index + m.Length - 1);
            }

            static long Number(string row, Regex rx)
            {
                return TokMatch(FindJsonMatch(row, rx, 1, false));
            }

            static TokenUsage ReadFields(string block, string app)
            {
                if (block == null) return null;
                long input = Number(block, RxInputTok), output = Number(block, RxOutputTok);
                long cached = Number(block, app == "codex" ? Cache : app == "claude" ? RxCacheReadTok : RxAgyCacheReadTok);
                long created = app == "claude" ? Number(block, RxCacheCreateTok) : 0;
                // 异常计数不参与聚合，避免畸形行产生负数或溢出。
                const long max = 1000000000000L;
                if (input > max || output > max || cached > max || created > max) return null;
                if (app != "codex") input += cached + created;
                if (input + output == 0) return null;
                return new TokenUsage { Input = input, Output = output, Cached = Math.Min(cached, input) };
            }

            void Add(TokenUsage sample)
            {
                Result.Input += sample.Input;
                Result.Output += sample.Output;
                Result.Cached += sample.Cached;
                Result.Tasks = 1;
            }

            // -1 早于本轮，0 时间不明，1 本轮开始后。只看顶层时间戳。
            int Timing(string line)
            {
                if (!prompt.HasValue) return 0;
                var m = FindJsonMatch(line, Timestamp, 1, false);
                DateTimeOffset time;
                if (m == null || !DateTimeOffset.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out time)) return 0;
                return time.LocalDateTime < prompt.Value ? -1 : 1;
            }

            static string CodexInfo(string line)
            {
                var payload = ObjectAt(line, Payload) ?? line;
                if (FindJsonMatch(payload, RxCodexTokenCount, 1, false) == null) return null;
                return ObjectAt(payload, Info) ?? payload;
            }

            // 中途启动时，若同一个尾段内有本轮之前的累计读数，仍可还原完整增量。
            TokenUsage PriorCodexTotal(string[] lines, int first, int last)
            {
                for (int i = last; i >= first; i--)
                {
                    var row = lines[i];
                    if (row.IndexOf("total_token_usage", StringComparison.Ordinal) < 0 || Timing(row) >= 0) continue;
                    var info = CodexInfo(row);
                    if (info != null) return ReadFields(ObjectAt(info, Total), App);
                }
                return null;
            }

            bool ReadCodex(string[] lines, int first, int i, TokenCursor prior)
            {
                string info = CodexInfo(lines[i]);
                if (info == null) return false;
                int timing = Timing(lines[i]);
                if (timing < 0) return true;
                var total = ReadFields(ObjectAt(info, Total), App);
                var last = ReadFields(ObjectAt(info, RxLastTokenUsage), App);
                if (total == null && last == null) return false;
                Next.Cumulative = total;
                var prev = prior == null ? null : prior.Cumulative;
                if (prev == null && total != null && timing > 0)
                    prev = PriorCodexTotal(lines, first, i - 1);
                if (prev != null && total != null && total.Input >= prev.Input && total.Output >= prev.Output)
                {
                    long input = total.Input - prev.Input, output = total.Output - prev.Output;
                    // 同一 token_count 可能随限额信息重复发出。
                    if (input + output > 0)
                        Add(new TokenUsage { Input = input, Output = output,
                            Cached = Math.Min(input, Math.Max(0, total.Cached - prev.Cached)) });
                }
                else if (last != null)
                {
                    // 首次观察或累计计数重置，只认最后一次模型调用，绝不导入历史总量。
                    Add(last);
                    Result.Partial = 1;
                }
                return true;
            }

            public void Collect(string[] lines, long start, long length)
            {
                var prior = Before != null && Before.App == App && Before.End <= length ? Before : null;
                long lower = prior == null ? 0 : prior.End;
                Next.End = length;
                if (prior != null)
                {
                    Next.LastMessage = prior.LastMessage;
                    if (length == prior.End) Next.Cumulative = prior.Cumulative;
                }
                var seen = new HashSet<string>(StringComparer.Ordinal);
                long pos = length;
                int first = start == 0 ? 0 : 1;
                for (int i = lines.Length - 1; i >= first; i--)
                {
                    string row = lines[i];
                    pos -= Encoding.UTF8.GetByteCount(row);
                    if (pos < lower) break;
                    pos--; // 分隔符 LF，CR 仍属于行本身
                    if (!row.TrimEnd().EndsWith("}", StringComparison.Ordinal))
                    {
                        // 末行可能仍在写入，下次从这一行的开头继续。
                        if (i == lines.Length - 1 && row.Length > 0) Next.End = pos + 1;
                        continue;
                    }
                    if (row.Length < 10) continue;
                    if (App == "codex")
                    {
                        if (row.IndexOf("token_count", StringComparison.Ordinal) < 0) continue;
                        if (ReadCodex(lines, first, i, prior)) return;
                        continue;
                    }

                    string block, id = null;
                    if (App == "claude")
                    {
                        if (row.IndexOf("usage", StringComparison.Ordinal) < 0 ||
                            FindJsonMatch(row, RxAssistantType, 1, false) == null ||
                            FindJsonMatch(row, RxSidechainTrue, 1, false) != null) continue;
                        var message = ObjectAt(row, Message);
                        if (message == null) continue;
                        block = ObjectAt(message, RxUsage);
                        var key = FindJsonMatch(message, MessageId, 1, false);
                        if (key != null) id = key.Groups[1].Value;
                    }
                    else if (App == "antigravity" && row.IndexOf("PLANNER_RESPONSE", StringComparison.Ordinal) >= 0 &&
                        FindJsonMatch(row, RxAgyType, 1, false) != null)
                    {
                        block = row;
                        var key = FindJsonMatch(row, MessageId, 1, false);
                        if (key != null) id = key.Groups[1].Value;
                    }
                    else continue;

                    int timing = Timing(row);
                    if (timing < 0) break;
                    var sample = ReadFields(block, App);
                    if (sample == null) continue;
                    if (id != null && (!seen.Add(id) || (prior != null && prior.LastMessage == id))) continue;
                    if (Result.Tasks == 0) Next.LastMessage = id;
                    bool single = (prior == null && timing == 0) || id == null;
                    if (single || start > lower) Result.Partial = 1;
                    // 缺失消息标识时，只保留最近一条，避免流式的同一回复被反复相加。
                    if (single && Result.Tasks > 0) break;
                    Add(sample);
                    if (single) break;
                }
            }
        }
        // 只在 UI 线程合并一次。跨午夜返回的读数仍归到任务完成的日期。
        void ApplyTokens(Session s, int gen, int seq, TokenScan scan)
        {
            if (scan == null || isClosed || gen != s.CtxGen || seq != s.CtxSeq || s.TokenMark != scan.Before) return;
            s.TokenMark = scan.Next;
            var delta = scan.Result;
            if (delta.Tasks == 0) return;
            DayStat day = null;
            if (stats.Today != scan.Day)
            {
                if (stats.History != null) day = stats.History.FindLast(x => x != null && x.Day == scan.Day);
                if (day == null) return;
            }
            var usage = (day == null ? stats.TodayTokens : day.Tokens) ?? new TokenUsage();
            if (usage.ByApp == null) usage.ByApp = new Dictionary<string, long>();
            long fromApp;
            usage.ByApp.TryGetValue(scan.App, out fromApp);
            long add = delta.Input + delta.Output;
            if (usage.Input < 0 || usage.Output < 0 || usage.Cached < 0 || usage.Cached > usage.Input ||
                usage.Input > long.MaxValue - add - usage.Output || fromApp > long.MaxValue - add ||
                usage.Tasks == int.MaxValue || usage.Partial == int.MaxValue) return;
            usage.Input += delta.Input;
            usage.Output += delta.Output;
            usage.Cached += delta.Cached;
            usage.Tasks++;
            usage.Partial += delta.Partial;
            usage.ByApp[scan.App] = fromApp + add;
            if (day == null) stats.TodayTokens = usage;
            else day.Tokens = usage;
            statsDirty = statsUrgent = true;
        }
    }
}
