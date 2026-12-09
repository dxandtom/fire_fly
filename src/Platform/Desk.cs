// 桌面与窗口工具：智能切窗、全屏检测、多端进程识别
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace FireflyPet
{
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

        // Win11 置顶自愈：温和拉回顶层，不抢焦点、不改变位置与尺寸
        public static bool EnsureTopmostNoActivate(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            return SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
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
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;
        [DllImport("user32.dll", SetLastError = true)] static extern bool SetWindowPos(IntPtr h, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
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
}
