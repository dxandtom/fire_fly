using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FireflyPet
{
    public partial class PetWindow
    {
        sealed class SpeechTag
        {
            public string Sid, Label, Status;
            public long StateTs;
        }
        SpeechTag activeTag;
        Grid speechHeader;
        TextBlock speechProject, speechState;
        Border speechPill;
        DateTime ambiguousToastUntil;
        Session lastToastSource;
        static readonly Brush[] SourceInk = SolidSteps(Color.FromRgb(0x32, 0x67, 0x5E));
        static readonly Brush[] StatusMint = SolidSteps(Color.FromRgb(0xCC, 0xEF, 0xE6));
        static readonly Brush[] StatusGold = SolidSteps(Color.FromRgb(0xFF, 0xDF, 0xAA));
        static readonly Brush[] StatusRose = SolidSteps(Color.FromRgb(0xFF, 0xDA, 0xD5));

        UIElement BuildSpeechContent()
        {
            var content = new StackPanel();
            speechHeader = new Grid { Visibility = Visibility.Collapsed, MinWidth = 174, Margin = new Thickness(0, 0, 0, 2) };
            speechHeader.ColumnDefinitions.Add(new ColumnDefinition());
            speechHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            speechProject = new TextBlock { FontFamily = bubbleText.FontFamily, FontSize = 11.5, FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            speechState = new TextBlock { FontFamily = bubbleText.FontFamily, FontSize = 11, FontWeight = FontWeights.SemiBold };
            speechPill = new Border { CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 1, 6, 1), Child = speechState };
            Grid.SetColumn(speechPill, 1);
            speechHeader.Children.Add(speechProject);
            speechHeader.Children.Add(speechPill);
            content.Children.Add(speechHeader);
            content.Children.Add(bubbleText);
            return content;
        }

        void TintSpeechHeader(double alpha)
        {
            if (activeTag == null) return;
            speechProject.Foreground = Step(SourceInk, alpha);
            speechState.Foreground = Step(BubbleInk, alpha);
            speechPill.Background = Step(activeTag.Status == "待确认" ? StatusGold : activeTag.Status == "出错了" ? StatusRose : StatusMint, alpha);
        }

        void SetSpeechHeader(SpeechTag tag, string text)
        {
            activeTag = tag;
            speechHeader.Visibility = tag == null ? Visibility.Collapsed : Visibility.Visible;
            bubbleText.TextAlignment = tag == null ? TextAlignment.Center : TextAlignment.Left;
            bubbleText.MaxHeight = tag == null ? 52 : 36;
            bool finished = tag != null && tag.Status == "待验收";
            bubbleText.FontSize = tag == null || finished ? 12 : 13;
            bubble.ToolTip = tag == null ? text : tag.Label + " · " + tag.Status + Environment.NewLine + text;
            if (tag == null) return;
            speechProject.Text = tag.Label;
            speechState.Text = finished ? tag.Status + "  +" + Growth.XpComplete + " XP" : tag.Status;
            TintSpeechHeader(bubbleAlpha);
        }

        static string SpeechKey(SpeechTag tag, string text)
        {
            return tag == null ? text : tag.Sid + "\n" + tag.Status + "\n" + text;
        }

        void Tell(Session s, string sid, string status, string text, int importance, int ms)
        {
            string project = s.Project ?? "";
            string label = project.StartsWith("[", StringComparison.Ordinal) ? FormatProject(s, true) :
                AppDisplayName(s.App) + (project.Length == 0 ? "" : " · " + project);
            SayTagged(text, importance, ms, false, new SpeechTag { Sid = sid, Label = label, Status = status, StateTs = s.StateTs });
        }

        void SyncBubbleMode()
        {
            if (cfg.Bubbles != "off")
            {
                if (!bubbleSticky) RestorePendingWait(null);
                return;
            }
            ClearBubbleQueue();
            bubbleSticky = bubbleHover = false;
            stickySid = "";
            bubbleRemainMs = 0;
            bubbleUntil = DateTime.MinValue;
            SetBubbleAlpha(0);
        }

        void PendingWait(Session s, string sid, string text)
        {
            s.WaitMessage = text;
            s.WaitVisited = false;
            if (bubbleSticky && stickySid != sid) return;
            Tell(s, sid, "待确认", text, 2, 0);
            if (bubbleSticky) stickySid = sid;
        }

        bool RestorePendingWait(string excludingSid)
        {
            Session previous;
            if (excludingSid != null && sessions.TryGetValue(excludingSid, out previous))
                previous.WaitVisited = true;
            if (cfg.Bubbles == "off") return false;
            if (bubbleSticky && stickySid != excludingSid) return true;
            var next = sessions.Where(x => x.Key != excludingSid && x.Value.State == "waiting" && !x.Value.WaitVisited)
                .OrderBy(x => x.Value.Last).FirstOrDefault();
            if (next.Value == null) return false;
            string msg = next.Value.WaitMessage;
            PendingWait(next.Value, next.Key, string.IsNullOrEmpty(msg) ? "需要你确认一下～" : msg);
            return bubbleSticky;
        }

        // BalloonTipClicked 不提供通知 ID。多个来源重叠时让用户选，避免切错应用。
        bool BeginNotice(string title, Session source, DateTime now)
        {
            if (source != null)
            {
                if (title == source.LastToastTitle && (now - source.LastToastAt).TotalSeconds < 5) return false;
                source.LastToastTitle = title;
                source.LastToastAt = now;
            }
            else if (lastToastSource == null && title == lastNotifyTitle && (now - lastNotify).TotalSeconds < 5) return false;
            if (lastToastSource != null && lastToastSource != source && (now - lastNotify).TotalSeconds < 15)
                ambiguousToastUntil = now.AddMinutes(1);
            lastToastSource = source;
            lastNotify = now;
            lastNotifyTitle = title;
            lastNotifyApp = source == null ? "" : source.App ?? "";
            lastNotifyProject = source == null ? "" : source.Project ?? "";
            return true;
        }
    }
}
