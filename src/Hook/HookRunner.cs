// Claude Code --hook 快速路径：写入 events.jsonl、同步安装与按需唤醒桌宠
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace FireflyPet
{
    // A later callback may supply a different app. Send the existing 128-bit
    // checkpoint digest for each supported domain, never the original turn.
    static class TurnFingerprints
    {
        const string Prefix = "fp1:";
        const int StandardLength = 4 + 4 * 32;
        static readonly string[] Domains = { "", "claude", "codex", "antigravity" };

        static string Digest(SHA256 sha, string domain, string sid, string id)
        {
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(domain + "\0" + sid + "\0" + id));
            return BitConverter.ToString(hash, 0, 16).Replace("-", "");
        }

        internal static string Encode(string sid, string id, string app)
        {
            string source = Stats.NormalizeAppKey(app);
            var value = new StringBuilder(Prefix);
            using (var sha = SHA256.Create())
            {
                foreach (string domain in Domains) value.Append(Digest(sha, domain, sid, id));
                if (Array.IndexOf(Domains, source) < 0)
                    value.Append(':').Append(source).Append(':').Append(Digest(sha, source, sid, id));
            }
            return value.ToString();
        }

        // Match Apply: only the legacy key denotes plaintext, even if its value
        // happens to look like a token. Never hash an existing turnV1 field.
        internal static bool Normalize(Dictionary<string, object> row)
        {
            object raw, sid, app;
            if (row == null || !row.TryGetValue("turn", out raw)) return false;
            row.Remove("turn");
            string id = Convert.ToString(raw, CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(id))
            {
                row.TryGetValue("sid", out sid);
                row.TryGetValue("app", out app);
                row["turnV1"] = Encode(Convert.ToString(sid, CultureInfo.InvariantCulture), id,
                    Convert.ToString(app, CultureInfo.InvariantCulture));
            }
            return true;
        }

        internal static bool Valid(string value)
        {
            if (value == null || value.Length < StandardLength || value.Length > StandardLength + 54 ||
                !value.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            int customEnd = value.Length - 33;
            if (value.Length != StandardLength && (customEnd < StandardLength + 2 ||
                value[StandardLength] != ':' || value[customEnd] != ':')) return false;
            for (int i = Prefix.Length; i < value.Length; ++i)
            {
                char c = value[i];
                if (i >= StandardLength && i <= customEnd)
                {
                    if (i != StandardLength && i != customEnd && !(c >= 'a' && c <= 'z') &&
                        !(c >= '0' && c <= '9') && c != '-' && c != '_') return false;
                }
                else if (!(c >= 'A' && c <= 'F') && !(c >= '0' && c <= '9')) return false;
            }
            return true;
        }

        internal static string ForDomain(string domain, string sid, string turn)
        {
            if (!Valid(turn))
                using (var sha = SHA256.Create()) return Digest(sha, domain, sid, turn);
            int slot = Array.IndexOf(Domains, domain);
            if (slot >= 0) return turn.Substring(Prefix.Length + slot * 32, 32);
            if (turn.Length > StandardLength &&
                turn.Substring(StandardLength + 1, turn.Length - StandardLength - 34) == domain)
                return turn.Substring(turn.Length - 32);
            return turn.Substring(Prefix.Length, 32); // unknown app on an implicit submission
        }
    }

    static class Hook
    {
        public static int Run()
        {
            try { Handle(ReadStdin(1500)); }
            catch (Exception e) { Program.Log("hook 失败: " + e.Message); }
            return 0;
        }

        const int MaxStdinBytes = 4 * 1024 * 1024;

        static string ReadStdin(int timeoutMs)
        {
            var box = new string[1];
            var t = new Thread(() =>
            {
                try
                {
                    using (var stdin = Console.OpenStandardInput())
                    using (var input = new MemoryStream())
                    {
                        var buf = new byte[16384];
                        int n;
                        while ((n = stdin.Read(buf, 0, Math.Min(buf.Length, MaxStdinBytes + 1 - (int)input.Length))) > 0)
                        {
                            if (input.Length + n > MaxStdinBytes) return;
                            input.Write(buf, 0, n);
                        }
                        box[0] = new UTF8Encoding(false, true).GetString(input.GetBuffer(), 0, (int)input.Length)
                            .TrimStart('\uFEFF');
                    }
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
            return t.Join(timeoutMs) ? box[0] : null;
        }

        static string Short(object v, int n)
        {
            string s = System.Text.RegularExpressions.Regex.Replace(Convert.ToString(v ?? "", CultureInfo.InvariantCulture), @"\s+", " ").Trim();
            return s.Length > n ? s.Substring(0, n - 1) + "…" : s;
        }

        static string Base(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            p = p.TrimEnd('/', '\\');
            int i = Math.Max(p.LastIndexOf('/'), p.LastIndexOf('\\'));
            return i >= 0 ? p.Substring(i + 1) : p;
        }

        // 从工具输入里挑一个最能说明"在干什么"的短字符串
        static string ToolDetail(string tool, Dictionary<string, object> input)
        {
            if (input == null) return "";
            Func<string, string> s = k => Str(input, k);
            switch (tool)
            {
                case "Bash": case "PowerShell": return Short(s("description") != "" ? s("description") : s("command"), 40);
                case "Read": case "Write": case "Edit": case "MultiEdit": case "NotebookEdit":
                    return Base(s("file_path") != "" ? s("file_path") : s("notebook_path"));
                case "Grep": case "Glob": return Short(s("pattern"), 30);
                case "WebFetch": try { return new Uri(s("url")).Host; } catch { return ""; }
                case "WebSearch": return Short(s("query"), 30);
                case "Task": case "Agent": return Short(s("description") != "" ? s("description") : s("subagent_type"), 30);
                default: return Short(s("description") != "" ? s("description") : s("file_path"), 30);
            }
        }

        // 与 pet-event.cjs 对齐。只传真实轮次，不从会话、提示词或工具调用推算。
        static string TurnId(Dictionary<string, object> d)
        {
            foreach (string key in new[] { "turn_id", "turnId", "turnID", "turn-id", "turn" })
            {
                object v;
                if (!d.TryGetValue(key, out v)) continue;
                if (v is string)
                {
                    string id = ((string)v).Trim();
                    if (id.Length > 0 && id.Length <= 256) return id;
                }
                else if (v is long || v is double)
                {
                    double n = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                    if (Math.Abs(n) <= 9007199254740991d && n == Math.Truncate(n))
                        return ((long)n).ToString(CultureInfo.InvariantCulture);
                }
            }
            return "";
        }

        static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return "";
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        const string TestPattern = @"\b(pytest|jest|vitest|mocha|phpunit|rspec|ctest|tox)\b|\b(go|cargo|dotnet|mvn|gradlew?|swift|deno|bun|mix|flutter)\s+test\b|\b(npm|pnpm|yarn)\s+(run\s+)?test|\bpython\S*\s+-m\s+(pytest|unittest)\b|\bmake\s+(test|check)\b|\bt_\w+\.ps1\b|\btests?[\\/][\w.\\/-]+\.(ps1|sh|py|js|ts)\b";
        const string BuildPattern = @"\b(npm|pnpm|yarn)\s+(run\s+)?build\b|\b(cargo|go|dotnet|swift|zig)\s+build\b|\bmsbuild\b|\bmvn\s+(package|compile|install|verify)\b|\bgradlew?\s+(build|assemble)\b|\bcmake\s+--build\b|(^|[;&|(]\s*)make(\s|$)|\btsc\b|\bnode\s+build\.js\b|\bvite\s+build\b|\bnext\s+build\b|\bwebpack\b|\bcsc(\.exe)?\b";

        public static string CommandKind(string cmd)
        {
            if (string.IsNullOrEmpty(cmd)) return "";
            var o = System.Text.RegularExpressions.RegexOptions.IgnoreCase;
            if (System.Text.RegularExpressions.Regex.IsMatch(cmd, TestPattern, o)) return "test";
            if (System.Text.RegularExpressions.Regex.IsMatch(cmd, BuildPattern, o)) return "build";
            return "";
        }

        // 桌宠没在运行时没人取走事件，文件会一直变大；超过上限就只留最近的一段
        const long MaxEventsBytes = 1024 * 1024, KeepEventsBytes = 128 * 1024;

        static FileStream CreateEventLock(string path)
        {
            return CheckedFile.CreateScratch(path, FileAccess.Write, true);
        }

        static bool IsStaleLock(string path)
        {
            var info = new FileInfo(path);
            return info.Exists && DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromSeconds(30) &&
                !UnsafeQueueEntry(info);
        }

        static void RemoveStaleLock(string path)
        {
            if (!IsStaleLock(path)) return;
            using (var stale = CheckedFile.OpenForRemoval(path))
                if (DateTime.UtcNow - CheckedFile.LastWriteUtc(stale) > TimeSpan.FromSeconds(30))
                    CheckedFile.Remove(stale);
        }

        // 与 pet-event.cjs 的 wx 互斥。锁只保护裁剪与追加，不包含启动、安装或读取输入。
        internal static FileStream AcquireEventLock(string path)
        {
            var watch = Stopwatch.StartNew();
            int delay = 1;
            while (true)
            {
                try
                {
                    return CreateEventLock(path);
                }
                catch (Exception e)
                {
                    if (!(e is IOException || e is UnauthorizedAccessException) || watch.ElapsedMilliseconds >= 500) throw;
                }
                try
                {
                    if (IsStaleLock(path))
                    {
                        // 二次检查，防止多个写入端同时清理 Node 异常退出遗留的旧锁时误删新锁。
                        string claim = path + ".recover";
                        RemoveStaleLock(claim);
                        using (CreateEventLock(claim))
                            RemoveStaleLock(path);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                Thread.Sleep(delay);
                delay = Math.Min(12, delay * 2);
            }
        }

        // 同一份解析逻辑供生产者、续租与退出使用。释放只检查归属，允许释放自身已过期租约。
        internal static int ReadHoldOwner(FileStream lease, bool liveOnly)
        {
            if (lease.Length > 96) return 0;
            byte[] bytes = new byte[(int)lease.Length];
            lease.Position = 0;
            for (int n = 0; n < bytes.Length;)
            {
                int read = lease.Read(bytes, n, bytes.Length - n);
                if (read == 0) throw new EndOfStreamException();
                n += read;
            }
            string text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            var match = System.Text.RegularExpressions.Regex.Match(text, @"\Apid=([1-9][0-9]{0,9})\r?\nexpires=([1-9][0-9]{0,14})\r?\n?\z");
            int pid;
            long expires;
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out pid) ||
                !long.TryParse(match.Groups[2].Value, out expires)) return 0;
            if (!liveOnly) return pid;
            long now = (DateTime.UtcNow.Ticks - 621355968000000000L) / TimeSpan.TicksPerMillisecond;
            if (expires <= now || expires > now + 120000) return 0;
            try
            {
                using (var owner = System.Diagnostics.Process.GetProcessById(pid))
                    return owner.HasExited ? 0 : pid;
            }
            catch (ArgumentException) { return 0; }
            catch (Exception) { return pid; } // 跨账户访问被拒绝等情况由过期时间兜底
        }

        // 调用方持有 events.jsonl.lock。-1 表示暂时无法核实，不能因此裁剪或覆盖租约。
        internal static int QueueHoldOwner(string file, bool prune)
        {
            string path = file + ".hold";
            if (!File.Exists(path)) return 0;
            bool invalid = false;
            try
            {
                using (var lease = CheckedFile.OpenForRead(path))
                {
                    int pid = ReadHoldOwner(lease, prune);
                    if (!prune || pid != 0) return pid;
                    invalid = true;
                }
                // 只有失效租约才申请删除权，并在执行删除的句柄上重验，不能误删刚续租的文件。
                using (var lease = CheckedFile.OpenForRemoval(path))
                {
                    int pid = ReadHoldOwner(lease, true);
                    if (pid == 0) CheckedFile.Remove(lease);
                    return pid;
                }
            }
            catch (FileNotFoundException) { return 0; }
            catch (CheckedFile.UnsafeFileException) { return 0; }
            // 只读核验已确认租约失效时，缺少 DELETE 权限不影响裁剪。
            catch (IOException) { return invalid ? 0 : -1; }
            catch (UnauthorizedAccessException) { return invalid ? 0 : -1; }
        }

        internal static bool UnsafeQueueEntry(FileInfo info)
        {
            FileAttributes attributes = info.Attributes;
            return attributes != (FileAttributes)(-1) &&
                ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                 !CheckedFile.IsSingleLinkFile(info.FullName));
        }

        internal static void RemoveQueueStage(string path)
        {
            try
            {
                using (var stage = CheckedFile.OpenForRemoval(path)) CheckedFile.Remove(stage);
            }
            catch (FileNotFoundException) { }
        }

        static void WriteQueueTail(Stream output, byte[] tail, int start, int last)
        {
            // Fingerprints can be longer than the original IDs. Keep the newest
            // whole records within the byte budget after conversion as well.
            var retained = new byte[KeepEventsBytes];
            int pos = retained.Length;
            while (last >= start)
            {
                int begin = Array.LastIndexOf(tail, (byte)10, last - 1) + 1;
                int count = last + 1 - begin;
                last = begin - 1;
                byte[] bytes = tail;
                string line = Encoding.UTF8.GetString(tail, begin, count).TrimStart('\uFEFF');
                if (line.IndexOf("\"turn\"", StringComparison.Ordinal) >= 0 ||
                    line.IndexOf("\\u", StringComparison.Ordinal) >= 0)
                {
                    var row = MiniJson.ParseLine(line);
                    if (row == null) continue;
                    if (TurnFingerprints.Normalize(row))
                    {
                        bytes = Encoding.UTF8.GetBytes(MiniJson.Write(row) + "\n");
                        begin = 0;
                        count = bytes.Length;
                    }
                }
                if (count > pos) break;
                pos -= count;
                Buffer.BlockCopy(bytes, begin, retained, pos, count);
            }
            output.Write(retained, pos, retained.Length - pos);
        }

        static void TrimEvents(string file)
        {
            string work = file + ".compacting";
            bool held = QueueHoldOwner(file, true) != 0;
            var info = new FileInfo(file);
            var pending = new FileInfo(work);
            if (UnsafeQueueEntry(info)) throw new CheckedFile.UnsafeFileException();
            if (UnsafeQueueEntry(pending)) return; // 占位对象保持原状，正常队列仍可追加。
            // 若上次已取得队列，直接继续裁剪，避免提前发布原件。
            if (!pending.Exists || info.Exists)
            {
                if (!info.Exists || info.Length <= MaxEventsBytes || held) return;
                try
                {
                    using (var source = CheckedFile.OpenForRemoval(file)) CheckedFile.Publish(source, work);
                }
                catch (FileNotFoundException) { return; } // 桌宠先取走了队列。
            }
            string stage = work + ".tmp";
            try
            {
                // work 仍是唯一原件，上次崩溃留下的半成品即使不用裁剪也不能留作输入。
                if (UnsafeQueueEntry(new FileInfo(stage))) return;
                RemoveQueueStage(stage);
                byte[] tail;
                string originalId;
                long originalLength;
                using (var fs = CheckedFile.OpenForRead(work))
                {
                    // 桌宠正在等待统计恢复。即使上个写者中断，也要原样交还队列。
                    if (fs.Length <= MaxEventsBytes || held) return;
                    originalId = CheckedFile.Identity(fs);
                    originalLength = fs.Length;
                    tail = new byte[KeepEventsBytes + 1];
                    fs.Seek(-tail.Length, SeekOrigin.End);
                    int n = 0, r;
                    while (n < tail.Length && (r = fs.Read(tail, n, tail.Length - n)) > 0) n += r;
                    if (n != tail.Length) throw new EndOfStreamException();
                }
                int first = Array.IndexOf(tail, (byte)'\n');
                int last = Array.LastIndexOf(tail, (byte)'\n');
                // 保持暂存句柄独占，复核被裁剪队列的身份后只替换目录项。
                using (var output = CheckedFile.OpenChecked(stage, true))
                {
                    try
                    {
                        WriteQueueTail(output, tail, first + 1, last);
                        output.Flush(true);
                        using (var original = CheckedFile.OpenForRead(work))
                        {
                            if (CheckedFile.Identity(original) != originalId || original.Length != originalLength)
                                throw new IOException("裁剪原件已变化");
                            if ((File.GetAttributes(work) & FileAttributes.ReadOnly) != 0)
                                throw new UnauthorizedAccessException("队列只读");
                        }
                        CheckedFile.ReplaceRegular(output, work);
                    }
                    catch { CheckedFile.Remove(output); throw; }
                }
            }
            finally
            {
                // 失败时恢复未改动的原件。若改名本身失败，下一位写者可恢复 work。
                using (var original = CheckedFile.OpenForRemoval(work)) CheckedFile.Publish(original, file);
            }
        }

        static void AppendEvent(string file, string line)
        {
            using (AcquireEventLock(file + ".lock"))
            {
                for (int i = 0; ; i++)
                {
                    try
                    {
                        TrimEvents(file);
                        using (var queue = CheckedFile.OpenForAppend(file))
                        {
                            byte[] bytes = Encoding.UTF8.GetBytes(line);
                            queue.Seek(0, SeekOrigin.End);
                            queue.Write(bytes, 0, bytes.Length);
                        }
                        return;
                    }
                    catch (CheckedFile.UnsafeFileException) { throw; }
                    catch (IOException)
                    {
                        if (i >= 9) throw;
                        Thread.Sleep(15);
                    }
                }
            }
        }

        // 用 MiniJson 读 AutoStart，避免 --hook 触发 System.Web.Extensions.dll 加载
        static bool ReadAutoStart()
        {
            try
            {
                string f = System.IO.Path.Combine(Program.DataDir, "config.json");
                if (!File.Exists(f)) return true;
                Dictionary<string, object> d;
                byte[] bytes;
                using (var file = CheckedFile.OpenForRead(f))
                    bytes = CheckedFile.ReadBounded(file, CheckedFile.ConfigLimit);
                if (bytes == null) return false;
                using (var reader = new StreamReader(new MemoryStream(bytes, false), Encoding.UTF8)) d = MiniJson.Parse(reader.ReadToEnd());
                object v;
                if (d != null && d.TryGetValue("AutoStart", out v) && v is bool) return (bool)v;
            }
            catch { }
            return true;
        }

        static void Handle(string raw)
        {
            if (raw == null) return; // 超限、解码失败或超时。正常 EOF 的空输入仍按旧协议处理。
            var d = MiniJson.Parse(string.IsNullOrEmpty(raw) ? "{}" : raw) ?? new Dictionary<string, object>();
            string ev = Str(d, "hook_event_name");
            if (ev == "") ev = "Unknown";
            var rec = new Dictionary<string, object>();
            rec["ts"] = Program.StartMs;
            rec["ev"] = ev;
            string sid = Str(d, "session_id");
            if (sid.Length > 36) sid = sid.Substring(0, 36);
            rec["sid"] = sid;
            string turn = TurnId(d);
            if (turn != "") rec["turnV1"] = TurnFingerprints.Encode(sid, turn, Str(d, "app"));
            if (Str(d, "cwd") != "") rec["cwd"] = Base(Str(d, "cwd"));
            if (Str(d, "app") != "") rec["app"] = Str(d, "app");
            string tool = Str(d, "tool_name");
            if (tool != "")
            {
                rec["tool"] = tool;
                object input;
                d.TryGetValue("tool_input", out input);
                string det = ToolDetail(tool, input as Dictionary<string, object>);
                if (det != "") rec["detail"] = det;
                if (tool == "Bash" || tool == "PowerShell")
                {
                    // 只看命令本身判断是不是测试/编译，桌宠据此在成功或失败时做反应
                    string kind = CommandKind(Str(input as Dictionary<string, object>, "command"));
                    if (kind != "") rec["kind"] = kind;
                    object resp;
                    var rd = d.TryGetValue("tool_response", out resp) ? resp as Dictionary<string, object> : null;
                    foreach (var k in new[] { "exitCode", "exit_code", "returnCode" })
                    {
                        long code;
                        if (long.TryParse(Str(rd, k), out code) && code != 0) rec["fail"] = 1;
                    }
                }
            }
            if (Str(d, "notification_type") != "") rec["ntype"] = Str(d, "notification_type");
            if (Str(d, "message") != "") rec["msg"] = Short(Str(d, "message"), 60);
            if (Str(d, "source") != "") rec["source"] = Str(d, "source");
            if (Str(d, "reason") != "") rec["reason"] = Str(d, "reason");
            object err;
            if (d.TryGetValue("error", out err) && err != null)
                rec["error"] = Short(err is string ? (string)err : MiniJson.Write(err), 60);
            if (Str(d, "agent_type") != "") rec["agent"] = Str(d, "agent_type");
            if ((ev == "Stop" || ev == "SessionStart") && Str(d, "transcript_path") != "") rec["tp"] = Str(d, "transcript_path");

            string line = MiniJson.Write(rec) + "\n";
            string file = System.IO.Path.Combine(Program.DataDir, "events.jsonl");
            try { AppendEvent(file, line); }
            catch (Exception e) { Program.Log("写入事件文件失败: " + e.Message); }

            if (ev == "SessionStart" || ev == "UserPromptSubmit")
            {
                try { Program.SyncInstall(); } catch (Exception e) { Program.Log("同步安装失败: " + e.Message); }
                if (ReadAutoStart()) { try { Program.LaunchPet(); } catch (Exception e) { Program.Log("启动桌宠失败: " + e.Message); } }
            }
        }
    }
}
