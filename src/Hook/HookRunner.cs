// Claude Code --hook 快速路径：写入 events.jsonl、同步安装与按需唤醒桌宠
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FireflyPet
{
    static class Hook
    {
        public static int Run()
        {
            try { Handle(ReadStdin(1500)); }
            catch (Exception e) { Program.Log("hook 失败: " + e.Message); }
            return 0;
        }

        static string ReadStdin(int timeoutMs)
        {
            var box = new string[1];
            var t = new Thread(() =>
            {
                try { using (var r = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false))) box[0] = r.ReadToEnd(); }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
            t.Join(timeoutMs); // stdin 迟迟不关时也别卡住 Claude
            return box[0] ?? "";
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
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }

        static bool IsStaleLock(string path)
        {
            var info = new FileInfo(path);
            return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0 &&
                DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromSeconds(30);
        }

        // 与 pet-event.cjs 的 wx 互斥。锁只保护裁剪与追加，不包含启动、安装或读取输入。
        static FileStream AcquireEventLock(string path)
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
                        if (IsStaleLock(claim)) File.Delete(claim);
                        using (CreateEventLock(claim))
                            if (IsStaleLock(path)) File.Delete(path);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                Thread.Sleep(delay);
                delay = Math.Min(12, delay * 2);
            }
        }

        static void TrimEvents(string file)
        {
            string work = file + ".compacting";
            // 若上次已取得队列，直接继续裁剪，避免提前发布原件。
            if (!File.Exists(work) || File.Exists(file))
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length <= MaxEventsBytes) return;
                try { File.Move(file, work); }
                catch (FileNotFoundException) { return; } // 桌宠先取走了队列。
            }
            string stage = work + ".tmp";
            try
            {
                byte[] tail;
                using (var fs = new FileStream(work, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    if (fs.Length <= MaxEventsBytes) return;
                    tail = new byte[KeepEventsBytes + 1];
                    fs.Seek(-tail.Length, SeekOrigin.End);
                    int n = 0, r;
                    while (n < tail.Length && (r = fs.Read(tail, n, tail.Length - n)) > 0) n += r;
                    if (n != tail.Length) throw new EndOfStreamException();
                }
                int first = Array.IndexOf(tail, (byte)'\n');
                int last = Array.LastIndexOf(tail, (byte)'\n');
                // 崩溃残留的临时文件不能用于恢复。完整写入并关闭后才替换原件。
                File.Delete(stage);
                try
                {
                    using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        output.Write(tail, first + 1, last - first);
                    // 同目录临时文件已继承目录权限，受限写者可跳过元数据合并错误。
                    File.Replace(stage, work, null, true);
                }
                catch
                {
                    try { File.Delete(stage); } catch { }
                    throw;
                }
            }
            finally
            {
                // 失败时恢复未改动的原件。若改名本身失败，下一位写者可恢复 work。
                File.Move(work, file);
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
                        File.AppendAllText(file, line, new UTF8Encoding(false));
                        return;
                    }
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
                var d = MiniJson.Parse(File.ReadAllText(f, Encoding.UTF8));
                object v;
                if (d != null && d.TryGetValue("AutoStart", out v) && v is bool) return (bool)v;
            }
            catch { }
            return true;
        }

        static void Handle(string raw)
        {
            var d = MiniJson.Parse(string.IsNullOrEmpty(raw) ? "{}" : raw) ?? new Dictionary<string, object>();
            string ev = Str(d, "hook_event_name");
            if (ev == "") ev = "Unknown";
            var rec = new Dictionary<string, object>();
            rec["ts"] = Program.StartMs;
            rec["ev"] = ev;
            string sid = Str(d, "session_id");
            rec["sid"] = sid.Length > 36 ? sid.Substring(0, 36) : sid;
            string turn = TurnId(d);
            if (turn != "") rec["turn"] = turn;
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
