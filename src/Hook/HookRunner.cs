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
        const string TrimMutexName = @"Local\FireflyClaudePetTrim";

        static void TrimEvents(string file)
        {
            using (var m = new Mutex(false, TrimMutexName))
            {
                bool locked = false;
                try
                {
                    try { locked = m.WaitOne(50); }
                    catch (AbandonedMutexException) { locked = true; }
                    if (!locked) return;
                    using (var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        if (fs.Length <= MaxEventsBytes) return;
                        var tail = new byte[KeepEventsBytes];
                        fs.Seek(-KeepEventsBytes, SeekOrigin.End);
                        int n = 0, r;
                        while (n < tail.Length && (r = fs.Read(tail, n, tail.Length - n)) > 0) n += r;
                        int idx = Array.IndexOf(tail, (byte)'\n', 0, n);
                        fs.SetLength(0);
                        if (idx >= 0 && idx + 1 < n)
                            fs.Write(tail, idx + 1, n - (idx + 1)); // 从完整的一行开始；无换行则丢弃残缺半行
                    }
                }
                finally
                {
                    if (locked) { try { m.ReleaseMutex(); } catch { } }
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
            try { if (new FileInfo(file).Length > MaxEventsBytes) TrimEvents(file); }
            catch (Exception e) { if (!(e is FileNotFoundException)) Program.Log("裁剪事件文件失败: " + e.Message); }
            for (int i = 0; i < 10; i++) // 桌宠正把文件改名取走时会短暂占用
            {
                try { File.AppendAllText(file, line, new UTF8Encoding(false)); break; }
                catch (IOException) { Thread.Sleep(30); }
            }

            if (ev == "SessionStart" || ev == "UserPromptSubmit")
            {
                try { Program.SyncInstall(); } catch (Exception e) { Program.Log("同步安装失败: " + e.Message); }
                if (ReadAutoStart()) { try { Program.LaunchPet(); } catch (Exception e) { Program.Log("启动桌宠失败: " + e.Message); } }
            }
        }
    }
}
