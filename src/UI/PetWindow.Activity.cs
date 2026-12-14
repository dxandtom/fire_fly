using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FireflyPet
{
    public partial class PetWindow
    {
        const int ActivityLimit = 16;
        static readonly string[] ActivityApps = { "claude", "codex", "antigravity" };

        struct ActivityPulse
        {
            internal string Event;
            internal DateTime When;
        }

        sealed class ActivityTask
        {
            internal string App, Project, Outcome;
            internal DateTime When;
            internal TimeSpan? Elapsed;
            internal int Files, Commands;
        }

        // 与事件消费共用 UI 线程。只存展示所需的值，不保留事件对象。
        readonly ActivityPulse[] activityPulses = new ActivityPulse[ActivityApps.Length];
        readonly List<ActivityTask> activityTasks = new List<ActivityTask>(ActivityLimit);
        ActivityView activityView;

        static int ActivitySource(string app)
        {
            // 早期 Claude 事件没有 app 字段。
            if (string.IsNullOrEmpty(app)) return 0;
            for (int i = 0; i < ActivityApps.Length; i++)
                if (string.Equals(app, ActivityApps[i], StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        static string ActivityEvent(string ev)
        {
            switch (ev)
            {
                case "SessionStart": case "UserPromptSubmit": case "PreToolUse":
                case "PostToolUse": case "PostToolUseFailure": case "PermissionRequest":
                case "Notification": case "SubagentStart": case "SubagentStop":
                case "PreCompact": case "TaskCanceled": case "Stop": case "StopFailure":
                case "SessionEnd": return ev;
                default: return "其他事件";
            }
        }

        internal void RecordPulse(string app, string ev, DateTime when)
        {
            int i = ActivitySource(app);
            if (i < 0 || when < activityPulses[i].When) return;
            activityPulses[i] = new ActivityPulse { Event = ActivityEvent(ev), When = when };
        }

        static string ActivityProject(string project)
        {
            const string fallback = "未命名项目";
            string name = (project ?? "").Trim().TrimEnd('/', '\\');
            int slash = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
            name = name.Substring(slash + 1).Trim();
            Guid id;
            if (name.Length == 0 || name == "." || name == ".." || Guid.TryParse(name, out id)
                || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0) return fallback;
            var shortName = new StringInfo(name);
            return shortName.LengthInTextElements <= 24 ? name : shortName.SubstringByTextElements(0, 23) + "…";
        }

        internal void RememberTask(string app, string project, string outcome, DateTime when,
                                   TimeSpan? elapsed, int fileCount, int commandCount)
        {
            if (outcome != "已完成" && outcome != "已取消" && outcome != "出错了") return;
            int pos = 0;
            while (pos < activityTasks.Count && activityTasks[pos].When > when) pos++;
            if (pos == ActivityLimit) return;
            if (activityTasks.Count == ActivityLimit) activityTasks.RemoveAt(ActivityLimit - 1);
            int source = ActivitySource(app);
            activityTasks.Insert(pos, new ActivityTask {
                App = source < 0 ? "其他" : AppDisplayName(ActivityApps[source]),
                Project = ActivityProject(project), Outcome = outcome, When = when, Elapsed = elapsed,
                Files = Math.Max(0, fileCount), Commands = Math.Max(0, commandCount)
            });
            if (activityView != null) activityView.TasksChanged();
        }

        internal void OpenActivity(bool diagnostics)
        {
            if (isClosed) return;
            if (activityView == null)
            {
                var view = new ActivityView(this);
                activityView = view;
                view.Closed += delegate { activityView = null; };
                var area = MyWorkArea();
                view.Width = Math.Min(520, area.Width);
                view.Height = Math.Min(546, area.Height);
                view.MinWidth = Math.Min(410, view.Width);
                view.MinHeight = Math.Min(320, view.Height);
                double x = Left + (Width + spriteW) / 2 - 8;
                if (x + view.Width > area.Right) x = Left + (Width - spriteW) / 2 - view.Width + 8;
                view.Left = Math.Max(area.Left, Math.Min(x, area.Right - view.Width));
                view.Top = Math.Max(area.Top, Math.Min(Top + BubbleArea, area.Bottom - view.Height));
            }
            activityView.SelectPage(diagnostics);
            if (!activityView.IsVisible) activityView.Show();
            if (activityView.WindowState == WindowState.Minimized) activityView.WindowState = WindowState.Normal;
            activityView.Activate();
        }

        internal void CloseActivity()
        {
            if (activityView != null) activityView.Close();
        }

        sealed class ActivityView : Window
        {
            static readonly Brush Ink = Growth.Frozen(Color.FromRgb(0x2B, 0x33, 0x3A));
            static readonly Brush Muted = Growth.Frozen(Color.FromRgb(0x56, 0x68, 0x70));
            static readonly Brush Teal = Growth.Frozen(Color.FromRgb(0x10, 0x70, 0x61));
            static readonly Brush Mint = Growth.Frozen(Color.FromRgb(0xD7, 0xF2, 0xE9));
            static readonly Brush ErrorInk = Growth.Frozen(Color.FromRgb(0xAC, 0x3D, 0x47));

            readonly PetWindow pet;
            readonly StackPanel rows = new StackPanel();
            readonly ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            readonly Button recent = ActionButton("最近任务");
            readonly Button status = ActionButton("运行状态");
            readonly TextBlock timestamp = LabelText("", Muted);
            readonly TextBlock hint = LabelText("", Muted);
            readonly StackPanel actions = new StackPanel();
            readonly TextBlock feedback = LabelText("", Muted);
            bool diagnostics;
            string report;

            internal ActivityView(PetWindow owner)
            {
                pet = owner;
                WindowStyle = WindowStyle.ToolWindow;
                WindowStartupLocation = WindowStartupLocation.Manual;
                Topmost = true;
                ShowInTaskbar = false;
                UseLayoutRounding = true;
                FontFamily = new FontFamily("Microsoft YaHei UI");
                FontSize = 13;
                Background = Growth.Frozen(Color.FromRgb(0xF4, 0xF8, 0xF7));

                var body = new DockPanel { Margin = new Thickness(16, 14, 16, 12) };
                var header = new DockPanel();
                var refresh = ActionButton("刷新");
                recent.Click += delegate { SelectPage(false); };
                status.Click += delegate { SelectPage(true); };
                refresh.Click += delegate { RefreshPage(); };
                DockPanel.SetDock(refresh, Dock.Right);
                header.Children.Add(refresh);
                header.Children.Add(recent);
                header.Children.Add(status);
                timestamp.ToolTip = "快照时间，按 F5 刷新";
                timestamp.HorizontalAlignment = HorizontalAlignment.Right;
                timestamp.Margin = new Thickness(0, 0, 10, 0);
                header.Children.Add(timestamp);
                DockPanel.SetDock(header, Dock.Top);
                body.Children.Add(header);
                hint.Margin = new Thickness(2, 12, 0, 12);
                hint.TextWrapping = TextWrapping.Wrap;
                DockPanel.SetDock(hint, Dock.Top);
                body.Children.Add(hint);

                var tools = new StackPanel { Orientation = Orientation.Horizontal };
                var copy = ActionButton("复制脱敏信息");
                var test = ActionButton("发送测试事件");
                copy.ToolTip = "只复制本页状态，不含项目名、路径或任务内容";
                test.ToolTip = "在本地模拟事件并预览气泡，不写入存档，也不会改变真实连接状态";
                copy.Click += delegate {
                    try { Clipboard.SetText(report); feedback.Text = "已复制本页状态，不含项目名、路径或任务内容。"; }
                    catch (System.Runtime.InteropServices.ExternalException) { feedback.Text = "剪贴板暂不可用，请重试。"; }
                };
                test.Click += delegate {
                    if (!CheckSample()) { feedback.Text = "本地测试事件解析失败。"; return; }
                    bool show = pet.IsVisible && pet.cfg.Bubbles != "off" && !pet.ReadingImportant(DateTime.Now)
                        && pet.bubbleQueue.Count == 0 && !pet.bubbleHover;
                    if (show) pet.Say("收到本地测试事件啦～", 1, 3000, true);
                    feedback.Text = "本地解析通过，未测试外部 Hook。" +
                        (show ? "已发送预览气泡。" : "桌宠隐藏、气泡关闭或有提示正在显示，已跳过预览。");
                };
                tools.Children.Add(copy);
                tools.Children.Add(test);
                feedback.TextWrapping = TextWrapping.Wrap;
                feedback.Margin = new Thickness(2, 7, 0, 0);
                actions.Children.Add(tools);
                actions.Children.Add(feedback);
                DockPanel.SetDock(actions, Dock.Bottom);
                body.Children.Add(actions);
                scroll.Content = rows;
                body.Children.Add(scroll);
                Content = body;
                PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                    if (e.Key == Key.Escape) { e.Handled = true; Close(); }
                    else if (e.Key == Key.F5) { e.Handled = true; RefreshPage(); }
                };
            }

            static Button ActionButton(string text)
            {
                return new Button {
                    Content = text, Padding = new Thickness(13, 6, 13, 6),
                    Background = Brushes.White, Foreground = Ink, BorderThickness = new Thickness(0),
                    Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand
                };
            }

            static TextBlock LabelText(string text, Brush color)
            {
                return new TextBlock {
                    Text = text, Foreground = color, VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
            }

            static void Highlight(Button button, bool selected)
            {
                button.Background = selected ? Mint : Brushes.White;
                button.Foreground = selected ? Teal : Ink;
                button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            }

            internal void SelectPage(bool showStatus)
            {
                diagnostics = showStatus;
                Title = diagnostics ? "流萤 · 运行状态" : "流萤 · 最近任务";
                Highlight(recent, !diagnostics);
                Highlight(status, diagnostics);
                actions.Visibility = diagnostics ? Visibility.Visible : Visibility.Collapsed;
                hint.Text = diagnostics
                    ? "仅显示本次启动收到的最近事件，无法据此判断 Hook 连接状态。"
                    : "仅在本次启动期间保留最近 " + ActivityLimit + " 条任务，退出后清空。";
                RefreshPage();
                scroll.ScrollToTop();
            }

            bool updatePending;
            internal void TasksChanged()
            {
                if (diagnostics || updatePending) return;
                updatePending = true;
                Dispatcher.BeginInvoke(new Action(delegate {
                    updatePending = false;
                    if (IsVisible && !diagnostics) RefreshPage();
                }));
            }

            void RefreshPage()
            {
                timestamp.Text = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                rows.Children.Clear();
                if (diagnostics) RenderStatus();
                else RenderTasks();
            }

            StackPanel Card()
            {
                var content = new StackPanel();
                rows.Children.Add(new Border {
                    Child = content, Background = Brushes.White, CornerRadius = new CornerRadius(9),
                    Margin = new Thickness(0, 0, 4, 8), Padding = new Thickness(14, 9, 14, 9)
                });
                return content;
            }

            static void Pair(StackPanel parent, string left, string right, Brush color, bool heading)
            {
                var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                var value = LabelText(right, color);
                value.Margin = new Thickness(10, 0, 0, 0);
                DockPanel.SetDock(value, Dock.Right);
                row.Children.Add(value);
                var key = LabelText(left, heading ? Ink : Muted);
                if (heading) { key.FontWeight = FontWeights.SemiBold; key.FontSize = 14; }
                else key.TextWrapping = TextWrapping.Wrap;
                row.Children.Add(key);
                parent.Children.Add(row);
            }

            static string Duration(TimeSpan? elapsed)
            {
                if (!elapsed.HasValue || elapsed.Value < TimeSpan.Zero) return "";
                var t = elapsed.Value;
                if (t.TotalSeconds < 1) return "不到 1 秒";
                if (t.TotalMinutes < 1) return t.Seconds + " 秒";
                if (t.TotalHours < 1) return t.Minutes + " 分 " + t.Seconds + " 秒";
                return (int)t.TotalHours + " 小时 " + t.Minutes + " 分";
            }

            static string Stamp(DateTime time)
            {
                return time.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            }

            void RenderTasks()
            {
                if (pet.activityTasks.Count == 0)
                {
                    var card = Card();
                    card.Children.Add(LabelText("本次启动暂无任务结果", Ink));
                    card.Children.Add(LabelText("任务完成、取消或出错后会显示在这里。", Muted));
                    return;
                }
                foreach (var task in pet.activityTasks)
                {
                    var card = Card();
                    var color = task.Outcome == "已完成" ? Teal : task.Outcome == "出错了" ? ErrorInk : Muted;
                    Pair(card, task.Project, task.Outcome, color, true);
                    string duration = Duration(task.Elapsed);
                    string detail = task.App + (duration.Length == 0 ? "" : "  ·  " + duration)
                        + "  ·  文件 " + task.Files + "  ·  命令 " + task.Commands;
                    Pair(card, detail, Stamp(task.When), Muted, false);
                }
            }

            // 复制内容与本页快照同源。这里不接受原始事件、项目名或异常消息。
            static void StatusLine(StackPanel card, StringBuilder text, string name, string value)
            {
                Pair(card, name, value, Ink, false);
                text.Append(name).Append("  ").AppendLine(value);
            }

            void RenderStatus()
            {
                var text = new StringBuilder("流萤  ·  运行状态  ").AppendLine(timestamp.Text);
                text.AppendLine("本次启动最近事件（不判断 Hook 连接状态）");
                var sources = Card();
                for (int i = 0; i < ActivityApps.Length; i++)
                {
                    var pulse = pet.activityPulses[i];
                    string last = pulse.Event == null ? "本次尚无事件" : pulse.Event + "    " + Stamp(pulse.When);
                    StatusLine(sources, text, AppDisplayName(ActivityApps[i]), last);
                }
                var resources = Card();
                var version = typeof(PetWindow).Assembly.GetName().Version;
                StatusLine(resources, text, "程序版本", version.Major == 0 ? "开发构建" : version.ToString(3));
                StatusLine(resources, text, "内存工作集", WorkingSetText());
                StatusLine(resources, text, "待处理队列", QueueSize(pet.eventsFile));
                StatusLine(resources, text, "处理中队列", QueueSize(pet.processingFile));

                var monitors = Card();
                StatusLine(monitors, text, "事件监视器", WatchState(pet.eventsWatcher, pet.watcherRestartPending));
                StatusLine(monitors, text, "配置监视器", WatchState(pet.configWatcher, pet.configWatcherRestartPending));
                var retry = pet.retryStatsAt;
                StatusLine(monitors, text, "存档重试", retry == DateTime.MinValue ? "无待重试"
                    : retry <= DateTime.UtcNow ? "等待重试" : "计划于 " + retry.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                report = text.ToString();
                feedback.Text = "本地自检只读写内存样例，不验证真实 Hook 连接。";
            }

            static string WatchState(FileSystemWatcher watcher, int restarting)
            {
                if (restarting != 0) return "等待重启";
                return watcher != null && watcher.EnableRaisingEvents ? "已启用" : "未启用";
            }

            static string WorkingSetText()
            {
                try
                {
                    using (var current = Process.GetCurrentProcess())
                        return (current.WorkingSet64 / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MiB";
                }
                catch (Exception) { return "暂不可用"; }
            }

            static string QueueSize(string path)
            {
                try
                {
                    long bytes = new FileInfo(path).Length;
                    return bytes < 1024 ? bytes + " 字节"
                        : (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KiB";
                }
                catch (FileNotFoundException) { return "0 字节"; }
                catch (IOException) { return "暂不可用"; }
                catch (UnauthorizedAccessException) { return "无法读取"; }
                catch (System.Security.SecurityException) { return "无法读取"; }
            }

            // 只验证独立的 JSONL 内存队列及事件识别，不进入真实事件处理流程。
            internal static bool CheckSample()
            {
                try
                {
                    const string sample = "{\"app\":\"codex\",\"ev\":\"SessionStart\"}\n{\"app\":\"codex\",\"ev\":\"Stop\"}\n";
                    byte[] bytes = Encoding.UTF8.GetBytes(sample);
                    using (var queue = new MemoryStream())
                    {
                        queue.Write(bytes, 0, bytes.Length);
                        queue.Position = 0;
                        using (var reader = EventLines(queue, queue.Length).GetEnumerator())
                        {
                            foreach (string expected in new[] { "SessionStart", "Stop" })
                            {
                                if (!reader.MoveNext()) return false;
                                var entry = Json.Parse(reader.Current);
                                if (entry == null || ActivitySource(Json.Str(entry, "app")) != 1
                                    || ActivityEvent(Json.Str(entry, "ev")) != expected) return false;
                            }
                            return !reader.MoveNext();
                        }
                    }
                }
                catch (Exception) { return false; }
            }
        }
    }
}
