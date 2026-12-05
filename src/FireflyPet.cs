// 流萤 · Claude Code 桌宠
// 透明置顶 WPF 窗口；读取 hook 写入的 ~/.claude/firefly-pet/events.jsonl，
// 按 Codex 宠物同款精灵表（8 列 × 11 行，192×208）播放状态动画，并带经验/等级成长。
// 运行模式：默认为桌宠；--hook 由 Claude Code 插件调用；--watch 为开机自启的守护进程。
// 用 Windows 自带的 .NET Framework csc.exe 编译（C# 5 语法），见 build.js。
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
    static class Program
    {
        public static string DataDir;
        public static string AppDir;
        public static string SnapDir;   // 调试用：定时把窗口内容渲染成 PNG
        public static bool HandbookOnStart; // 调试用：启动即打开成长手册（配合 --snap 截图）
        public static int TestHour = -1;    // 调试用：每日总结按这个钟点判断，不用改系统时间
        public static string RestartExe;    // 发现新版后，退出时用它重新启动自己
        public static DateTime? TestDate;   // 调试用：节日按这个日期判断（--test-date 2026-12-25）
        public static DateTime Today { get { return TestDate ?? DateTime.Today; } }
        // 进程一启动就取时间：几个异步 hook 同时启动时，按它排序更接近事件发生的顺序
        public static readonly long StartMs = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;

        public const string PetMutex = "Local\\FireflyClaudePet";
        // 退出信号：桌宠是工具窗口，收不到系统的"关闭"消息；--quit 发这两个信号，她们存好数据后自己退出
        public const string PetQuit = "Local\\FireflyClaudePetQuit", WatchQuit = "Local\\FireflyClaudePetWatchQuit";
        public const string WatchMutex = "Local\\FireflyClaudePetWatch";

        [STAThread]
        static int Main(string[] args)
        {
            AppDir = AppDomain.CurrentDomain.BaseDirectory;
            DataDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "firefly-pet");
            bool demo = false, watch = false, hook = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--data" && i + 1 < args.Length) DataDir = args[++i];
                else if (args[i] == "--snap" && i + 1 < args.Length) SnapDir = args[++i];
                else if (args[i] == "--demo") demo = true;
                else if (args[i] == "--watch") watch = true;
                else if (args[i] == "--hook") hook = true;
                else if (args[i] == "--handbook") HandbookOnStart = true;
                else if (args[i] == "--test-hour" && i + 1 < args.Length) int.TryParse(args[++i], out TestHour);
                else if (args[i] == "--test-date" && i + 1 < args.Length)
                {
                    DateTime td;
                    if (DateTime.TryParse(args[++i], CultureInfo.InvariantCulture, DateTimeStyles.None, out td)) TestDate = td.Date;
                }
                else if (args[i] == "--focus-claude") return Desk.FocusClaude();
                else if (args[i] == "--quit") return Quit();
            }
            Directory.CreateDirectory(DataDir);
            if (hook) return Hook.Run();
            if (watch) return Watcher.Run();
            return RunPet(demo);
        }

        // 让正在运行的桌宠和守护进程退出，最多等 10 秒；返回 0 = 都已退出
        static int Quit()
        {
            foreach (string name in new[] { PetQuit, WatchQuit })
            {
                EventWaitHandle ev;
                if (EventWaitHandle.TryOpenExisting(name, out ev)) using (ev) ev.Set();
            }
            for (int i = 0; i < 100; i++)
            {
                if (!Watcher.PetRunning() && !Watcher.WatchRunning()) return 0;
                Thread.Sleep(100);
            }
            return 1;
        }

        // 桌宠和守护进程固定从这里运行（插件目录会随版本变化，开机自启需要一个稳定路径）
        public static string InstalledExe { get { return System.IO.Path.Combine(DataDir, "app", "FireflyPet.exe"); } }

        const string SyncMutexName = @"Local\FireflyClaudePetSync";

        // 把插件里的 exe 和素材同步到 ~/.claude/firefly-pet/app。
        // 正在运行的 exe 不能覆盖但可以改名，所以先挪成 .old 再复制，旧进程不受影响，下次启动就是新版。
        public static void SyncInstall()
        {
            string self = System.Reflection.Assembly.GetExecutingAssembly().Location;
            string dst = InstalledExe, dstDir = System.IO.Path.GetDirectoryName(dst);
            if (string.Equals(System.IO.Path.GetFullPath(self), System.IO.Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase)) return;
            using (var m = new Mutex(false, SyncMutexName))
            {
                bool locked = false;
                try
                {
                    try { locked = m.WaitOne(2000); }
                    catch (AbandonedMutexException) { locked = true; }
                    if (!locked) return;
                    if (File.Exists(dst))
                    {
                        var a = new FileInfo(dst);
                        var b = new FileInfo(self);
                        if (a.Length == b.Length && a.LastWriteTimeUtc == b.LastWriteTimeUtc) return;
                        if (a.Length == b.Length && File.ReadAllBytes(dst).SequenceEqual(File.ReadAllBytes(self))) return;
                    }
                    // 插件升级后没重启的旧会话，hook 还在用旧插件目录里的 exe：安装目录里已经是更新的版本，就不要倒退回去
                    if (File.Exists(dst) && ExeTime(dst) > ExeTime(self).AddSeconds(2))
                    {
                        Log("安装目录里的版本更新，不用旧版覆盖（来自 " + self + "）");
                        return;
                    }
                    Directory.CreateDirectory(System.IO.Path.Combine(dstDir, "assets"));
                    foreach (var o in Directory.GetFiles(dstDir, "FireflyPet.exe*.old")) { try { File.Delete(o); } catch { } }
                    if (File.Exists(dst)) File.Move(dst, dst + "." + DateTime.Now.Ticks + ".old");
                    File.Copy(self, dst);
                    string srcAssets = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets");
                    if (Directory.Exists(srcAssets))
                        foreach (var f in Directory.GetFiles(srcAssets))
                            File.Copy(f, System.IO.Path.Combine(dstDir, "assets", System.IO.Path.GetFileName(f)), true);
                    Log("已同步安装到 " + dstDir);
                }
                finally
                {
                    if (locked) { try { m.ReleaseMutex(); } catch { } }
                }
            }
        }

        // 启动时记下自己 exe 的修改时间。插件升级后 SyncInstall 会把更新的 exe 放进安装目录（复制保留修改时间），
        // 正在运行的旧桌宠和守护进程靠比较这个时间发现新版，空闲时自己换成新版。
        static readonly DateTime SelfTime = ExeTime(System.Reflection.Assembly.GetExecutingAssembly().Location);

        static DateTime ExeTime(string f)
        {
            try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MaxValue; }
        }

        public static bool NewerInstalled()
        {
            try { return File.Exists(InstalledExe) && ExeTime(InstalledExe) > SelfTime.AddSeconds(2); } catch { return false; }
        }

        public static void LaunchPet()
        {
            if (Watcher.PetRunning()) return;
            string exe = File.Exists(InstalledExe) ? InstalledExe : System.Reflection.Assembly.GetExecutingAssembly().Location;
            Process.Start(new ProcessStartInfo(exe, "--data \"" + DataDir + "\"") { UseShellExecute = false });
        }

        // 单独成方法：守护模式不会因 JIT 编译 Main 而加载 WPF
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static int RunPet(bool demo)
        {
            bool created;
            using (var mutex = new Mutex(true, PetMutex, out created))
            {
                if (!created) return 0;
                string pidFile = System.IO.Path.Combine(DataDir, "pet.pid");
                try { File.WriteAllText(pidFile, Process.GetCurrentProcess().Id.ToString()); } catch { }

                // 透明窗口用显卡渲染时，每帧要从显存读回再贴到桌面，这条路径在画萤火、气泡渐变、夜光时会漏非托管内存
                // （实测每分钟 5～27MB）。窗口很小，软件渲染反而更省：不再泄漏，启动内存从约 160MB 降到约 80MB，CPU 也更低
                RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                var app = new Application();
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                app.DispatcherUnhandledException += (s, e) => { Log("未处理异常: " + e.Exception); e.Handled = true; };
                var win = new PetWindow(demo);
                var quit = new EventWaitHandle(false, EventResetMode.AutoReset, PetQuit);
                new Thread(() =>
                {
                    quit.WaitOne();
                    Log("收到退出信号");
                    win.Dispatcher.BeginInvoke(new Action(() => win.Close()));
                }) { IsBackground = true }.Start();
                app.Run(win);
                GC.KeepAlive(quit);
                try { File.Delete(pidFile); } catch { }
                GC.KeepAlive(mutex);
            }
            // 互斥量释放之后再启动新版，否则新进程会以为已经有一只在运行
            if (RestartExe != null)
            {
                try { Process.Start(new ProcessStartInfo(RestartExe, "--data \"" + DataDir + "\"") { UseShellExecute = false }); }
                catch (Exception e) { Log("换新版重启失败: " + e.Message); }
            }
            return 0;
        }

        public static void Log(string msg)
        {
            try
            {
                string f = System.IO.Path.Combine(DataDir, "pet.log");
                if (File.Exists(f) && new FileInfo(f).Length > 256 * 1024)
                {
                    string bak = f + ".1";
                    try { if (File.Exists(bak)) File.Delete(bak); } catch { }
                    try { File.Move(f, bak); }
                    catch { try { File.Delete(f); } catch { } }
                }
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine);
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- 跟随 Claude 桌面端

    // 开机自启的守护进程（--watch）：不加载 WPF，每 3 秒看一眼 Claude 桌面端是否在运行，
    // 桌面端从无到有时拉起桌宠；桌宠自己负责在桌面端退出后跟着退出。
    static class Watcher
    {
        public static int Run()
        {
            bool created;
            using (var mutex = new Mutex(true, Program.WatchMutex, out created))
            {
                if (!created) return 0;
                string cfgFile = System.IO.Path.Combine(Program.DataDir, "config.json");
                bool was = false;
                var quit = new EventWaitHandle(false, EventResetMode.AutoReset, Program.WatchQuit);
                while (!Program.NewerInstalled())
                {
                    bool up = ClaudeDesktopRunning();
                    // 只在"桌面端刚启动"时拉起：用户手动退出桌宠后，不会被立刻拉回来
                    if (up && !was && Json.Load<Config>(cfgFile).FollowClaude)
                    {
                        try { Program.LaunchPet(); }
                        catch (Exception e) { Program.Log("守护进程启动桌宠失败: " + e.Message); }
                    }
                    was = up;
                    if (quit.WaitOne(3000)) { Program.Log("守护进程收到退出信号"); return 0; }
                }
            }
            // 插件升级带来了新版：自己退出，让新版接着守护
            Program.Log("守护进程发现新版，切换到 " + Program.InstalledExe);
            try { Process.Start(new ProcessStartInfo(Program.InstalledExe, "--watch --data \"" + Program.DataDir + "\"") { UseShellExecute = false }); }
            catch (Exception e) { Program.Log("守护进程换新版失败: " + e.Message); }
            return 0;
        }

        public static bool PetRunning() { return MutexExists(Program.PetMutex); }
        public static bool WatchRunning() { return MutexExists(Program.WatchMutex); }

        static bool MutexExists(string name)
        {
            Mutex m;
            if (!Mutex.TryOpenExisting(name, out m)) return false;
            m.Dispose();
            return true;
        }

        // Claude 桌面端的主程序也叫 claude.exe；Claude Code CLI（含桌面端内置的那份）同名，按路径排除
        // 每 3 秒问一次：先看上次找到的那个桌面端进程还在不在（很便宜），不在了才把所有进程扫一遍
        static int knownDesktop;
        public static bool ClaudeDesktopRunning()
        {
            if (knownDesktop != 0 && IsDesktopPath(ImagePath(knownDesktop, true))) return true;
            knownDesktop = DesktopPids().FirstOrDefault();
            return knownDesktop != 0;
        }

        public static bool IsDesktopPath(string path)
        {
            path = path.ToLowerInvariant();
            return path.EndsWith("\\claude.exe") && !path.Contains("\\claude-code\\") && !path.Contains("\\.local\\") && !path.Contains("\\npm\\");
        }

        // 每个 claude.exe 是不是桌面端只查一次路径；进程列表用轻量快照（Process.GetProcessesByName 每次约 10ms）
        static readonly Dictionary<int, bool> desktopCache = new Dictionary<int, bool>();

        public static HashSet<int> DesktopPids()
        {
            var pids = new HashSet<int>();
            lock (desktopCache)
            {
                var alive = PidsNamed("claude.exe");
                foreach (int pid in desktopCache.Keys.Where(k => !alive.Contains(k)).ToList()) desktopCache.Remove(pid);
                foreach (int pid in alive)
                {
                    bool desk;
                    if (!desktopCache.TryGetValue(pid, out desk))
                    {
                        string path = ImagePath(pid);
                        desk = IsDesktopPath(path);
                        if (path.Length > 0) desktopCache[pid] = desk; // 查不到路径的（刚启动或没权限）下次再查
                    }
                    if (desk) pids.Add(pid);
                }
            }
            return pids;
        }

        static HashSet<int> PidsNamed(string exe)
        {
            var pids = new HashSet<int>();
            IntPtr snap = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return pids;
            try
            {
                var e = new PROCESSENTRY32 { dwSize = Marshal.SizeOf(typeof(PROCESSENTRY32)) };
                for (bool ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
                    if (string.Equals(e.szExeFile, exe, StringComparison.OrdinalIgnoreCase)) pids.Add(e.th32ProcessID);
            }
            finally { CloseHandle(snap); }
            return pids;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32
        {
            public int dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public int th32ModuleID, cntThreads, th32ParentProcessID, pcPriClassBase, dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(int flags, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] static extern bool Process32First(IntPtr snap, ref PROCESSENTRY32 e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] static extern bool Process32Next(IntPtr snap, ref PROCESSENTRY32 e);

        // aliveOnly：进程已经退出（还有别人拿着句柄）时当作不存在
        public static string ImagePath(int pid, bool aliveOnly = false)
        {
            IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (h == IntPtr.Zero) return "";
            try
            {
                int code;
                if (aliveOnly && GetExitCodeProcess(h, out code) && code != 259 /* STILL_ACTIVE */) return "";
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : "";
            }
            finally { CloseHandle(h); }
        }

        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr h, out int code);
    }

    // ---------------------------------------------------------------- 窗口工具：跳回 Claude、全屏检测

    static class Desk
    {
        static int fgPid = -1;
        static int fgKind;
        static readonly HashSet<string> Terminals = new HashSet<string> {
            "windowsterminal", "openconsole", "conhost", "cmd", "powershell", "pwsh", "wezterm-gui", "alacritty", "mintty",
            "tabby", "warp",
            "code", "cursor", "windsurf", "antigravity", "codex", "trae", "zed",
            "idea64", "pycharm64", "webstorm64", "rider64", "goland64", "clion64" };
        static HashSet<string> ExtraTerminals = new HashSet<string>();

        public static void SetExtraApps(IEnumerable<string> apps)
        {
            var set = new HashSet<string>();
            if (apps != null)
            {
                foreach (var a in apps)
                {
                    if (string.IsNullOrWhiteSpace(a)) continue;
                    string name = a.Trim().ToLowerInvariant();
                    if (name.EndsWith(".exe")) name = name.Substring(0, name.Length - 4);
                    if (name != "") set.Add(name);
                }
            }
            ExtraTerminals = set;
            fgPid = -1;
        }

        static bool IsTerminalOrEditor(string procName)
        {
            return Terminals.Contains(procName) || ExtraTerminals.Contains(procName);
        }

        // 前台窗口属于谁：1 = Claude 桌面端，2 = 终端或编辑器（含 Antigravity / Codex / CLI），0 = 其他。只看进程，不读窗口内容
        public static int ForegroundKind()
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return 0;
            int pid;
            GetWindowThreadProcessId(fg, out pid);
            if (pid != fgPid)
            {
                fgPid = pid;
                string path = Watcher.ImagePath(pid);
                string name = System.IO.Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
                fgKind = Watcher.IsDesktopPath(path) ? 1 : IsTerminalOrEditor(name) ? 2 : 0;
            }
            return fgKind;
        }

        public static bool ClaudeInForeground() { return ForegroundKind() == 1; }

        public const int FocusOk = 0, FocusNotFound = 1, FocusFlashed = 2;

        // 把 Claude 桌面端的主窗口切到最前面（保留兼容接口与 --focus-claude）
        public static int FocusClaude() { return FocusApp("claude", ""); }

        static string WindowTitle(IntPtr h)
        {
            int len = GetWindowTextLength(h);
            if (len <= 0) return "";
            var sb = new StringBuilder(len + 1);
            GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }

        static bool TitleHasProject(IntPtr h, string project)
        {
            if (string.IsNullOrEmpty(project)) return false;
            return WindowTitle(h).IndexOf(project, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // 按应用类型与项目名智能切回对应窗口
        public static int FocusApp(string app, string project)
        {
            string normApp = (app ?? "").Trim().ToLowerInvariant();
            string proj = (project ?? "").Trim();
            if (normApp == "" && proj.StartsWith("[Antigravity] ", StringComparison.OrdinalIgnoreCase))
            {
                normApp = "antigravity";
                proj = proj.Substring(14).Trim();
            }
            else if (normApp == "" && proj.StartsWith("[Codex] ", StringComparison.OrdinalIgnoreCase))
            {
                normApp = "codex";
                proj = proj.Substring(8).Trim();
            }

            IntPtr found = FindWindowByApp(normApp, proj);
            if (found == IntPtr.Zero) return FocusNotFound;
            string label = normApp == "antigravity" ? "Antigravity" : normApp == "codex" ? "Codex" : "Claude";
            return ActivateWindow(found, label);
        }

        static IntPtr FindWindowByApp(string app, string project)
        {
            if (app == "antigravity")
            {
                IntPtr agyMatch = IntPtr.Zero, agyFirst = IntPtr.Zero, termMatch = IntPtr.Zero;
                EnumWindows((h, l) =>
                {
                    int pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (pid == SelfPid || !IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero || GetWindowTextLength(h) == 0) return true;
                    string name = System.IO.Path.GetFileNameWithoutExtension(Watcher.ImagePath(pid)).ToLowerInvariant();
                    if (name.Contains("antigravity"))
                    {
                        if (agyFirst == IntPtr.Zero) agyFirst = h;
                        if (TitleHasProject(h, project)) { agyMatch = h; return false; }
                    }
                    else if (termMatch == IntPtr.Zero && IsTerminalOrEditor(name) && TitleHasProject(h, project))
                    {
                        termMatch = h;
                    }
                    return true;
                }, IntPtr.Zero);
                return agyMatch != IntPtr.Zero ? agyMatch : agyFirst != IntPtr.Zero ? agyFirst : termMatch;
            }

            if (app == "codex")
            {
                IntPtr codexMatch = IntPtr.Zero, codexFirst = IntPtr.Zero, termMatch = IntPtr.Zero, termFirst = IntPtr.Zero;
                EnumWindows((h, l) =>
                {
                    int pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (pid == SelfPid || !IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero || GetWindowTextLength(h) == 0) return true;
                    string name = System.IO.Path.GetFileNameWithoutExtension(Watcher.ImagePath(pid)).ToLowerInvariant();
                    if (name.Contains("codex"))
                    {
                        if (codexFirst == IntPtr.Zero) codexFirst = h;
                        if (TitleHasProject(h, project)) { codexMatch = h; return false; }
                    }
                    else if (IsTerminalOrEditor(name))
                    {
                        if (termFirst == IntPtr.Zero) termFirst = h;
                        if (termMatch == IntPtr.Zero && TitleHasProject(h, project)) termMatch = h;
                    }
                    return true;
                }, IntPtr.Zero);
                return codexMatch != IntPtr.Zero ? codexMatch : termMatch != IntPtr.Zero ? termMatch : codexFirst != IntPtr.Zero ? codexFirst : termFirst;
            }

            // 默认 Claude：优先找 Claude 桌面端；若带项目名且桌面端未运行，则回退匹配对应项目终端/编辑器
            var pids = Watcher.DesktopPids();
            if (pids.Count > 0)
            {
                IntPtr desktopMatch = IntPtr.Zero, desktopFirst = IntPtr.Zero;
                EnumWindows((h, l) =>
                {
                    int pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (!pids.Contains(pid) || !IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero || GetWindowTextLength(h) == 0) return true;
                    if (desktopFirst == IntPtr.Zero) desktopFirst = h;
                    if (TitleHasProject(h, project)) { desktopMatch = h; return false; }
                    return string.IsNullOrEmpty(project) ? false : true;
                }, IntPtr.Zero);
                if (desktopMatch != IntPtr.Zero) return desktopMatch;
                if (desktopFirst != IntPtr.Zero) return desktopFirst;
            }
            if (!string.IsNullOrEmpty(project))
            {
                IntPtr termMatch = IntPtr.Zero;
                EnumWindows((h, l) =>
                {
                    int pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (pid == SelfPid || !IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero || GetWindowTextLength(h) == 0) return true;
                    string name = System.IO.Path.GetFileNameWithoutExtension(Watcher.ImagePath(pid)).ToLowerInvariant();
                    if (IsTerminalOrEditor(name) && TitleHasProject(h, project)) { termMatch = h; return false; }
                    return true;
                }, IntPtr.Zero);
                return termMatch;
            }
            return IntPtr.Zero;
        }

        static int ActivateWindow(IntPtr found, string label)
        {
            if (IsIconic(found)) ShowWindow(found, SW_RESTORE);
            SetForegroundWindow(found);
            if (GetForegroundWindow() != found)
            {
                // 先借前景输入队列切换，避免每次都模拟 Alt 触发菜单栏高亮
                int dummy;
                int fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out dummy), me = GetCurrentThreadId();
                bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
                BringWindowToTop(found);
                SetForegroundWindow(found);
                if (attached) AttachThreadInput(me, fgThread, false);
            }
            if (GetForegroundWindow() != found)
            {
                // 仍被前台锁拦下时，再退回到 Alt 键技巧
                keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
                keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                int dummy;
                int fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out dummy), me = GetCurrentThreadId();
                bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
                BringWindowToTop(found);
                SetForegroundWindow(found);
                if (attached) AttachThreadInput(me, fgThread, false);
            }
            if (GetForegroundWindow() == found) return FocusOk;
            var fi = new FLASHWINFO { cbSize = Marshal.SizeOf(typeof(FLASHWINFO)), hwnd = found, dwFlags = 3 | 12 /* 标题+任务栏，直到切到前台 */, uCount = 5 };
            FlashWindowEx(ref fi);
            Program.Log("切换到 " + label + " 被系统拦下，改为闪烁任务栏");
            return FocusFlashed;
        }

        // 用户多久没碰键盘鼠标了
        public static double IdleSeconds()
        {
            var li = new LASTINPUTINFO { cbSize = Marshal.SizeOf(typeof(LASTINPUTINFO)) };
            if (!GetLastInputInfo(ref li)) return 0;
            return unchecked((uint)Environment.TickCount - li.dwTime) / 1000.0;
        }

        // 前台窗口是否在 self 所在的显示器上全屏（桌面、任务栏本身不算）
        public static bool ForegroundFullscreen(IntPtr self)
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == self) return false;
            var cls = new StringBuilder(64);
            GetClassName(fg, cls, cls.Capacity);
            string c = cls.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return false;
            IntPtr mon = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
            if (mon != MonitorFromWindow(self, MONITOR_DEFAULTTONEAREST)) return false;
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            RECT r;
            if (!GetMonitorInfo(mon, ref mi) || !GetWindowRect(fg, out r)) return false;
            return r.Left <= mi.Monitor.Left && r.Top <= mi.Monitor.Top && r.Right >= mi.Monitor.Right && r.Bottom >= mi.Monitor.Bottom;
        }

        static readonly int SelfPid = Process.GetCurrentProcess().Id;

        // 「坐在窗口上」用：前台窗口的外框（物理像素）。
        // 返回 0 没有合适的窗口（桌面、最小化、最大化、全屏、太小），1 找到了，2 前台是自己的窗口（手册等），保持不动
        public static int PerchTarget(IntPtr self, out IntPtr hwnd, out Rect rect)
        {
            hwnd = GetForegroundWindow(); rect = Rect.Empty;
            if (hwnd == IntPtr.Zero || hwnd == self) return 2;
            int pid;
            GetWindowThreadProcessId(hwnd, out pid);
            if (pid == SelfPid) return 2;
            var cls = new StringBuilder(64);
            GetClassName(hwnd, cls, cls.Capacity);
            string c = cls.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return 0;
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsZoomed(hwnd)) return 0;
            int cloaked;
            if (DwmGetCloaked(hwnd, 14 /* DWMWA_CLOAKED */, out cloaked, 4) == 0 && cloaked != 0) return 0;
            RECT r;
            if (DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS，不含阴影 */, out r, Marshal.SizeOf(typeof(RECT))) != 0 && !GetWindowRect(hwnd, out r)) return 0;
            if (r.Right - r.Left < 320 || r.Bottom - r.Top < 160) return 0;
            if (ForegroundFullscreen(self)) return 0;
            rect = new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            return 1;
        }

        // 轻量查询已知目标窗口的当前外框（物理像素），供 30fps 丝滑粘滞跟随；窗口关闭/隐藏/最小化/最大化返回 false
        public static bool TryWindowRect(IntPtr hwnd, out Rect rect)
        {
            rect = Rect.Empty;
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd) || IsZoomed(hwnd)) return false;
            RECT r;
            if (DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out r, Marshal.SizeOf(typeof(RECT))) != 0 && !GetWindowRect(hwnd, out r))
                return false;
            if (r.Right - r.Left < 320 || r.Bottom - r.Top < 160) return false;
            rect = new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            return true;
        }

        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] static extern int DwmGetCloaked(IntPtr h, int attr, out int v, int size);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);

        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT Monitor, Work; public int Flags; }
        [StructLayout(LayoutKind.Sequential)] struct FLASHWINFO { public int cbSize; public IntPtr hwnd; public int dwFlags; public int uCount; public int dwTimeout; }
        [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public int cbSize; public uint dwTime; }
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FLASHWINFO fi);
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO li);
        [DllImport("user32.dll")] static extern bool AttachThreadInput(int from, int to, bool attach);
        [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
        [DllImport("kernel32.dll")] static extern int GetCurrentThreadId();
        const int GW_OWNER = 4, SW_RESTORE = 9, MONITOR_DEFAULTTONEAREST = 2, KEYEVENTF_KEYUP = 2;
        const byte VK_MENU = 0x12;
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, int cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, int flags, UIntPtr extra);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, int flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    }

    // ---------------------------------------------------------------- Claude Code hook

    // 插件的 hooks.json 以 `FireflyPet.exe --hook` 调用：Claude Code 把事件 JSON 写到 stdin，
    // 这里精简后追加到 events.jsonl，桌宠自己去读。必须快、必须安静：不向 stdout 输出任何内容
    // （UserPromptSubmit 的 stdout 会进上下文），永远返回 0。
    // hook 每次都是新起的进程：加载 JavaScriptSerializer（System.Web.Extensions）就要 40ms 左右，
    // 所以 hook 用这个只有几十行的小解析器；桌宠自己仍用 Json 类
    static class MiniJson
    {
        public static Dictionary<string, object> Parse(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            try { int i = 0; return Value(s, ref i) as Dictionary<string, object>; } catch { return null; }
        }

        static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        static object Value(string s, ref int i)
        {
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException();
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>();
                i++; Ws(s, ref i);
                if (i >= s.Length) throw new FormatException();
                if (s[i] == '}') { i++; return d; }
                while (true)
                {
                    Ws(s, ref i);
                    string k = Str(s, ref i);
                    Ws(s, ref i);
                    if (i >= s.Length || s[i++] != ':') throw new FormatException();
                    d[k] = Value(s, ref i);
                    Ws(s, ref i);
                    if (i >= s.Length) throw new FormatException();
                    char n = s[i++];
                    if (n == '}') return d;
                    if (n != ',') throw new FormatException();
                }
            }
            if (c == '[')
            {
                var l = new List<object>();
                i++; Ws(s, ref i);
                if (i >= s.Length) throw new FormatException();
                if (s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Value(s, ref i));
                    Ws(s, ref i);
                    if (i >= s.Length) throw new FormatException();
                    char n = s[i++];
                    if (n == ']') return l;
                    if (n != ',') throw new FormatException();
                }
            }
            if (c == '"') return Str(s, ref i);
            if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
            int st = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (i == st) throw new FormatException();
            string num = s.Substring(st, i - st);
            long lv;
            if (long.TryParse(num, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out lv)) return lv;
            return double.Parse(num, CultureInfo.InvariantCulture);
        }

        static string Str(string s, ref int i)
        {
            if (i >= s.Length || s[i] != '"') throw new FormatException();
            i++;
            var sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length) throw new FormatException();
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) throw new FormatException();
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException();
                        sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16)); i += 4; break;
                    default: sb.Append(e); break;
                }
            }
        }

        public static string Write(object v)
        {
            var sb = new StringBuilder();
            W(sb, v);
            return sb.ToString();
        }

        static void W(StringBuilder sb, object v)
        {
            if (v == null) { sb.Append("null"); return; }
            if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
            if (v is string) { Q(sb, (string)v); return; }
            var d = v as IDictionary<string, object>;
            if (d != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (var kv in d) { if (!first) sb.Append(','); first = false; Q(sb, kv.Key); sb.Append(':'); W(sb, kv.Value); }
                sb.Append('}');
                return;
            }
            var l = v as System.Collections.IEnumerable;
            if (l != null)
            {
                sb.Append('[');
                bool first = true;
                foreach (var x in l) { if (!first) sb.Append(','); first = false; W(sb, x); }
                sb.Append(']');
                return;
            }
            if (v is double || v is float)
            {
                double dv = Convert.ToDouble(v);
                sb.Append(double.IsNaN(dv) || double.IsInfinity(dv) ? "0" : dv.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
        }

        static void Q(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            sb.Append('"');
        }
    }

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

    // ---------------------------------------------------------------- 开机自启

    static class Autorun
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "FireflyClaudePet";

        public static bool Enabled
        {
            get
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key))
                    return k != null && k.GetValue(Name) != null;
            }
        }

        // 由用户在右键菜单里手动开关
        public static void Set(bool on)
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key))
            {
                if (on)
                {
                    string exe = File.Exists(Program.InstalledExe) ? Program.InstalledExe : System.Reflection.Assembly.GetExecutingAssembly().Location;
                    k.SetValue(Name, "\"" + exe + "\" --watch");
                    Process.Start(new ProcessStartInfo(exe, "--watch") { UseShellExecute = false }); // 已在运行的话会自己退出
                }
                else k.DeleteValue(Name, false);
            }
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
        public static void Save(string file, object o)
        {
            try
            {
                string tmp = file + ".tmp";
                byte[] data = new UTF8Encoding(false).GetBytes(S.Serialize(o));
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    fs.Write(data, 0, data.Length);
                    fs.Flush(true);
                }
                if (!File.Exists(file)) { File.Move(tmp, file); return; }
                try { File.Replace(tmp, file, file + ".bak", true); }
                catch (IOException)
                {
                    File.Copy(file, file + ".bak", true);
                    File.Copy(tmp, file, true);
                    File.Delete(tmp);
                }
            }
            catch (Exception e) { Program.Log("保存失败 " + file + ": " + e.Message); }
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

        public Stats()
        {
            FirstMet = Program.Today.ToString("yyyy-MM-dd"); Today = FirstMet; LastActiveDay = ""; SummaryDay = ""; NightCareDay = "";
            Achievements = new List<string>(); History = new List<DayStat>(); Treasures = new Dictionary<string, int>();
        }

        // 断了一天以上就不算连续了
        public int CurrentStreak()
        {
            DateTime d = Program.Today;
            string today = d.ToString("yyyy-MM-dd"), yesterday = d.AddDays(-1).ToString("yyyy-MM-dd");
            return LastActiveDay == today || LastActiveDay == yesterday ? Streak : 0;
        }
    }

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
                if (k == st.Today) list.Add(new DayStat { Day = k, Completes = st.TodayCompletes, Tools = st.TodayTools, Prompts = st.TodayPrompts, ClaudeSeconds = st.TodayClaudeSeconds });
                else list.Add(map.TryGetValue(k, out x) ? x : new DayStat { Day = k });
            }
            return list;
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

    public class DayStat
    {
        public string Day { get; set; }
        public int ClaudeSeconds { get; set; }
        public int Completes { get; set; }
        public int Tools { get; set; }
        public int Prompts { get; set; }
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
        public DateTime Last;
        public long StateTs;            // 最近一次改动状态的事件时间（毫秒）；异步 hook 可能晚到，更早的事件不再改状态
        public DateTime? PromptAt;      // 这一轮任务开始的时间，用来算耗时
        public string Project = "";     // 项目文件夹名，多个会话同时进行时标在气泡前
        public string App = "";         // 来源应用："" / "claude" / "antigravity" / "codex"
        public bool StuckWarned;        // 这次长时间没动静已经提醒过
        public HashSet<string> Files = new HashSet<string>(); // 这一轮改过的文件
        public int Commands;            // 这一轮跑过的命令
        public int Subagents;           // 正在跑的子代理（身边绕着的小萤火）
        public string Transcript = "";  // 会话记录文件，只用来读末尾的 token 数
        public long CtxTokens;          // 最近一次回复时上下文用了多少 token（0 = 还不知道）
        public long CtxLimit;           // 已识别的上下文窗口上限（0 = 自动按 200K/1M 判断）
        public int CtxGen;              // 压缩/清空代数，防止旧异步读取覆盖新状态
        public bool CtxWarned;          // 这次快满已经提醒过
    }

    // ---------------------------------------------------------------- 窗口

    public class PetWindow : Window
    {
        const int CellW = 192, CellH = 208, BubbleArea = 70, BadgeArea = 22;

        static readonly Dictionary<string, Anim> Anims = new Dictionary<string, Anim>
        {
            { "idle",          new Anim(0, 900, 320, 140, 160, 320, 900) },
            { "running-right", new Anim(1, 90, 90, 90, 90, 90, 90, 90, 90) },
            { "running-left",  new Anim(2, 90, 90, 90, 90, 90, 90, 90, 90) },
            { "waving",        new Anim(3, 170, 170, 170, 220) },
            { "jumping",       new Anim(4, 90, 110, 160, 110, 130) },
            { "failed",        new Anim(5, 160, 160, 200, 260, 900, 220, 180, 300) },
            { "waiting",       new Anim(6, 220, 220, 220, 220, 220, 220) },
            { "running",       new Anim(7, 130, 130, 130, 130, 130, 130) },
            { "review",        new Anim(8, 260, 260, 260, 260, 260, 260) },
        };

        // 优先级：需要你处理的 > 出错 > 等你验收 > 工作中 > 空闲
        static readonly Dictionary<string, int> Priority = new Dictionary<string, int>
        {
            { "waiting", 5 }, { "failed", 4 }, { "review", 3 }, { "running", 2 }, { "idle", 1 },
        };

        readonly string eventsFile, processingFile, configFile, statsFile;
        readonly Config cfg;
        readonly Stats stats;
        readonly Random rnd = new Random();
        readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>();
        readonly Dictionary<string, DateTime> endedSessions = new Dictionary<string, DateTime>(); // 已结束的会话，晚到的异步事件不再让它复活
        const int MaxEndedSessions = 200;
        FileSystemWatcher eventsWatcher;
        int eventWatchPending;
        BitmapSource[,] frames;

        // 视图
        Grid root;
        Image sprite;
        Canvas fx;
        Border bubble;
        StackPanel bubbleWrap;
        TextBlock bubbleText;
        Polygon bubbleTail;
        Border badge;
        TextBlock badgeText;
        Rectangle badgeBar;
        WF.NotifyIcon tray;
        double scale, spriteW, spriteH;

        // 动画状态
        string curAnim = "";
        int frameIdx;
        double frameElapsed, curFrameDur;
        readonly Queue<KeyValuePair<string, int>> overlays = new Queue<KeyValuePair<string, int>>();
        KeyValuePair<string, int>? overlay;
        string lastOverlayKey;
        const int MaxOverlayQueue = 3;
        int lookIdx = -1;
        bool looking;
        Point lastCursor;
        DateTime lastCursorMove = DateTime.MinValue;
        bool squashOn;
        double squashStart, squashDur, squashSx, squashSy;
        ScaleTransform squashTx;

        // 交互
        bool pressed, dragging;
        Point pressCursor, pressWin;
        double dragPrevX;
        int dragDir;
        DateTime dragDirAt;
        DateTime hoverCooldown = DateTime.MinValue;
        DateTime failOverlayCooldown = DateTime.MinValue;

        // 散步
        bool walking;
        double walkTarget;
        DateTime nextWander;

        // 气泡
        DateTime bubbleUntil = DateTime.MinValue;
        bool bubbleSticky;

        readonly Stopwatch clock = Stopwatch.StartNew();
        double lastTickMs;
        bool statsDirty, statsUrgent;
        DateTime lastStatsSave = DateTime.UtcNow;
        const double StatsFlushSeconds = 12.0;
        bool asyncCtx;
        bool demoMode;
        int curLevel = 1;
        double cachedDipScaleX, cachedDipScaleY;

        // 甩出去 / 坐窗口 / 子代理萤火 / 夜光 / 会话一览
        bool throwing, throwGrounded;
        double throwVx, throwVy;
        DateTime throwStart;
        readonly Queue<KeyValuePair<double, Point>> dragTrail = new Queue<KeyValuePair<double, Point>>();
        bool perched, perchReturning;
        IntPtr perchWnd, perchSkip;
        DateTime lastPerchCheck;
        double perchRetStart, perchRetDur, perchRetX0, perchRetY0, perchRetX1, perchRetY1;
        readonly List<Ellipse> orbiters = new List<Ellipse>();
        Ellipse nightGlow;
        Border chip;
        TextBlock chipText;
        SessionsWindow sessionsWin;

        static readonly Brush BadgeBg = Growth.Frozen(Color.FromArgb(0xB0, 0x1E, 0x26, 0x2C));
        static readonly Brush BadgeBarBg = Growth.Frozen(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        static readonly Brush ChipWaitBg = Growth.Frozen(Color.FromArgb(0xE0, 0xF0, 0x9A, 0x3E));
        static readonly Brush ChipNormalBg = Growth.Frozen(Color.FromArgb(0xB0, 0x1E, 0x26, 0x2C));

        public PetWindow(bool demo)
        {
            demoMode = demo;
            asyncCtx = Application.Current != null;
            eventsFile = System.IO.Path.Combine(Program.DataDir, "events.jsonl");
            processingFile = System.IO.Path.Combine(Program.DataDir, "events.processing.jsonl");
            configFile = System.IO.Path.Combine(Program.DataDir, "config.json");
            statsFile = System.IO.Path.Combine(Program.DataDir, "stats.json");
            cfg = Json.Load<Config>(configFile);
            Desk.SetExtraApps(cfg.ExtraApps);
            stats = Json.Load<Stats>(statsFile);
            curLevel = Growth.Level(stats.Xp);
            if (!File.Exists(configFile)) Json.Save(configFile, cfg);

            Title = cfg.PetName;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            ShowActivated = false;
            UseLayoutRounding = true;

            LoadSprites();
            BuildView();
            ApplyScale(cfg.Scale, false);
            PlaceInitially();
            BuildTray();

            SourceInitialized += (s, e) =>
            {
                var h = new WindowInteropHelper(this).Handle;
                int ex = GetWindowLong(h, GWL_EXSTYLE);
                SetWindowLong(h, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
                RefreshDipScale();
                var hs = HwndSource.FromHwnd(h);
                if (hs != null) hs.AddHook(WndProc);
            };
            Loaded += (s, e) =>
            {
                RefreshDipScale();
                PollEvents(); // 先吃掉积压事件（只记经验，不演出）
                Overlay("waving", 2);
                if (!cfg.AutorunHintShown)
                {
                    cfg.AutorunHintShown = true; SaveConfig();
                    Say("初次见面～右键我可以开启开机自启哦", 1, 8000, true);
                }
                else Say(Greeting(), 1, 3500);
                nextWander = DateTime.Now.AddSeconds(20 + rnd.Next(30));
                if (demoMode) RunDemo();
                if (Program.SnapDir != null) StartSnapshots();
                if (Program.HandbookOnStart)
                {
                    OpenHandbook();
                    if (Program.SnapDir != null)
                    {
                        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                        t.Tick += (s2, e2) => { t.Stop(); SnapElement(handbook.Body, "handbook.png"); };
                        t.Start();
                    }
                }
            };
            Closed += (s, e) =>
            {
                if (eventsWatcher != null)
                {
                    try { eventsWatcher.EnableRaisingEvents = false; eventsWatcher.Dispose(); } catch { }
                    eventsWatcher = null;
                }
                SaveStats();
                if (tray != null) { var ic = tray.Icon; tray.Visible = false; tray.Dispose(); if (ic != null) ic.Dispose(); }
            };

            // 画面每 33ms 一帧；藏起来时停掉，人离开 5 分钟以上（多半锁屏了）降到每秒 4 帧
            var tick = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            tick.Tick += (s, e) => Tick();
            tick.Start();
            IsVisibleChanged += (s, e) => { tick.IsEnabled = IsVisible; if (!IsVisible) { EndBall(); EndGame(false); ReleaseGamePools(); } };
            Closed += (s, e) => CloseFloats();
            // 换日、计时、会话超时这些不看画面，每秒一次，藏起来也照常
            var stale = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            stale.Tick += (s, e) =>
            {
                CheckStale(DateTime.Now);
                double idle = 0;
                try { idle = Desk.IdleSeconds(); } catch { }
                UpdateAway(idle);
                CheckFestival(idle);
                CheckLines();
                CheckCtxWarn();
                var want = TimeSpan.FromMilliseconds(idle > 300 && BaseState() == "idle" && !walking && !throwing && !ballOn && !gameOn ? 250 : 33);
                if (tick.Interval != want) tick.Interval = want;
            };
            stale.Start();
            StartEventWatcher();
            var poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            poll.Tick += (s, e) => PollEvents();
            poll.Start();

            // 见过 Claude 桌面端、之后它连续两次检查都不在了，就跟着退出（只用 CLI 时从没见过桌面端，不受影响）
            var follow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            follow.Tick += (s, e) =>
            {
                if (Watcher.ClaudeDesktopRunning()) { sawClaude = true; claudeGone = 0; }
                else if (sawClaude && cfg.FollowClaude && ++claudeGone >= 2) Close();
                // 插件升级后安装目录里有了新版、或者内存占用太高：等她闲下来（没任务、没在说话、没开窗口）再换个新进程
                if (!QuietNow()) return;
                if (Program.NewerInstalled())
                {
                    Program.Log("发现新版，换成 " + Program.InstalledExe);
                    Program.RestartExe = Program.InstalledExe;
                    Close();
                    return;
                }
                long mb = 0;
                try { using (var me = Process.GetCurrentProcess()) mb = me.PrivateMemorySize64 >> 20; } catch { }
                if (mb >= MemoryLimitMb)
                {
                    Program.Log("内存占用 " + mb + "MB，重启一下");
                    Program.RestartExe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                    Close();
                }
            };
            follow.Start();

            var fullscreen = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            fullscreen.Tick += (s, e) => CheckFullscreen();
            fullscreen.Start();
        }

        bool sawClaude;
        int claudeGone;
        const long MemoryLimitMb = 300; // 刚启动约 80MB；万一长时间运行涨到这里，就趁空闲换个新进程（保底，正常到不了）

        bool QuietNow()
        {
            return BaseState() == "idle" && !dragging && !throwing && !ballOn && !gameOn && !walking && !perchReturning &&
                featQueue.Count == 0 && announce.Count == 0 &&
                !bubbleSticky && DateTime.Now >= bubbleUntil &&
                (handbook == null || !handbook.IsVisible) && report == null && (sessionsWin == null || !sessionsWin.IsVisible);
        }
        bool autoHidden; // 因为全屏被自动藏起来（用户手动隐藏的不算）

        void CheckFullscreen()
        {
            bool full = false;
            try { full = cfg.HideInFullscreen && Desk.ForegroundFullscreen(new WindowInteropHelper(this).Handle); }
            catch (Exception e) { Program.Log("全屏检测失败: " + e.Message); }
            if (full && IsVisible && !dragging) { autoHidden = true; Hide(); }
            else if (!full && autoHidden) { autoHidden = false; Show(); Topmost = false; Topmost = true; }
        }

        // ------------------------------------------------------------ 构建

        static BitmapImage TryLoadValidSheet(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                if (bmp.PixelWidth / CellW < 8 || bmp.PixelHeight / CellH < 11) return null;
                return bmp;
            }
            catch (Exception e) { Program.Log("加载精灵表失败 " + path + ": " + e.Message); return null; }
        }

        void LoadSprites()
        {
            string sheet = cfg.Spritesheet;
            if (!System.IO.Path.IsPathRooted(sheet)) sheet = System.IO.Path.Combine(Program.AppDir, "assets", sheet);
            BitmapImage bmp = TryLoadValidSheet(sheet);
            if (bmp == null)
            {
                string fallback = System.IO.Path.Combine(Program.AppDir, "assets", "firefly-spritesheet.png");
                if (!string.Equals(sheet, fallback, StringComparison.OrdinalIgnoreCase))
                {
                    Program.Log("精灵表无效（至少需要 8×11 格）：" + sheet + "，已回退默认皮肤");
                    bmp = TryLoadValidSheet(fallback);
                }
            }
            if (bmp == null) throw new InvalidDataException("精灵表缺失或尺寸不足（需要至少 " + (CellW * 8) + "×" + (CellH * 11) + "）：" + sheet);
            int rows = bmp.PixelHeight / CellH, cols = bmp.PixelWidth / CellW;
            frames = new BitmapSource[rows, cols];
            // 每帧复制成独立位图：CroppedBitmap 每次绘制都要重新裁剪（显卡渲染下还会漏内存，实测每分钟约 5MB），
            // 独立位图多占约 10MB，软件渲染下 CPU 少三成
            var src = new FormatConvertedBitmap(bmp, PixelFormats.Pbgra32, null, 0);
            src.Freeze();
            int stride = CellW * 4;
            var px = new byte[stride * CellH];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    src.CopyPixels(new Int32Rect(c * CellW, r * CellH, CellW, CellH), px, stride, 0);
                    var f = BitmapSource.Create(CellW, CellH, bmp.DpiX, bmp.DpiY, PixelFormats.Pbgra32, null, px, stride);
                    f.Freeze();
                    frames[r, c] = f;
                }
        }

        void BuildView()
        {
            root = new Grid();
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition());

            // 气泡
            bubbleText = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 52,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12,
                Foreground = BubbleInk[AlphaSteps],
                TextAlignment = TextAlignment.Center,
            };
            bubble = new Border
            {
                Child = bubbleText,
                Background = BubbleBg[AlphaSteps],
                BorderBrush = BubbleLine[AlphaSteps],
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 4, 9, 5),
                MaxWidth = 220,
            };
            bubbleTail = new Polygon
            {
                Points = new PointCollection { new Point(0, 0), new Point(12, 0), new Point(6, 7) },
                Fill = bubble.Background,
                Stroke = bubble.BorderBrush,
                StrokeThickness = 1.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, -1.5, 0, 0),
            };
            bubbleWrap = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Hidden };
            bubbleWrap.Children.Add(bubble);
            bubbleWrap.Children.Add(bubbleTail);
            bubbleWrap.IsHitTestVisible = false;
            Grid.SetRow(bubbleWrap, 0);
            Panel.SetZIndex(bubbleWrap, 10);
            root.Children.Add(bubbleWrap);

            // 精灵
            var spriteHost = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
            sprite = new Image { Stretch = Stretch.Fill, Cursor = Cursors.Hand };
            ApplyScaling();
            fx = new Canvas { IsHitTestVisible = false };
            nightGlow = new Ellipse { IsHitTestVisible = false, Visibility = Visibility.Collapsed, Fill = NightSteps[0] };
            spriteHost.Children.Add(nightGlow);
            spriteHost.Children.Add(sprite);
            spriteHost.Children.Add(fx);
            Grid.SetRow(spriteHost, 1);
            root.Children.Add(spriteHost);

            sprite.MouseLeftButtonDown += OnDown;
            sprite.MouseMove += OnMove;
            sprite.MouseLeftButtonUp += OnUp;
            sprite.MouseEnter += OnEnter;
            sprite.ContextMenuOpening += (s, e) => { sprite.ContextMenu = BuildMenu(); };
            sprite.ContextMenu = BuildMenu();

            // 等级徽章
            badgeText = new TextBlock { FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 10, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center };
            var barBg = new Grid { Width = 40, Height = 2.5, Background = BadgeBarBg, Margin = new Thickness(0, 1, 0, 1) };
            badgeBar = new Rectangle { HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            barBg.Children.Add(badgeBar);
            var badgeStack = new StackPanel();
            badgeStack.Children.Add(badgeText);
            badgeStack.Children.Add(barBg);
            badge = new Border
            {
                Child = badgeStack,
                Background = BadgeBg,
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 0, 6, 1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
            };
            Grid.SetRow(badge, 2);
            root.Children.Add(badge);

            // 同时有几个会话时，徽章右边出现「N 个会话」，点开一览
            chipText = new TextBlock { FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
            chip = new Border
            {
                Child = chipText, CornerRadius = new CornerRadius(7), Padding = new Thickness(6, 1, 6, 2),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                RenderTransform = new TranslateTransform(58, 0), Visibility = Visibility.Collapsed,
                Cursor = Cursors.Hand, ToolTip = "同时有几个会话在进行，点我看一览",
            };
            chip.MouseLeftButtonUp += (s, e) => { OpenSessions(); e.Handled = true; };
            Grid.SetRow(chip, 2);
            root.Children.Add(chip);
            UpdateBadge();
            badge.IsHitTestVisible = true;
            badge.Cursor = Cursors.Hand;
            badge.ToolTip = "点我打开成长手册";
            badge.MouseLeftButtonUp += (s, e) => { OpenHandbook(); e.Handled = true; };

            Content = root;
        }

        HandbookWindow handbook;
        ReportWindow report;

        void OpenReport(string period)
        {
            if (report != null) { report.ShowPeriod(period); report.Activate(); return; }
            report = new ReportWindow(stats, cfg.PetName, period);
            report.Closed += (s, e) => report = null;
            report.Show();
            report.Activate();
        }

        void ApplyScaling()
        {
            RenderOptions.SetBitmapScalingMode(sprite, cfg.PixelSharp ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
        }

        void OpenHandbook()
        {
            if (handbook != null) { handbook.Refresh(); handbook.Activate(); return; }
            handbook = new HandbookWindow(stats, cfg.PetName);
            handbook.OpenReport = OpenReport;
            handbook.Closed += (s, e) => handbook = null;
            handbook.Show();
            handbook.Activate();
        }

        void ApplyScale(double s, bool keepFeet)
        {
            double oldW = Width, oldH = Height;
            scale = s;
            spriteW = Math.Round(CellW * s);
            spriteH = Math.Round(CellH * s);
            double w = Math.Max(spriteW + 40, 236), h = BubbleArea + spriteH + BadgeArea;
            root.RowDefinitions[0].Height = new GridLength(BubbleArea);
            root.RowDefinitions[1].Height = new GridLength(spriteH);
            root.RowDefinitions[2].Height = new GridLength(BadgeArea);
            sprite.Width = spriteW; sprite.Height = spriteH;
            fx.Width = spriteW; fx.Height = spriteH;
            nightGlow.Width = spriteW * 1.05; nightGlow.Height = spriteH * 0.85;
            bubbleWrap.Margin = new Thickness(0, 0, 0, -spriteH * 0.06);
            Width = w; Height = h;
            if (keepFeet && !double.IsNaN(oldW))
            {
                Left += (oldW - w) / 2;
                Top += oldH - h;
                SavePos();
            }
        }

        void PlaceInitially()
        {
            bool ok = false;
            if (cfg.HasPos && !double.IsNaN(cfg.Left) && !double.IsNaN(cfg.Top))
            {
                double cx = cfg.Left + Width / 2, cy = cfg.Top + Height / 2;
                double kSys = DipScale();
                foreach (var scr in WF.Screen.AllScreens)
                {
                    var wa = scr.WorkingArea;
                    double k = DipScaleAt(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2);
                    var dipWa = new Rect(wa.Left * k, wa.Top * k, wa.Width * k, wa.Height * k);
                    if (dipWa.Contains(cx, cy)) { ok = true; break; }
                    if (Math.Abs(k - kSys) > 0.001)
                    {
                        var sysWa = new Rect(wa.Left * kSys, wa.Top * kSys, wa.Width * kSys, wa.Height * kSys);
                        if (sysWa.Contains(cx, cy)) { ok = true; break; }
                    }
                }
            }
            if (ok) { Left = cfg.Left; Top = cfg.Top; }
            else ResetPosition();
        }

        void ResetPosition()
        {
            perched = false; perchReturning = false;
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 24;
            Top = wa.Bottom - Height + 4;
            SavePos();
        }

        void SavePos()
        {
            RefreshDipScale();
            cfg.HasPos = true; cfg.Left = Left; cfg.Top = Top;
            Json.Save(configFile, cfg);
        }

        void SaveConfig() { Json.Save(configFile, cfg); }

        SD.Icon BuildTrayIcon()
        {
            var f0 = frames[0, 0];
            const int cropX = 40, cropY = 12, cropW = 112, cropH = 112;
            using (var cropBmp = new SD.Bitmap(cropW, cropH, SD.Imaging.PixelFormat.Format32bppPArgb))
            {
                var bd = cropBmp.LockBits(new SD.Rectangle(0, 0, cropW, cropH), SD.Imaging.ImageLockMode.WriteOnly, SD.Imaging.PixelFormat.Format32bppPArgb);
                try { f0.CopyPixels(new Int32Rect(cropX, cropY, cropW, cropH), bd.Scan0, bd.Stride * cropH, bd.Stride); }
                finally { cropBmp.UnlockBits(bd); }
                using (var face = new SD.Bitmap(32, 32))
                {
                    using (var g = SD.Graphics.FromImage(face))
                    {
                        g.InterpolationMode = SD.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(cropBmp, new SD.Rectangle(0, 0, 32, 32), new SD.Rectangle(0, 0, cropW, cropH), SD.GraphicsUnit.Pixel);
                    }
                    IntPtr hIcon = face.GetHicon();
                    try
                    {
                        using (var tmp = SD.Icon.FromHandle(hIcon))
                            return (SD.Icon)tmp.Clone();
                    }
                    finally { DestroyIcon(hIcon); }
                }
            }
        }

        List<string> ScanSkins()
        {
            var list = new List<string>();
            try
            {
                string dir = System.IO.Path.Combine(Program.AppDir, "assets");
                if (Directory.Exists(dir))
                {
                    foreach (var f in Directory.GetFiles(dir, "*.png"))
                        list.Add(System.IO.Path.GetFileName(f));
                    list.Sort(StringComparer.OrdinalIgnoreCase);
                }
            }
            catch { }
            return list;
        }

        bool SwitchSkin(string file)
        {
            if (string.IsNullOrEmpty(file)) return false;
            string path = System.IO.Path.IsPathRooted(file) ? file : System.IO.Path.Combine(Program.AppDir, "assets", file);
            if (TryLoadValidSheet(path) == null)
            {
                Say("这张皮肤图尺寸不对（至少需要 8×11 格）～", 1, 4000, true);
                return false;
            }
            cfg.Spritesheet = file;
            LoadSprites();
            shown = null;
            int row = Anims.ContainsKey(curAnim) ? Anims[curAnim].Row : 0;
            int col = Math.Max(0, Math.Min(frameIdx, frames.GetLength(1) - 1));
            SetFrame(row, col);
            if (tray != null)
            {
                try
                {
                    var old = tray.Icon;
                    tray.Icon = BuildTrayIcon();
                    if (old != null) old.Dispose();
                }
                catch { }
            }
            SaveConfig();
            return true;
        }

        void BuildTray()
        {
            try
            {
                SD.Icon icon = BuildTrayIcon();
                tray = new WF.NotifyIcon { Icon = icon, Text = cfg.PetName + " · 桌宠", Visible = true };
                var menu = new WF.ContextMenuStrip();
                menu.Items.Add("显示 / 隐藏", null, (s, e) => ToggleVisible());
                menu.Items.Add("回到右下角", null, (s, e) => { Show(); ResetPosition(); });
                menu.Items.Add("成长手册…", null, (s, e) => OpenHandbook());
                menu.Items.Add("陪伴报告…", null, (s, e) => OpenReport("day"));
                menu.Items.Add("会话一览…", null, (s, e) => OpenSessions());
                menu.Items.Add("演示全部动作", null, (s, e) => { Show(); RunDemo(); });
                menu.Items.Add("-");
                menu.Items.Add("退出", null, (s, e) => Close());
                tray.ContextMenuStrip = menu;
                tray.MouseClick += (s, e) => { if (e.Button == WF.MouseButtons.Left) ToggleVisible(); };
                tray.BalloonTipClicked += (s, e) =>
                {
                    try
                    {
                        var t = TargetSession(null);
                        Desk.FocusApp(t != null ? t.App : "", t != null ? t.Project : "");
                    }
                    catch { }
                };
            }
            catch (Exception e) { Program.Log("托盘图标失败: " + e.Message); }
        }

        void ToggleVisible()
        {
            autoHidden = false;
            if (IsVisible) Hide(); else { Show(); Topmost = false; Topmost = true; }
        }

        ContextMenu BuildMenu()
        {
            long into, need;
            int lv = Growth.Level(stats.Xp, out into, out need);
            var m = new ContextMenu();
            m.Items.Add(new MenuItem { Header = cfg.PetName + " · Lv." + lv + "「" + Growth.Title(lv) + "」", IsEnabled = false });
            m.Items.Add(new MenuItem { Header = "经验 " + into + " / " + need + "   今日完成 " + stats.TodayCompletes + " 次", IsEnabled = false });
            m.Items.Add(new MenuItem { Header = "累计：对话 " + stats.Prompts + " · 工具 " + stats.Tools + " · 完成 " + stats.Completes, IsEnabled = false });
            int nx = Growth.NextPerkLevel(lv);
            m.Items.Add(new MenuItem { Header = nx == 0 ? "所有内容都已解锁" : "下一个解锁：Lv." + nx + " " + Growth.PerkNames(nx) + "（还差 " + (Growth.TotalXp(nx) - stats.Xp) + " 经验）", IsEnabled = false });
            var book = new MenuItem { Header = "成长手册（等级、解锁、经验怎么来）…", FontWeight = FontWeights.Bold };
            book.Click += (s, e) => OpenHandbook();
            m.Items.Add(book);
            var rep = new MenuItem { Header = "陪伴报告（今天、本周、本月、今年）…" };
            rep.Click += (s, e) => OpenReport("day");
            m.Items.Add(rep);
            var sess = new MenuItem { Header = "会话一览（" + SessionRows().Count + " 个进行中）…" };
            sess.Click += (s, e) => OpenSessions();
            m.Items.Add(sess);
            var play = new MenuItem { Header = "陪她玩" };
            var ballItem = new MenuItem { Header = perched ? "扔个光球（坐在窗口上时不行）" : "扔个光球给她（也可以拖着光球甩）", IsEnabled = !perched && !gameOn };
            ballItem.Click += (s, e) => ThrowBall();
            play.Items.Add(ballItem);
            var gameItem = new MenuItem { Header = "接萤火小游戏（30 秒，最高 " + stats.GameBest + " 分）", IsEnabled = !perched && !gameOn };
            gameItem.Click += (s, e) => StartGame();
            play.Items.Add(gameItem);
            play.Items.Add(new Separator());
            var linesItem = new MenuItem { Header = "编辑我的台词…" };
            linesItem.Click += (s, e) => EditLines();
            play.Items.Add(linesItem);
            m.Items.Add(play);
            m.Items.Add(new Separator());

            var size = new MenuItem { Header = "大小" };
            foreach (var p in new[] {
                new KeyValuePair<string, double>("小 (50%)", 0.5),
                new KeyValuePair<string, double>("中 (70%)", 0.7),
                new KeyValuePair<string, double>("大 (100%)", 1.0),
                new KeyValuePair<string, double>("较大 (125%)", 1.25),
                new KeyValuePair<string, double>("超大 (150%)", 1.5)
            })
            {
                double v = p.Value;
                var it = new MenuItem { Header = p.Key, IsCheckable = true, IsChecked = Math.Abs(cfg.Scale - v) < 0.01 };
                it.Click += (s, e) => { cfg.Scale = v; ApplyScale(v, true); SaveConfig(); };
                size.Items.Add(it);
            }
            m.Items.Add(size);

            var skinMenu = new MenuItem { Header = "外观 / 皮肤" };
            var skins = ScanSkins();
            string curSkin = System.IO.Path.GetFileName(cfg.Spritesheet ?? "firefly-spritesheet.png");
            if (skins.Count == 0)
            {
                skinMenu.Items.Add(new MenuItem { Header = "（assets 目录下暂无皮肤）", IsEnabled = false });
            }
            else
            {
                foreach (var fn in skins)
                {
                    string file = fn;
                    string label = System.IO.Path.GetFileNameWithoutExtension(file);
                    var it = new MenuItem { Header = label, IsCheckable = true, IsChecked = string.Equals(curSkin, file, StringComparison.OrdinalIgnoreCase) };
                    it.Click += (s, e) => SwitchSkin(file);
                    skinMenu.Items.Add(it);
                }
            }
            m.Items.Add(skinMenu);

            var bub = new MenuItem { Header = "气泡" };
            foreach (var p in new[] { new KeyValuePair<string, string>("全部（含工具动态）", "all"), new KeyValuePair<string, string>("精简（只说重要的）", "brief"), new KeyValuePair<string, string>("关闭", "off") })
            {
                string v = p.Value;
                var it = new MenuItem { Header = p.Key, IsCheckable = true, IsChecked = cfg.Bubbles == v };
                it.Click += (s, e) => { cfg.Bubbles = v; SaveConfig(); };
                bub.Items.Add(it);
            }
            m.Items.Add(bub);

            var look = new MenuItem { Header = "视线跟随鼠标", IsCheckable = true, IsChecked = cfg.LookAtCursor };
            look.Click += (s, e) => { cfg.LookAtCursor = !cfg.LookAtCursor; SaveConfig(); };
            m.Items.Add(look);

            var ctx = new MenuItem { Header = "会话上下文快满时提醒", IsCheckable = true, IsChecked = cfg.CtxBar };
            ctx.Click += (s, e) => { cfg.CtxBar = !cfg.CtxBar; SaveConfig(); };
            m.Items.Add(ctx);

            bool canWander = lv >= Growth.WanderLevel;
            var wander = new MenuItem { Header = canWander ? "散步模式" : "散步模式（Lv." + Growth.WanderLevel + " 解锁）", IsCheckable = true, IsChecked = cfg.Wander && canWander, IsEnabled = canWander };
            wander.Click += (s, e) => { cfg.Wander = !cfg.Wander; SaveConfig(); };
            m.Items.Add(wander);

            bool canPerch = lv >= Growth.PerchLevel;
            var perch = new MenuItem { Header = canPerch ? "坐在窗口上" : "坐在窗口上（Lv." + Growth.PerchLevel + " 解锁）", IsCheckable = true, IsChecked = cfg.Perch && canPerch, IsEnabled = canPerch };
            perch.Click += (s, e) => { cfg.Perch = !cfg.Perch; perchSkip = IntPtr.Zero; SaveConfig(); };
            m.Items.Add(perch);

            var full = new MenuItem { Header = "全屏时自动隐藏", IsCheckable = true, IsChecked = cfg.HideInFullscreen };
            full.Click += (s, e) => { cfg.HideInFullscreen = !cfg.HideInFullscreen; SaveConfig(); };
            m.Items.Add(full);

            var sharp = new MenuItem { Header = "像素清晰（边缘更锐利）", IsCheckable = true, IsChecked = cfg.PixelSharp };
            sharp.Click += (s, e) => { cfg.PixelSharp = !cfg.PixelSharp; ApplyScaling(); SaveConfig(); };
            m.Items.Add(sharp);

            var care = new MenuItem { Header = "提醒、声音与节日" };
            var notify = new MenuItem { Header = "系统通知（看不到我时提醒你）", IsCheckable = true, IsChecked = cfg.SystemNotify };
            notify.Click += (s, e) => { cfg.SystemNotify = !cfg.SystemNotify; SaveConfig(); };
            care.Items.Add(notify);

            var testNotify = new MenuItem { Header = "发一条测试通知" };
            testNotify.Click += (s, e) =>
            {
                if (tray == null) { Say("托盘图标还没准备好，过一会儿再试～", 1, 3000, true); return; }
                ShowToast("测试通知", "能看到这条，说明系统通知正常；点它会切回对应窗口。");
                Say("发了一条系统通知，看看屏幕右下角～没看到的话，检查 Windows 的通知设置和勿扰模式。", 1, 6000, true);
            };
            care.Items.Add(testNotify);
            var brk = new MenuItem { Header = "休息提醒（连续忙太久、深夜）", IsCheckable = true, IsChecked = cfg.BreakReminder };
            brk.Click += (s, e) => { cfg.BreakReminder = !cfg.BreakReminder; SaveConfig(); };
            care.Items.Add(brk);
            var snd = new MenuItem { Header = "提示音（等你确认时）", IsCheckable = true, IsChecked = cfg.Sound };
            snd.Click += (s, e) => { cfg.Sound = !cfg.Sound; SaveConfig(); if (cfg.Sound) { lastChime = DateTime.MinValue; Chime(); } };
            care.Items.Add(snd);
            var fest = new MenuItem { Header = "节日特效（春节、中秋、圣诞、生日…）", IsCheckable = true, IsChecked = cfg.Festive };
            fest.Click += (s, e) => { cfg.Festive = !cfg.Festive; SaveConfig(); festDay = null; };
            care.Items.Add(fest);
            var bday = new MenuItem { Header = string.IsNullOrEmpty(cfg.Birthday) ? "我的生日…" : "我的生日（" + cfg.Birthday + "）…" };
            bday.Click += (s, e) => AskBirthday();
            care.Items.Add(bday);
            m.Items.Add(care);

            var auto = new MenuItem { Header = "收到会话事件时自动出现", IsCheckable = true, IsChecked = cfg.AutoStart };
            auto.Click += (s, e) => { cfg.AutoStart = !cfg.AutoStart; SaveConfig(); };
            m.Items.Add(auto);

            var followItem = new MenuItem { Header = "跟随 Claude 桌面端出现 / 退出", IsCheckable = true, IsChecked = cfg.FollowClaude };
            followItem.Click += (s, e) => { cfg.FollowClaude = !cfg.FollowClaude; SaveConfig(); };
            m.Items.Add(followItem);

            bool autorunOn = false;
            try { autorunOn = Autorun.Enabled; } catch { }
            var autorun = new MenuItem { Header = "开机自启（Claude 桌面端一打开我就出现）", IsCheckable = true, IsChecked = autorunOn };
            autorun.Click += (s, e) =>
            {
                try { Autorun.Set(!autorunOn); Say(!autorunOn ? "好，以后开机我就在后台等你～" : "已关闭开机自启。", 1, 3000, true); }
                catch (Exception ex) { Program.Log("设置开机自启失败: " + ex.Message); Say("设置开机自启失败了…", 1, 3000, true); }
            };
            m.Items.Add(autorun);

            m.Items.Add(new Separator());
            var demo = new MenuItem { Header = "演示全部动作" };
            demo.Click += (s, e) => RunDemo();
            m.Items.Add(demo);
            var reset = new MenuItem { Header = "回到右下角" };
            reset.Click += (s, e) => ResetPosition();
            m.Items.Add(reset);
            var hide = new MenuItem { Header = "隐藏（托盘图标可唤回）" };
            hide.Click += (s, e) => Hide();
            m.Items.Add(hide);
            var quit = new MenuItem { Header = "退出" };
            quit.Click += (s, e) => Close();
            m.Items.Add(quit);
            return m;
        }

        // ------------------------------------------------------------ 主循环

        void Tick()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            double dt = Math.Min(now - lastTickMs, 200);
            lastTickMs = now;
            DateTime t = DateTime.Now;

            string baseState = BaseState();
            UpdateLook(t, baseState);
            UpdateBall(dt);
            UpdateGame(dt);
            UpdateWander(t, dt, baseState);
            UpdateThrow(dt);
            UpdatePerch(t);
            UpdateOrbit();
            UpdateSparks();
            UpdateGlow(t, dt);
            UpdateSquash();
            UpdateAmbient(baseState);
            if (gamePoolReleaseAt > 0 && !gameOn && now >= gamePoolReleaseAt) ReleaseGamePools();

            string want;
            if (dragging) want = dragDir > 0 ? "running-right" : dragDir < 0 ? "running-left" : "idle";
            else if (throwing) want = throwVx >= 0 ? "running-right" : "running-left";
            else if (walking) want = walkTarget > Left ? "running-right" : "running-left";
            else if (overlay.HasValue) want = overlay.Value.Key;
            else if (baseState == "idle" && looking) want = "look";
            else want = baseState;

            if (dragging && (t - dragDirAt).TotalMilliseconds > 250) dragDir = 0;

            if (want != curAnim)
            {
                curAnim = want;
                frameIdx = 0;
                frameElapsed = 0;
                curFrameDur = Anims.ContainsKey(curAnim) ? FrameDur(curAnim, 0) : 0;
            }
            Advance(dt);

            // 气泡
            if (bubbleSticky && baseState != "waiting") { bubbleSticky = false; bubbleUntil = t; }
            bool showBubble = bubbleSticky || t < bubbleUntil;
            double target = showBubble ? 1 : 0;
            if (bubbleAlpha != target)
                SetBubbleAlpha(bubbleAlpha + Math.Sign(target - bubbleAlpha) * Math.Min(Math.Abs(target - bubbleAlpha), dt / 160));
        }

        // 渐变不用 Opacity（元素或画刷的都不用），换成"颜色里带 alpha"的冻结画刷，分 16 档：
        // 软件渲染下 Opacity 要先画到离屏缓冲再混合，更费 CPU，实测剩余的内存增长也更大
        const int AlphaSteps = 16;
        static Color Fade(Color c, double a) { return Color.FromArgb((byte)Math.Round(c.A * a), c.R, c.G, c.B); }
        static Brush[] Steps(Func<double, Brush> make)
        {
            var r = new Brush[AlphaSteps + 1];
            for (int i = 0; i <= AlphaSteps; i++) { r[i] = make((double)i / AlphaSteps); r[i].Freeze(); }
            return r;
        }
        static Brush Step(Brush[] steps, double a) { return steps[(int)Math.Round(Math.Max(0, Math.Min(1, a)) * AlphaSteps)]; }
        static Brush[] SolidSteps(Color c) { return Steps(a => new SolidColorBrush(Fade(c, a))); }

        static readonly Brush[] BubbleBg = SolidSteps(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
        static readonly Brush[] BubbleLine = SolidSteps(Color.FromRgb(0x6C, 0xCF, 0xB8));
        static readonly Brush[] BubbleInk = SolidSteps(Color.FromRgb(0x2B, 0x33, 0x3A));

        double bubbleAlpha;
        void SetBubbleAlpha(double a)
        {
            bubbleAlpha = a;
            Brush bg = Step(BubbleBg, a);
            if (bubble.Background != bg)
            {
                bubble.Background = bubbleTail.Fill = bg;
                bubble.BorderBrush = bubbleTail.Stroke = Step(BubbleLine, a);
                bubbleText.Foreground = Step(BubbleInk, a);
            }
            bubbleWrap.Visibility = a > 0 ? Visibility.Visible : Visibility.Hidden;
        }

        double FrameDur(string animName, int idx)
        {
            Anim a = Anims[animName];
            int d = a.Dur[idx];
            if (animName == "idle" && (idx == 0 || idx == 5))
                return 700 + rnd.Next(1101); // 700~1800ms 随机停留，使眨眼节奏更自然
            return d;
        }

        void TriggerSquash(double sx, double sy, double durMs)
        {
            squashOn = true;
            squashStart = clock.Elapsed.TotalMilliseconds;
            squashDur = durMs;
            squashSx = sx;
            squashSy = sy;
            if (squashTx == null) squashTx = new ScaleTransform(1, 1);
            sprite.RenderTransformOrigin = new Point(0.5, 1.0);
            if (sprite.RenderTransform != squashTx) sprite.RenderTransform = squashTx;
        }

        void UpdateSquash()
        {
            if (!squashOn) return;
            double p = (clock.Elapsed.TotalMilliseconds - squashStart) / squashDur;
            if (p >= 1)
            {
                squashOn = false;
                sprite.RenderTransform = null; // 结束立即置回 null，保持软件渲染零额外开销
                return;
            }
            double env = Math.Exp(-4.5 * p) * Math.Cos(p * Math.PI * 1.5);
            squashTx.ScaleX = 1.0 + (squashSx - 1.0) * env;
            squashTx.ScaleY = 1.0 + (squashSy - 1.0) * env;
        }

        void Advance(double dt)
        {
            if (curAnim == "look")
            {
                int li = lookIdx < 0 ? 0 : lookIdx;
                int r = li < 8 ? 9 : 10, c = li % 8;
                SetFrame(r, c);
                return;
            }
            Anim a = Anims[curAnim];
            if (curFrameDur <= 0) curFrameDur = FrameDur(curAnim, frameIdx);
            frameElapsed += dt;
            while (frameElapsed >= curFrameDur)
            {
                frameElapsed -= curFrameDur;
                frameIdx++;
                if (frameIdx >= a.Dur.Length)
                {
                    if (overlay.HasValue && overlay.Value.Key == curAnim && !dragging && !walking)
                    {
                        int left = overlay.Value.Value - 1;
                        if (left > 0)
                        {
                            overlay = new KeyValuePair<string, int>(curAnim, left);
                        }
                        else
                        {
                            if (overlays.Count > 0)
                            {
                                overlay = overlays.Dequeue();
                                if (overlays.Count == 0) lastOverlayKey = null;
                                curAnim = overlay.Value.Key;
                            }
                            else
                            {
                                overlay = null;
                                lastOverlayKey = null;
                                string next = BaseState();
                                if (next == "idle" && looking)
                                {
                                    curAnim = "look";
                                    frameIdx = 0; frameElapsed = 0; curFrameDur = 0;
                                    int li = lookIdx < 0 ? 0 : lookIdx;
                                    SetFrame(li < 8 ? 9 : 10, li % 8);
                                    return;
                                }
                                curAnim = next;
                            }
                            a = Anims[curAnim];
                            frameIdx = 0; frameElapsed = 0;
                            curFrameDur = FrameDur(curAnim, 0);
                            break;
                        }
                    }
                    frameIdx = 0;
                }
                curFrameDur = FrameDur(curAnim, frameIdx);
            }
            SetFrame(a.Row, frameIdx);
        }

        BitmapSource shown;
        void SetFrame(int r, int c)
        {
            var f = frames[r, c];
            if (f != shown) { shown = f; sprite.Source = f; }
        }

        void Overlay(string name, int loops)
        {
            if (!Anims.ContainsKey(name) || loops <= 0) return;
            if (!overlay.HasValue)
            {
                overlay = new KeyValuePair<string, int>(name, loops);
                return;
            }
            if (overlays.Count == 0 && overlay.Value.Key == name)
            {
                overlay = new KeyValuePair<string, int>(name, Math.Min(Math.Max(overlay.Value.Value, loops), 3));
                return;
            }
            if (overlays.Count > 0 && lastOverlayKey == name) return;
            while (overlays.Count >= MaxOverlayQueue) overlays.Dequeue();
            overlays.Enqueue(new KeyValuePair<string, int>(name, loops));
            lastOverlayKey = name;
        }

        string BaseState()
        {
            string best = "idle";
            foreach (var s in sessions.Values)
                if (Priority[s.State] > Priority[best]) best = s.State;
            return best;
        }

        const int StuckMinutes = 10;

        // 和 Claude 一起的时长：桌面端（聊天和 Code 标签页都算）在前台、你 2 分钟内动过电脑才计时；锁屏时前台不是它
        DateTime lastTimeTick = DateTime.Now;
        void TrackClaudeTime(DateTime t)
        {
            double gap = (t - lastTimeTick).TotalSeconds;
            if (gap < 5) return;
            lastTimeTick = t;
            if (gap > 15) return; // 电脑睡眠/卡住过，这段不算
            bool on;
            try
            {
                int kind = Desk.IdleSeconds() < 120 ? Desk.ForegroundKind() : 0;
                // 终端或编辑器在前台时，要有 Claude Code 会话 3 分钟内有动静才算（不然只是在写别的代码）
                on = kind == 1 || (kind == 2 && sessions.Values.Any(x => (t - x.Last).TotalMinutes < 3));
            }
            catch { on = false; }
            if (!on) return;
            int add = (int)Math.Round(gap);
            int before = stats.TodayClaudeSeconds;
            stats.TodayClaudeSeconds += add; stats.ClaudeSeconds += add;
            int chunk = Growth.ClaudeXpMinutes * 60;
            if (before / chunk != stats.TodayClaudeSeconds / chunk && stats.TodayClaudeSeconds / chunk <= Growth.ClaudeXpPerDay)
                GainXp(Growth.XpClaudeTime, true);
            if (before / 60 != stats.TodayClaudeSeconds / 60) statsDirty = true; // 每满一分钟存一次，不必每 5 秒写盘
        }

        void RollDay()
        {
            string today = Program.Today.ToString("yyyy-MM-dd");
            if (stats.Today == today) return;
            // 把过去那天记进历史，成长手册画最近 7 天
            if (!string.IsNullOrEmpty(stats.Today) && (stats.TodayCompletes > 0 || stats.TodayTools > 0 || stats.TodayPrompts > 0 || stats.TodayClaudeSeconds > 0))
            {
                if (stats.History == null) stats.History = new List<DayStat>();
                string old = stats.Today;
                stats.History.RemoveAll(x => x.Day == old);
                stats.History.Add(new DayStat { Day = old, Completes = stats.TodayCompletes, Tools = stats.TodayTools, Prompts = stats.TodayPrompts, ClaudeSeconds = stats.TodayClaudeSeconds });
                if (stats.History.Count > 400) stats.History.RemoveRange(0, stats.History.Count - 400); // 够画「今年」
            }
            stats.Today = today; stats.TodayCompletes = 0; stats.TodayPats = 0; stats.TodayPlayXp = 0; stats.TodayPrompts = 0; stats.TodayTools = 0; stats.TodayClaudeSeconds = 0;
            statsDirty = true; statsUrgent = true;
        }

        static string AppDisplayName(string app)
        {
            if (app == "antigravity") return "Antigravity";
            if (app == "codex") return "Codex";
            return "Claude";
        }

        static string FormatProject(Session s, bool forList)
        {
            string proj = string.IsNullOrEmpty(s.Project) ? (forList ? "（未知项目）" : "") : s.Project;
            string prefix = s.App == "antigravity" ? "AGY" : s.App == "codex" ? "Codex" : "";
            if (proj == "") return prefix != "" ? "[" + prefix + "]" : "";
            if (proj.StartsWith("[") && proj.IndexOf(']') > 0) return proj; // 兼容旧事件避免双层括号
            if (prefix != "") return "[" + prefix + "·" + proj + "]";
            return forList ? proj : "[" + proj + "]";
        }

        Session TargetSession(string preferredState)
        {
            return sessions.Values
                .Where(x => preferredState == null || x.State == preferredState)
                .OrderByDescending(x => Priority[x.State])
                .ThenByDescending(x => x.Last)
                .FirstOrDefault();
        }

        // 同时有多个会话在忙时，在气泡前标出项目名
        string ProjectTag(Session s)
        {
            int active = sessions.Values.Count(x => (DateTime.Now - x.Last).TotalMinutes < 30);
            if (active <= 1) return "";
            string label = FormatProject(s, false);
            return label != "" ? label + " " : "";
        }

        // 看不到她（隐藏、被全屏挡住、人走开了）时，弹一个系统通知
        DateTime lastNotify = DateTime.MinValue;
        string lastNotifyTitle = "";
        void Notify(string title, string text)
        {
            if (!cfg.SystemNotify || tray == null) return;
            if (IsVisible && Desk.IdleSeconds() < 60) return;
            // 授权请求和对应的通知会接连到达，只弹一次；不同内容（比如紧接着"任务完成"）照常弹
            if (title == lastNotifyTitle && (DateTime.Now - lastNotify).TotalSeconds < 5) return;
            lastNotify = DateTime.Now; lastNotifyTitle = title;
            ShowToast(title, text);
        }

        void ShowToast(string title, string text)
        {
            try { tray.ShowBalloonTip(6000, cfg.PetName + " · " + title, text, WF.ToolTipIcon.None); }
            catch (Exception e) { Program.Log("系统通知失败: " + e.Message); }
        }

        // 连续一起工作的天数
        void MarkActive(DateTime when)
        {
            string day = when.ToString("yyyy-MM-dd");
            if (string.Compare(day, stats.LastActiveDay ?? "", StringComparison.Ordinal) <= 0) return;
            stats.Streak = stats.LastActiveDay == when.AddDays(-1).ToString("yyyy-MM-dd") ? stats.Streak + 1 : 1;
            stats.BestStreak = Math.Max(stats.BestStreak, stats.Streak);
            stats.LastActiveDay = day;
        }

        void Unlock(string id, bool live)
        {
            if (stats.Achievements == null) stats.Achievements = new List<string>();
            if (stats.Achievements.Contains(id)) return;
            var def = Feats.All.FirstOrDefault(x => x.Id == id);
            if (def == null) return;
            stats.Achievements.Add(id);
            statsDirty = true; statsUrgent = true;
            if (!live) return;
            featQueue.Add(def); // 等当前气泡（比如"完成啦"）说完再宣布
            if (handbook != null && handbook.IsVisible) handbook.Refresh();
        }

        readonly List<Feats.Def> featQueue = new List<Feats.Def>();
        readonly Queue<string> announce = new Queue<string>(); // 收藏品等其他要宣布的事

        void AnnounceFeats()
        {
            if (bubbleSticky || DateTime.Now < bubbleUntil) return;
            if (featQueue.Count == 0)
            {
                if (announce.Count > 0) { Overlay("jumping", 1); Fireflies(5); Say(announce.Dequeue(), 1, 6000, true); }
                return;
            }
            Overlay("jumping", 1);
            Say(featQueue.Count == 1
                ? "解锁成就「" + featQueue[0].Name + "」！" + featQueue[0].Desc + "～"
                : "解锁成就" + string.Concat(featQueue.Select(x => "「" + x.Name + "」").ToArray()) + "！去成长手册看看吧～", 1, 5000, true);
            featQueue.Clear();
        }

        void CheckFeats(bool live)
        {
            foreach (var def in Feats.All)
                if (def.Done != null && def.Done(stats)) Unlock(def.Id, live);
        }

        // 晚上第一次互动时，说说今天一起做了什么
        bool MaybeSummary()
        {
            string today = Program.Today.ToString("yyyy-MM-dd");
            if ((Program.TestHour >= 0 ? Program.TestHour : DateTime.Now.Hour) < 18 || stats.SummaryDay == today || (stats.TodayCompletes < 1 && stats.TodayClaudeSeconds < 600)) return false;
            stats.SummaryDay = today; statsDirty = true;
            int streak = stats.CurrentStreak();
            string with = stats.TodayClaudeSeconds >= 60 ? "一起工作了 " + Growth.Duration(stats.TodayClaudeSeconds) : "";
            Say((stats.TodayCompletes > 0
                    ? "今天一起完成了 " + stats.TodayCompletes + " 个任务、调用了 " + stats.TodayTools + " 次工具" + (with != "" ? "，" + with : "")
                    : "今天" + with) +
                (streak >= 2 ? "，已经连续陪你 " + streak + " 天啦" : "") + "，辛苦啦～", 1, 7000, true);
            return true;
        }

        // Claude Code 的通知原文是英文，常见的几句翻成中文
        static string Zh(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return msg;
            var m = System.Text.RegularExpressions.Regex.Match(msg, @"^Claude needs your permission to use (.+?)\.?$");
            if (m.Success) return "要用 " + m.Groups[1].Value + "，需要你点一下允许～";
            if (msg.StartsWith("Claude is waiting for your input")) return "Claude 在等你回复～";
            if (msg.StartsWith("Claude Code needs your attention") || msg.StartsWith("Claude needs your attention")) return "Claude 需要你看一下～";
            if (msg.StartsWith("Claude Code login successful")) return "登录成功～";
            return msg;
        }

        // ------------------------------------------------------------ 关怀：休息、深夜、纪念日

        DateTime activeSince = DateTime.Now, nextBreakNag = DateTime.MinValue, breakNagAt = DateTime.MinValue;
        const int BreakMinutes = 50, BreakAgainMinutes = 25;

        void CheckCare(DateTime t)
        {
            double idle = Desk.IdleSeconds();
            if (idle >= 300) { activeSince = t; return; } // 离开过 5 分钟（含锁屏），算休息过了
            if (!IsVisible || bubbleSticky || t < bubbleUntil || idle > 60 || dragging || throwing) return;
            if (CheckAnniversary()) return;
            if (!cfg.BreakReminder) return;

            // 深夜还在和 Claude 一起忙：一晚只提醒一次
            int h = t.Hour;
            string night = (h < 5 ? t.AddDays(-1) : t).ToString("yyyy-MM-dd");
            if ((h >= 23 || h < 5) && stats.NightCareDay != night && sessions.Values.Any(x => (t - x.Last).TotalMinutes < 10))
            {
                stats.NightCareDay = night; statsDirty = true;
                Overlay("waving", 1);
                Say(h >= 23 ? "已经 " + h + " 点多啦，忙完这个就早点休息吧～" : "都凌晨 " + h + " 点了…做完这个就去睡吧，明天我还在。", 1, 8000, true);
                return;
            }

            // 连续工作太久：最好趁 Claude 在跑长任务时提；一直没这种机会，就再多等 10 分钟直接提
            int breakMin = cfg.BreakMinutes > 0 ? cfg.BreakMinutes : BreakMinutes;
            double mins = (t - activeSince).TotalMinutes;
            if (mins < breakMin || t < nextBreakNag) return;
            var busy = sessions.Values.FirstOrDefault(x => x.State == "running" && x.PromptAt.HasValue && (t - x.PromptAt.Value).TotalMinutes >= 2);
            if (busy == null && mins < breakMin + 10) return;
            nextBreakNag = t.AddMinutes(BreakAgainMinutes);
            breakNagAt = t;
            Overlay("waving", 1);
            string m = "已经连续忙了 " + (int)mins + " 分钟啦，";
            Say(busy != null ? m + "这边正在干活，正好起来走走、喝口水吧～" : m + "起来活动一下、看看远处吧～", 1, 12000, true);
        }

        static readonly int[] Milestones = { 7, 30, 100, 200, 365, 500, 730, 1000, 1095 };

        bool CheckAnniversary()
        {
            DateTime met;
            if (!DateTime.TryParseExact(stats.FirstMet ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out met)) return false;
            int days = (Program.Today - met).Days;
            int m = Milestones.Where(x => x <= days).DefaultIfEmpty(0).Max();
            if (m <= stats.AnniversaryShown) return false;
            stats.AnniversaryShown = m; statsDirty = true;
            if (days - m > 3) return false; // 早就过去的纪念日不补了
            Overlay("jumping", 2);
            if (Growth.Level(stats.Xp) >= Growth.FirefliesLevel) Fireflies(9);
            Say(m % 365 == 0 ? "我们认识整整 " + (m / 365) + " 年啦！谢谢你一直都在～" : "今天是我们认识的第 " + m + " 天！谢谢你一直陪着我～", 1, 7000, true);
            return true;
        }

        void PruneEndedSessions(DateTime now)
        {
            if (endedSessions.Count == 0) return;
            List<string> expired = null;
            foreach (var kv in endedSessions)
            {
                if ((now - kv.Value).TotalHours >= 24)
                {
                    if (expired == null) expired = new List<string>();
                    expired.Add(kv.Key);
                }
            }
            if (expired != null) foreach (var k in expired) endedSessions.Remove(k);
            if (endedSessions.Count > MaxEndedSessions)
            {
                var old = endedSessions.OrderBy(kv => kv.Value).Take(endedSessions.Count - MaxEndedSessions).Select(kv => kv.Key).ToList();
                foreach (var k in old) endedSessions.Remove(k);
            }
        }

        void CheckStale(DateTime t)
        {
            List<string> staleKeys = null;
            foreach (var kv in sessions)
            {
                var s = kv.Value;
                double min = (t - s.Last).TotalMinutes;
                if ((s.State == "failed" && min > 0.33) || (s.State == "review" && min > 20) ||
                    ((s.State == "running" || s.State == "waiting") && min > 60))
                    s.State = "idle";
                if (s.State == "idle" && min >= 24 * 60)
                {
                    if (staleKeys == null) staleKeys = new List<string>();
                    staleKeys.Add(kv.Key);
                }
            }
            if (staleKeys != null) foreach (var k in staleKeys) sessions.Remove(k);
            PruneEndedSessions(t);
            RollDay();
            TrackClaudeTime(t);
            AnnounceFeats();
            CheckCare(t);
            UpdateChip();
            curLevel = Growth.Level(stats.Xp);
            if (gamePoolReleaseAt > 0 && !gameOn && clock.Elapsed.TotalMilliseconds >= gamePoolReleaseAt) ReleaseGamePools();
            foreach (var s in sessions.Values) if (s.Subagents > 0 && (t - s.Last).TotalMinutes > 10) s.Subagents = 0;
            int stuckMin = cfg.StuckMinutes > 0 ? cfg.StuckMinutes : StuckMinutes;
            foreach (var kv in sessions)
            {
                var s = kv.Value;
                if (s.State != "running" || s.StuckWarned || (t - s.Last).TotalMinutes < stuckMin) continue;
                s.StuckWarned = true;
                string msg = ProjectTag(s) + "已经 " + stuckMin + " 分钟没动静了，是在跑很久的命令，还是卡住了？去看看吧～";
                Overlay("waiting", 1);
                Say(msg, 1, 10000, true);
                Notify("是不是卡住了？", msg);
            }
            FlushDirtyStats(false);
        }

        void RefreshDipScale()
        {
            var src = PresentationSource.FromVisual(this);
            if (src != null && src.CompositionTarget != null)
            {
                var m = src.CompositionTarget.TransformFromDevice;
                if (m.M11 > 0) cachedDipScaleX = m.M11;
                if (m.M22 > 0) cachedDipScaleY = m.M22;
            }
        }

        Point CursorDip()
        {
            POINT p;
            GetCursorPos(out p);
            if (cachedDipScaleX <= 0) RefreshDipScale();
            double kx = cachedDipScaleX > 0 ? cachedDipScaleX : 1;
            double ky = cachedDipScaleY > 0 ? cachedDipScaleY : kx;
            return new Point(p.X * kx, p.Y * ky);
        }

        static int StepLook(int cur, int target, int maxStep)
        {
            int diff = (target - cur + 16) % 16;
            if (diff > 8) diff -= 16;
            if (Math.Abs(diff) <= maxStep) return target;
            return (cur + Math.Sign(diff) * maxStep + 16) % 16;
        }

        void UpdateLook(DateTime t, string baseState)
        {
            if (!cfg.LookAtCursor || dragging || walking || baseState != "idle")
            {
                looking = false; lookIdx = -1;
                return;
            }
            Point c = CursorDip();
            if ((c - lastCursor).Length > 2) { lastCursor = c; lastCursorMove = t; }
            double fx0 = Left + Width / 2, fy0 = Top + BubbleArea + spriteH * 0.32;
            double dx = c.X - fx0, dy = c.Y - fy0, dist = Math.Sqrt(dx * dx + dy * dy);
            if ((t - lastCursorMove).TotalSeconds > 3 || dist < spriteW * 0.4 || dist > 1100 || sprite.IsMouseOver)
            {
                // 鼠标移出或静止超时：先快速沿圆周最短路径步进回正（0），再切回 idle
                if (looking && lookIdx > 0)
                {
                    lookIdx = StepLook(lookIdx, 0, 2);
                    looking = true;
                }
                else { looking = false; lookIdx = -1; }
                return;
            }
            double ang = (Math.Atan2(dx, -dy) * 180 / Math.PI + 360) % 360;   // 0=上，90=右，顺时针
            int targetIdx = (int)Math.Round(ang / 22.5) % 16;
            // 轻微滞回，避免在两个方向之间抖动
            if (lookIdx >= 0 && lookIdx != targetIdx)
            {
                double center = lookIdx * 22.5, diff = Math.Abs(((ang - center) + 540) % 360 - 180);
                if (diff < 14) targetIdx = lookIdx;
            }
            if (lookIdx < 0) lookIdx = StepLook(0, targetIdx, 2);
            else
            {
                int ringDiff = (targetIdx - lookIdx + 16) % 16;
                if (ringDiff > 8) ringDiff -= 16;
                lookIdx = StepLook(lookIdx, targetIdx, Math.Abs(ringDiff) >= 4 ? 2 : 1);
            }
            looking = true;
        }

        void UpdateWander(DateTime t, double dt, string baseState)
        {
            bool free = dodging || ballOn;
            bool allowed = free ? !dragging && !throwing && !perched
                : cfg.Wander && curLevel >= Growth.WanderLevel && !dragging && !throwing && !perched && baseState == "idle" && !overlay.HasValue && !gameOn;
            if (walking)
            {
                if (!allowed) { walking = false; dodging = false; SavePos(); return; }
                double step = 70 * dt / 1000 * Math.Max(scale, 0.6) / 0.7 * (free ? 3.2 : 1);
                double d = walkTarget - Left;
                if (Math.Abs(d) <= step) { Left = walkTarget; walking = false; dodging = false; if (!ballOn) SavePos(); nextWander = t.AddSeconds(25 + rnd.Next(40)); }
                else Left += Math.Sign(d) * step;
                return;
            }
            if (!allowed || looking || t < nextWander) return;
            var wa = MyWorkArea();
            double minX = wa.Left - (Width - spriteW) / 2, maxX = wa.Right - Width + (Width - spriteW) / 2;
            double dist = (120 + rnd.Next(220)) * (rnd.Next(2) == 0 ? -1 : 1);
            walkTarget = Math.Max(minX, Math.Min(maxX, Left + dist));
            if (Math.Abs(walkTarget - Left) < 30) { nextWander = t.AddSeconds(20); return; }
            walking = true;
        }

        // ------------------------------------------------------------ 鼠标

        void OnDown(object sender, MouseButtonEventArgs e)
        {
            pressed = true; dragging = false;
            dragTrail.Clear(); throwing = false; throwGrounded = false; perchReturning = false;
            pressCursor = CursorDip();
            pressWin = new Point(Left, Top);
            dragPrevX = pressCursor.X;
            sprite.CaptureMouse();
            e.Handled = true;
        }

        void OnMove(object sender, MouseEventArgs e)
        {
            if (!pressed) return;
            Point c = CursorDip();
            if (!dragging && (c - pressCursor).Length > 4) { dragging = true; walking = false; }
            if (!dragging) return;
            Left = pressWin.X + c.X - pressCursor.X;
            Top = pressWin.Y + c.Y - pressCursor.Y;
            if (c.X - dragPrevX > 1.5) { dragDir = 1; dragDirAt = DateTime.Now; }
            else if (c.X - dragPrevX < -1.5) { dragDir = -1; dragDirAt = DateTime.Now; }
            dragPrevX = c.X;
            dragTrail.Enqueue(new KeyValuePair<double, Point>(clock.Elapsed.TotalMilliseconds, new Point(Left, Top)));
            while (dragTrail.Count > 8) dragTrail.Dequeue();
        }

        void OnUp(object sender, MouseButtonEventArgs e)
        {
            if (!pressed) return;
            pressed = false;
            sprite.ReleaseMouseCapture();
            if (dragging)
            {
                dragging = false; dragDir = 0;
                if (perched) { perchSkip = perchWnd; perched = false; } // 从窗口上拖下来：不再坐这个窗口
                if (gameOn || !TryThrow()) SavePos(); // 小游戏里拖着她接萤火，松手不甩出去
            }
            else OnClick();
            e.Handled = true;
        }

        void OnEnter(object sender, MouseEventArgs e)
        {
            if (pressed || DateTime.Now < hoverCooldown) return;
            hoverCooldown = DateTime.Now.AddSeconds(6);
            string b = BaseState();
            if ((b == "idle" || b == "review") && !overlay.HasValue) Overlay("jumping", 1);
            if (!bubbleSticky && DateTime.Now >= bubbleUntil) Say(StatusLine(), 0, 2500, true); // 每日总结只在点她时说，悬停不抢
        }

        void OnClick()
        {
            string b = BaseState();
            if (b == "review" || b == "waiting")
            {
                Session target = TargetSession(b) ?? TargetSession(null);
                string app = target != null ? target.App : "";
                string proj = target != null ? target.Project : "";
                string appName = AppDisplayName(app);
                int r = Desk.FocusNotFound;
                try { r = Desk.FocusApp(app, proj); } catch (Exception e) { Program.Log("切换到 " + appName + " 失败: " + e.Message); }
                bool jumped = r == Desk.FocusOk;
                if (b == "review") foreach (var s in sessions.Values) if (s.State == "review") s.State = "idle";
                Overlay("waving", 1);
                bubbleSticky = false; // 你已经点过来了，"需要你确认"的常驻气泡可以收起
                if (r == Desk.FocusFlashed) Say("任务栏里闪的那个就是 " + appName + "，点它过去吧～", 1, 4000, true);
                else if (b == "review") Say(jumped ? "带你回去看看～" : "嗯，交给你检查啦～", 1, 2500, true);
                else Say(jumped ? "就在这里，等你确认～" : "那边在等你确认哦～", 1, 2500, true);
                return;
            }
            if ((DateTime.Now - breakNagAt).TotalSeconds < 60) // 刚提醒过休息，点她表示"知道啦"
            {
                breakNagAt = DateTime.MinValue; activeSince = DateTime.Now;
                Overlay("waving", 1);
                Say("去吧～这边有我盯着。", 1, 3000, true);
                return;
            }
            if (CheckPoke()) return;
            stats.Pats++;
            if (stats.TodayPats < Growth.PatsPerDay) { stats.TodayPats++; GainXp(Growth.XpPat, true); }
            statsDirty = true;
            TriggerSquash(1.12, 0.88, 200);
            Overlay("jumping", 1);
            if (!MaybeSummary()) Say(MyLine("摸头", Growth.RandomLine(curLevel, rnd)), 1, 3000, true);
            CheckFeats(true);
        }

        // ------------------------------------------------------------ 气泡

        void Say(string text, int importance, int ms) { Say(text, importance, ms, false); }

        // importance：0 工具动态，1 一般，2 需要注意；force 为用户主动交互
        void Say(string text, int importance, int ms, bool force)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (!force)
            {
                if (cfg.Bubbles == "off") return;
                if (cfg.Bubbles == "brief" && importance < 1) return;
            }
            if (bubbleSticky && ms > 0 && importance < 2) return; // 等待确认的提示不被普通消息覆盖
            bubbleText.Text = text;
            bubbleSticky = ms <= 0;
            bubbleUntil = DateTime.Now.AddMilliseconds(Math.Max(ms, 0));
        }

        string StatusLine()
        {
            long into, need;
            int lv = Growth.Level(stats.Xp, out into, out need);
            return "Lv." + lv + "「" + Growth.Title(lv) + "」 " + into + "/" + need + " XP";
        }

        string Greeting()
        {
            int h = DateTime.Now.Hour;
            if (h < 6) return "这么晚还在努力呀…我陪着你。";
            if (h < 11) return "早上好！今天也一起加油吧～";
            if (h < 14) return "中午好～记得吃饭哦。";
            if (h < 18) return "下午好，我们继续吧！";
            return "晚上好～今天辛苦啦。";
        }

        static string ToolText(string tool, string detail)
        {
            string d = string.IsNullOrEmpty(detail) ? "" : detail;
            switch (tool)
            {
                case "Bash": case "PowerShell": return d == "" ? "执行命令中…" : "执行：" + d;
                case "Read": return "阅读 " + d;
                case "Edit": case "MultiEdit": return "修改 " + d;
                case "Write": return "写入 " + d;
                case "NotebookEdit": return "编辑笔记本 " + d;
                case "Grep": case "Glob": return "搜索 " + d;
                case "WebFetch": return "浏览 " + d;
                case "WebSearch": return "上网查查：" + d;
                case "Task": case "Agent": return "派出小帮手：" + d;
                case "TodoWrite": return "整理一下待办清单～";
            }
            if (tool.StartsWith("mcp__")) { var parts = tool.Split(new[] { "__" }, StringSplitOptions.None); return "调用 " + parts[parts.Length - 1]; }
            return "使用 " + tool + (d == "" ? "" : "：" + d);
        }

        // ------------------------------------------------------------ 事件

        void StartEventWatcher()
        {
            try
            {
                Directory.CreateDirectory(Program.DataDir);
                eventsWatcher = new FileSystemWatcher(Program.DataDir, "events.jsonl")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false
                };
                FileSystemEventHandler onEv = (s, e) => TriggerEventPoll();
                RenamedEventHandler onRen = (s, e) => TriggerEventPoll();
                eventsWatcher.Changed += onEv;
                eventsWatcher.Created += onEv;
                eventsWatcher.Renamed += onRen;
                eventsWatcher.EnableRaisingEvents = true;
            }
            catch (Exception e) { Program.Log("启动事件监听失败: " + e.Message); }
        }

        void TriggerEventPoll()
        {
            if (Interlocked.Exchange(ref eventWatchPending, 1) != 0) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    Interlocked.Exchange(ref eventWatchPending, 0);
                    PollEvents();
                }));
            }
            catch { Interlocked.Exchange(ref eventWatchPending, 0); }
        }

        void PollEvents()
        {
            try
            {
                if (!File.Exists(processingFile))
                {
                    if (!File.Exists(eventsFile) || new FileInfo(eventsFile).Length == 0) return;
                    File.Move(eventsFile, processingFile); // hook 之后会自动新建 events.jsonl
                }
                string text = File.ReadAllText(processingFile, Encoding.UTF8);
                long nowMs = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                var batch = new List<Dictionary<string, object>>();
                foreach (var line in text.Split('\n'))
                {
                    if (line.Trim().Length == 0) continue;
                    var d = Json.Parse(line); // 半行（裁剪时留下的）解析失败会得到 null
                    if (d != null) batch.Add(d);
                }
                // 异步 hook 写入顺序不一定等于发生顺序，按事件时间排一下（OrderBy 是稳定排序）
                foreach (var d in batch.OrderBy(x => Json.Num(x, "ts")))
                {
                    long ts = Json.Num(d, "ts");
                    Apply(d, ts, nowMs - ts < 10000);
                }
                FlushDirtyStats(false);
                try { File.Delete(processingFile); } catch { }
            }
            catch (IOException) { /* 文件正被 hook 占用，下次再读 */ }
            catch (Exception e) { Program.Log("读取事件失败: " + e); }
        }

        void Apply(Dictionary<string, object> d, long ts, bool live)
        {
            string ev = Json.Str(d, "ev"), sid = Json.Str(d, "sid"), tool = Json.Str(d, "tool"), detail = Json.Str(d, "detail");
            DateTime when = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ts).ToLocalTime();
            if (ev == "SessionStart") endedSessions.Remove(sid);
            bool ended = endedSessions.ContainsKey(sid);
            Session s;
            if (!sessions.TryGetValue(sid, out s)) { s = new Session { Last = when }; if (!ended) sessions[sid] = s; }
            if (when > s.Last) s.Last = when;
            // 异步 hook 可能晚到：比这个会话已处理过的事件更早的，只记统计和经验，不改状态、不说话
            bool fresh = !ended && ts >= s.StateTs;
            if (fresh) s.StateTs = ts;
            bool recent = fresh && (DateTime.Now - when).TotalMinutes < 60;
            bool talk = live && fresh;
            RollDay();
            bool today = when.ToString("yyyy-MM-dd") == stats.Today;
            if (Json.Str(d, "cwd") != "") s.Project = Json.Str(d, "cwd");
            if (Json.Str(d, "app") != "") s.App = Json.Str(d, "app").ToLowerInvariant();
            if (Json.Str(d, "tp") != "") s.Transcript = Json.Str(d, "tp");
            if (fresh) s.StuckWarned = false;

            switch (ev)
            {
                case "SessionStart":
                {
                    string src = Json.Str(d, "source");
                    if (src == "startup") stats.Sessions++;
                    if (fresh && (src == "compact" || src == "clear")) { s.CtxTokens = 0; s.CtxLimit = 0; s.CtxWarned = false; s.CtxGen++; }
                    if (recent) s.State = "idle";
                    if (talk && src != "compact")
                    {
                        Overlay("waving", 2);
                        Say(src == "resume" ? "欢迎回来，我们继续吧。" : src == "clear" ? "好，从头开始～" : Greeting(), 1, 3500);
                    }
                    break;
                }
                case "UserPromptSubmit":
                    stats.Prompts++;
                    if (today) stats.TodayPrompts++;
                    MarkActive(when);
                    if (recent) s.State = "running";
                    if (fresh) s.PromptAt = when;
                    if (fresh) { s.Files.Clear(); s.Commands = 0; s.Subagents = 0; }
                    GainXp(Growth.XpPrompt, live);
                    if (talk) Say("收到～让我想想…", 1, 2500);
                    break;
                case "PreToolUse":
                    if (recent) s.State = "running";
                    if (talk) Say(ToolText(tool, detail), 0, 3000);
                    if (talk) Beat();
                    break;
                case "PostToolUse":
                    stats.Tools++;
                    if (today) stats.TodayTools++;
                    CountWork(s, tool, detail);
                    if (recent) s.State = "running";
                    GainXp(Growth.XpTool, live);
                    if (talk && Json.Str(d, "kind") != "") ToolResult(Json.Str(d, "kind"), Json.Num(d, "fail") != 0);
                    break;
                case "PostToolUseFailure":
                    stats.Tools++;
                    if (today) stats.TodayTools++;
                    CountWork(s, tool, detail);
                    if (recent) s.State = "running";
                    if (talk && Json.Str(d, "kind") != "") ToolResult(Json.Str(d, "kind"), true);
                    else if (talk && DateTime.Now > failOverlayCooldown)
                    {
                        failOverlayCooldown = DateTime.Now.AddSeconds(10);
                        Overlay("failed", 1);
                        Say(tool + " 好像出错了…我再想想。", 1, 3000);
                    }
                    break;
                case "PermissionRequest":
                    if (recent) s.State = "waiting";
                    if (talk)
                    {
                        Overlay("waving", 1);
                        Say(ProjectTag(s) + "需要你确认：" + ToolText(tool, detail), 2, 0);
                        Chime();
                        Notify("需要你确认", ProjectTag(s) + ToolText(tool, detail));
                    }
                    break;
                case "Notification":
                {
                    string nt = Json.Str(d, "ntype");
                    if (nt == "permission_prompt" || nt == "elicitation_dialog")
                    {
                        if (recent) s.State = "waiting";
                        string text = ProjectTag(s) + (Json.Str(d, "msg") == "" ? "需要你确认一下～" : Zh(Json.Str(d, "msg")));
                        if (talk && !bubbleSticky) Say(text, 2, 0);
                        if (talk) Notify("需要你确认", text);
                        if (talk) Chime();
                    }
                    else if (nt == "idle_prompt")
                    {
                        if (recent && s.State == "idle") s.State = "review";
                    }
                    else if (talk) Say(ProjectTag(s) + Zh(Json.Str(d, "msg")), 1, 3500);
                    break;
                }
                case "SubagentStart":
                    if (recent) { s.State = "running"; s.Subagents = Math.Min(s.Subagents + 1, 9); }
                    break;
                case "SubagentStop":
                    if (s.Subagents > 0) s.Subagents--;
                    GainXp(Growth.XpSubagent, live);
                    break;
                case "PreCompact":
                    if (recent) s.State = "running";
                    if (talk) Say("整理一下记忆…", 1, 3000);
                    break;
                case "Stop":
                {
                    stats.Completes++;
                    if (today) stats.TodayCompletes++;
                    MarkActive(when);
                    if (when.Hour < 5) Unlock("night_owl", live);
                    else if (when.Hour >= 5 && when.Hour < 8) Unlock("early_bird", live);
                    if (recent) s.State = "review";
                    if (recent && s.Transcript != "") RefreshCtx(s, talk);
                    var span = TimeSpan.Zero;
                    if (fresh && s.PromptAt.HasValue && when > s.PromptAt.Value)
                    {
                        span = when - s.PromptAt.Value;
                        if (span.TotalMinutes >= 30) Unlock("marathon", live);
                    }
                    string took = fresh ? WorkSummary(s, span) : "";
                    if (fresh) { s.PromptAt = null; s.Subagents = 0; }
                    if (talk)
                    {
                        Overlay("jumping", 1);
                        string[] done = { "完成啦！来看看吧～", "做好了，要检查一下吗？", "搞定～等你验收哦。" };
                        string doneText = ProjectTag(s) + MyLine("完成", done[rnd.Next(done.Length)]) + took;
                        Say(doneText + "  +" + Growth.XpComplete + " XP", 1, 5000);
                        Notify("任务完成", doneText);
                        if (Growth.Level(stats.Xp) >= Growth.FirefliesLevel) Fireflies(7);
                        if (Growth.Level(stats.Xp) >= Growth.TreasureLevel && rnd.NextDouble() < Treasures.Chance(span)) GiveTreasure();
                    }
                    GainXp(Growth.XpComplete, live);
                    statsUrgent = true;
                    break;
                }
                case "StopFailure":
                    stats.Failures++;
                    if (recent) s.State = "failed";
                    s.Subagents = 0;
                    if (talk)
                    {
                        string err = Json.Str(d, "error");
                        Say(ProjectTag(s) + "呜…请求失败了" + (err == "" ? "。" : "：" + err), 2, 6000);
                        Notify("请求失败", ProjectTag(s) + (err == "" ? "请求失败了" : err));
                    }
                    break;
                case "SessionEnd":
                    sessions.Remove(sid);
                    endedSessions[sid] = DateTime.Now;
                    PruneEndedSessions(DateTime.Now);
                    if (talk) { Overlay("waving", 1); Say("下次见～", 1, 2500); }
                    break;
            }
            statsDirty = true;
            CheckFeats(live);
        }

        // 记下这一轮改了哪些文件、跑了几条命令，完成时报给你
        static void CountWork(Session s, string tool, string detail)
        {
            if (!s.PromptAt.HasValue) return; // 这一轮结束后才晚到的异步事件
            if ((tool == "Edit" || tool == "Write" || tool == "MultiEdit" || tool == "NotebookEdit") && detail != "") s.Files.Add(detail);
            else if (tool == "Bash" || tool == "PowerShell") s.Commands++;
        }

        // 「（用了 3 分 20 秒 · 改了 4 个文件 · 跑了 6 条命令）」
        static string WorkSummary(Session s, TimeSpan span)
        {
            var parts = new List<string>();
            if (span.TotalSeconds >= 3) parts.Add("用了 " + Elapsed(span));
            if (s.Files.Count > 0) parts.Add("改了 " + s.Files.Count + " 个文件");
            if (s.Commands > 0) parts.Add("跑了 " + s.Commands + " 条命令");
            s.Files.Clear(); s.Commands = 0;
            return parts.Count == 0 ? "" : "（" + string.Join(" · ", parts.ToArray()) + "）";
        }

        // 等你确认时轻响一声（右键「提醒与声音」里开启）
        DateTime lastChime = DateTime.MinValue;
        void Chime()
        {
            if (!cfg.Sound || (DateTime.Now - lastChime).TotalSeconds < 5) return;
            lastChime = DateTime.Now;
            try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
        }

        // Lv.12 收藏品：完成任务时抽到一件，等当前气泡说完再宣布
        void GiveTreasure()
        {
            var t = Treasures.Roll(rnd);
            if (stats.Treasures == null) stats.Treasures = new Dictionary<string, int>();
            int n;
            stats.Treasures.TryGetValue(t.Id, out n);
            stats.Treasures[t.Id] = n + 1;
            statsDirty = true; statsUrgent = true;
            string rare = t.Rarity > 0 ? "（" + Treasures.RarityNames[t.Rarity] + "！）" : "";
            announce.Enqueue(n == 0 ? "送你一件新收藏「" + t.Name + "」" + rare + t.Desc : "又收到一个「" + t.Name + "」，已经有 " + (n + 1) + " 个啦～");
            if (handbook != null && handbook.IsVisible) handbook.Refresh();
        }

        static string Elapsed(TimeSpan t)
        {
            if (t.TotalHours >= 1) return (int)t.TotalHours + " 小时 " + t.Minutes + " 分";
            if (t.TotalMinutes >= 1) return (int)t.TotalMinutes + " 分 " + t.Seconds + " 秒";
            return (int)t.TotalSeconds + " 秒";
        }

        void GainXp(int amount, bool live)
        {
            int before = curLevel;
            stats.Xp += amount;
            int after = Growth.Level(stats.Xp);
            curLevel = after;
            statsDirty = true;
            if (after > before) statsUrgent = true;
            UpdateBadge();
            if (after > before && live)
            {
                Overlay("jumping", 2);
                Overlay("waving", 2);
                string unlock = Growth.Unlock(after);
                Say("升级啦！Lv." + after + "「" + Growth.Title(after) + "」" + (unlock != null ? "\n" + unlock : ""), 2, 6000);
                Fireflies(12);
            }
        }

        void UpdateBadge()
        {
            long into, need;
            int lv = Growth.Level(stats.Xp, out into, out need);
            curLevel = lv;
            var br = Growth.TierBrush(lv);
            badgeText.Text = "Lv." + lv;
            if (badgeText.Foreground != br) badgeText.Foreground = br;
            if (badgeBar.Fill != br) badgeBar.Fill = br;
            badgeBar.Width = 40.0 * into / need;
        }

        void SaveStats()
        {
            if (!statsDirty) return;
            statsDirty = false;
            statsUrgent = false;
            lastStatsSave = DateTime.UtcNow;
            Json.Save(statsFile, stats);
        }

        void FlushDirtyStats(bool force)
        {
            if (!statsDirty) return;
            if (force || statsUrgent || (DateTime.UtcNow - lastStatsSave).TotalSeconds >= StatsFlushSeconds)
                SaveStats();
        }

        // ------------------------------------------------------------ 特效

        static readonly Brush[] GlowSteps = Steps(MakeGlow);
        static Brush MakeGlow(double a)
        {
            var b = new RadialGradientBrush();
            b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xD8), a), 0));
            b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0xE0, 0xD8, 0xFF, 0x7A), a), 0.35));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x9A, 0xF5, 0x6A), 1));
            return b;
        }

        // 飞出去的萤火与特效粒子：完全由 30fps Tick 纯数学插值驱动（无 DoubleAnimation 时钟，不用 Opacity 动画）
        class Spark
        {
            public FrameworkElement E;
            public Brush[] Steps;
            public double Start, Dur;
            public double X0, Y0, X1, Y1;
            public bool EaseOutX, EaseOutY;
            public double SwayAmp, SwayFreq, SwayPhase;
            public double Gravity;
        }
        readonly List<Spark> sparks = new List<Spark>();

        void UpdateSparks()
        {
            if (sparks.Count == 0) return;
            double now = clock.Elapsed.TotalMilliseconds;
            for (int i = sparks.Count - 1; i >= 0; i--)
            {
                var sp = sparks[i];
                double p = (now - sp.Start) / sp.Dur;
                if (p >= 1) { fx.Children.Remove(sp.E); sparks.RemoveAt(i); continue; }
                if (p <= 0)
                {
                    if (sp.E.Visibility != Visibility.Hidden) sp.E.Visibility = Visibility.Hidden;
                    continue;
                }
                double tx = sp.EaseOutX ? 1.0 - (1.0 - p) * (1.0 - p) : p;
                double ty = sp.EaseOutY ? 1.0 - (1.0 - p) * (1.0 - p) : p;
                double x = sp.X0 + (sp.X1 - sp.X0) * tx;
                if (sp.SwayAmp != 0) x += Math.Sin(p * sp.SwayFreq + sp.SwayPhase) * sp.SwayAmp;
                double y = sp.Y0 + (sp.Y1 - sp.Y0) * ty + sp.Gravity * p * p;
                Canvas.SetLeft(sp.E, x);
                Canvas.SetTop(sp.E, y);

                double a = p < 0.25 ? p / 0.25 : p < 0.55 ? 1 - 0.3 * (p - 0.25) / 0.3 : 0.7 * (1 - (p - 0.55) / 0.45);
                Brush b = Step(sp.Steps ?? GlowSteps, a);
                var sh = sp.E as Shape;
                if (sh != null) { if (sh.Fill != b) sh.Fill = b; }
                else { var tb = (TextBlock)sp.E; if (tb.Foreground != b) tb.Foreground = b; }
                var vis = a > 0 ? Visibility.Visible : Visibility.Hidden;
                if (sp.E.Visibility != vis) sp.E.Visibility = vis;
            }
        }

        void Fireflies(int n)
        {
            double now = clock.Elapsed.TotalMilliseconds;
            double k = Math.Max(scale, 0.6);
            for (int i = 0; i < n; i++)
            {
                double size = 9 * k;
                var e = new Ellipse { Width = size, Height = size, Fill = GlowSteps[0], Visibility = Visibility.Hidden, IsHitTestVisible = false };
                double x0 = spriteW * (0.15 + 0.7 * rnd.NextDouble()), y0 = spriteH * (0.45 + 0.45 * rnd.NextDouble());
                double x1 = x0 + (rnd.NextDouble() - 0.5) * 50 * scale;
                double y1 = y0 - spriteH * (0.45 + 0.35 * rnd.NextDouble());
                Canvas.SetLeft(e, x0); Canvas.SetTop(e, y0);
                fx.Children.Add(e);
                sparks.Add(new Spark
                {
                    E = e,
                    Start = now + i * 110,
                    Dur = 1500 + rnd.Next(900),
                    X0 = x0, Y0 = y0, X1 = x1, Y1 = y1,
                    EaseOutX = false, EaseOutY = true,
                    SwayAmp = 4 * k, SwayFreq = 2 * Math.PI, SwayPhase = rnd.NextDouble() * 2 * Math.PI,
                });
            }
        }

        // ------------------------------------------------------------ 打节拍、测试结果、离开打盹、节日

        static readonly FontFamily SymbolFont = new FontFamily("Segoe UI Symbol");
        static Brush[] GlowOf(Color c)
        {
            return Steps(a =>
            {
                var b = new RadialGradientBrush();
                b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0xFF, (byte)((c.R + 255) / 2), (byte)((c.G + 255) / 2), (byte)((c.B + 255) / 2)), a), 0));
                b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0xE8, c.R, c.G, c.B), a), 0.4));
                b.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1));
                return b;
            });
        }
        static readonly Brush[] GlowGold = GlowOf(Color.FromRgb(0xFF, 0xC8, 0x3A)), GlowRed = GlowOf(Color.FromRgb(0xFF, 0x4D, 0x4D)),
            GlowPink = GlowOf(Color.FromRgb(0xFF, 0x6F, 0xB0)), GlowBlue = GlowOf(Color.FromRgb(0x4F, 0xB6, 0xFF)),
            GlowPurple = GlowOf(Color.FromRgb(0xA8, 0x6B, 0xFF)), GlowOrange = GlowOf(Color.FromRgb(0xFF, 0x8C, 0x2E)),
            GlowGreen = GlowOf(Color.FromRgb(0x5C, 0xD6, 0x5C));
        static readonly Brush[][] Colorful = { GlowRed, GlowGold, GlowPink, GlowBlue, GlowPurple, GlowGreen };
        static readonly Brush[] HeartInk = SolidSteps(Color.FromRgb(0xFF, 0x5E, 0x9C)), SnowInk = SolidSteps(Color.FromRgb(0x8E, 0xC8, 0xF2)),
            ZInk = SolidSteps(Color.FromRgb(0x6F, 0x8F, 0xBF));

        static Ellipse Dot(double size) { return new Ellipse { Width = size, Height = size }; }
        static TextBlock Glyph(string text, double size) { return new TextBlock { Text = text, FontSize = size, FontWeight = FontWeights.Bold, FontFamily = SymbolFont }; }

        // 一个从 (x0,y0) 飘到 (x1,y1) 的小东西；完全由 30fps UpdateSparks 驱动（无 DoubleAnimation，不用 Opacity）
        void Particle(FrameworkElement e, Brush[] steps, double x0, double y0, double x1, double y1, double dur, double delay, bool easeOut, double swayAmp = 0, double gravity = 0)
        {
            e.IsHitTestVisible = false;
            e.Visibility = Visibility.Hidden;
            Canvas.SetLeft(e, x0); Canvas.SetTop(e, y0);
            fx.Children.Add(e);
            sparks.Add(new Spark
            {
                E = e,
                Steps = steps,
                Start = clock.Elapsed.TotalMilliseconds + delay,
                Dur = dur,
                X0 = x0, Y0 = y0, X1 = x1, Y1 = y1,
                EaseOutX = easeOut, EaseOutY = easeOut,
                SwayAmp = swayAmp, SwayFreq = 2.5 * Math.PI, SwayPhase = rnd.NextDouble() * 2 * Math.PI,
                Gravity = gravity,
            });
        }

        void Firework(double x, double y, Brush[] steps, int n, double delay)
        {
            double k = Math.Max(scale, 0.6);
            for (int i = 0; i < n; i++)
            {
                double ang = 2 * Math.PI * i / n + rnd.NextDouble() * 0.3, r = (36 + rnd.Next(16)) * k;
                Particle(Dot(7 * k), steps, x, y, x + Math.Cos(ang) * r, y + Math.Sin(ang) * r, 900 + rnd.Next(300), delay, true, 0, 16 * k);
            }
        }

        void FireworkShow()
        {
            for (int j = 0; j < 3; j++)
                Firework(spriteW * (0.2 + 0.6 * rnd.NextDouble()), spriteH * (0.05 + 0.25 * rnd.NextDouble()), Colorful[rnd.Next(Colorful.Length)], 12, j * 380);
        }

        void Confetti(int n)
        {
            double k = Math.Max(scale, 0.6), x0 = spriteW * 0.5, y0 = spriteH * 0.5;
            for (int i = 0; i < n; i++)
                Particle(Dot(7 * k), Colorful[i % Colorful.Length], x0, y0, x0 + (rnd.NextDouble() - 0.5) * spriteW * 0.9, y0 - spriteH * (0.3 + 0.4 * rnd.NextDouble()), 1000 + rnd.Next(400), i * 30, true, 6 * k, 24 * k);
        }

        // 跟着工具调用打节拍：工作动作立刻换到下一帧，手边蹦出一颗小光点
        double lastBeat;
        void Beat()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (now - lastBeat < 150 || !IsVisible) return;
            lastBeat = now;
            Anim a;
            if (!overlay.HasValue && !dragging && !walking && Anims.TryGetValue(curAnim, out a) && frameIdx < a.Dur.Length)
                frameElapsed = Math.Max(frameElapsed, curFrameDur > 0 ? curFrameDur : a.Dur[frameIdx]);
            double k = Math.Max(scale, 0.6), x = spriteW * (0.35 + 0.3 * rnd.NextDouble()), y = spriteH * 0.58;
            Particle(Dot(6 * k), GlowGold, x, y, x + (rnd.NextDouble() - 0.5) * 24 * k, y - 26 * k, 600, 0, true);
        }

        // 测试/编译命令跑完：通过就撒彩色萤火，没过就着急一下
        DateTime passCooldown = DateTime.MinValue;
        void ToolResult(string kind, bool fail)
        {
            string what = kind == "test" ? "测试" : "编译";
            if (fail)
            {
                if (DateTime.Now < failOverlayCooldown) return;
                failOverlayCooldown = DateTime.Now.AddSeconds(10);
                Overlay("failed", 1);
                Say(what + "没过…别急，一起看看哪里不对。", 1, 3500);
                return;
            }
            if (DateTime.Now < passCooldown) return;
            passCooldown = DateTime.Now.AddSeconds(20);
            Overlay("jumping", 1);
            Confetti(14);
            Say(kind == "test" ? "测试全过啦！" : "编译通过～", 1, 3000);
        }

        // 你离开 5 分钟以上：她打盹冒 Zzz；你一回来就招手，告诉你离开了多久、这段时间 Claude 完成了几个任务
        const int AwaySeconds = 300;
        bool away;
        DateTime awaySince;
        long awayCompletes;
        void UpdateAway(double idle)
        {
            DateTime now = DateTime.Now;
            if (!away)
            {
                if (idle >= AwaySeconds) { away = true; awaySince = now.AddSeconds(-idle); awayCompletes = stats.Completes; }
                return;
            }
            if (idle >= 3) return;
            away = false;
            if (!IsVisible || bubbleSticky) return; // 正在等你确认的那条更要紧
            long sec = (long)(now - awaySince).TotalSeconds, done = stats.Completes - awayCompletes;
            Overlay("waving", 2);
            Say("回来啦～你离开了 " + Growth.Duration(sec) + (done > 0 ? "，这段时间一共完成了 " + done + " 个任务" : "") + "。", 1, 5000, true);
        }

        string festDay, festKind, festGreet;
        void CheckFestival(double idle)
        {
            string today = Program.Today.ToString("yyyy-MM-dd");
            if (today != festDay)
            {
                festDay = today; festKind = null; festGreet = null;
                if (cfg.Festive) Festival.Find(Program.Today, cfg.Birthday, out festKind, out festGreet);
                nextAmbient = 0;
            }
            if (festKind == null || stats.FestivalDay == today || !IsVisible || idle > 60 || bubbleSticky || DateTime.Now < bubbleUntil || dragging) return;
            stats.FestivalDay = today;
            statsDirty = true;
            SaveStats();
            Overlay("waving", 2);
            FireworkShow();
            Say(festGreet, 1, 6000, true);
        }

        // 每帧看一眼：打盹时冒 Zzz，节日里飘雪、飘爱心、放烟花
        double nextAmbient;
        int zCount;
        void UpdateAmbient(string baseState)
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (now < nextAmbient || dragging || throwing) return;
            double k = Math.Max(scale, 0.6), W = spriteW, H = spriteH;
            if (away && baseState == "idle" && !walking)
            {
                int z = zCount++ % 3;
                Particle(Glyph(z == 2 ? "Z" : "z", (10 + 4 * z) * k), ZInk, W * 0.6, H * 0.3, W * 0.6 + 26 * k, H * 0.3 - 44 * k, 2600, 0, true);
                nextAmbient = now + (z == 2 ? 2600 : 900);
                return;
            }
            nextAmbient = now + 1000;
            if (festKind == null) return;
            double x = W * rnd.NextDouble();
            switch (festKind)
            {
                case "snow":
                    Particle(Glyph("❄", (9 + rnd.Next(6)) * k), SnowInk, x, -0.2 * H, x + (rnd.NextDouble() - 0.5) * 30 * k, 0.95 * H, 4000 + rnd.Next(1500), 0, false, 12 * k);
                    nextAmbient = now + 700;
                    break;
                case "hearts":
                    x = W * (0.3 + 0.4 * rnd.NextDouble());
                    Particle(Glyph("♥", (12 + rnd.Next(6)) * k), HeartInk, x, 0.45 * H, x + (rnd.NextDouble() - 0.5) * 40 * k, -0.2 * H, 2400, 0, true, 5 * k);
                    nextAmbient = now + 2500;
                    break;
                case "lanterns":
                case "moon":
                    Particle(Dot((10 + rnd.Next(5)) * k), festKind == "moon" ? GlowGold : (rnd.Next(2) == 0 ? GlowOrange : GlowRed), x, 0.85 * H, x + (rnd.NextDouble() - 0.5) * 30 * k, -0.2 * H, 4200, 0, false, 4 * k);
                    nextAmbient = now + 2200;
                    break;
                case "spooky":
                    Particle(Dot(8 * k), rnd.Next(2) == 0 ? GlowPurple : GlowOrange, x, 0.7 * H, x + (rnd.NextDouble() - 0.5) * 80 * k, 0.1 * H, 2600, 0, true);
                    nextAmbient = now + 1800;
                    break;
                case "leaves":
                    Particle(Dot(8 * k), GlowGreen, x, 0.8 * H, x + (rnd.NextDouble() - 0.5) * 50 * k, 0.05 * H, 3000, 0, true, 8 * k);
                    nextAmbient = now + 2000;
                    break;
                case "fireworks":
                    FireworkShow();
                    nextAmbient = now + 15000;
                    break;
                case "birthday":
                    if (rnd.Next(2) == 0) FireworkShow(); else Confetti(14);
                    nextAmbient = now + 12000;
                    break;
            }
        }

        void AskBirthday()
        {
            var w = new Window { Title = "我的生日", SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true };
            var sp = new StackPanel { Margin = new Thickness(18) };
            sp.Children.Add(new TextBlock { Text = "设好后，生日那天她会放烟花给你庆祝。", Margin = new Thickness(0, 0, 0, 12) });
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var mon = new ComboBox { Width = 64 };
            var day = new ComboBox { Width = 64 };
            for (int i = 1; i <= 12; i++) mon.Items.Add(i);
            for (int i = 1; i <= 31; i++) day.Items.Add(i);
            int bm = 0, bd = 0;
            if (!string.IsNullOrEmpty(cfg.Birthday) && cfg.Birthday.Length == 5) { int.TryParse(cfg.Birthday.Substring(0, 2), out bm); int.TryParse(cfg.Birthday.Substring(3, 2), out bd); }
            mon.SelectedIndex = (bm >= 1 && bm <= 12 ? bm : Program.Today.Month) - 1;
            day.SelectedIndex = (bd >= 1 && bd <= 31 ? bd : Program.Today.Day) - 1;
            row.Children.Add(mon);
            row.Children.Add(new TextBlock { Text = " 月   ", VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(day);
            row.Children.Add(new TextBlock { Text = " 日", VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(row);
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var ok = new Button { Content = "保存", Width = 68, IsDefault = true };
            var clear = new Button { Content = "清除", Width = 68, Margin = new Thickness(8, 0, 0, 0) };
            ok.Click += (s, e) =>
            {
                int mm = (int)mon.SelectedItem, dd = Math.Min((int)day.SelectedItem, DateTime.DaysInMonth(2024, mm));
                cfg.Birthday = mm.ToString("00") + "-" + dd.ToString("00");
                SaveConfig();
                festDay = null;
                w.Close();
                Say("记住啦，" + mm + " 月 " + dd + " 日～", 1, 3000, true);
            };
            clear.Click += (s, e) => { cfg.Birthday = null; SaveConfig(); festDay = null; w.Close(); };
            btns.Children.Add(ok);
            btns.Children.Add(clear);
            sp.Children.Add(btns);
            w.Content = sp;
            w.Show();
            w.Activate();
        }

        // ------------------------------------------------------------ 自定义台词：数据目录下的 lines.txt，保存后几秒内生效

        Dictionary<string, List<string>> myLines = new Dictionary<string, List<string>>();
        DateTime linesStamp = DateTime.MinValue, linesCheck = DateTime.MinValue;
        static string LinesFile { get { return System.IO.Path.Combine(Program.DataDir, "lines.txt"); } }

        const string LinesTemplate =
            "# " + "流萤的自定义台词。每行一句，写在对应的 [分组] 下面；# 开头的是注释，不会说出来。\r\n" +
            "# 保存后几秒内就生效，不用重启。你写的台词和自带的各占一半机会。\r\n" +
            "\r\n" +
            "[摸头]\r\n" +
            "# 点她一下时说，例如：\r\n" +
            "# 今天也辛苦啦～\r\n" +
            "\r\n" +
            "[完成]\r\n" +
            "# 完成一轮任务时说（前面自动加项目名，后面加耗时），例如：\r\n" +
            "# 搞定！奖励自己一杯奶茶吧～\r\n" +
            "\r\n" +
            "[连戳]\r\n" +
            "# 短时间连续点她好几下时说，说完她会躲开，例如：\r\n" +
            "# 别戳啦，痒～\r\n";

        public static Dictionary<string, List<string>> ParseLines(IEnumerable<string> lines)
        {
            var d = new Dictionary<string, List<string>>();
            List<string> cur = null;
            foreach (var raw in lines)
            {
                string l = (raw ?? "").Trim();
                if (l == "" || l.StartsWith("#")) continue;
                if (l.StartsWith("[") && l.EndsWith("]"))
                {
                    string k = l.Substring(1, l.Length - 2).Trim();
                    if (!d.TryGetValue(k, out cur)) d[k] = cur = new List<string>();
                    continue;
                }
                if (cur != null) cur.Add(l.Length > 80 ? l.Substring(0, 80) : l);
            }
            return d;
        }

        void CheckLines()
        {
            if (DateTime.Now < linesCheck) return;
            linesCheck = DateTime.Now.AddSeconds(3);
            DateTime st = DateTime.MinValue;
            try { if (File.Exists(LinesFile)) st = File.GetLastWriteTimeUtc(LinesFile); } catch { }
            if (st == linesStamp) return;
            try { myLines = st == DateTime.MinValue ? new Dictionary<string, List<string>>() : ParseLines(File.ReadAllLines(LinesFile)); linesStamp = st; }
            catch (Exception e) { Program.Log("读取台词文件失败: " + e.Message); } // 记事本正在保存，下次再读
        }

        // 你写了这一组台词时，一半机会用你的
        string MyLine(string key, string fallback)
        {
            List<string> l;
            if (myLines.TryGetValue(key, out l) && l.Count > 0 && rnd.Next(2) == 0) return l[rnd.Next(l.Count)];
            return fallback;
        }

        void EditLines()
        {
            try
            {
                if (!File.Exists(LinesFile)) File.WriteAllText(LinesFile, LinesTemplate, new UTF8Encoding(true));
                Process.Start("notepad.exe", "\"" + LinesFile + "\"");
                Say("写好保存就行，我马上就会说～", 1, 3000, true);
            }
            catch (Exception e) { Program.Log("打开台词文件失败: " + e.Message); Say("台词文件打不开…", 1, 3000, true); }
        }

        // ------------------------------------------------------------ 连戳：今天摸头的经验拿满以后，2.5 秒内点她 5 下，她嘟囔一句，往远离鼠标的方向跑开

        readonly Queue<DateTime> pokes = new Queue<DateTime>();
        bool dodging;
        DateTime pokeQuietUntil; // 连戳跑开后这段时间里再点她不理，免得新气泡盖掉"别戳啦"
        static readonly string[] PokeLines = { "别、别戳啦！", "哼，不理你了～", "好痒…我躲远一点！", "再戳我就跑啦！" };

        bool CheckPoke()
        {
            var now = DateTime.Now;
            if (dodging || now < pokeQuietUntil) return true; // 正在躲、或刚躲完气泡还没消失：这下点击不算摸头也不计数
            RollDay();
            if (stats.TodayPats < Growth.PatsPerDay) { pokes.Clear(); return false; } // 摸头还加经验时她乐意被摸，不躲
            pokes.Enqueue(now);
            while (pokes.Count > 0 && (now - pokes.Peek()).TotalSeconds > 2.5) pokes.Dequeue();
            if (pokes.Count < 5) return false;
            pokes.Clear();
            pokeQuietUntil = now.AddMilliseconds(2500);
            Say(MyLine("连戳", PokeLines[rnd.Next(PokeLines.Length)]), 1, 2500, true);
            if (perched || throwing || gameOn || ballOn) { Overlay("failed", 1); return true; }
            var wa = MyWorkArea();
            double minX = wa.Left - (Width - spriteW) / 2, maxX = wa.Right - Width + (Width - spriteW) / 2;
            double dir = CursorDip().X < Left + Width / 2 ? 1 : -1;
            double dist = 170 + rnd.Next(90);
            double target = Math.Max(minX, Math.Min(maxX, Left + dir * dist));
            if (Math.Abs(target - Left) < 60) target = Math.Max(minX, Math.Min(maxX, Left - dir * dist)); // 那边是屏幕边，往另一边跑
            walkTarget = target; walking = true; dodging = true;
            return true;
        }

        // ------------------------------------------------------------ 上下文快满提醒：只读会话记录末尾那条回复里的 token 数，不看聊天内容

        Session ctxWarnSession; DateTime ctxWarnAt;

        static readonly System.Text.RegularExpressions.Regex RxUsage = new System.Text.RegularExpressions.Regex("(?<!\\\\)\"usage\"\\s*:\\s*\\{", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxAssistantType = new System.Text.RegularExpressions.Regex("(?<!\\\\)\"type\"\\s*:\\s*\"assistant\"", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxSidechainTrue = new System.Text.RegularExpressions.Regex("(?<!\\\\)\"isSidechain\"\\s*:\\s*true\\b", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxModel = new System.Text.RegularExpressions.Regex("(?<!\\\\)\"model\"\\s*:\\s*\"([^\"]+)\"", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxModel1M = new System.Text.RegularExpressions.Regex("(^|[^a-zA-Z0-9])1m([^a-zA-Z0-9]|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxInputTok = new System.Text.RegularExpressions.Regex("\"input_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxCacheCreateTok = new System.Text.RegularExpressions.Regex("\"cache_creation_input_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxCacheReadTok = new System.Text.RegularExpressions.Regex("\"cache_read_input_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex RxOutputTok = new System.Text.RegularExpressions.Regex("\"output_tokens\"\\s*:\\s*(\\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);

        // 窗口按 200K 算；用量已经超过 200K 的会话一定是 1M 窗口
        public static long ContextWindow(long tokens)
        {
            return ResolveContextWindow(tokens, null, 0);
        }

        public static long ResolveContextWindow(long tokens, string model, long configWindow)
        {
            if (configWindow > 0) return configWindow;
            if (!string.IsNullOrEmpty(model) && RxModel1M.IsMatch(model)) return 1000000;
            return tokens > 200000 ? 1000000 : 200000;
        }

        public static int CtxPercent(long tokens)
        {
            return CtxPercentFor(tokens, ContextWindow(tokens));
        }

        public static int CtxPercentFor(long tokens, long limit)
        {
            if (tokens <= 0) return 0;
            long w = limit > 0 ? limit : ContextWindow(tokens);
            return (int)Math.Min(100, tokens * 100 / w);
        }

        // 从会话记录末尾往前找最后一条带 usage 的回复，同时提取 model 字段；读不到返回 false
        public static bool TryReadContextUsage(string path, out long tokens, out string model)
        {
            tokens = 0; model = "";
            try
            {
                if (string.IsNullOrEmpty(path)) return false;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long len = fs.Length, start = Math.Max(0, len - 512 * 1024);
                    fs.Seek(start, SeekOrigin.Begin);
                    var buf = new byte[len - start];
                    int n = 0;
                    while (n < buf.Length) { int r = fs.Read(buf, n, buf.Length - n); if (r <= 0) break; n += r; }
                    var lines = Encoding.UTF8.GetString(buf, 0, n).Split('\n');
                    for (int i = lines.Length - 1; i >= (start > 0 ? 1 : 0); i--) // 截断的第一行不完整，跳过
                    {
                        string l = lines[i];
                        if (l.IndexOf("usage", StringComparison.Ordinal) < 0) continue;
                        var um = RxUsage.Matches(l);
                        if (um.Count == 0 || !RxAssistantType.IsMatch(l)) continue;
                        if (RxSidechainTrue.IsMatch(l)) continue;
                        string us = l.Substring(um[um.Count - 1].Index);
                        long sum = Tok(us, RxInputTok) + Tok(us, RxCacheCreateTok) + Tok(us, RxCacheReadTok) + Tok(us, RxOutputTok);
                        if (sum > 0)
                        {
                            tokens = sum;
                            var mm = RxModel.Match(l);
                            if (mm.Success) model = mm.Groups[1].Value;
                            return true;
                        }
                    }
                }
            }
            catch (Exception e) { if (!(e is FileNotFoundException || e is DirectoryNotFoundException)) Program.Log("读取上下文用量失败: " + e.Message); }
            return false;
        }

        // 从会话记录末尾往前找最后一条带 usage 的回复，加起来就是那一刻的上下文大小；读不到返回 0
        public static long ContextTokens(string path)
        {
            long tokens; string model;
            return TryReadContextUsage(path, out tokens, out model) ? tokens : 0;
        }

        static long Tok(string s, System.Text.RegularExpressions.Regex rx)
        {
            var m = rx.Match(s);
            long v;
            return m.Success && long.TryParse(m.Groups[1].Value, out v) ? v : 0;
        }

        long SessionCtxLimit(Session s)
        {
            if (cfg.ContextWindow > 0) return cfg.ContextWindow;
            return s.CtxLimit > 0 ? s.CtxLimit : ContextWindow(s.CtxTokens);
        }

        void RefreshCtx(Session s, bool talk)
        {
            string path = s.Transcript;
            if (string.IsNullOrEmpty(path)) return;
            int gen = s.CtxGen;
            long cfgWin = cfg.ContextWindow > 0 ? cfg.ContextWindow : 0;
            if (!asyncCtx)
            {
                long t; string model;
                if (TryReadContextUsage(path, out t, out model) && t > 0)
                    ApplyCtxResult(s, gen, t, ResolveContextWindow(t, model, cfgWin), talk);
                return;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                long t; string model;
                if (!TryReadContextUsage(path, out t, out model) || t <= 0) return;
                long limit = ResolveContextWindow(t, model, cfgWin);
                try { Dispatcher.BeginInvoke(new Action(() => ApplyCtxResult(s, gen, t, limit, talk))); }
                catch { }
            });
        }

        void ApplyCtxResult(Session s, int gen, long t, long limit, bool talk)
        {
            if (t <= 0 || s.CtxGen != gen) return;
            s.CtxTokens = t;
            s.CtxLimit = limit;
            int used = CtxPercentFor(t, SessionCtxLimit(s));
            if (used < 50) s.CtxWarned = false;
            else if (used >= 80 && !s.CtxWarned && talk && cfg.CtxBar)
            {
                s.CtxWarned = true;
                ctxWarnSession = s; ctxWarnAt = DateTime.Now.AddSeconds(6); // 等"完成啦"说完再提醒
            }
        }

        void CheckCtxWarn()
        {
            if (ctxWarnSession != null && DateTime.Now >= ctxWarnAt && !bubbleSticky && IsVisible)
            {
                var w = ctxWarnSession; ctxWarnSession = null;
                Overlay("waiting", 1);
                Say(ProjectTag(w) + "这个会话的上下文已经用了 " + CtxPercentFor(w.CtxTokens, SessionCtxLimit(w)) + "%，快装满啦。告一段落时可以 /compact 一下，或者开个新会话～", 2, 8000);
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
                    int ex = GetWindowLong(h, GWL_EXSTYLE) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                    if (clickThrough) ex |= 0x20; // WS_EX_TRANSPARENT：鼠标穿过去
                    SetWindowLong(h, GWL_EXSTYLE, ex);
                };
            }
        }

        static Brush GlowBall(Color core, Color mid)
        {
            var g = new RadialGradientBrush();
            g.GradientStops.Add(new GradientStop(core, 0));
            g.GradientStops.Add(new GradientStop(mid, 0.45));
            g.GradientStops.Add(new GradientStop(Color.FromArgb(0, mid.R, mid.G, mid.B), 1));
            g.Freeze();
            return g;
        }
        static readonly Brush BallInk = GlowBall(Color.FromRgb(0xFF, 0xFB, 0xE6), Color.FromRgb(0xFF, 0xD5, 0x6A));
        static readonly Brush BugInk = GlowBall(Color.FromRgb(0xFF, 0xE0, 0xE0), Color.FromRgb(0xFF, 0x4D, 0x4D));

        double PetCenterX { get { return Left + Width / 2; } }
        double FeetY { get { return Top + BubbleArea + spriteH * 0.92; } }

        // ------------------------------------------------------------ 扔光球：她跑过去接；你也可以拖着光球甩出去

        FloatWin ball;
        bool ballOn, ballHeld;
        double bx, by, bvx, bvy, ballFloor, ballAge; // ballAge：这一扔过了多少毫秒
        int ballChaseDir;
        double ballDirFlipAt;
        readonly Queue<KeyValuePair<double, Point>> ballTrail = new Queue<KeyValuePair<double, Point>>();
        const double BallSize = 22;

        void ThrowBall()
        {
            if (!IsVisible || perched || gameOn) return;
            var wa = MyWorkArea();
            if (ball == null)
            {
                ball = new FloatWin(new Ellipse { Width = BallSize, Height = BallSize, Fill = BallInk }, BallSize, false) { Cursor = Cursors.Hand };
                ball.MouseLeftButtonDown += (s, e) => { ballHeld = true; ballTrail.Clear(); ball.CaptureMouse(); e.Handled = true; };
                ball.MouseMove += (s, e) =>
                {
                    if (!ballHeld) return;
                    var c = CursorDip();
                    bx = c.X; by = c.Y;
                    ballTrail.Enqueue(new KeyValuePair<double, Point>(clock.Elapsed.TotalMilliseconds, c));
                    while (ballTrail.Count > 6) ballTrail.Dequeue();
                    PlaceBall();
                };
                ball.MouseLeftButtonUp += (s, e) => { if (ballHeld) { ballHeld = false; ball.ReleaseMouseCapture(); FlingBall(); } e.Handled = true; };
            }
            bx = PetCenterX; by = Top + BubbleArea + spriteH * 0.2;
            double dir = rnd.Next(2) == 0 ? -1 : 1;
            if (bx - wa.Left < 320) dir = 1; else if (wa.Right - bx < 320) dir = -1; // 往宽敞的一边扔
            bvx = dir * (0.25 + rnd.NextDouble() * 0.2); bvy = -(0.75 + rnd.NextDouble() * 0.3);
            ballFloor = Math.Min(FeetY, wa.Bottom) - BallSize / 2;
            ballOn = true; ballHeld = false; ballAge = 0; ballChaseDir = 0; ballDirFlipAt = 0;
            PlaceBall();
            if (!ball.IsVisible) ball.Show();
            Overlay("jumping", 1);
            Say("接球啦——", 1, 1500, true);
        }

        void PlaceBall() { ball.Left = bx - BallSize / 2; ball.Top = by - BallSize / 2; }

        void FlingBall()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            var pts = ballTrail.Where(x => now - x.Key < 120).ToList();
            bvx = bvy = 0;
            if (pts.Count >= 2 && pts[pts.Count - 1].Key - pts[0].Key >= 15)
            {
                double dtm = pts[pts.Count - 1].Key - pts[0].Key;
                bvx = (pts[pts.Count - 1].Value.X - pts[0].Value.X) / dtm; bvy = (pts[pts.Count - 1].Value.Y - pts[0].Value.Y) / dtm;
                double sp = Math.Sqrt(bvx * bvx + bvy * bvy);
                if (sp > 2.5) { bvx *= 2.5 / sp; bvy *= 2.5 / sp; }
            }
            ballFloor = Math.Min(FeetY, MyWorkArea().Bottom) - BallSize / 2;
            if (by > ballFloor) by = ballFloor;
            ballAge = 0;
        }

        void UpdateBall(double dt)
        {
            if (!ballOn) return;
            ballAge += dt;
            var wa = MyWorkArea();
            ballFloor = Math.Min(FeetY, wa.Bottom) - BallSize / 2; // 随当前位置与屏幕动态更新地面高度
            double minX = wa.Left + spriteW * 0.5, maxX = wa.Right - spriteW * 0.5; // 光球不滚到她够不着的屏幕边
            if (!ballHeld)
            {
                bvy += 0.0025 * dt;
                bx += bvx * dt; by += bvy * dt;
                if (bx < minX) { bx = minX; bvx = Math.Abs(bvx) * 0.7; }
                if (bx > maxX) { bx = maxX; bvx = -Math.Abs(bvx) * 0.7; }
                if (by < wa.Top + BallSize) { by = wa.Top + BallSize; bvy = Math.Abs(bvy) * 0.5; }
                if (by >= ballFloor)
                {
                    by = ballFloor;
                    if (bvy > 0.25) { bvy = -bvy * 0.6; bvx *= 0.85; } // 落地弹起
                    else { bvy = 0; bvx *= Math.Pow(0.996, dt); if (Math.Abs(bvx) < 0.01) bvx = 0; } // 滚着慢下来
                }
                PlaceBall();
            }
            if (!dragging && !throwing)
            {
                double dx = bx - PetCenterX;
                double dead = spriteW * 0.18; // 水平死区 + 方向切换防抖，避免在球下左右抽搐
                if (Math.Abs(dx) > dead)
                {
                    int dir = dx > 0 ? 1 : -1;
                    double nowMs = clock.Elapsed.TotalMilliseconds;
                    if (ballChaseDir == 0 || dir == ballChaseDir || nowMs - ballDirFlipAt >= 160)
                    {
                        if (dir != ballChaseDir) { ballChaseDir = dir; ballDirFlipAt = nowMs; }
                        walkTarget = bx - Width / 2;
                        walking = true;
                    }
                }
                else if (walking)
                {
                    walking = false;
                    ballChaseDir = 0;
                }
            }
            bool low = by > Top + BubbleArea + spriteH * 0.3 && by < FeetY + BallSize;
            if (!ballHeld && !dragging && Math.Abs(PetCenterX - bx) < spriteW * 0.22 && low && ballAge > 400) { CatchBall(); return; }
            if (ballAge > 25000) { EndBall(); Say("光球跑丢了…再扔一个？", 1, 2500, true); }
        }

        void CatchBall()
        {
            EndBall();
            stats.Balls++;
            statsDirty = true;
            string[] got = { "接到啦！", "好球～", "嘿嘿，再来一个？", "稳稳接住！" };
            int xp = PlayXp(1);
            TriggerSquash(1.15, 0.86, 200);
            Overlay("jumping", 1);
            Firework(spriteW / 2, spriteH * 0.45, GlowGold, 8, 0);
            Say(got[rnd.Next(got.Length)] + (xp > 0 ? "  +" + xp + " XP" : ""), 1, 2500, true);
        }

        void EndBall()
        {
            if (!ballOn) return;
            ballOn = false; ballHeld = false; walking = false; ballChaseDir = 0;
            if (ball != null) { ball.ReleaseMouseCapture(); ball.Hide(); }
            SavePos();
        }

        // 玩耍得的经验每天最多 Growth.PlayXpPerDay 点
        int PlayXp(int n)
        {
            RollDay();
            n = Math.Max(0, Math.Min(n, Growth.PlayXpPerDay - stats.TodayPlayXp));
            if (n > 0) { stats.TodayPlayXp += n; GainXp(n, true); }
            statsDirty = true;
            return n;
        }

        // ------------------------------------------------------------ 接萤火小游戏：萤火从屏幕上方落下，拖着她左右接；红色的是 bug，别接

        class Mote { public FloatWin W; public double X, Y, Vy; public bool Bug; }
        readonly List<Mote> motes = new List<Mote>();
        readonly Stack<FloatWin> motePool = new Stack<FloatWin>(), bugPool = new Stack<FloatWin>();
        bool gameOn;
        double gameStart, nextMote, gamePoolReleaseAt;
        int gameScore, lastGameSec = -1;
        const double GameMs = 30000, MoteSize = 18;

        void StartGame()
        {
            if (gameOn || !IsVisible || perched) return;
            EndBall();
            gamePoolReleaseAt = 0;
            gameOn = true; gameScore = 0; lastGameSec = -1; walking = false;
            gameStart = clock.Elapsed.TotalMilliseconds + 2500; nextMote = gameStart;
            Overlay("waving", 1);
            Say("接萤火！按住我左右拖：金色 +1，红色是 bug，-2。准备…", 2, 2500, true);
        }

        void UpdateGame(double dt)
        {
            if (!gameOn) return;
            double now = clock.Elapsed.TotalMilliseconds;
            if (now < gameStart) return;
            double el = now - gameStart;
            if (el >= GameMs) { EndGame(true); return; }
            int secs = (int)Math.Ceiling((GameMs - el) / 1000.0);
            if (secs != lastGameSec)
            {
                lastGameSec = secs;
                if (DateTime.Now >= bubbleUntil.AddMilliseconds(-400) || (bubbleText.Text ?? "").IndexOf("bug") < 0)
                    Say(gameScore + " 分 · 还剩 " + secs + " 秒", 1, 1500, true);
            }
            var wa = MyWorkArea();
            if (now >= nextMote && motes.Count < 10)
            {
                bool bug = el > 4000 && rnd.NextDouble() < 0.2;
                double x = Math.Max(wa.Left + 20, Math.Min(wa.Right - 20, PetCenterX + (rnd.NextDouble() * 2 - 1) * 380));
                if (bug)
                {
                    Mote lastGold = null;
                    for (int k = motes.Count - 1; k >= 0; k--)
                        if (!motes[k].Bug) { lastGold = motes[k]; break; }
                    if (lastGold != null && Math.Abs(x - lastGold.X) < 40)
                    {
                        double alt = x >= lastGold.X ? lastGold.X + 52 : lastGold.X - 52;
                        if (alt < wa.Left + 20 || alt > wa.Right - 20)
                            alt = x >= lastGold.X ? lastGold.X - 52 : lastGold.X + 52;
                        x = Math.Max(wa.Left + 20, Math.Min(wa.Right - 20, alt));
                    }
                }
                var m = new Mote { X = x, Y = wa.Top + MoteSize, Vy = 0.15 + el / GameMs * 0.17 + rnd.NextDouble() * 0.08, Bug = bug };
                var pool = bug ? bugPool : motePool;
                m.W = pool.Count > 0 ? pool.Pop() : new FloatWin(new Ellipse { Width = MoteSize, Height = MoteSize, Fill = bug ? BugInk : BallInk }, MoteSize, true);
                m.W.Left = m.X - MoteSize / 2; m.W.Top = m.Y - MoteSize / 2;
                m.W.Show();
                motes.Add(m);
                nextMote = now + Math.Max(380, 850 - el / GameMs * 450) * (0.7 + rnd.NextDouble() * 0.6);
            }
            double l = Left + (Width - spriteW) / 2, top = Top + BubbleArea, pad = MoteSize / 2;
            var box = new Rect(l + spriteW * 0.15 - pad, top + spriteH * 0.1 - pad, spriteW * 0.7 + MoteSize, spriteH * 0.75 + MoteSize);
            for (int i = motes.Count - 1; i >= 0; i--)
            {
                var m = motes[i];
                m.Y += m.Vy * dt;
                if (box.Contains(m.X, m.Y))
                {
                    gameScore = Math.Max(0, gameScore + (m.Bug ? -2 : 1));
                    if (m.Bug) { Overlay("failed", 1); Say("呀，是 bug！" + gameScore + " 分 · 还剩 " + secs + " 秒", 1, 1500, true); }
                    else
                    {
                        double k = Math.Max(scale, 0.6), px = m.X - l, py = Math.Max(spriteH * 0.1, m.Y - top);
                        Particle(Dot(7 * k), GlowGold, px, py, px, py - 30 * k, 500, 0, true);
                        Say(gameScore + " 分 · 还剩 " + secs + " 秒", 1, 1500, true);
                    }
                    RecycleMote(i);
                    continue;
                }
                if (m.Y > wa.Bottom + MoteSize) { RecycleMote(i); continue; }
                m.W.Top = m.Y - MoteSize / 2;
            }
        }

        void RecycleMote(int i)
        {
            var m = motes[i];
            m.W.Hide();
            (m.Bug ? bugPool : motePool).Push(m.W);
            motes.RemoveAt(i);
        }

        void EndGame(bool finished)
        {
            if (!gameOn) return;
            gameOn = false; lastGameSec = -1;
            for (int i = motes.Count - 1; i >= 0; i--) RecycleMote(i);
            gamePoolReleaseAt = clock.Elapsed.TotalMilliseconds + 5000; // 5 秒内未开新局则释放隐藏透明窗体
            SavePos();
            if (!finished) return;
            bool record = gameScore > stats.GameBest;
            if (record) stats.GameBest = gameScore;
            statsDirty = true;
            int xp = PlayXp(gameScore / 3);
            Overlay("jumping", 1);
            if (record) FireworkShow();
            Say("时间到！得了 " + gameScore + " 分" + (record ? "，新纪录！" : "（最高 " + stats.GameBest + " 分）") + (xp > 0 ? "  +" + xp + " XP" : ""), 1, 5000, true);
        }

        void ReleaseGamePools()
        {
            gamePoolReleaseAt = 0;
            if (gameOn) return;
            while (motePool.Count > 0) motePool.Pop().Close();
            while (bugPool.Count > 0) bugPool.Pop().Close();
        }

        void CloseFloats()
        {
            gamePoolReleaseAt = 0;
            foreach (var m in motes) m.W.Close();
            motes.Clear();
            foreach (var w in motePool.Concat(bugPool)) w.Close();
            motePool.Clear(); bugPool.Clear();
            if (ball != null) { ball.Close(); ball = null; }
        }

        // ------------------------------------------------------------ 甩出去：松手时还在快速移动，就飞出去落到屏幕底部

        double DipScale()
        {
            if (cachedDipScaleX <= 0) RefreshDipScale();
            return cachedDipScaleX > 0 ? cachedDipScaleX : 1;
        }

        // 按物理像素点获取该点所在显示器的 DIP 换算因子（96 / DPI），兼容混合 DPI 多屏；旧系统异常时回退 DipScale()
        double DipScaleAt(int px, int py)
        {
            try
            {
                IntPtr mon = MonitorFromPoint(new POINT { X = px, Y = py }, 2 /* MONITOR_DEFAULTTONEAREST */);
                if (mon != IntPtr.Zero)
                {
                    uint dx, dy;
                    if (GetDpiForMonitor(mon, 0 /* MDT_EFFECTIVE_DPI */, out dx, out dy) == 0 && dx > 0)
                        return 96.0 / dx;
                }
            }
            catch { }
            return DipScale();
        }

        // 某个物理像素点所在显示器的工作区（按该显示器自身 DPI 换算成 DIP）
        Rect WorkAreaAt(double px, double py)
        {
            int ix = (int)Math.Round(px), iy = (int)Math.Round(py);
            double k = DipScaleAt(ix, iy);
            var wa = WF.Screen.FromPoint(new SD.Point(ix, iy)).WorkingArea;
            return new Rect(wa.Left * k, wa.Top * k, wa.Width * k, wa.Height * k);
        }

        Rect MyWorkArea() { double k = DipScale(); return WorkAreaAt((Left + Width / 2) / k, (Top + Height / 2) / k); }

        bool HasAdjacentScreen(double dipCx, double dipCy, int dir)
        {
            double k = DipScale();
            int px = (int)Math.Round(dipCx / k), py = (int)Math.Round(dipCy / k);
            var cur = WF.Screen.FromPoint(new SD.Point(px, py)).Bounds;
            int probeX = dir > 0 ? cur.Right + 10 : cur.Left - 10;
            int probeY = Math.Max(cur.Top + 10, Math.Min(cur.Bottom - 10, py));
            foreach (var s in WF.Screen.AllScreens)
                if (s.Bounds.Contains(probeX, probeY)) return true;
            return false;
        }

        bool TryThrow()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            var pts = dragTrail.Where(x => now - x.Key < 120).ToList();
            if (pts.Count < 2) return false;
            var a = pts[0];
            var b = pts[pts.Count - 1];
            double dtm = b.Key - a.Key;
            if (dtm < 15) return false;
            double vx = (b.Value.X - a.Value.X) / dtm, vy = (b.Value.Y - a.Value.Y) / dtm;
            double sp = Math.Sqrt(vx * vx + vy * vy);
            if (sp < 1.2) return false; // 每毫秒不到 1.2 DIP：算轻轻放下，原地不动
            double cap = Math.Min(1, 3 / sp);
            throwVx = vx * cap; throwVy = vy * cap;
            throwing = true; throwGrounded = false; throwStart = DateTime.Now; walking = false;
            return true;
        }

        void UpdateThrow(double dt)
        {
            if (!throwing) return;
            var wa = MyWorkArea();
            double side = (Width - spriteW) / 2;
            double minX = wa.Left - side, maxX = wa.Right - Width + side;
            double floor = wa.Bottom - Height + 4, ceil = wa.Top - BubbleArea;
            if (!throwGrounded) throwVy += 0.0025 * dt; // 重力
            double x = Left + throwVx * dt, y = Top + throwVy * dt;
            double cx = Left + Width / 2, cy = Top + Height / 2;
            if (x < minX && !HasAdjacentScreen(cx, cy, -1)) { x = minX; throwVx = -throwVx * 0.5; }
            if (x > maxX && !HasAdjacentScreen(cx, cy, 1)) { x = maxX; throwVx = -throwVx * 0.5; }
            if (y < ceil) { y = ceil; throwVy = 0; }
            if (throwGrounded && y < floor - 2) throwGrounded = false; // 滑入更低邻屏时继续下落
            bool stopped = false;
            if (y >= floor)
            {
                y = floor;
                if (!throwGrounded && throwVy > 0.35)
                {
                    throwVy = -throwVy * 0.35;
                    throwVx *= 0.7; // 落地弹一下
                    TriggerSquash(1.16, 0.84, 180);
                }
                else
                {
                    if (!throwGrounded)
                    {
                        throwGrounded = true;
                        TriggerSquash(1.14, 0.86, 200);
                    }
                    throwVy = 0;
                    throwVx *= Math.Pow(0.985, dt); // 地面滑行指数摩擦
                    if (Math.Abs(throwVx) <= 0.05) { throwVx = 0; stopped = true; }
                }
            }
            Left = x; Top = y;
            bool timedOut = (DateTime.Now - throwStart).TotalSeconds > 5;
            if (stopped || timedOut)
            {
                if (timedOut && Top < floor) Top = floor; // 超时兜底直接落地，防浮空
                throwing = false; throwGrounded = false;
                if (stopped) Overlay("jumping", 1);
                SavePos();
            }
        }

        // ------------------------------------------------------------ 坐在窗口上（Lv.15）

        bool TryComputePerchPos(Rect r, out double left, out double top)
        {
            int px = (int)Math.Round(r.Left + r.Width / 2), py = (int)Math.Round(r.Top + 10);
            double k = DipScaleAt(px, py);
            var wa = WorkAreaAt(px, py);
            double side = (Width - spriteW) / 2;
            top = r.Top * k - (BubbleArea + spriteH * 0.96);
            left = r.Right * k - Width - 160; // 让开右上角的最小化 / 关闭按钮
            left = Math.Max(Math.Max(r.Left * k - side, wa.Left - side), Math.Min(left, wa.Right - Width + side));
            return top >= wa.Top - BubbleArea * 0.6;
        }

        void StartPerchReturn()
        {
            perched = false; perchWnd = IntPtr.Zero;
            if (!cfg.HasPos) return;
            double dx = cfg.Left - Left, dy = cfg.Top - Top;
            if (dx * dx + dy * dy < 4) { Left = cfg.Left; Top = cfg.Top; return; }
            perchReturning = true;
            perchRetStart = clock.Elapsed.TotalMilliseconds;
            perchRetDur = 260;
            perchRetX0 = Left; perchRetY0 = Top;
            perchRetX1 = cfg.Left; perchRetY1 = cfg.Top;
            Overlay("jumping", 1);
        }

        void UpdatePerch(DateTime t)
        {
            if (perchReturning)
            {
                if (pressed || dragging || throwing || ballOn || gameOn) { perchReturning = false; return; }
                double p = (clock.Elapsed.TotalMilliseconds - perchRetStart) / perchRetDur;
                if (p >= 1)
                {
                    Left = perchRetX1; Top = perchRetY1;
                    perchReturning = false;
                    TriggerSquash(1.10, 0.90, 180);
                }
                else
                {
                    double e = 1.0 - Math.Pow(1.0 - p, 3);
                    double arc = Math.Sin(p * Math.PI) * Math.Min(48, Math.Max(18, Math.Abs(perchRetX1 - perchRetX0) * 0.08));
                    Left = perchRetX0 + (perchRetX1 - perchRetX0) * e;
                    Top = perchRetY0 + (perchRetY1 - perchRetY0) * e - arc;
                }
                return;
            }

            bool allowed = cfg.Perch && curLevel >= Growth.PerchLevel && IsVisible && !pressed && !dragging && !throwing && !ballOn && !gameOn && !dodging;
            bool due = (t - lastPerchCheck).TotalMilliseconds >= 200;

            // 已停靠在有效窗口上：在 33ms Tick 中轻量同步窗口移动，实现 30fps 丝滑粘滞跟随
            if (!due)
            {
                if (allowed && perched && perchWnd != IntPtr.Zero)
                {
                    Rect tr;
                    if (Desk.TryWindowRect(perchWnd, out tr))
                    {
                        double tl, tt;
                        if (TryComputePerchPos(tr, out tl, out tt))
                        {
                            if (Math.Abs(Left - tl) > 0.5) Left = tl;
                            if (Math.Abs(Top - tt) > 0.5) Top = tt;
                            return;
                        }
                    }
                    // 目标窗口已最小化/关闭/移出可见顶边，不等 200ms 立即走完整检测
                }
                else return;
            }

            lastPerchCheck = t;
            IntPtr fg = IntPtr.Zero;
            Rect r = Rect.Empty;
            int kind = 0;
            if (allowed)
            {
                try { kind = Desk.PerchTarget(new WindowInteropHelper(this).Handle, out fg, out r); }
                catch (Exception e) { kind = 0; cfg.Perch = false; Program.Log("坐窗口检测失败，已关闭: " + e.Message); }
            }
            if (kind == 2) return; // 前台是成长手册之类自己的窗口，原地不动
            if (kind == 1)
            {
                if (fg == perchSkip) { perched = false; perchWnd = IntPtr.Zero; return; } // 你把她从这个窗口上拖开了
                perchSkip = IntPtr.Zero;
                double left, top;
                if (TryComputePerchPos(r, out left, out top))
                {
                    if (!perched || fg != perchWnd) { walking = false; Overlay("jumping", 1); }
                    perched = true; perchWnd = fg;
                    if (Math.Abs(Left - left) > 0.5) Left = left;
                    if (Math.Abs(Top - top) > 0.5) Top = top;
                    return;
                }
            }
            if (perched) StartPerchReturn(); // 没地方坐了，平滑跳回原位
        }

        // ------------------------------------------------------------ 子代理萤火、夜光

        // 有子代理在跑时，身边绕着几颗小萤火（最多 6 颗）
        void UpdateOrbit()
        {
            int n = 0;
            foreach (var s in sessions.Values) n += s.Subagents;
            if (n > 6) n = 6;
            if (n == 0 && orbiters.Count == 0) return;
            while (orbiters.Count < n)
            {
                double size = 7 * Math.Max(scale, 0.6);
                var e = new Ellipse { Width = size, Height = size, Fill = GlowSteps[AlphaSteps], IsHitTestVisible = false };
                orbiters.Add(e);
                fx.Children.Add(e);
            }
            while (orbiters.Count > n) { fx.Children.Remove(orbiters[orbiters.Count - 1]); orbiters.RemoveAt(orbiters.Count - 1); }
            if (n == 0) return;
            double sec = clock.Elapsed.TotalSeconds;
            for (int i = 0; i < n; i++)
            {
                double a = sec * 1.6 + i * 2 * Math.PI / n;
                var e = orbiters[i];
                Canvas.SetLeft(e, spriteW / 2 + Math.Cos(a) * spriteW * 0.42 - e.Width / 2);
                Canvas.SetTop(e, spriteH * 0.58 + Math.Sin(a) * spriteH * 0.08 - e.Height / 2);
                Brush b = Step(GlowSteps, (Math.Sin(a) < 0 ? 0.35 : 0.9) * (0.75 + 0.25 * Math.Sin(sec * 4 + i))); // 转到身后时暗一些
                if (e.Fill != b) e.Fill = b;
            }
        }

        // Lv.20 夜光：晚上 7 点到早上 6 点，身后亮起柔和的萤光（帧率无关指数平滑）
        void UpdateGlow(DateTime t, double dt)
        {
            int h = Program.TestHour >= 0 ? Program.TestHour : t.Hour;
            bool on = (h >= 19 || h < 6) && curLevel >= Growth.GlowLevel;
            double target = on ? 0.7 + 0.3 * Math.Sin(clock.Elapsed.TotalSeconds * 1.3) : 0;
            if (Math.Abs(nightAlpha - target) <= 0.003) return;
            double k = 1.0 - Math.Exp(-Math.Max(dt, 0) / 500.0);
            nightAlpha = target == 0 && nightAlpha < 0.02 ? 0 : nightAlpha + (target - nightAlpha) * k;
            Brush b = Step(NightSteps, nightAlpha);
            if (nightGlow.Fill != b) nightGlow.Fill = b;
            nightGlow.Visibility = nightAlpha > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        double nightAlpha;
        static readonly Brush[] NightSteps = Steps(MakeNightGlow);
        static Brush MakeNightGlow(double a)
        {
            var b = new RadialGradientBrush();
            b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0x55, 0x9E, 0xFF, 0xD8), a), 0));
            b.GradientStops.Add(new GradientStop(Fade(Color.FromArgb(0x22, 0x7F, 0xE6, 0xC8), a), 0.55));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x7F, 0xE6, 0xC8), 1));
            return b;
        }

        // ------------------------------------------------------------ 会话一览

        // 每行：项目、状态、时长、状态键
        List<string[]> SessionRows()
        {
            var now = DateTime.Now;
            return sessions.Values
                .Where(x => x.State != "idle" || (now - x.Last).TotalMinutes < 30)
                .OrderByDescending(x => Priority[x.State]).ThenByDescending(x => x.Last)
                .Select(x => new[]
                {
                    FormatProject(x, true),
                    StateName(x) + (x.CtxTokens > 0 ? " · 上下文 " + CtxPercentFor(x.CtxTokens, SessionCtxLimit(x)) + "%" : ""),
                    x.State == "running" && x.PromptAt.HasValue ? "已 " + Elapsed(now - x.PromptAt.Value) : Ago(now - x.Last),
                    x.State,
                    x.App ?? "",
                    x.Project ?? "",
                }).ToList();
        }

        static string StateName(Session x)
        {
            switch (x.State)
            {
                case "waiting": return "等你确认";
                case "failed": return "出错了";
                case "review": return "完成了，待验收";
                case "running": return x.Subagents > 0 ? "工作中（" + x.Subagents + " 个小帮手）" : "工作中";
                default: return "空闲";
            }
        }

        static string Ago(TimeSpan t)
        {
            if (t.TotalMinutes < 1) return "刚刚";
            return t.TotalHours < 1 ? (int)t.TotalMinutes + " 分钟前" : (int)t.TotalHours + " 小时前";
        }

        void OpenSessions()
        {
            if (sessionsWin != null && sessionsWin.IsVisible) { sessionsWin.Activate(); return; }
            sessionsWin = new SessionsWindow(SessionRows);
            sessionsWin.Show();
            var wa = MyWorkArea();
            double w = sessionsWin.ActualWidth, h = sessionsWin.ActualHeight;
            double x = Left + (Width + spriteW) / 2 - 8;
            if (x + w > wa.Right) x = Left + (Width - spriteW) / 2 - w + 8;
            sessionsWin.Left = Math.Max(wa.Left, Math.Min(x, wa.Right - w));
            sessionsWin.Top = Math.Max(wa.Top, Math.Min(Top + BubbleArea, wa.Bottom - h));
        }

        void UpdateChip()
        {
            var rows = SessionRows();
            bool show = rows.Count >= 2;
            chip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) return;
            chipText.Text = rows.Count + " 个会话";
            bool wait = rows.Any(r => r[3] == "waiting");
            var bg = wait ? ChipWaitBg : ChipNormalBg;
            if (chip.Background != bg) chip.Background = bg;
        }

        // ------------------------------------------------------------ 演示

        void RunDemo()
        {
            const string sid = "__demo__";
            var steps = new List<KeyValuePair<int, Action>>();
            Action<string, string, int> st = (state, text, imp) =>
            {
                Session s;
                if (!sessions.TryGetValue(sid, out s)) { s = new Session(); sessions[sid] = s; }
                s.State = state; s.Last = DateTime.Now;
                Say(text, Math.Max(imp, 1), 2600, true);
            };
            steps.Add(new KeyValuePair<int, Action>(0, () => { Overlay("waving", 2); Say("演示开始～这是打招呼", 1, 2600, true); }));
            steps.Add(new KeyValuePair<int, Action>(2800, () => st("running", "running：思考 / 使用工具中", 1)));
            steps.Add(new KeyValuePair<int, Action>(5800, () => st("waiting", "waiting：需要你确认权限", 2)));
            steps.Add(new KeyValuePair<int, Action>(8800, () => { st("running", "工具出错时会这样…", 1); Overlay("failed", 1); }));
            steps.Add(new KeyValuePair<int, Action>(11300, () => { st("review", "review：完成啦，等你验收", 1); Overlay("jumping", 1); Fireflies(8); }));
            steps.Add(new KeyValuePair<int, Action>(14500, () => st("failed", "failed：请求失败", 2)));
            steps.Add(new KeyValuePair<int, Action>(17500, () => { sessions.Remove(sid); Overlay("running-right", 2); Overlay("running-left", 2); Say("拖动时会朝拖动方向跑", 1, 2600, true); }));
            steps.Add(new KeyValuePair<int, Action>(20500, () => { Say("移动鼠标，我会看向你～演示结束", 1, 3000, true); }));
            foreach (var step in steps)
            {
                var a = step.Value;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(step.Key, 1)) };
                timer.Tick += (s, e) => { timer.Stop(); a(); };
                timer.Start();
            }
        }

        void SnapElement(FrameworkElement el, string file)
        {
            Directory.CreateDirectory(Program.SnapDir);
            var rtb = new RenderTargetBitmap((int)Math.Ceiling(el.ActualWidth), (int)Math.Ceiling(el.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            var host = new DrawingVisual();
            using (var dc = host.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                dc.DrawRectangle(new VisualBrush(el), null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
            }
            rtb.Render(host);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var f = File.Create(System.IO.Path.Combine(Program.SnapDir, file))) enc.Save(f);
        }

        void StartSnapshots()
        {
            Directory.CreateDirectory(Program.SnapDir);
            int n = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
            timer.Tick += (s, e) =>
            {
                if (++n > 30) { timer.Stop(); return; }
                var rtb = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth), (int)Math.Ceiling(ActualHeight), 96, 96, PixelFormats.Pbgra32);
                rtb.Render(root);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using (var f = File.Create(System.IO.Path.Combine(Program.SnapDir, "snap-" + n.ToString("00") + "-" + curAnim + ".png"))) enc.Save(f);
            };
            timer.Start();
        }

        // ------------------------------------------------------------ Win32

        const int WM_DISPLAYCHANGE = 0x007E, WM_DPICHANGED = 0x02E0;
        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_DPICHANGED || msg == WM_DISPLAYCHANGE) RefreshDipScale();
            return IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, int flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
        const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    }
}
