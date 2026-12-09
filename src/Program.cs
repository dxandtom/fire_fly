// 流萤 · Claude Code 桌宠 — 入口、守护进程与开机自启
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
                else if (args[i] == "--focus-app" && i + 1 < args.Length)
                {
                    string focusApp = args[++i];
                    string focusProj = (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) ? args[++i] : "";
                    return Desk.FocusApp(focusApp, focusProj);
                }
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

        static void CleanOldBinaries()
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(AppDir)) dirs.Add(AppDir.TrimEnd('\\', '/'));
            if (!string.IsNullOrEmpty(AppDomain.CurrentDomain.BaseDirectory))
                dirs.Add(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/'));
            if (!string.IsNullOrEmpty(DataDir))
                dirs.Add(System.IO.Path.Combine(DataDir, "app"));
            foreach (string dir in dirs)
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (string f in Directory.GetFiles(dir, "FireflyPet.exe*.old"))
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
                catch { }
            }
        }

        // 单独成方法：守护模式不会因 JIT 编译 Main 而加载 WPF
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static int RunPet(bool demo)
        {
            bool created;
            using (var mutex = new Mutex(true, PetMutex, out created))
            {
                if (!created) return 0;
                CleanOldBinaries();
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
                    bool up = AnyHostDesktopRunning();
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
            path = (path ?? "").ToLowerInvariant();
            return path.EndsWith("\\claude.exe") && !path.Contains("\\claude-code\\") && !path.Contains("\\.local\\") && !path.Contains("\\npm\\");
        }

        public static bool IsAntigravityDesktopPath(string path)
        {
            path = (path ?? "").ToLowerInvariant();
            return path.EndsWith("\\antigravity.exe") && !path.Contains("\\node_modules\\") && !path.Contains("\\npm\\");
        }

        public static bool IsCodexDesktopPath(string path)
        {
            path = (path ?? "").ToLowerInvariant();
            if (!path.EndsWith("\\codex.exe")) return false;
            if (path.Contains("\\npm\\") || path.Contains("\\node_modules\\") || path.Contains("\\.local\\")
                || path.Contains("\\.cargo\\") || path.Contains("\\scoop\\") || path.Contains("\\winget\\links\\")
                || path.Contains("\\resources\\") || path.Contains("\\vendor\\"))
                return false;
            return true;
        }

        public static bool IsHostDesktopPath(string path)
        {
            return IsDesktopPath(path) || IsAntigravityDesktopPath(path) || IsCodexDesktopPath(path);
        }

        static volatile int knownHostDesktop;
        static readonly Dictionary<int, bool> hostCache = new Dictionary<int, bool>();
        static readonly string[] HostExes = { "claude.exe", "antigravity.exe", "codex.exe" };

        // 检测 Claude / Antigravity / Codex 任意桌面端是否在运行：优先复查已缓存 PID，失效时单次快照扫描
        public static bool AnyHostDesktopRunning()
        {
            int pid = knownHostDesktop;
            if (pid != 0 && IsHostDesktopPath(ImagePath(pid, true))) return true;
            pid = HostDesktopPids().FirstOrDefault();
            knownHostDesktop = pid;
            return pid != 0;
        }

        public static HashSet<int> HostDesktopPids()
        {
            var pids = new HashSet<int>();
            lock (hostCache)
            {
                var alive = PidsNamedAny(HostExes);
                foreach (int pid in hostCache.Keys.Where(k => !alive.Contains(k)).ToList()) hostCache.Remove(pid);
                foreach (int pid in alive)
                {
                    bool desk;
                    if (!hostCache.TryGetValue(pid, out desk))
                    {
                        string path = ImagePath(pid);
                        desk = IsHostDesktopPath(path);
                        if (path.Length > 0) hostCache[pid] = desk;
                    }
                    if (desk) pids.Add(pid);
                }
            }
            return pids;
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
            return PidsNamedAny(new[] { exe });
        }

        static HashSet<int> PidsNamedAny(string[] exes)
        {
            var pids = new HashSet<int>();
            IntPtr snap = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return pids;
            try
            {
                var e = new PROCESSENTRY32 { dwSize = Marshal.SizeOf(typeof(PROCESSENTRY32)) };
                for (bool ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
                {
                    for (int i = 0; i < exes.Length; i++)
                    {
                        if (string.Equals(e.szExeFile, exes[i], StringComparison.OrdinalIgnoreCase))
                        {
                            pids.Add(e.th32ProcessID);
                            break;
                        }
                    }
                }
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
}
