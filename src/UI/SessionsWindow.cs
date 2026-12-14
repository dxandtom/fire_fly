using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FireflyPet
{
    public class SessionsWindow : Window
    {
        static readonly Brush Ink = Growth.Frozen(Color.FromRgb(0x24, 0x34, 0x3A));
        static readonly Brush Muted = Growth.Frozen(Color.FromRgb(0x58, 0x6B, 0x72));
        static readonly Brush PageBg = Growth.Frozen(Color.FromRgb(0xF4, 0xF8, 0xF7));
        static readonly Brush Hover = Growth.Frozen(Color.FromRgb(0xE0, 0xF2, 0xED));
        static readonly Brush Wait = Growth.Frozen(Color.FromRgb(0xA4, 0x59, 0x09));
        static readonly Brush Fail = Growth.Frozen(Color.FromRgb(0xB6, 0x3E, 0x45));
        static readonly Brush Review = Growth.Frozen(Color.FromRgb(0x0B, 0x76, 0x60));
        static readonly Brush Run = Growth.Frozen(Color.FromRgb(0x26, 0x66, 0xA6));
        const string Guide = "点击会话切回窗口   ·   Esc 关闭";

        readonly Func<List<string[]>> rows;
        readonly Action<string[]> focused;
        readonly Func<string, string, int> focusApp;
        readonly StackPanel list = new StackPanel { Background = Brushes.Transparent };
        readonly TextBlock empty = new TextBlock { Text = "现在没有进行中的会话～", Margin = new Thickness(8), Foreground = Muted };
        readonly TextBlock hint = new TextBlock { Text = Guide, Foreground = Muted, FontSize = 12, Margin = new Thickness(8, 6, 0, 0) };
        readonly Dictionary<string, SessionRow> entries = new Dictionary<string, SessionRow>(StringComparer.Ordinal);
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        bool done, focusing;
        SessionRow retry;

        public SessionsWindow(Func<List<string[]>> rows) : this(rows, null) { }

        public SessionsWindow(Func<List<string[]>> rows, Action<string[]> focused) : this(rows, focused, Desk.FocusApp) { }

        internal SessionsWindow(Func<List<string[]>> rows, Action<string[]> focused, Func<string, string, int> focusApp)
        {
            this.rows = rows;
            this.focused = focused;
            this.focusApp = focusApp;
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
            UseLayoutRounding = true;
            var body = new StackPanel { Width = 332, Margin = new Thickness(8, 6, 8, 10) };
            body.Children.Add(empty);
            body.Children.Add(new ScrollViewer {
                Content = list, MaxHeight = 416, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
            });
            body.Children.Add(hint);
            Content = body;

            timer.Tick += RefreshRows;
            Loaded += (s, e) => { if (!done) timer.Start(); };
            Closing += (s, e) => done = true;
            Closed += (s, e) => { done = true; timer.Stop(); timer.Tick -= RefreshRows; };
            Deactivated += (s, e) => { if (!focusing) Done(); };
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) { e.Handled = true; Done(); } };
            Fill();
        }

        void Done() { if (done) return; done = true; Close(); }

        void RefreshRows(object sender, EventArgs e)
        {
            if (!done && !focusing) Fill();
        }

        static string KeyFor(string[] r, HashSet<string> seen)
        {
            if (r.Length > 6 && !string.IsNullOrEmpty(r[6])) return "sid:" + r[6];
            // 旧调用没有 sid，同应用同项目按出现次序区分。
            string prefix = "legacy:" + (r.Length > 4 ? r[4] : "") + "\0" + (r.Length > 5 ? r[5] : r[0]) + "\0";
            int index = 0;
            while (seen.Contains(prefix + index)) index++;
            return prefix + index;
        }

        void Fill()
        {
            var data = rows();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var order = new List<SessionRow>(data.Count);
            // 鼠标停留或按住时，只更新内容，新行追加到末尾，消失的行原地禁用。
            bool pinned = list.IsMouseOver || list.IsMouseCaptureWithin;
            foreach (var r in data)
            {
                string key = KeyFor(r, seen);
                if (!seen.Add(key)) continue;
                SessionRow row;
                if (!entries.TryGetValue(key, out row))
                {
                    row = new SessionRow(key);
                    row.Click += OnRowClick;
                    entries.Add(key, row);
                    if (pinned) list.Children.Add(row);
                }
                row.Update(r);
                order.Add(row);
            }
            for (int i = list.Children.Count - 1; i >= 0; i--)
            {
                var row = (SessionRow)list.Children[i];
                if (seen.Contains(row.Key)) continue;
                if (retry == row) ShowHint(null, Guide, Muted);
                if (pinned) { row.Expire(); continue; }
                list.Children.RemoveAt(i);
                entries.Remove(row.Key);
            }
            if (!pinned)
            {
                for (int i = 0; i < order.Count; i++)
                {
                    var row = order[i];
                    if (i < list.Children.Count && list.Children[i] == row) continue;
                    if (row.Parent == list) list.Children.Remove(row);
                    list.Children.Insert(i, row);
                }
            }
            var visibility = list.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (empty.Visibility != visibility) empty.Visibility = visibility;
        }

        void ShowHint(SessionRow row, string text, Brush color)
        {
            if (retry != null) retry.MarkRetry(null);
            retry = row;
            if (retry != null) retry.MarkRetry(color);
            hint.Text = text;
            hint.Foreground = color;
        }

        void OnRowClick(object sender, RoutedEventArgs e)
        {
            var row = (SessionRow)sender;
            var current = row.Data;
            if (done || focusing || current == null) return;
            focusing = true; // FocusApp 可能同步触发 Deactivated。
            try
            {
                int result;
                try
                {
                    result = focusApp(current.Length > 4 ? current[4] : "", current.Length > 5 ? current[5] : current[0]);
                }
                catch (Exception)
                {
                    ShowHint(row, "切换出错，请再次点击该行重试", Fail);
                    return;
                }
                if (result == Desk.FocusOk)
                {
                    try { if (focused != null) focused(current); }
                    catch (Exception ex) { Program.Log("会话切换后的状态更新失败：" + ex.GetType().Name); }
                    finally { Done(); }
                }
                else if (result == Desk.FocusFlashed)
                    ShowHint(row, "请点任务栏中闪烁的窗口，或再点该行重试", Wait);
                else if (result == Desk.FocusNotFound)
                    ShowHint(row, "未找到窗口，请打开对应项目后再点该行重试", Fail);
                else
                    ShowHint(row, "未能切换窗口，请再次点击该行重试", Fail);
            }
            finally { focusing = false; }
        }

        // 原生 Button 保留按下、捕获、松开和键盘激活的语义，只替换外观。
        sealed class SessionRow : Button
        {
            static readonly ControlTemplate Bare = new ControlTemplate(typeof(Button)) {
                VisualTree = new FrameworkElementFactory(typeof(ContentPresenter))
            };
            static readonly Geometry Pause = Geometry.Parse("M5,3 L5,13 M11,3 L11,13");
            static readonly Geometry Warning = Geometry.Parse("M8,1 L15,14 1,14 Z M8,6 L8,9 M8,11.5 L8,11.6");
            static readonly Geometry Check = Geometry.Parse("M2,8 L6,12 14,4");
            static readonly Geometry Active = Geometry.Parse("M2,3 L7,8 2,13 M9,3 L14,8 9,13");
            static readonly Geometry Idle = Geometry.Parse("M3,8 L13,8");
            static readonly Geometry Arrow = Geometry.Parse("M3,13 L13,3 M5,3 L13,3 13,11");

            static readonly Geometry Retry = Geometry.Parse("M14,7 A6,6 0 1 0 13,11 M14,2 L14,7 9,7");

            public readonly string Key;
            public string[] Data { get; private set; }
            readonly TextBlock project = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            readonly TextBlock state = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            readonly TextBlock time = new TextBlock { FontSize = 11.5, Foreground = Muted, Margin = new Thickness(8, 0, 0, 0) };
            readonly Path icon = Glyph(null, Muted);
            readonly Path arrow = Glyph(Arrow, Muted);
            string lastState;

            static Path Glyph(Geometry shape, Brush color)
            {
                return new Path {
                    Data = shape, Stroke = color, Width = 16, Height = 16, StrokeThickness = 1.8,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center
                };
            }

            public SessionRow(string key)
            {
                Key = key;
                Template = Bare;
                Cursor = Cursors.Hand;
                Foreground = Ink;
                var title = new DockPanel();
                DockPanel.SetDock(time, Dock.Right);
                title.Children.Add(time);
                title.Children.Add(project);
                var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                lines.Children.Add(title);
                lines.Children.Add(state);
                var panel = new DockPanel();
                icon.Margin = new Thickness(0, 0, 9, 0);
                panel.Children.Add(icon);
                arrow.Margin = new Thickness(10, 0, 0, 0);
                DockPanel.SetDock(arrow, Dock.Right);
                panel.Children.Add(arrow);
                panel.Children.Add(lines);
                var card = new Border {
                    Child = panel, Background = Brushes.White, CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(10, 0, 10, 0), MinHeight = 48, Margin = new Thickness(0, 2, 0, 2)
                };
                Content = card;
                MouseEnter += (s, e) => card.Background = Hover;
                MouseLeave += (s, e) => card.Background = Brushes.White;
            }

            public void MarkRetry(Brush color)
            {
                arrow.Data = color == null ? Arrow : Retry;
                arrow.Stroke = color ?? Muted;
            }

            public void Expire()
            {
                if (Data == null) return;
                Data = null;
                IsEnabled = false;
                Opacity = 0.55;
                state.Text = "会话已结束";
                state.ToolTip = null;
                time.Text = "";
            }

            public void Update(string[] r)
            {
                Data = r; // 即使文案相同，点击也必须传回最新的 sid 和 StateTs。
                if (!IsEnabled) { IsEnabled = true; Opacity = 1; }
                if (project.Text != r[0]) { project.Text = r[0]; project.ToolTip = r[0]; }
                if (state.Text != r[1]) { state.Text = r[1]; state.ToolTip = r[1]; }
                if (time.Text != r[2]) time.Text = r[2];
                if (lastState == r[3] && icon.Data != null) return;
                lastState = r[3];
                switch (lastState)
                {
                    case "waiting": SetState(Pause, Wait); break;
                    case "failed": SetState(Warning, Fail); break;
                    case "review": SetState(Check, Review); break;
                    case "running": SetState(Active, Run); break;
                    default: SetState(Idle, Muted); break;
                }
            }

            void SetState(Geometry shape, Brush color)
            {
                icon.Data = shape;
                icon.Stroke = state.Foreground = color;
            }
        }
    }
}
