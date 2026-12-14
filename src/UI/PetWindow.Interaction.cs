using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FireflyPet
{
    public partial class PetWindow
    {
        // 只在本次运行生效，不改用户的气泡、通知、全屏和隐藏偏好。
        DateTime focusUntilUtc, stepAsideUntilUtc;
        bool FocusQuiet { get { return DateTime.UtcNow < focusUntilUtc; } }
        string FocusLabel()
        {
            var left = (int)Math.Ceiling((focusUntilUtc - DateTime.UtcNow).TotalMinutes);
            return left > 0 ? "结束专注（还剩 " + left + " 分钟）" : "专注 30 分钟";
        }

        void ToggleFocus()
        {
            if (FocusQuiet) { focusUntilUtc = DateTime.MinValue; return; }
            focusUntilUtc = DateTime.UtcNow.AddMinutes(30);
            toolBurst = null;
            KeepImportantQueue();
            if (!bubbleSticky && bubbleImportance < 2 && !bubbleHover) bubbleUntil = DateTime.MinValue;
        }

        bool CanStepAside()
        {
            return !pressed && !dragging && !throwing && !ballOn && !gameOn;
        }

        void StepAside()
        {
            if (!IsVisible || !CanStepAside()) return;
            stepAsideUntilUtc = DateTime.UtcNow.AddSeconds(10);
            autoHidden = false;
            Hide();
        }

        bool AwaitingReturn(bool full, DateTime utc)
        {
            if (stepAsideUntilUtc == DateTime.MinValue) return false;
            if (IsVisible) { stepAsideUntilUtc = DateTime.MinValue; return false; }
            if (utc < stepAsideUntilUtc || full) return true;
            stepAsideUntilUtc = DateTime.MinValue;
            autoHidden = true; // 复用退出全屏后的恢复路径。
            return false;
        }

        void AddActivityMenu(ContextMenu menu)
        {
            var recent = new MenuItem { Header = "最近任务…" };
            recent.Click += (s, e) => OpenActivity(false);
            menu.Items.Add(recent);
            var focus = new MenuItem { Header = FocusLabel(), IsCheckable = true, IsChecked = FocusQuiet,
                ToolTip = "专注期间只主动提示授权、出错和任务完成。点击可以随时结束。" };
            focus.Click += (s, e) => ToggleFocus();
            menu.Items.Add(focus);
        }

        // 靠近工作区时才吸附，保留气泡和徽章空间。按住 Shift 可以精确摆放。
        static double SnapAxis(double value, double start, double end)
        {
            if (end < start) return value;
            double nearest = Math.Abs(value - start) < Math.Abs(value - end) ? start : end;
            return Math.Abs(value - nearest) <= 10 ? nearest : value;
        }

        void SnapAfterDrag()
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;
            var area = MyWorkArea();
            Left = SnapAxis(Left, area.Left, area.Right - Width);
            Top = SnapAxis(Top, area.Top, area.Bottom - Height);
        }

        // 点击已成功切换窗口不等于同意授权。待确认的气泡只由对应会话的新事件解除。
        void SessionFocused(string[] row)
        {
            long ts;
            if (row == null || row.Length < 8 || !long.TryParse(row[7], out ts)) return;
            Session s;
            if (sessions.TryGetValue(row[6], out s) && s.StateTs == ts && row[3] == "review" && s.State == "review")
                s.State = "idle";
        }

        bool ReadingImportant(DateTime now)
        {
            return bubbleSticky || (bubbleImportance >= 2 && (bubbleHover || now < bubbleUntil));
        }

        void KeepImportantQueue()
        {
            int count = bubbleQueue.Count;
            while (count-- > 0)
            {
                BubbleItem item = bubbleQueue.Dequeue();
                if (item.Importance >= 2) bubbleQueue.Enqueue(item);
            }
            lastQueuedBubbleText = null;
        }

        bool StillRelevant(SpeechTag tag)
        {
            if (tag == null) return true;
            Session source;
            if (!sessions.TryGetValue(tag.Sid, out source)) return false;
            if (tag.Status == "待验收") return source.State == "review" && source.StateTs == tag.StateTs;
            if (tag.Status == "出错了") return source.State == "failed" && source.StateTs == tag.StateTs;
            if (tag.Status == "思考中" || tag.Status == "工具出错") return source.State == "running";
            return true;
        }

        // 高频明细只保留最近一组。计数仍由 Apply 逐条处理，不合并权限、失败或完成事件。
        sealed class ToolBurst
        {
            public Session Owner;
            public string Sid, Name, FirstText;
            public int Count;
            public double Updated, Next;
            public bool Pending;
        }
        ToolBurst toolBurst;
        double nextToolBubbleAt;

        void NoteTool(Session source, string sid, string tool, string detail)
        {
            if (FocusQuiet || cfg.Bubbles != "all" || bubbleSticky) return;
            double now = clock.Elapsed.TotalMilliseconds;
            var b = toolBurst;
            if (b == null || b.Owner != source || b.Name != tool || now - b.Updated > 2000)
            {
                toolBurst = b = new ToolBurst { Owner = source, Sid = sid, Name = tool,
                    FirstText = ToolText(tool, detail), Next = nextToolBubbleAt };
            }
            b.Count++;
            b.Updated = now;
            b.Pending = true;
            if (b.Count == 1) FlushToolBurst(now);
        }

        static string ToolCountText(string tool, int count)
        {
            switch (tool)
            {
                case "Read": return "连续读取文件 " + count + " 次";
                case "Grep": case "Glob": return "连续搜索 " + count + " 次";
                case "Write": case "Edit": case "MultiEdit": return "连续编辑文件 " + count + " 次";
                case "Bash": case "PowerShell": return "连续执行 " + count + " 条命令";
                default: return "连续调用 " + Config.SafeTruncate(tool, 20) + " " + count + " 次";
            }
        }

        void FlushToolBurst(double now)
        {
            var b = toolBurst;
            if (b == null) return;
            if (now - b.Updated > 3000 || b.Owner.State != "running" || FocusQuiet || bubbleSticky || cfg.Bubbles != "all")
            {
                toolBurst = null;
                return;
            }
            if (!b.Pending || now < b.Next || bubbleHover || bubbleQueue.Count > 0 ||
                (bubbleImportance > 0 && DateTime.Now < bubbleUntil)) return;
            b.Pending = false;
            // 不同工具或并发会话交替时也限制频率，避免频繁切换项目名。
            nextToolBubbleAt = b.Next = now + 850;
            Tell(b.Owner, b.Sid, "工作中", b.Count == 1 ? b.FirstText : ToolCountText(b.Name, b.Count), 0, 3000);
        }
    }
}
