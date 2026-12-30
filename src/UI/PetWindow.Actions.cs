// 丰富动作。所有绘制坐标均使用精灵表的 192 × 208 逻辑像素，计时单位为毫秒。
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FireflyPet
{
    public partial class PetWindow
    {
        enum WorkPose { Rest, Start, Read, Type, Think, Wave, Approval, Rally, Celebrate }

        const double SeatPivot = 171, StartMs = 560, RallyMs = 1530, CelebrateMs = 1360, WaveMs = 880;
        // 庆祝顺序：原有起跳、落地、抬手、笑眼、收手。不将正面图镜像压扁来模拟转身。
        static readonly int[] CelebrateCells = { 32, 33, 34, 35, 36, 25, 26, 25, 27 };
        static readonly int[] CelebrateEnds = { 90, 230, 400, 510, 650, 780, 1070, 1200, 1360 };
        static readonly int[] RallyEnds = { 130, 280, 460, 710, 940, 1120, 1280, 1530 };

        static int ChoreographyCell(int[] cells, int[] ends, double age)
        {
            for (int i = 0; i < ends.Length - 1; i++)
                if (age < ends[i]) return cells == null ? i : cells[i];
            return cells == null ? ends.Length - 1 : cells[ends.Length - 1];
        }

        static int CelebrationCell(double age, bool sitting)
        {
            // 坐姿不离开窗沿；没有专用坐姿时只用抬手/笑眼的上半身。
            if (sitting) return age < 220 || age >= 1200 ? 27 : age < 410 || age >= 1070 ? 25 : 26;
            return ChoreographyCell(CelebrateCells, CelebrateEnds, age);
        }

        double ActiveRallyMs()
        {
            Anim fail = V3Track("fail");
            return fail == null ? RallyMs : fail.TotalMs;
        }

        double ThinkExitMs()
        {
            Anim thoughtTrack = V3Track("think");
            return celebrateWithIdea && thoughtTrack != null ?
                IsMotion48(thoughtTrack) ? TrackRangeMs(thoughtTrack, 32, 47) : thoughtTrack.Dur.Length == 12 ? TrackRangeMs(thoughtTrack, 8, 11) : 0 : 0;
        }
        double CelebrationJumpMs()
        {
            Anim jump = V3Track("jump");
            return jump != null ? jump.TotalMs : motionV2Jump ? MotionJumpMs : wardrobeV3 ? 0 : 650;
        }

        // The authored reaction already contains a smile and settling movement.
        // Keep only a short handoff at its exact neutral, not a dead 420ms pause.
        const int LightCelebrateHoldMs = 80, LightResultMergeMs = 2700;
        double ActiveCelebrationMs()
        {
            if (resultPose != WorkPose.Celebrate) return MeasureCelebrationMs();
            // 离座只收紧一次，重新停靠也不能恢复已结束的坐姿尾段。
            if (celebrationSeated && !perched)
            {
                celebrationDurationMs = Math.Min(celebrationDurationMs, MeasureCelebrationMs());
                celebrationSeated = false;
            }
            return celebrationDurationMs;
        }

        double MeasureCelebrationMs()
        {
            // New single-hop celebration already returns to the exact neutral. Do not
            // immediately launch the old energetic post-jump gesture track.
            if (lightweightJump && !perched)
                return ClassicSuccessRecoveryMs + ThinkExitMs() + CelebrationJumpMs() + LightCelebrateHoldMs;
            Anim celebrate = V3Track("celebrate"), greeting = V3Track("wave");
            return ClassicSuccessRecoveryMs + V4SuccessBridgeMs - V4JumpEntryOffset + ThinkExitMs() + CelebrationJumpMs() +
                (celebrate != null ? celebrate.TotalMs : motionV2Celebrate ? MotionCelebrateMs :
                 greeting != null ? greeting.TotalMs : motionV2Wave ? MotionWaveMs : CelebrateMs - 650);
        }

        double ActiveWaveMs()
        {
            Anim greeting = V3Track("wave");
            return greeting != null ? greeting.TotalMs : motionV2Wave ? MotionWaveMs : WaveMs;
        }

        int ActiveCelebrationCell(double age, bool sitting)
        {
            Anim jump = V3Track("jump"), greeting = V3Track("wave"), celebrate = V3Track("celebrate");
            // 坐姿只从招手行采样，不误用腾空的头尾帧。
            if (sitting)
                return greeting != null ? FrameCellAt(greeting, age) :
                    motionV2Wave ? MotionWaveRow * 8 + FrameColumnAt(MotionWaveAnim, age) : CelebrationCell(age, true);
            double ideaMs = ThinkExitMs();
            if (ideaMs > 0 && age < ideaMs)
            {
                Anim idea = V3Track("think");
                return idea.CellAt(TrackRangeStep(idea, IsMotion48(idea) ? 32 : 8, IsMotion48(idea) ? 47 : 11, age, false));
            }
            age = Math.Max(0, age - ideaMs);
            double jumpMs = CelebrationJumpMs();
            if (age < jumpMs)
                return jump != null ? FrameCellAt(jump, age) :
                    motionV2Jump ? MotionJumpRow * 8 + FrameColumnAt(MotionJumpAnim, age) : CelebrationCell(age, false);
            if (lightweightJump && jump != null) return jump.CellAt(jump.Dur.Length - 1);
            double waveAge = age - jumpMs;
            if (celebrate != null) return FrameCellAt(celebrate, waveAge);
            if (motionV2Celebrate) return MotionCelebrateRow * 8 + FrameColumnAt(MotionCelebrateAnim, waveAge);
            return greeting != null ? FrameCellAt(greeting, waveAge) :
                motionV2Wave ? MotionWaveRow * 8 + FrameColumnAt(MotionWaveAnim, waveAge) : CelebrationCell(650 + waveAge, false);
        }

        static double LightCelebrationProgress(double jumpAge, Anim jump)
        {
            // Synchronize the existing subtle sparkle with the face/hand acting
            // at the authored apex, not with a preceding prop or idea-exit pose.
            int peakIndex = IsMotion48(jump) ? 23 : jump.Dur.Length == 24 ? 10 : 7;
            double peak = TrackRangeMs(jump, 0, peakIndex - 1) + jump.Dur[peakIndex] * 0.5;
            double finish = jump.TotalMs + LightCelebrateHoldMs;
            jumpAge = Math.Max(0, Math.Min(finish, jumpAge));
            return jumpAge <= peak ? 0.5 * jumpAge / peak :
                0.5 + 0.5 * (jumpAge - peak) / (finish - peak);
        }

        static double SmoothUnit(double p)
        {
            p = Math.Max(0, Math.Min(1, p));
            return p * p * (3 - 2 * p);
        }

        // 流萤原跳跃图的各格高度不同。沿已绘制的蓄力/起跳/落地调整少量纵向位移，
        // 让脸部在切换关键姿势时不会突然上/下窜。地面上的首尾不位移，不改变真实窗口坐标。
        static double CelebrationLift(double age)
        {
            if (age < 175) return 0;
            if (age < 230) return 8 * SmoothUnit((age - 175) / 55);
            if (age < 315) return -3 + 9 * SmoothUnit((age - 230) / 85);
            if (age < 400) return 6 - 9 * SmoothUnit((age - 315) / 85);
            if (age < 510) return 7 - 14 * SmoothUnit((age - 400) / 110);
            return 0;
        }

        static double LandingAccent(double age)
        {
            // 落地后轻微收势，首尾为零，与精灵自带的跳跃高度不叠加。
            return age > 510 && age < 650 ? Math.Sin(Math.PI * (age - 510) / 140) : 0;
        }
        const double FullTurn = Math.PI * 2;
        WorkPose workPose, nextWork, resultPose;
        double poseSince, readyUntil, toolUntil, resultSince, celebrationDurationMs, rallyDurationMs, resultMergeMs, seatAge;
        bool celebrationSeated;
        bool workRunning, actionVisible, seatCut, celebrateAfterRally, celebrateWithIdea;
        BitmapSource actionFrame, actionSheetKey;
        int sitColumns = -1;

        // 原精灵仍接收鼠标事件，保留自己的弹性变换。坐姿裁切与全身重心分别落在外层。
        readonly MatrixTransform actionBody = new MatrixTransform();
        readonly MatrixTransform actionUnits = new MatrixTransform();
        readonly MatrixTransform seatedBody = new MatrixTransform();
        readonly RectangleGeometry seatClip = new RectangleGeometry();
        Decorator actionTorso;
        Canvas actionProps, actionMarks;
        ActionPart cushion, leftBoot, rightBoot, book, leaf, keyboard, leftPaw, rightPaw;
        ActionPart thought, rays, wave, slump, flash, starOne, starTwo;

        // 每个活动部件只录制一次矢量图。以后仅修改变换，不重建图形或触发布局。
        sealed class ActionPart : Canvas
        {
            readonly DrawingGroup drawing = new DrawingGroup();
            readonly MatrixTransform motion = new MatrixTransform();

            internal ActionPart(Canvas parent)
            {
                RenderTransform = motion;
                parent.Children.Add(this);
            }

            internal void Paint(string path, Brush fill, Brush edge = null, double width = 1.8)
            {
                Pen pen = edge == null ? null : new Pen(edge, width) {
                    LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
                };
                drawing.Children.Add(new GeometryDrawing(fill, pen, Geometry.Parse(path)));
            }

            protected override void OnRender(DrawingContext dc)
            {
                if (!drawing.IsFrozen) drawing.Freeze();
                dc.DrawDrawing(drawing);
            }

            internal void Show(bool show)
            {
                Visibility want = show ? Visibility.Visible : Visibility.Hidden;
                if (Visibility != want) Visibility = want;
            }

            internal void Place(double x, double y, double angle = 0, double sx = 1, double sy = 1)
            {
                double a = angle * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
                motion.Matrix = new Matrix(c * sx, s * sx, -s * sy, c * sy, x, y);
            }
        }

        static Brush ActionColor(byte r, byte g, byte b)
        {
            var ink = new SolidColorBrush(Color.FromRgb(r, g, b));
            ink.Freeze();
            return ink;
        }

        static readonly Brush Outline = ActionColor(42, 48, 75), Marine = ActionColor(37, 104, 117),
            Jade = ActionColor(61, 192, 177), Mint = ActionColor(181, 249, 226),
            Vanilla = ActionColor(255, 249, 221), Honey = ActionColor(255, 195, 83),
            Coral = ActionColor(239, 114, 100), Periwinkle = ActionColor(166, 185, 228);

        static Canvas ActionCanvas(MatrixTransform units)
        {
            return new Canvas { Width = 0, Height = 0, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
                Visibility = Visibility.Hidden, RenderTransform = units };
        }

        void BuildActionLayer(Grid spriteHost)
        {
            // 不依赖 spriteHost 的宽度，夜光可能比精灵宽。星轨独立于身体，不会随转身翻面。
            var body = new Grid { HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, RenderTransform = actionBody };
            int index = spriteHost.Children.IndexOf(sprite);
            spriteHost.Children.RemoveAt(index);
            actionTorso = new Decorator { Child = sprite };
            body.Children.Add(actionTorso);
            actionProps = ActionCanvas(actionUnits);
            body.Children.Add(actionProps);
            spriteHost.Children.Insert(index, body);
            actionMarks = ActionCanvas(actionUnits);
            spriteHost.Children.Insert(index + 1, actionMarks);

            cushion = new ActionPart(actionProps);
            cushion.Show(false);
            cushion.Paint("M-49 -7 Q-54 2 -42 5 Q0 12 42 5 Q54 2 49 -7 Q0 -14 -49 -7Z", Marine, Outline);
            cushion.Paint("M-49 -7 Q0 2 49 -7 M-45 1 Q0 9 45 1", null, Mint, 2);
            cushion.Paint("M0 -7 L6 -2 0 4 -6 -2Z", Honey, Outline, 1.4);
            leftBoot = MakeBoot(cushion);
            rightBoot = MakeBoot(cushion);
            BuildWorkProps();
            BuildActionMarks();
        }

        static ActionPart MakeBoot(Canvas parent)
        {
            var foot = new ActionPart(parent);
            foot.Paint("M-8 0 Q-7 -7 0 -7 Q8 -7 8 0 L7 16 -6 17Z", Vanilla, Outline);
            foot.Paint("M-7 3 Q0 6 7 3 L7 8 Q0 11 -7 8Z", Mint, Marine, 1.3);
            foot.Paint("M-6 13 Q0 15 8 12 L9 19 Q17 19 17 26 Q17 31 5 31 L-4 30 Q-10 29 -8 22Z", Marine, Outline, 2.2);
            foot.Paint("M-7 24 Q0 28 16 25 L16 28 Q12 32 -6 29Z", Jade, Outline, 1.4);
            foot.Paint("M-5 16 L7 19 M8 22 L12 22", null, Mint, 2);
            foot.Paint("M4 14 L8 17 5 21 1 18Z", Honey, Outline, 1.2);
            return foot;
        }

        void BuildWorkProps()
        {
            // 书脊为翻页轴。正反页共用一个图形，沿水平投影越过书脊。
            book = new ActionPart(actionProps);
            book.Paint("M-35 -12 L-3 -6 0 -3 3 -6 35 -12 34 14 4 19 Q0 24 -4 19 L-34 14Z", Marine, Outline, 2.5);
            book.Paint("M0 -8 Q-9 -17 -31 -15 L-30 10 Q-10 10 0 16 Q10 10 30 10 L31 -15 Q9 -17 0 -8Z", Vanilla, Outline);
            book.Paint("M0 -8 L0 16 M-25 -8 L-9 -5 M-25 -3 L-13 -1 M-25 2 L-9 5 M9 -5 L24 -8 M9 0 L25 -3 M9 5 L19 3", null, Marine, 1.6);
            book.Paint("M-20 12 L-14 13 -14 23 -17 20 -20 22Z", Coral, Outline, 1.2);
            leaf = new ActionPart(book);
            leaf.Paint("M0 -8 Q9 -20 28 -18 L28 7 Q10 6 0 16Z", Vanilla, Marine, 1.3);
            leaf.Paint("M7 -6 Q13 -11 22 -11 M7 0 Q13 -5 20 -5", null, Marine, 1.5);

            keyboard = new ActionPart(actionProps);
            keyboard.Paint("M-40 6 L-35 -9 Q-35 -12 -31 -12 L31 -12 Q35 -12 35 -9 L40 6 39 11 Q39 14 35 14 L-35 14 Q-39 14 -39 11Z", Marine, Outline, 2.4);
            keyboard.Paint("M-39 7 L-34 -10 34 -10 39 7Z", Periwinkle, Outline, 1.6);
            keyboard.Paint("M-29 -5 H29 M-31 0 H31 M-13 5 H13", null, Vanilla, 3.4);
            keyboard.Paint("M-22 -8 L-23 2 M-13 -8 L-14 2 M-4 -8 V2 M5 -8 V2 M14 -8 L15 2 M23 -8 L24 2", null, Marine, 1.8);
            keyboard.Paint("M26 11 H32", null, Mint, 2.3);
            leftPaw = MakePaw(keyboard);
            rightPaw = MakePaw(keyboard);
        }

        static ActionPart MakePaw(Canvas parent)
        {
            var paw = new ActionPart(parent);
            paw.Paint("M-9 -9 L-8 -2 Q-8 4 -2 4 L7 4 Q12 2 7 -3 L4 -8Z", Vanilla, Outline);
            paw.Paint("M-10 -12 L6 -12 6 -6 -10 -6Z", Jade, Outline);
            paw.Paint("M-6 -9 H-2", null, Mint, 2);
            return paw;
        }

        void BuildActionMarks()
        {
            // 侧上方保留给提示图形，不覆盖面部或底部徽章。
            thought = new ActionPart(actionMarks);
            thought.Paint("M-15 21 a2 2 0 1 0 4 0 a2 2 0 1 0 -4 0 M-9 15 a3 3 0 1 0 6 0 a3 3 0 1 0 -6 0", Mint, Outline, 1.5);
            thought.Paint("M-5 7 C-5 1 -11 1 -11 -7 A11 11 0 1 1 11 -7 C11 1 5 1 5 7Z", Honey, Outline, 2.2);
            thought.Paint("M0 6 V-1 L-4 -6 M0 -1 L4 -6 M-6 -10 L-4 -12", null, Vanilla, 2);
            thought.Paint("M-5 6 H5 L4 11 -4 11Z", Jade, Outline);
            rays = new ActionPart(thought);
            rays.Paint("M0 -23 V-28 M-15 -18 L-19 -22 M15 -18 L19 -22 M16 -4 L21 -3", null, Outline, 4.4);
            rays.Paint("M0 -23 V-28 M-15 -18 L-19 -22 M15 -18 L19 -22 M16 -4 L21 -3", null, Honey, 2.5);

            wave = new ActionPart(actionMarks);
            wave.Paint("M0 -10 Q11 0 0 10 M8 -15 Q24 0 8 15", null, Outline, 5);
            wave.Paint("M0 -10 Q11 0 0 10 M8 -15 Q24 0 8 15", null, Mint, 2.7);
            slump = new ActionPart(actionMarks);
            slump.Paint("M-5 -7 L-6 3 M1 -8 L0 9 M7 -5 L6 4", null, Outline, 4);
            slump.Paint("M-5 -7 L-6 3 M1 -8 L0 9 M7 -5 L6 4", null, Periwinkle, 2);
            flash = new ActionPart(actionMarks);
            flash.Paint("M-4 9 L-12 -9 -5 -11 0 7Z M3 7 L6 -5 12 -3 6 9Z", Honey, Outline, 1.6);
            starOne = MakeActionStar(actionMarks, Honey);
            starTwo = MakeActionStar(actionMarks, Mint);
        }

        static ActionPart MakeActionStar(Canvas host, Brush color)
        {
            var star = new ActionPart(host);
            star.Paint("M0 -13 Q1 -2 10 0 Q1 2 0 13 Q-2 2 -10 0 Q-1 -2 0 -13Z", color, Outline, 1.6);
            star.Paint("M0 -4 L2 0 0 4 -2 0Z", Vanilla);
            return star;
        }

        static bool ToolHas(string tool, string word)
        {
            return tool.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static WorkPose PoseForTool(string tool)
        {
            if (string.IsNullOrEmpty(tool)) return WorkPose.Think;
            if (ToolHas(tool, "write") || ToolHas(tool, "edit") || ToolHas(tool, "patch") ||
                ToolHas(tool, "bash") || ToolHas(tool, "shell") || ToolHas(tool, "exec") ||
                ToolHas(tool, "command") || ToolHas(tool, "build")) return WorkPose.Type;
            if (ToolHas(tool, "read") || ToolHas(tool, "glob") || ToolHas(tool, "grep") ||
                ToolHas(tool, "fetch") || ToolHas(tool, "search") || ToolHas(tool, "list") ||
                ToolHas(tool, "view") || ToolHas(tool, "get_")) return WorkPose.Read;
            return WorkPose.Think;
        }

        Anim WorkTrackForPose(WorkPose pose)
        {
            if (pose == WorkPose.Think) return V3Track("think");
            if (pose == WorkPose.Type) return V3Track("type");
            if (pose != WorkPose.Read) return null;
            // 便装/制服中的平板或书本动作允许同装扮共享给检索；不跨皮肤借用旧位图。
            return V3Track("read") ?? (wardrobeV3 ? V3Track("think") : null);
        }

        void ActionBeat(string tool)
        {
            if (!cfg.RichMotion || !IsVisible) return;
            double now = clock.Elapsed.TotalMilliseconds;
            if (!workRunning && now >= toolUntil) readyUntil = now + StartMs;
            nextWork = PoseForTool(tool);
            Anim track = WorkTrackForPose(nextWork);
            toolUntil = now + Math.Max(2450, track == null ? 0 : track.TotalMs);
            WakeFrameRate();
        }

        void SetCelebrationTiming()
        {
            celebrationSeated = perched;
            celebrationDurationMs = MeasureCelebrationMs();
            // 活跃换肤可以延长播放和去重窗口，但不能缩短原有的去重窗口。
            int mergeFloor = lightweightJump ? LightResultMergeMs : 1800;
            resultMergeMs = Math.Max(resultMergeMs, Math.Max(mergeFloor, celebrationDurationMs));
        }

        void BeginResult(WorkPose outcome, double now)
        {
            if (outcome == WorkPose.Celebrate)
            {
                resultMergeMs = 0;
                SetCelebrationTiming();
            }
            else
            {
                rallyDurationMs = ActiveRallyMs();
                resultMergeMs = Math.Max(1800, rallyDurationMs);
            }
            resultPose = outcome;
            resultSince = now;
        }

        bool ResultActive(double now)
        {
            return resultPose != WorkPose.Rest &&
                now - resultSince < (resultPose == WorkPose.Rally ? rallyDurationMs : ActiveCelebrationMs());
        }

        bool HasFailureOverlay()
        {
            if (overlay.HasValue && overlay.Value.Key == "failed") return true;
            foreach (var item in overlays)
                if (item.Key == "failed") return true;
            return false;
        }

        bool ResultOwnsSprite()
        {
            return ResultActive(clock.Elapsed.TotalMilliseconds) || celebrateAfterRally || HasFailureOverlay();
        }

        void SessionWave(int loops)
        {
            // 结果展示期间跳过会话问候和告别手势，待确认的招手仍由通知事件直接触发。
            if (cfg.RichMotion && ResultOwnsSprite()) return;
            Overlay("waving", loops);
        }

        void CancelCelebration()
        {
            if (resultPose == WorkPose.Celebrate) resultPose = WorkPose.Rest;
            v4SuccessBridge = celebrateAfterRally = celebrateWithIdea = false;
            classicSuccessRow = -1;
        }

        // 丰富动作的起跳、收势和星点共用 resultSince，合并或延后的成功不再产生独立跳跃。
        void CompleteTaskMotion()
        {
            if (cfg.RichMotion) ActionResult(false);
            else Overlay("jumping", 1);
        }

        void ActionResult(bool fail)
        {
            if (!cfg.RichMotion || !IsVisible) return;
            double now = clock.Elapsed.TotalMilliseconds;
            WorkPose outcome = fail ? WorkPose.Rally : WorkPose.Celebrate;
            if (!fail && ((resultPose == WorkPose.Rally && ResultActive(now)) || HasFailureOverlay()))
            {
                // 普通工具失败只播放 failed。先等失败播完，再合并播放一次成功。
                celebrateAfterRally = true;
                celebrateWithIdea = false;
                return;
            }
            celebrateAfterRally = false;
            if (resultPose == outcome && now - resultSince < resultMergeMs) return;
            InterruptV3CosmeticsForResult();
            CaptureClassicSuccessRecovery(fail);
            v4SuccessBridge = !fail && !lightweightJump && ClassicSuccessRecoveryMs == 0 && HasV4Bridge(2, 0) &&
                IsWorkingPose(workPose) && actionVisible && !perched && !FocusQuiet;
            celebrateWithIdea = !v4SuccessBridge && ClassicSuccessRecoveryMs == 0 && !fail &&
                workPose == WorkPose.Think && HasV3Track("think");
            BeginResult(outcome, now);
            readyUntil = toolUntil = 0;
            WakeFrameRate();
        }

        static bool IsWorkingPose(WorkPose pose)
        {
            return pose == WorkPose.Read || pose == WorkPose.Type || pose == WorkPose.Think;
        }

        WorkPose ChooseAction(double now, string state)
        {
            // 首次进入工作态时工具名可能还没到。后续只保留最新工具，至少演完一次动作节拍。
            bool active = state == "running" || (state == "idle" && now < toolUntil);
            if (active && !workRunning && now >= toolUntil)
                readyUntil = now + StartMs;
            workRunning = active;
            if (state == "waiting")
            {
                toolUntil = readyUntil = 0;
                CancelCelebration();
                resultPose = WorkPose.Rest;
                return HasV3Track("approval") ? WorkPose.Approval : WorkPose.Wave;
            }
            if (celebrateAfterRally && !ResultActive(now) && !HasFailureOverlay())
            {
                celebrateAfterRally = false;
                InterruptV3CosmeticsForResult();
                v4SuccessBridge = false;
                classicSuccessRow = -1;
                BeginResult(WorkPose.Celebrate, now);
            }
            if (ResultActive(now)) return resultPose;
            if (!active) return WorkPose.Rest;
            if (now < readyUntil) return WorkPose.Start;
            if (IsWorkingPose(workPose) && now - poseSince < 780) return workPose;
            return now < toolUntil ? nextWork : WorkPose.Think;
        }

        // 第 12 行可选，按从左到右连续的完整坐姿帧播放，空行/空尾帧不参与。
        // 只在首次坐下或换肤时探测已在内存中的 Pbgra32 帧，不读取外部文件。
        const int SitRow = 11;
        readonly byte[] sitScan = new byte[CellW * 4];

        static bool HasSitInk(BitmapSource frame, byte[] scan)
        {
            if (frame == null) return false;
            for (int y = 48; y <= 144; y += 32)
            {
                frame.CopyPixels(new Int32Rect(0, y, CellW, 1), scan, scan.Length, 0);
                int count = 0;
                for (int i = 3; i < scan.Length; i += 4)
                    if (scan[i] >= 64 && ++count >= 8) return true;
            }
            return false;
        }

        int SitColumns()
        {
            if (sitColumns >= 0) return sitColumns;
            sitColumns = 0;
            if (frames.GetLength(0) > SitRow)
                while (sitColumns < Math.Min(8, frames.GetLength(1)) && HasSitInk(frames[SitRow, sitColumns], sitScan))
                    sitColumns++;
            return sitColumns;
        }

        void UpdateSeat(bool cut, double phase, double sx, double sy)
        {
            if (seatCut != cut)
            {
                seatCut = cut;
                cushion.Show(cut);
                actionTorso.Clip = cut ? seatClip : null;
                actionTorso.RenderTransform = cut ? seatedBody : Transform.Identity;
            }
            if (!cut) return;

            // 旧皮肤保留上半身全部表情和跟随视线。腰线压进坐垫，双膝各有转轴，
            // 小腿交替前伸、后收，后摆时缩短投影。呼吸只改变上身，不移动坐垫。
            double swing = Math.Sin(phase), breath = Math.Sin(phase * 0.5);
            double h = 0.934 + 0.009 * breath - 0.052 * Math.Exp(-seatAge / 145) * Math.Sin(seatAge / 54);
            seatedBody.Matrix = new Matrix(1.025, 0, 0, h, -2.4 * sx, (SeatPivot - 160 * h) * sy);
            leftBoot.Place(-15, -1, 9 + 15 * swing, -1, 0.87 + 0.13 * swing);
            rightBoot.Place(15, -1, -9 + 15 * swing, 1, 0.87 - 0.13 * swing);
        }

        void ResetActionLayer()
        {
            // ApplyMotionRows 已替换轨道并清空图集键。先用旧时长判定，过期的失败不再延长。
            if (actionSheetKey == null && resultPose == WorkPose.Rally && ResultActive(clock.Elapsed.TotalMilliseconds))
            {
                rallyDurationMs = ActiveRallyMs();
                resultMergeMs = Math.Max(resultMergeMs, rallyDurationMs);
            }
            if (!actionVisible) return;
            actionVisible = false;
            workPose = WorkPose.Rest;
            seatAge = 0;
            actionProps.Visibility = actionMarks.Visibility = Visibility.Hidden;
            actionBody.Matrix = Matrix.Identity;
            UpdateSeat(false, 0, 1, 1);
        }

        void UpdateActions(double now, double dt, string baseState)
        {
            actionFrame = null;
            v4SeatActive = false;
            if (actionTorso == null) return;
            if (!cfg.RichMotion || !IsVisible)
            {
                CancelCelebration();
                workRunning = false;
                readyUntil = toolUntil = 0;
                resultPose = WorkPose.Rest;
                ResetClassicWorkBridges();
                ResetActionLayer();
                return;
            }

            WorkPose pose = ChooseAction(now, baseState);
            double classicEntryOffset;
            if (ShowClassicHandoff(now, baseState, pose, out classicEntryOffset)) return;
            bool sitting = perched && !perchArriving;
            bool urgentApproval = pose == WorkPose.Approval && baseState == "waiting";
            if (lifeNapping || lifePeeking || dragging || throwing || walking || perchArriving ||
                perchReturning || ((gameOn || ballOn) && !urgentApproval) || (pressed && !sitting) ||
                (!sitting && pose == WorkPose.Rest))
            {
                ResetActionLayer();
                return;
            }

            if (actionSheetKey != frames[0, 0])
            {
                actionSheetKey = frames[0, 0];
                sitColumns = -1;
            }
            if (!actionVisible || pose != workPose || classicEntryOffset > 0)
            {
                // The new companion ends at the exact loop anchor. Do not re-play the old
                // book/tablet entry after reaching it.
                poseSince = now - classicEntryOffset;
                workPose = pose;
                actionVisible = true;
                // 开工和上一姿势的 780ms 保持都不占用新轨的第一轮播放时间。
                if (pose == nextWork && now < toolUntil)
                {
                    Anim track = WorkTrackForPose(pose);
                    if (track != null) toolUntil = Math.Max(toolUntil, now + track.TotalMs - classicEntryOffset);
                }
                if (loadedMotionV3) WakeFrameRate(); // 新动作开始即刻恢复快帧
            }
            double age = (pose == WorkPose.Celebrate || pose == WorkPose.Rally) ? now - resultSince : now - poseSince;
            age = Math.Max(0, age);
            double sx = spriteW / CellW, sy = spriteH / CellH;
            if (actionUnits.Matrix.OffsetX != -spriteW / 2 || actionUnits.Matrix.OffsetY != -spriteH / 2)
            {
                actionUnits.Matrix = new Matrix(sx, 0, 0, sy, -spriteW / 2, -spriteH / 2);
                seatClip.Rect = new Rect(0, 0, spriteW, 165 * sy);
                cushion.Place(96, SeatPivot);
            }

            seatAge = sitting ? seatAge + Math.Max(0, dt) : 0;
            double phase = seatAge * FullTurn / 1820;
            bool v4Seat = sitting && pose == WorkPose.Rest && CanV4Seat(baseState);
            bool custom = sitting && ((!overlay.HasValue && (baseState == "idle" || baseState == "running") &&
                pose != WorkPose.Rally && pose != WorkPose.Wave && pose != WorkPose.Approval) ||
                (pose == WorkPose.Celebrate && (!overlay.HasValue || overlay.Value.Key == "jumping"))) && SitColumns() > 0;
            if (v4Seat) { custom = true; actionFrame = V4SeatFrame(seatAge); }
            else if (custom)
                actionFrame = frames[SitRow, (int)(seatAge / 230 % sitColumns)];
            else if (sitting && overlay.HasValue && overlay.Value.Key == "jumping")
                actionFrame = frames[0, 0]; // 坐稳后跳跃帧的腰线会离开坐垫
            // 新装扮没有专属坐姿时，保留同装扮的落脚图，不拼接原裙装的矢量靴子。
            UpdateSeat(sitting && !custom && !wardrobeV3, phase, sx, sy);
            DrawActionPose(pose, age, sitting, custom, phase, sy);
        }

        void DrawActionPose(WorkPose pose, double age, bool sitting, bool custom, double phase, double sy)
        {
            bool approval = pose == WorkPose.Approval;
            // 独立真实互动如摸头、接球、子代理出现先播放其自身画面，不能被工作道具/循环遮住。
            bool cosmeticTrack = !approval && overlay.HasValue && loadedMotionV3 &&
                (overlay.Value.Key == "pat" || overlay.Value.Key == "play" || overlay.Value.Key == "subagent" || overlay.Value.Key == "wake" || overlay.Value.Key == "celebrate") &&
                HasV3Track(overlay.Value.Key);
            Anim workTrack = !custom && !overlay.HasValue ? WorkTrackForPose(pose) : null;
            bool reading = pose == WorkPose.Read && workTrack == null && !cosmeticTrack;
            bool typing = pose == WorkPose.Type && workTrack == null && !cosmeticTrack;
            bool waving = pose == WorkPose.Wave && age % 4800 < ActiveWaveMs() && !cosmeticTrack;
            bool rally = pose == WorkPose.Rally && !cosmeticTrack;
            Anim rallyTrack = rally && !custom ? V3Track("fail") : null;
            // 不盖住排队中的其他独立动作；刚完成的跳跃是庆祝动作的一部分。
            bool celebrating = pose == WorkPose.Celebrate && (!overlay.HasValue || overlay.Value.Key == "jumping");
            bool rising = rally && rallyTrack == null && age >= 940;
            book.Show(reading);
            keyboard.Show(typing);
            thought.Show(pose == WorkPose.Think && workTrack == null && !cosmeticTrack);
            wave.Show(waving && !motionV2Wave && !HasV3Track("wave"));
            slump.Show(rally && rallyTrack == null && !rising);
            flash.Show(pose == WorkPose.Start && !cosmeticTrack);
            starOne.Show(celebrating || rising);
            starTwo.Show(celebrating || rising);
            Visibility props = seatCut || reading || typing ? Visibility.Visible : Visibility.Hidden;
            Visibility marks = !cosmeticTrack && ((pose == WorkPose.Think && workTrack == null) ||
                (waving && !motionV2Wave && !HasV3Track("wave")) || (rally && rallyTrack == null) ||
                celebrating || pose == WorkPose.Start) ? Visibility.Visible : Visibility.Hidden;
            if (actionProps.Visibility != props) actionProps.Visibility = props;
            if (actionMarks.Visibility != marks) actionMarks.Visibility = marks;

            // 互动帧跳过工作姿势，仍与其他站立帧共用下方的窗沿对齐。
            double tilt = 0, lift = 0, width = 1, height = 1;
            switch (cosmeticTrack ? WorkPose.Rest : pose)
            {
                case WorkPose.Start:
                {
                    // 先蓄力，随后挺身，收势时交给最近一次工具。
                    double p = Math.Min(1, age / StartMs);
                    double dip = Math.Sin(Math.PI * Math.Min(1, p * 3));
                    double up = Math.Sin(Math.PI * Math.Max(0, (p - 0.26) / 0.74));
                    // Work-start flash uses the current modern neutral instead of an interim pose.
                    Anim idle = V3Track("idle");
                    if (loadedMotionV3 && idle != null && !custom && !sitting && !overlay.HasValue)
                        actionFrame = frames[idle.RowAt(0), idle.Column(0)];
                    if (!loadedMotionV3)
                    {
                        height += 0.043 * up - 0.072 * dip;
                        width += 0.045 * dip - 0.025 * up;
                        lift = 9 * up;
                    }
                    double size = 0.6 + 0.54 * up;
                    flash.Place(153, 54 - 12 * up, 16 - 10 * up, size, size);
                    break;
                }
                case WorkPose.Read:
                {
                    if (workTrack != null)
                    {
                        if (IsMotion48(workTrack))
                        {
                            double entry = TrackRangeMs(workTrack, 0, 14);
                            if (age < entry) UseActionRange(workTrack, 0, 14, age, false);
                            else UseActionRange(workTrack, 15, 47, age - entry, true);
                        }
                        else if (workTrack.Dur.Length == 16 && V3Track("read") == workTrack &&
                            wardrobeV3 && classicWorkBridgeValid[0])
                        {
                            double entry = TrackRangeMs(workTrack, 0, 6);
                            if (age < entry) UseActionRange(workTrack, 0, 6, age, false);
                            else UseActionRange(workTrack, 7, 15, age - entry, true);
                        }
                        else if (workTrack.Dur.Length == 12 && V3Track("read") == workTrack)
                        {
                            double entry = TrackRangeMs(workTrack, 0, 1);
                            if (age < entry) UseActionRange(workTrack, 0, 1, age, false);
                            else UseActionRange(workTrack, 2, 11, age - entry, true);
                        }
                        else UseActionTrack(workTrack, age, true);
                        break;
                    }
                    double beat = age % 1640;
                    double page = Math.Min(1, Math.Max(0, (beat - 845) / 625));
                    double flick = Math.Sin(page * Math.PI);
                    double scan = Math.Sin(beat * FullTurn / 1640);
                    book.Place(96, (sitting ? 142 : 150) - 2 * flick, -1.5 * scan);
                    leaf.Show(page > 0 && page < 1);
                    if (page > 0 && page < 1)
                        leaf.Place(0, -1.5 * flick, -5 * flick, Math.Cos(page * Math.PI), 1 + 0.24 * flick);
                    break;
                }
                case WorkPose.Type:
                {
                    if (workTrack != null)
                    {
                        if (IsMotion48(workTrack))
                        {
                            double entry = TrackRangeMs(workTrack, 0, 14);
                            if (age < entry) UseActionRange(workTrack, 0, 14, age, false);
                            else UseActionRange(workTrack, 15, 47, age - entry, true);
                        }
                        else if (workTrack.Dur.Length == 16 && wardrobeV3 && classicWorkBridgeValid[1])
                        {
                            double entry = TrackRangeMs(workTrack, 0, 6);
                            if (age < entry) UseActionRange(workTrack, 0, 6, age, false);
                            else UseActionRange(workTrack, 7, 15, age - entry, true);
                        }
                        else if (workTrack.Dur.Length == 12)
                        {
                            double entry = workTrack.Dur[0];
                            if (age < entry) UseActionRange(workTrack, 0, 0, age, false);
                            else UseActionRange(workTrack, 1, 11, age - entry, true);
                        }
                        else UseActionTrack(workTrack, age, true);
                        break;
                    }
                    double beat = Math.Sin(age * FullTurn / 390);
                    keyboard.Place(96, sitting ? 149 : 160, -1.8);
                    leftPaw.Place(-16 + 4 * beat, -7 + 5 * beat, 6 * beat);
                    rightPaw.Place(16 + 4 * beat, -7 - 5 * beat, 6 * beat, -1);
                    break;
                }
                case WorkPose.Think:
                {
                    if (workTrack != null)
                    {
                        if (IsMotion48(workTrack))
                        {
                            double entry = TrackRangeMs(workTrack, 0, 11);
                            if (age < entry) UseActionRange(workTrack, 0, 11, age, false);
                            else UseActionRange(workTrack, 12, 31, age - entry, true);
                        }
                        else if (workTrack.Dur.Length == 12)
                        {
                            double entry = TrackRangeMs(workTrack, 0, 2);
                            if (age < entry) UseActionRange(workTrack, 0, 2, age, false);
                            else UseActionRange(workTrack, 3, 7, age - entry, true);
                        }
                        else UseActionTrack(workTrack, age, true);
                        break;
                    }
                    double ponder = Math.Sin(age * FullTurn / 3250);
                    thought.Place(158, 51 - 4 * ponder, 9 + 5 * ponder);
                    rays.Show(age % 3250 > 2040);
                    break;
                }
                case WorkPose.Wave:
                    if (waving)
                    {
                        double t = age % 4800;
                        double hello = Math.Sin(t * FullTurn / 460);
                        double accent = Math.Sin(Math.PI * t / ActiveWaveMs());
                        wave.Place(156 + 3 * hello, 89 - 4 * hello, -12 + 10 * hello, accent, accent);
                        if (!overlay.HasValue && frames != null)
                        {
                            Anim greeting = ActiveAnimation("waving");
                            UseActionTrack(greeting, t, false);
                        }
                    }
                    break;
                case WorkPose.Approval:
                {
                    Anim waiting = V3Track("approval");
                    // 真实待确认期间短动作+静止停留；普通权限检查不进入该状态。
                    if (!custom && waiting != null)
                    {
                        if (IsMotion48(waiting))
                        {
                            double entry = TrackRangeMs(waiting, 0, 31);
                            if (age < entry) UseActionRange(waiting, 0, 31, age, false);
                            else UseActionRange(waiting, 32, 47, age - entry, true);
                        }
                        else if (waiting.Dur.Length == 16)
                        {
                            double entry = TrackRangeMs(waiting, 0, 11);
                            if (age < entry) UseActionRange(waiting, 0, 11, age, false);
                            else UseActionRange(waiting, 12, 15, age - entry, true);
                        }
                        else if (waiting.Dur.Length == 12)
                        {
                            double entry = TrackRangeMs(waiting, 0, 9);
                            if (age < entry) UseActionRange(waiting, 0, 9, age, false);
                            else UseActionRange(waiting, 10, 11, age - entry, true);
                        }
                        else UseActionTrack(waiting, age % (waiting.TotalMs + 3000), false);
                    }
                    break;
                }
                case WorkPose.Rally:
                {
                    if (rallyTrack != null) { UseActionTrack(rallyTrack, age, false); break; }
                    double down = Math.Sin(Math.PI * Math.Min(1, age / 940));
                    double p = Math.Max(0, Math.Min(1, (age - 940) / (RallyMs - 940)));
                    double up = Math.Sin(Math.PI * p);
                    // 失败行有完整的低头、蹲下、抬头、起身过程；不再从蹲姿突变到招手。
                    int col = ChoreographyCell(null, RallyEnds, age);
                    if (sitting) col = col >= 2 && col < 5 ? 1 : col;
                    if (frames != null) actionFrame = frames[5, col];
                    if (!rising)
                        slump.Place(35, 49 + 10 * down, -10, 0.85, 0.85);
                    else
                    {
                        starOne.Place(158, 91 - 19 * p, 22 * p, 0.64 * up, 0.64 * up);
                        starTwo.Place(34, 115 - 18 * p, -20 * p, 0.5 * up, 0.5 * up);
                    }
                    break;
                }
                case WorkPose.Celebrate:
                {
                    if (!celebrating) break;
                    double p = Math.Min(1, age / ActiveCelebrationMs());
                    double recovery = sitting ? 0 : ClassicSuccessRecoveryMs;
                    if (recovery > 0 && age < recovery)
                    {
                        actionFrame = ClassicSuccessRecoveryFrame(age);
                        starOne.Show(false); starTwo.Show(false);
                        actionBody.Matrix = Matrix.Identity;
                        return;
                    }
                    age = Math.Max(0, age - recovery);
                    double bridge = sitting ? 0 : V4SuccessBridgeMs;
                    if (bridge > 0 && age < bridge)
                    {
                        actionFrame = V4BridgeFrame(2, 0, age);
                        starOne.Show(false); starTwo.Show(false);
                        actionBody.Matrix = Matrix.Identity;
                        return;
                    }
                    age = Math.Max(0, age - bridge) + (bridge > 0 ? V4JumpEntryOffset : 0);
                    int cell = ActiveCelebrationCell(age, sitting);
                    if (!custom && frames != null) actionFrame = frames[cell / 8, cell % 8];
                    // 新图集已经画出起跳、落地、衣摆和发丝的 Follow-through，不再二次拉伸整个人。
                    bool legacyJump = !wardrobeV3 && !motionV2Jump && !HasV3Track("jump");
                    double jumpAge = age - ThinkExitMs();
                    Anim light = lightweightJump && !sitting ? V3Track("jump") : null;
                    if (light != null) p = LightCelebrationProgress(jumpAge, light);
                    double settle = sitting || !legacyJump ? 0 : LandingAccent(jumpAge);
                    if (!sitting && legacyJump && jumpAge >= 0 && loadedMotionV2)
                        lift = CelebrationLift(jumpAge);
                    width += 0.022 * settle;
                    height -= 0.03 * settle;
                    double gleam = Math.Sin(Math.PI * p);
                    starOne.Place(159 + 8 * p, 94 - 28 * p, 34 * p, 0.72 * gleam, 0.72 * gleam);
                    starTwo.Place(34 - 6 * p, 131 - 35 * p, -36 * p, 0.52 * gleam, 0.52 * gleam);
                    break;
                }
            }

            if (sitting)
            {
                tilt *= 0.68;
                lift *= 0.3;
                if (wardrobeV3 && !custom) lift += 203 - SeatPivot; // 同装扮中性落脚帧对齐窗沿
                // 工作时只动道具，避免自定义坐姿把整个人带歪。
                if (custom && !cosmeticTrack && !v4SeatActive && pose != WorkPose.Start && pose != WorkPose.Celebrate && !IsWorkingPose(pose))
                    tilt += looking && lookIdx >= 0 ? 2.4 * Math.Sin(lookIdx * FullTurn / 16) : 1.6 * Math.Sin(phase / 2);
            }
            double pivot = (sitting ? SeatPivot : pose == WorkPose.Celebrate ? 203 : 196) * sy;
            Matrix body = Matrix.Identity;
            body.ScaleAt(width, height, spriteW / 2, pivot);
            body.RotateAt(tilt, spriteW / 2, pivot);
            body.Translate(0, -lift * sy);
            if (actionBody.Matrix != body) actionBody.Matrix = body;
        }
    }
}
