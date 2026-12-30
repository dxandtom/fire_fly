// 与 t_release.cs 共用无图构造器。仅互动保护用例在屏幕外显示窗口，不创建 Application。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Threading;
using IOPath = System.IO.Path;

namespace FireflyPet
{
    static class PipelineTest
    {
        [STAThread]
        public static int Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "ff-pipeline-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                using (new Timer(_ => { Console.Error.WriteLine("Pipeline timeout"); Environment.Exit(2); }, null, 30000, Timeout.Infinite))
                    PetWindow.CheckPipeline(root);
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
            finally
            {
                foreach (string file in Directory.GetFiles(root)) File.Delete(file);
                Directory.Delete(root);
            }
        }
    }

    public partial class PetWindow
    {
        // 同优先级哨兵把下一片留给下一次 Pump，观察 UI 是否确实让出了调度。
        void PumpPipeline()
        {
            var frame = new DispatcherFrame();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        void WaitPipeline(Func<bool> done)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.ElapsedMilliseconds > 8000) throw new TimeoutException("pipeline did not settle");
                PumpPipeline();
                Thread.Sleep(1);
            }
        }

        string TestEvent(int n, string name = "SessionStart", string label = "")
        {
            return Json.S.Serialize(new { ev = name, sid = "测试", app = "codex", turn = "test-turn",
                source = "startup", ts = at - 30000 + n, cwd = label });
        }

        string WireTestEvent(int n, string name, string label = "")
        {
            return Json.S.Serialize(new { ev = name, sid = "测试", app = "codex",
                turnV1 = TurnFingerprints.Encode("测试", "test-turn", "codex"),
                source = "startup", ts = at - 30000 + n, cwd = label });
        }

        void CheckEventReader()
        {
            File.WriteAllText(eventsFile, TestEvent(70) + "\r\n", new UTF8Encoding(true));
            string crossing = TestEvent(1);
            int prefix = Encoding.UTF8.GetByteCount(crossing.Substring(0, crossing.IndexOf('测')));
            using (var file = File.OpenWrite(eventsFile))
            {
                // 无效填充行后第一个汉字恰被原来的 8 MiB 读取边界拆开。
                file.Position = 8L * 1024 * 1024 - prefix - 2;
                file.WriteByte(10);
                var bytes = Encoding.UTF8.GetBytes(crossing + "\n{bad\n");
                file.Write(bytes, 0, bytes.Length);
            }
            using (var output = File.AppendText(eventsFile))
            {
                output.WriteLine(TestEvent(2, "SessionStart", "first"));
                output.WriteLine(TestEvent(2, "SessionStart", "second"));
                for (int i = 3; i <= 69; i++) output.WriteLine(TestEvent(i));
                output.Write(TestEvent(71)); // 无末尾换行
            }

            using (File.Open(eventsFile + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                PollEvents();
                WaitPipeline(() => !eventBusy);
                AssertCase(File.Exists(eventsFile) && stats.Sessions == 0, "honor producer lock");
            }
            File.Delete(eventsFile + ".lock");
            PollEvents();
            var reader = eventWorker;
            for (int i = 0; i < 50; i++) PollEvents();
            AssertCase(reader == eventWorker && reader.Wait(5000) && stats.Sessions == 0, "single reader without blocking on UI");
            PumpPipeline();
            AssertCase(stats.Sessions > 0 && stats.Sessions <= 16 && applyingBatch != null, "bounded UI slice");
            var rows = applyingBatch.Rows;
            AssertCase(rows.Count == 72 && Json.Str(rows[0].Data, "sid") == "测试" &&
                rows[0].Time < rows[1].Time && rows[1].Time == rows[2].Time &&
                Json.Str(rows[1].Data, "cwd") == "first" && Json.Str(rows[2].Data, "cwd") == "second",
                "cross-boundary UTF-8 and stable ordering");
            AssertCase(File.Exists(processingFile), "unapplied batch retained");
            File.AppendAllText(processingFile, "\n" + TestEvent(72, "SubagentStart", "追加项目"));
            File.WriteAllText(eventsFile, TestEvent(74, "Stop") + "\n" + TestEvent(73, "UserPromptSubmit") + "\n" + TestEvent(74, "Stop"));
            PollEvents();
            WaitPipeline(() => !eventBusy && statsWriter == null);
            AssertCase(stats.Sessions == 72 && stats.Prompts == 1 && stats.Completes == 1, "no lost tail or duplicate stop");
            AssertCase(sessions["测试"].Project == "追加项目", "append during UI apply is consumed before next batch");
            AssertCase(!File.Exists(eventsFile) && !File.Exists(processingFile), "both batches acknowledged");

            File.WriteAllText(processingFile, TestEvent(75) + "\n");
            using (File.Open(processingFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                PollEvents();
                WaitPipeline(() => !eventBusy);
                AssertCase(stats.Sessions == 72, "sharing violation leaves batch unconsumed");
            }
            using (File.Open(processingFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                PollEvents();
                WaitPipeline(() => !eventBusy);
                PollEvents();
                WaitPipeline(() => !eventBusy);
                AssertCase(stats.Sessions == 73 && processingConsumedOffset > 0, "failed cleanup does not replay");
            }
            File.AppendAllText(processingFile, TestEvent(76));
            PollEvents();
            WaitPipeline(() => !eventBusy && statsWriter == null);
            AssertCase(stats.Sessions == 74 && !File.Exists(processingFile), "resume at acknowledged offset");
        }

        void CheckStatsWriter()
        {
            stats.Completes = 10;
            statsDirty = true;
            SaveStats();
            var first = statsWriter;
            for (int i = 11; i <= 19; i++)
            {
                stats.Completes = i;
                statsDirty = true;
                SaveStats();
            }
            AssertCase(first != null && first == statsWriter && first.Wait(5000), "one writer, no Dispatcher wait");
            AssertCase(Json.Load<Stats>(statsFile).Completes == 10, "immutable UI snapshot");
            WaitPipeline(() => statsWriter == null);
            AssertCase(!statsDirty && Json.Load<Stats>(statsFile).Completes == 19 &&
                Json.Load<Stats>(statsFile + ".bak").Completes == 10, "coalescing and atomic backup");

            using (File.Open(statsFile + ".tmp", FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                stats.Completes = 20;
                statsDirty = true;
                SaveStats();
                WaitPipeline(() => statsWriter == null);
                AssertCase(statsDirty && statsBackoff == 2 && retryStatsAt > DateTime.UtcNow, "failed write backs off");
                FlushDirtyStats(false);
                AssertCase(statsWriter == null, "no retry before deadline");
            }
            retryStatsAt = DateTime.MinValue;
            FlushDirtyStats(false);
            WaitPipeline(() => statsWriter == null);
            AssertCase(!statsDirty && statsBackoff == 1 && Json.Load<Stats>(statsFile).Completes == 20, "automatic retry");
        }

        void DrainEvents()
        {
            PollEvents();
            WaitPipeline(() => !eventBusy && statsWriter == null && (leaseWorker == null || leaseWorker.IsCompleted));
        }

        void CheckStatsAcks()
        {
            asyncCtx = true;
            AssertCase(Json.Save(statsFile, stats), "seed stats");
            lastStatsSave = DateTime.UtcNow;
            File.WriteAllText(eventsFile, TestEvent(1, "PostToolUse"));
            DrainEvents();
            string first = AckFile(1);
            AssertCase(statsDirty && File.Exists(first) && !File.Exists(processingFile) &&
                Json.Load<Stats>(statsFile).Tools == 0, "QR-006 throttled batch retained, claim slot free");
            using (File.Open(statsFile + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                lastStatsSave = DateTime.UtcNow.AddMinutes(-1);
                FlushDirtyStats(false);
                WaitPipeline(() => statsWriter == null);
                AssertCase(statsBackoff == 2 && statsPersistedSeq == 0 && File.Exists(first),
                    "QR-006 failed snapshot cannot acknowledge");
                retryStatsAt = DateTime.UtcNow.AddMinutes(1);
                File.WriteAllText(eventsFile, TestEvent(2, "PostToolUse"));
                DrainEvents();
                File.WriteAllText(eventsFile, "{bad\n");
                DrainEvents();
                DrainEvents();
                AssertCase(stats.Tools == 2 && stats.Xp == 2 * Growth.XpTool && !File.Exists(eventsFile) &&
                    !File.Exists(processingFile) && File.Exists(first) && File.Exists(AckFile(2)) &&
                    pendingAcks.Count == 2 && statsBackoff == 2, "QR-006 consume during backoff, no replay or receipt for bad rows");
            }
            retryStatsAt = DateTime.MinValue;
            FlushDirtyStats(false);
            WaitPipeline(() => !eventBusy && statsWriter == null);
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(disk.Tools == 2 && disk.Xp == stats.Xp && statsPersistedSeq == statsMutationSeq &&
                !File.Exists(first) && !File.Exists(AckFile(2)), "QR-006 success automatically retires covered batches");

            File.WriteAllText(eventsFile, TestEvent(4, "PostToolUse"));
            DrainEvents();
            long older = statsMutationSeq;
            File.WriteAllText(eventsFile, TestEvent(5, "PostToolUse"));
            PollEvents();
            AssertCase(eventWorker.Wait(5000), "next UI slice posted before writer callback");
            SaveStats();
            WaitPipeline(() => !eventBusy && statsWriter == null);
            AssertCase(statsPersistedSeq == older && statsMutationSeq > older && statsDirty &&
                !File.Exists(AckFile(4)) && File.Exists(AckFile(5)) && Json.Load<Stats>(statsFile).Tools == 3,
                "QR-006 older write cannot retire newer work");
            isClosed = true;
            SaveStats();
            AssertCase(!File.Exists(AckFile(5)) && Json.Load<Stats>(statsFile).Tools == 4,
                "QR-006 close saves and acknowledges outstanding snapshot");
        }

        // 无图构造器默认使用空统计；模拟重启时把存档中的所有可写字段还原。
        static PetWindow RestartPipeline(string root)
        {
            var next = new PetWindow(root);
            var disk = Json.Load<Stats>(next.statsFile);
            next.stats.RestoreFrom(disk);
            next.PrepareJournal();
            next.curLevel = Growth.Level(next.stats.Xp);
            return next;
        }

        void CheckReplayOrder(string root)
        {
            asyncCtx = true;
            File.WriteAllText(eventsFile, TestEvent(0, "PostToolUse"));
            DrainEvents();
            File.WriteAllText(eventsFile, TestEvent(1, "PostToolUse"));
            DrainEvents();
            using (File.OpenRead(AckFile(1)))
            using (File.OpenRead(AckFile(2)))
            {
                SaveStats();
                WaitPipeline(() => !eventBusy && statsWriter == null);
                AssertCase(Json.Load<Stats>(statsFile).EventCursor.Batch == 2 &&
                    File.Exists(AckFile(1)) && File.Exists(AckFile(2)),
                    "QR-006 crash window after replace and before delete");
                retryStatsAt = DateTime.UtcNow.AddMinutes(1);
                File.WriteAllText(eventsFile, TestEvent(2, "UserPromptSubmit"));
                DrainEvents();
                File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "PostToolUse", sid = "测试",
                    app = "codex", turn = "test-turn", ts = at - 30000 + 3, tool = "Bash" }));
                DrainEvents();
                AssertCase(File.Exists(AckFile(3)) && File.Exists(AckFile(4)), "two unconfirmed snapshots");
            }
            isClosed = true; // 不执行关闭补存，模拟异常中止
            File.WriteAllText(processingFile, TestEvent(4, "Stop"));
            File.WriteAllText(eventsFile, TestEvent(5, "SessionStart", "last"));
            var next = RestartPipeline(root);
            next.DrainEvents();
            AssertCase(next.stats.Tools == 3 && next.stats.Prompts == 1 && next.stats.Completes == 1 &&
                next.stats.Xp == 3 * Growth.XpTool + Growth.XpComplete + Growth.XpPrompt &&
                next.activityTasks[0].Commands == 1 && next.sessions["测试"].Project == "last",
                "QR-006 skip committed file, replay snapshots in order before processing and live queue");
            next.isClosed = true;
            next.SaveStats();
            AssertCase(!File.Exists(processingFile) && !File.Exists(eventsFile) &&
                Directory.GetFiles(root, "*.ack.*").Length == 0, "recovery acknowledged");
        }

        void CheckFallbackAck(string root)
        {
            File.WriteAllText(eventsFile, TestEvent(1, "PostToolUse"));
            DrainEvents();
            using (File.OpenRead(AckFile(1))) SaveStats();
            isClosed = true;
            File.Move(statsFile, statsFile + ".tmp"); // 首次写完 .tmp、主档尚未替换
            var next = RestartPipeline(root);
            string original = File.ReadAllText(statsFile + ".tmp");
            using (File.Open(statsFile + ".save.tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                next.DrainEvents();
                AssertCase(next.stats.FromTemp && next.statsDirty && next.stats.Tools == 1 &&
                    File.Exists(AckFile(1)) && !File.Exists(statsFile) && File.ReadAllText(statsFile + ".tmp") == original,
                    "failed primary recovery never truncates the sole valid tmp or acknowledges its receipt");
            }
            next.retryStatsAt = DateTime.MinValue;
            using (File.OpenRead(statsFile + ".tmp")) next.FlushDirtyStats(false);
            AssertCase(!File.Exists(AckFile(1)) && Json.Load<Stats>(statsFile).Tools == 1,
                "QR-006 restored primary retires retained snapshot");
        }

        void CheckLockedPrimary(string root)
        {
            CheckPrimaryRecovery(root, false);
        }

        void CheckPrimaryRecovery(string root, bool queuedReload)
        {
            AssertCase(Json.Save(statsFile, new Stats { Tools = 1 }) &&
                Json.Save(statsFile, new Stats { Tools = 20, Xp = 123 }), "seed newer primary and older backup");
            File.WriteAllText(AckFile(3), TestEvent(1, "PostToolUse"));
            File.WriteAllText(processingFile, TestEvent(2, "PostToolUse"));
            File.WriteAllText(eventsFile, TestEvent(3, "PostToolUse"));
            PetWindow next;
            using (File.Open(statsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                next = RestartPipeline(root);
                next.asyncCtx = true;
                next.DrainEvents();
                next.MarkStatsDirty();
                next.SaveStats();
                AssertCase(next.stats.LoadPending && !next.stats.FromFallback && next.statsWriter == null &&
                    next.replayFiles == null && File.Exists(AckFile(3)) && File.Exists(processingFile) &&
                    File.Exists(eventsFile) && File.Exists(eventsFile + ".hold") && !File.Exists(statsFile + ".broken"),
                    "sharing violation suspends replay, claims and saves without treating primary as corrupt");
                if (queuedReload)
                {
                    // Finish both failed reads under the lock. Leave the result
                    // queued on the Dispatcher until DrainEvents polls after unlock.
                    next.PollEvents();
                    AssertCase(next.eventWorker.Wait(5000) && next.eventBusy && next.stats.LoadPending,
                        "locked result is in flight when the primary reopens");
                }
            }
            // 解锁后若定时刷盘先于重读到达，也不能把空档或旧备份写回。
            next.FlushDirtyStats(true);
            AssertCase(next.statsWriter == null && Json.Load<Stats>(statsFile).Tools == 20 &&
                Json.Load<Stats>(statsFile + ".bak").Tools == 1, "no stale write after unlock before reload");
            next.DrainEvents();
            AssertCase(!next.stats.LoadPending && !next.stats.FromFallback && next.replayFiles != null,
                "reload the primary and enter replay after unlock, queued=" + queuedReload);
            if (!queuedReload)
                AssertCase(next.leaseWorker == null, "reload and write callbacks do not race the claim with a redundant renewal");
            AssertCase(next.stats.Tools == 23 && next.stats.Xp == 123 + 3 * Growth.XpTool,
                "apply all three original sources before close, tools=" + next.stats.Tools +
                ", xp=" + next.stats.Xp + ", live=" + File.Exists(eventsFile) +
                ", processing=" + File.Exists(processingFile) + ", pending=" + next.pendingAcks.Count);
            next.isClosed = true;
            next.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(!next.stats.LoadPending && !disk.LoadPending && !disk.FromFallback &&
                disk.Tools == 23 && disk.Xp == 123 + 3 * Growth.XpTool,
                "persist all three sources exactly once, tools=" + disk.Tools + ", xp=" + disk.Xp);
            var acks = Directory.GetFiles(root, "*.ack.*");
            AssertCase(!File.Exists(eventsFile) && !File.Exists(eventsFile + ".hold") &&
                !File.Exists(processingFile) && acks.Length == 0,
                "retire originals after save, live=" + File.Exists(eventsFile) + ", hold=" +
                File.Exists(eventsFile + ".hold") + ", processing=" + File.Exists(processingFile) + ", acks=" + acks.Length);
            var restarted = RestartPipeline(root);
            restarted.DrainEvents();
            AssertCase(!restarted.EventRecoveryBusy() && restarted.stats.Tools == 23 &&
                restarted.stats.Xp == 123 + 3 * Growth.XpTool, "no original source charged again after restart");
        }

        void CheckQueuedRetirement()
        {
            asyncCtx = true;
            retryStatsAt = DateTime.UtcNow.AddMinutes(1); // No writer callback can supply an extra poll.
            File.WriteAllText(processingFile, TestEvent(1, "PostToolUse"));
            File.WriteAllText(eventsFile, TestEvent(2, "PostToolUse"));
            using (File.Open(processingFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                PollEvents();
                AssertCase(eventWorker.Wait(5000) && eventBusy, "recovered row awaits UI application");
                PollEvents();
                PumpPipeline();
                AssertCase(eventWorker.Wait(5000) && stats.Tools == 1 && processingConsumedOffset > 0 &&
                    File.Exists(processingFile) && File.Exists(eventsFile), "sharing denial interrupted retirement after apply");
            }
            // No new timer tick. The already queued request must drive the retry.
            WaitPipeline(delegate { return !eventBusy && (leaseWorker == null || leaseWorker.IsCompleted); });
            AssertCase(stats.Tools == 2 && stats.Xp == 2 * Growth.XpTool && statsWriter == null &&
                statsDirty && !File.Exists(eventsFile) && pendingAcks.Count == 2,
                "coalesced poll resumes at the applied offset without bypassing write backoff");
            isClosed = true;
            SaveStats();
            AssertCase(Json.Load<Stats>(statsFile).Tools == 2 && pendingAcks.Count == 0 &&
                !File.Exists(processingFile) && !File.Exists(eventsFile + ".hold"), "close retires both saved sources");
        }

        void CheckReplayIdentity(string root)
        {
            string row = TestEvent(1, "PostToolUse");
            File.WriteAllText(AckFile(2), row);
            File.WriteAllText(AckFile(7), row);
            File.WriteAllText(processingFile, row);
            string priorId, fingerprint;
            long length;
            using (var file = File.OpenRead(processingFile))
            {
                priorId = EventFileId(file); length = file.Length;
                fingerprint = EventFingerprint(file, length, null);
            }
            AssertCase(Json.Save(statsFile, new Stats {
                Tools = 1, Xp = Growth.XpTool,
                EventCursor = new EventCheckpoint { Batch = 7, FileId = priorId, Offset = length, Fingerprint = fingerprint }
            }), "seed verified cursor for the canonical file");
            // 两个等长的新快照，一个小于游标、一个与游标同号；真正的旧文件还在原位。
            File.AppendAllText(processingFile, "\n" + TestEvent(2, "PostToolUse"));
            var next = RestartPipeline(root);
            next.retryStatsAt = DateTime.UtcNow.AddMinutes(1);
            using (File.OpenRead(AckFile(2)))
            using (File.OpenRead(AckFile(7)))
            {
                next.DrainEvents();
                AssertCase(next.stats.Tools == 4 && next.stats.Xp == 4 * Growth.XpTool &&
                    next.stats.EventCursor.Batch > 7 && next.stats.EventCursor.FileId == priorId &&
                    File.Exists(AckFile(2)) && File.Exists(AckFile(7)) && next.pendingAcks.Count == 3,
                    "lower and same-number unknown snapshots replay, canonical resumes with a higher number");
                next.SaveStats();
                var disk = Json.Load<Stats>(statsFile);
                var low = disk.EventReceipts.Find(x => x.Spool == 2);
                var collision = disk.EventReceipts.Find(x => x.Spool == 7 && x.FileId != priorId);
                var original = disk.EventReceipts.Find(x => x.Spool == 7 && x.FileId == priorId);
                AssertCase(disk.EventReceipts.Count == 3 && low != null && collision != null && original != null &&
                    low.Batch > 7 && collision.Batch > low.Batch && original.Batch > collision.Batch &&
                    original.Batch == disk.EventCursor.Batch, "monotone logical batches preserve both physical spool 7 identities");
                AssertCase(next.retryDeletes.Count == 2 && next.pendingAcks.Count == 0 &&
                    next.retryDeletesAt > DateTime.UtcNow, "locked deletes back off without blocking confirmed suffix");
            }
            next.isClosed = true; // 已写盘但原件仍在，重启必须核对两个文件的身份
            var again = RestartPipeline(root);
            again.DrainEvents();
            AssertCase(again.stats.Tools == 4 && !File.Exists(AckFile(2)) && !File.Exists(AckFile(7)),
                "persisted per-file receipts skip genuine old snapshots across restart");
            File.WriteAllText(eventsFile, TestEvent(4, "PostToolUse"));
            long watermark = again.stats.EventCursor.Batch;
            again.DrainEvents();
            AssertCase(again.stats.Tools == 5 && again.stats.EventCursor.Batch > watermark,
                "new claims stay above the recovered watermark");
            again.isClosed = true;
            again.SaveStats();
        }

        void CheckDedupTail(string root)
        {
            asyncCtx = true;
            using (var writer = File.CreateText(eventsFile))
                for (int i = 0; i < 40; ++i)
                    writer.WriteLine(Json.S.Serialize(new { ev = "Stop", sid = "legacy", ts = at - 30000 + i }));
            PollEvents();
            AssertCase(eventWorker.Wait(5000), "dedup batch posted");
            using (var locked = File.OpenRead(processingFile))
            {
                PumpPipeline();
                long firstSeq = statsMutationSeq;
                SaveStats();
                AssertCase(statsWriter.Wait(5000) && Json.Load<Stats>(statsFile).EventCursor.Limit == locked.Length &&
                    stats.Completes == 1, "partial snapshot covers first legacy Stop");
                WaitPipeline(() => !eventBusy && statsWriter == null);
                var cursor = Json.Load<Stats>(statsFile).EventCursor;
                AssertCase(statsPersistedSeq > firstSeq && cursor.Limit == 0 && cursor.Rows == 0 &&
                    cursor.Offset == locked.Length && stats.Completes == 1, "all-rejected tail persists final cursor");
            }
            isClosed = true;
            var next = RestartPipeline(root);
            next.DrainEvents();
            AssertCase(next.stats.Completes == 1 && next.stats.Xp == Growth.XpComplete && !File.Exists(processingFile),
                "restart without TurnClosed does not charge tail again");
        }

        void CheckAckLimit(string root)
        {
            using (File.Open(statsFile + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                MarkStatsDirty();
                SaveStats();
                retryStatsAt = DateTime.UtcNow.AddMinutes(1);
                for (int i = 0; i < MaxPendingAcks; i++)
                {
                    File.WriteAllText(eventsFile, TestEvent(i, "PostToolUse"));
                    PollEvents();
                }
                File.WriteAllText(eventsFile, TestEvent(100, "PostToolUse"));
                PollEvents();
                File.AppendAllText(eventsFile, "\n" + TestEvent(101, "PostToolUse"));
                PollEvents();
                AssertCase(pendingAcks.Count == MaxPendingAcks && stats.Tools == MaxPendingAcks &&
                    Directory.GetFiles(root, "*.ack.*").Length == MaxPendingAcks &&
                    File.ReadAllLines(eventsFile).Length == 2 && File.Exists(eventsFile + ".hold") && !File.Exists(processingFile),
                    "persistent failure bounds snapshots and leaves new rows in producer queue");
            }
            FlushDirtyStats(true);
            PollEvents();
            SaveStats();
            AssertCase(Json.Load<Stats>(statsFile).Tools == MaxPendingAcks + 2 && !File.Exists(eventsFile) &&
                !File.Exists(eventsFile + ".hold") && Directory.GetFiles(root, "*.ack.*").Length == 0 && eventReceipts.Count == 0,
                "write recovery drains bounded prefix and resumes live queue without loss");
        }

        void AssertIdlePolls()
        {
            // DeleteOnClose 会让只查锁文件是否存在的断言失效，目录写入时间也必须保持不变。
            string dir = System.IO.Path.GetDirectoryName(eventsFile);
            Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddHours(-1));
            DateTime idle = Directory.GetLastWriteTimeUtc(dir);
            for (int i = 0; i < 3; ++i)
                AssertCase(!TryClaimEventBatch() && !File.Exists(eventsFile + ".lock") && Directory.GetLastWriteTimeUtc(dir) == idle,
                    "idle poll creates no transient lock or directory write");
        }

        void CheckIdleQueue()
        {
            string hold = eventsFile + ".hold";
            const string stale = "pid=2147483647\nexpires=1\n";
            File.WriteAllText(eventsFile, "");
            AssertIdlePolls();
            File.WriteAllText(hold, stale);
            AssertCase(!TryClaimEventBatch() && !File.Exists(hold), "prune a foreign expired lease once");
            AssertIdlePolls();
            File.WriteAllText(hold, stale);
            using (File.Open(hold, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                AssertCase(!TryClaimEventBatch() && File.ReadAllText(hold) == stale, "nondeletable foreign lease remains intact");
                AssertIdlePolls();
                File.AppendAllText(eventsFile, TestEvent(1, "PostToolUse"));
                DrainEvents();
                AssertCase(stats.Tools == 1 && !File.Exists(eventsFile) && !queueHeld && File.ReadAllText(hold) == stale,
                    "new data wakes an idle zero-byte queue despite the cached foreign lease");
                using (var lease = CheckedFile.OpenForUpdate(hold)) WriteOwnLease(lease);
                AssertCase(!TryClaimEventBatch() && new FileInfo(hold).Length == 0, "a live refresh on the same file wakes release");
                AssertIdlePolls();
            }
        }

        void CheckUndeletableLease()
        {
            string hold = eventsFile + ".hold";
            HoldQueuedEvents();
            using (File.Open(hold, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                File.WriteAllText(eventsFile, TestEvent(1, "PostToolUse"));
                DrainEvents();
                AssertCase(stats.Tools == 1 && !queueHeld && new FileInfo(hold).Length == 0, "no DELETE right clears owner and lease");
                UpdateQueueHold(true, true);
                AssertIdlePolls();
                using (Hook.AcquireEventLock(eventsFile + ".lock"))
                    AssertCase(Hook.QueueHoldOwner(eventsFile, true) == 0, "no renewal or backpressure from cleared lease");
                HoldQueuedEvents();
                AssertCase(queueHeld && new FileInfo(hold).Length > 0, "a new claim can reuse the cleared lease");
                ReleaseQueueHold();
                AssertCase(!queueHeld && new FileInfo(hold).Length == 0, "second release also invalidates the lease");
            }
        }

        void CheckQueueLease()
        {
            string hold = eventsFile + ".hold", gate = eventsFile + ".lock", work = eventsFile + ".compacting";
            AssertIdlePolls();
            File.WriteAllText(hold, "pid=" + queueOwnerPid + "\nexpires=1\n");
            AssertCase(!TryClaimEventBatch() && !File.Exists(hold), "orphaned own lease still requires a locked release");
            using (File.Open(gate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                HoldQueuedEvents();
                AssertCase(!File.Exists(hold), "lease cannot be created outside producer gate");
            }
            File.Delete(gate);
            HoldQueuedEvents();
            string lease = File.ReadAllText(hold);
            AssertCase(lease.StartsWith("pid=" + queueOwnerPid + "\nexpires="), "lease includes owner and expiration");
            string identity;
            using (var current = CheckedFile.OpenForUpdate(hold))
            {
                identity = CheckedFile.Identity(current);
                AssertCase(Hook.ReadHoldOwner(current, false) == queueOwnerPid, "verify owner on the writable handle");
                bool blocked = false;
                try { File.Move(hold, hold + ".other"); }
                catch (IOException) { blocked = true; }
                catch (UnauthorizedAccessException) { blocked = true; }
                AssertCase(blocked, "lease handle prevents name substitution between verification and renewal");
                WriteOwnLease(current);
                AssertCase(Hook.ReadHoldOwner(current, true) == queueOwnerPid, "same handle contains a complete live lease");
            }
            File.WriteAllText(hold, "pid=" + queueOwnerPid + "\r\nexpires=999999999999999\r\n");
            HoldQueuedEvents();
            using (var renewed = CheckedFile.OpenForRead(hold))
                AssertCase(CheckedFile.Identity(renewed) == identity && Hook.ReadHoldOwner(renewed, true) == queueOwnerPid &&
                    renewed.Length == lease.Length, "renew own lease in place and truncate only its old trailing bytes");
            lease = File.ReadAllText(hold);
            using (File.Open(gate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                AssertCase(!TryClaimEventBatch() && File.ReadAllText(hold) == lease,
                    "empty queue does not release a lease outside producer gate");
            }
            File.Delete(gate);
            File.WriteAllText(hold, "pid=2147483647\nexpires=1\n");
            ReleaseQueueHold();
            AssertCase(File.Exists(hold), "release never deletes a different owner's lease");
            File.WriteAllText(hold, "pid=" + queueOwnerPid + "\nexpires=1\n");
            HoldQueuedEvents();
            using (Hook.AcquireEventLock(gate))
                AssertCase(Hook.QueueHoldOwner(eventsFile, true) == queueOwnerPid, "renew expired lease under lock");
            File.WriteAllText(work, TestEvent(1, "PostToolUse"));
            File.WriteAllText(work + ".tmp", "partial");
            File.WriteAllText(eventsFile, TestEvent(2, "PostToolUse"));
            AssertCase(TryClaimEventBatch() && !File.Exists(work) && !File.Exists(work + ".tmp") && File.Exists(hold) && File.Exists(eventsFile),
                "claim interrupted compaction first and keep live queue protected");
            DrainEvents();
            AssertCase(stats.Tools == 2 && !File.Exists(hold), "consume both sources and release own lease");
            HoldQueuedEvents();
            isClosed = true;
            SaveStats();
            AssertCase(!File.Exists(hold) && !File.Exists(gate), "normal close releases the lease and producer gate");
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateSymbolicLinkW",
            CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
        static extern byte TryTestLink(string path, string target, uint flags);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
            ExactSpelling = true)]
        static extern bool CreateHardLinkW(string path, string target, IntPtr security);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileW",
            CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
        static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenTestDirectory(string path, uint access,
            FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint code,
            byte[] input, int length, IntPtr output, int size, out int returned, IntPtr overlapped);

        // 直接创建 NTFS 目录联接，无需开发者模式或额外的命令进程。
        void SetTestJunction(string target, string slotPath = null)
        {
            byte[] name = Encoding.Unicode.GetBytes(@"\??\" + target);
            byte[] data = new byte[20 + name.Length];
            using (var writer = new BinaryWriter(new MemoryStream(data)))
            {
                writer.Write(0xA0000003u); // IO_REPARSE_TAG_MOUNT_POINT
                writer.Write((ushort)(data.Length - 8));
                writer.Write((ushort)0);
                writer.Write((ushort)0);
                writer.Write((ushort)name.Length);
                writer.Write((ushort)(name.Length + 2));
                writer.Write((ushort)0);
                writer.Write(name);
            }
            int returned;
            using (var slot = OpenTestDirectory(slotPath ?? processingFile, 0x40000000u, FileShare.None, IntPtr.Zero, 3, 0x02200000u, IntPtr.Zero))
                AssertCase(!slot.IsInvalid && DeviceIoControl(slot, 0x900A4, data, data.Length, IntPtr.Zero, 0, out returned, IntPtr.Zero),
                    "create processing slot junction");
        }

        void CheckOccupiedSlot(string root, bool junction)
        {
            string target = junction ? System.IO.Path.Combine(root, "target") : processingFile;
            string sentinel = System.IO.Path.Combine(target, "keep.txt");
            long first = junction ? 1 : 2;
            if (junction) File.WriteAllText(processingFile, TestEvent(0, "PostToolUse"));
            LoadReplayFiles();
            if (junction) File.Delete(processingFile); // 枚举后、实际读取前被目录联接换入
            Directory.CreateDirectory(processingFile);
            try
            {
                Directory.CreateDirectory(target);
                File.WriteAllText(sentinel, "untouched");
                if (junction) SetTestJunction(target);
                else Directory.CreateDirectory(AckFile(1));
                HoldQueuedEvents();
                File.WriteAllText(eventsFile, TestEvent(1, "UserPromptSubmit"));
                var batch = ReadEventBatch();
                AssertCase(batch != null && batch.Source.Path == AckFile(first) && batch.Source.Spool == first &&
                    File.Exists(AckFile(first)) && !File.Exists(eventsFile), "claim directly to the next free regular snapshot");
                ApplyEventSlice(batch, false);
                AssertCase(FinishEventBatch(batch), "finish direct snapshot");
                File.WriteAllText(eventsFile, TestEvent(2, "Stop"));
                DrainEvents();
                AssertCase(stats.Tools == 0 && stats.Prompts == 1 && stats.Completes == 1 && stats.EventCursor.Spool == first + 1 &&
                    !queueHeld && !File.Exists(eventsFile + ".hold") && !File.Exists(eventsFile) &&
                    Directory.GetFiles(root, "*.ack.*").Length == 0 && !EventRecoveryBusy() &&
                    Directory.Exists(processingFile) && File.ReadAllText(sentinel) == "untouched" &&
                    ((File.GetAttributes(processingFile) & FileAttributes.ReparsePoint) != 0) == junction,
                    "directory or junction left intact while successive snapshots drain and release the lease");
            }
            finally
            {
                if (junction) Directory.Delete(processingFile);
                else Directory.Delete(AckFile(1));
                File.Delete(sentinel);
                Directory.Delete(target);
            }
        }

        static void AppendNodeTool(string root, [System.Runtime.CompilerServices.CallerFilePath] string source = "")
        {
            var start = new ProcessStartInfo("node", "t_event_bridge.js --pipeline-append \"" + root + "\"") {
                WorkingDirectory = System.IO.Path.GetDirectoryName(source), UseShellExecute = false, CreateNoWindow = true
            };
            using (var node = Process.Start(start))
                AssertCase(node.WaitForExit(5000) && node.ExitCode == 0, "real Node bridge appended to the isolated queue");
        }

        void CheckUnsafeCompaction(string root, string kind)
        {
            string work = eventsFile + ".compacting";
            bool fileLink = kind == "compact-link", junction = kind == "compact-junction";
            bool hardLink = kind == "compact-hardlink", fileTarget = fileLink || hardLink;
            string target = junction ? System.IO.Path.Combine(root, "target") : work;
            string sentinel = fileTarget ? System.IO.Path.Combine(root, "outside.txt") : System.IO.Path.Combine(target, "keep.txt");
            string contents = TestEvent(0, "PostToolUse", "outside");
            if (!fileTarget) { Directory.CreateDirectory(work); Directory.CreateDirectory(target); }
            try
            {
                File.WriteAllText(sentinel, contents);
                if (hardLink)
                {
                    // 哨兵本身是有效事件，不能认领、计数或改名。先占主队列，再单独占压缩槽。
                    AssertCase(CreateHardLinkW(eventsFile, sentinel, IntPtr.Zero), "create linked live queue");
                    foreach (bool remove in new[] { false, true })
                    {
                        bool refused = false;
                        try
                        {
                            using (var input = remove ? CheckedFile.OpenForRemoval(eventsFile) : CheckedFile.OpenForRead(eventsFile)) { }
                        }
                        catch (CheckedFile.UnsafeFileException) { refused = true; }
                        AssertCase(refused, "recheck the link count on both read and removal handles");
                    }
                    HoldQueuedEvents();
                    DrainEvents();
                    AssertCase(stats.Tools == 0 && stats.Xp == 0 && !sessions.ContainsKey("测试") &&
                        File.Exists(eventsFile) && !RegularQueueFile(eventsFile) && !File.Exists(processingFile) &&
                        !queueHeld && !EventRecoveryBusy() && File.ReadAllBytes(sentinel).SequenceEqual(Encoding.UTF8.GetBytes(contents)),
                        "ignore a linked live queue without consuming its target or keeping a lease");
                    File.Delete(eventsFile);
                    AssertCase(CreateHardLinkW(work, sentinel, IntPtr.Zero), "create linked compaction slot");
                }
                if (junction) SetTestJunction(target, work);
                if (fileLink && TryTestLink(work, sentinel, 2) == 0 && TryTestLink(work, sentinel, 0) == 0)
                {
                    Console.WriteLine("SKIP file symlink fixture (requires developer mode or privilege)");
                    return;
                }
                HoldQueuedEvents();
                var attributes = File.GetAttributes(work);
                int consumed = 0;
                foreach (string sid in new[] { "测试", "hook", "node" })
                {
                    // 硬链接必须在没有共享锁帮忙拦截的情况下安全拒绝。
                    using (var guard = hardLink ? null : File.Open(sentinel, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        if (sid == "测试") File.WriteAllText(eventsFile, TestEvent(1, "PostToolUse", "safe"));
                        else if (sid == "hook")
                            typeof(Hook).GetMethod("Handle", System.Reflection.BindingFlags.NonPublic |
                                System.Reflection.BindingFlags.Static).Invoke(null, new object[] {
                                    Json.S.Serialize(new { hook_event_name = "PostToolUse", session_id = sid })
                                });
                        else AppendNodeTool(root);
                        AssertCase(RegularQueueFile(eventsFile) && File.GetAttributes(work) == attributes,
                            kind + " " + sid + " appends to a regular queue without moving the obstacle");
                        // 仅消费期间拒绝隔离，下一次真实生产端追加时占位对象仍在，且未被锁定。
                        using (var pin = hardLink ? null : OpenTestDirectory(work, 0x80000000u, FileShare.Read, IntPtr.Zero, 3, 0x02200000u, IntPtr.Zero))
                        {
                            AssertCase(hardLink || !pin.IsInvalid, "pin the compaction slot itself without following it");
                            DrainEvents();
                            SaveStats();
                            DrainEvents();
                        }
                    }
                    ++consumed;
                    AssertCase(stats.Tools == consumed && stats.Xp == consumed * Growth.XpTool &&
                        sessions.ContainsKey(sid) && sessions["测试"].Project == "safe" && !PathOccupied(eventsFile) &&
                        !queueHeld && !File.Exists(eventsFile + ".hold") && !EventRecoveryBusy() &&
                        File.GetAttributes(work) == attributes && !RegularQueueFile(work) &&
                        File.ReadAllBytes(sentinel).SequenceEqual(Encoding.UTF8.GetBytes(contents)),
                        kind + " consumes " + sid + " once, releases its lease and preserves the slot and target");
                }
            }
            finally
            {
                if (junction)
                {
                    if (Directory.Exists(work)) Directory.Delete(work);
                    if (Directory.Exists(work + ".bad")) Directory.Delete(work + ".bad");
                }
                if (fileTarget) { File.Delete(work); File.Delete(work + ".bad"); }
                File.Delete(sentinel);
                if (!fileTarget) Directory.Delete(target);
            }
        }

        void CheckRetireOccupied(string root, bool late)
        {
            string retire = processingFile + ".abc12345.retire", slot = AckFile(1);
            string keep = System.IO.Path.Combine(slot, "keep.txt");
            AssertCase(Json.Save(statsFile, stats), "seed stats before unnumbered retirement");
            File.WriteAllText(retire, TestEvent(1, "UserPromptSubmit"));
            if (!late) Directory.CreateDirectory(slot);
            retryStatsAt = DateTime.UtcNow.AddMinutes(1);
            try
            {
                var batch = ReadEventBatch();
                AssertCase(batch != null && batch.Source.Path == retire, "read unnumbered replacement");
                ApplyEventSlice(batch, false);
                if (late) Directory.CreateDirectory(slot);
                File.WriteAllText(keep, "untouched");
                AssertCase(FinishEventBatch(batch) && !File.Exists(retire) && File.Exists(batch.Source.Path) &&
                    (late ? batch.Source.Path.EndsWith(".retire") : batch.Source.Path == AckFile(2)),
                    "occupied ack slot preserves a recoverable name and the receipt number");
                isClosed = true;
                File.WriteAllText(eventsFile, TestEvent(2, "Stop"));
                var next = RestartPipeline(root);
                next.DrainEvents();
                AssertCase(next.stats.Prompts == 1 && next.stats.Completes == 1 && !next.queueHeld &&
                    !File.Exists(eventsFile + ".hold") && !File.Exists(eventsFile) && !File.Exists(batch.Source.Path) &&
                    File.ReadAllText(keep) == "untouched", "retired prompt precedes the live stop without altering the directory");
            }
            finally { File.Delete(keep); Directory.Delete(slot); }
        }

        // 优先测试文件符号链接。普通账户无创建权限时用同一位置的 NTFS 联接，不跳过断言。
        void PlaceTestReparse(string path, string target)
        {
            if (TryTestLink(path, target, 2) != 0 || TryTestLink(path, target, 0) != 0) return;
            Directory.CreateDirectory(path);
            SetTestJunction(IOPath.GetDirectoryName(target), path);
        }

        void CheckPidProtection(string root, bool reparse)
        {
            string pid = IOPath.Combine(root, "pet.pid"), owned = pid + ".owned";
            string backup = statsFile + ".bak", outside = IOPath.Combine(root, "outside");
            string other = IOPath.Combine(outside, "keep");
            byte[] good = Encoding.UTF8.GetBytes(Json.S.Serialize(new Stats { Xp = 831, Tools = 9 }));
            File.WriteAllText(statsFile, "{damaged");
            File.WriteAllBytes(backup, good);
            Directory.CreateDirectory(outside);
            File.WriteAllBytes(other, good);
            try
            {
                File.WriteAllText(pid, "12345");
                var stamp = Program.WritePid(pid);
                using (var self = Process.GetCurrentProcess())
                    AssertCase(stamp != null && File.ReadAllText(pid) == self.Id.ToString() && CheckedFile.IsSingleLinkFile(pid),
                        "startup publishes the current PID over a regular stale file");
                File.Move(pid, owned);
                File.Copy(owned, pid);
                Program.RemovePid(pid, stamp);
                AssertCase(File.Exists(pid), "a new file holding the same PID is not the published file");
                File.Delete(pid);
                if (reparse) PlaceTestReparse(pid, other);
                else AssertCase(CreateHardLinkW(pid, backup, IntPtr.Zero), "PID shares the only valid backup");
                var failed = Program.WritePid(pid);
                Program.RemovePid(pid, failed);
                Program.RemovePid(pid, stamp);
                AssertCase(failed == null && (reparse ? (File.GetAttributes(pid) & FileAttributes.ReparsePoint) != 0 :
                    File.ReadAllBytes(pid).SequenceEqual(good) && !CheckedFile.IsSingleLinkFile(pid)) &&
                    File.ReadAllBytes(backup).SequenceEqual(good) && File.ReadAllBytes(other).SequenceEqual(good),
                    "neither startup nor shutdown writes through, replaces or deletes an unsafe PID");
                var next = RestartPipeline(root);
                AssertCase(next.stats.FromFallback && !next.stats.LoadPending && next.stats.Xp == 831 && next.stats.Tools == 9,
                    "PetWindow restoration still sees the only working backup after PID publication");
                next.SaveStats();
                AssertCase(!next.statsDirty && Json.Load<Stats>(statsFile).Xp == 831 &&
                    File.ReadAllBytes(backup).SequenceEqual(good) && Directory.GetFiles(root, "*.tmp").Length == 0,
                    "the backup promotes without changing its bytes or leaking a stage");
                if (Directory.Exists(pid)) Directory.Delete(pid);
                else File.Delete(pid);
                File.Move(owned, pid);
                Program.RemovePid(pid, stamp);
                AssertCase(!File.Exists(pid), "normal exit removes its own verified PID");
            }
            finally
            {
                if (Directory.Exists(pid)) Directory.Delete(pid);
                else File.Delete(pid);
                File.Delete(other);
                Directory.Delete(outside);
            }
        }

        // 只清理本测试创建的目录。遇到目录联接只摘除联接，绝不递归进入目标。
        static void RemoveFixtureDirectory(string path)
        {
            if (!Directory.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            {
                foreach (string child in Directory.GetDirectories(path)) RemoveFixtureDirectory(child);
                foreach (string file in Directory.GetFiles(path)) File.Delete(file);
            }
            Directory.Delete(path);
        }

        static byte[] testSprite;

        static void PngWord(Stream output, uint word)
        {
            for (int shift = 24; shift >= 0; shift -= 8) output.WriteByte((byte)((word >> shift) & 255));
        }

        static void PngChunk(Stream output, string type, byte[] data)
        {
            PngWord(output, (uint)data.Length);
            uint crc = uint.MaxValue;
            foreach (byte value in Encoding.ASCII.GetBytes(type).Concat(data))
            {
                output.WriteByte(value);
                crc ^= value;
                for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
            }
            PngWord(output, ~crc);
        }

        static byte[] SpritePayload(byte[] pixels)
        {
            using (var stream = new MemoryStream())
            {
                stream.WriteByte(0x78);
                stream.WriteByte(0x9c);
                using (var deflate = new DeflateStream(stream, CompressionMode.Compress, true))
                    deflate.Write(pixels, 0, pixels.Length);
                uint a = 1, b = 0;
                foreach (byte value in pixels) { a = (a + value) % 65521; b = (b + a) % 65521; }
                PngWord(stream, (b << 16) | a);
                return stream.ToArray();
            }
        }

        static byte[] SpriteFixture(byte[] payload, int width = 1536, int height = 2288, byte interlace = 0)
        {
            using (var stream = new MemoryStream())
            using (var header = new MemoryStream())
            {
                stream.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
                PngWord(header, (uint)width);
                PngWord(header, (uint)height);
                header.Write(new byte[] { 1, 0, 0, 0, interlace }, 0, 5);
                PngChunk(stream, "IHDR", header.ToArray());
                PngChunk(stream, "IDAT", payload.Take(1).ToArray());
                PngChunk(stream, "IDAT", payload.Skip(1).Take(payload.Length - 3).ToArray());
                PngChunk(stream, "IDAT", payload.Skip(payload.Length - 2).ToArray());
                PngChunk(stream, "IEND", new byte[0]);
                return stream.ToArray();
            }
        }

        static byte[] MakeSprite(int width, int height)
        {
            return SpriteFixture(SpritePayload(new byte[((width + 7) / 8 + 1) * height]), width, height);
        }

        static IEnumerable<byte[]> InvalidSprites()
        {
            var pixels = new byte[193 * 2288];
            byte[] good = SpritePayload(pixels), badAdler = (byte[])good.Clone();
            badAdler[badAdler.Length - 1] ^= 1;
            pixels[pixels.Length - 193] = 5;
            yield return SpriteFixture(new byte[] { 0x78, 0x9c, 3, 0, 0, 0, 0, 1 });
            yield return SpriteFixture(SpritePayload(new byte[pixels.Length - 1]));
            yield return SpriteFixture(SpritePayload(new byte[pixels.Length + 2]));
            yield return SpriteFixture(SpritePayload(pixels));
            yield return SpriteFixture(badAdler);
            yield return SpriteFixture(new byte[] { 0x78, 0x20 }.Concat(good.Skip(2)).ToArray());
            var trailer = good.Skip(good.Length - 4);
            yield return SpriteFixture(good.Take(good.Length - 5).Concat(trailer).ToArray());
            yield return SpriteFixture(good.Take(good.Length - 4).Concat(new byte[1]).Concat(trailer).ToArray());
            yield return SpriteFixture(good.Concat(new byte[1]).ToArray());
            yield return SpriteFixture(good.Concat(new byte[1]).Concat(trailer).ToArray());
            yield return SpriteFixture(good, int.MaxValue, int.MaxValue, 1);
            yield return SpriteFixture(good, interlace: 1);
            var adam7 = new byte[(25 + 25 + 49) * 286 + (49 + 97) * 572 + (97 + 193) * 1144];
            adam7[adam7.Length - 193] = 5;
            yield return SpriteFixture(SpritePayload(adam7), interlace: 1);
        }

        void CheckSpriteContents(string exe, string art, string sprite, string sheet)
        {
            byte[] valid = File.ReadAllBytes(sprite);
            DateTime written = File.GetLastWriteTimeUtc(sprite);
            foreach (int offset in new[] { 0, 29, valid.Length - 13, valid.Length - 1 })
            {
                byte[] bad = (byte[])valid.Clone();
                bad[offset] ^= 1;
                File.WriteAllBytes(sheet, bad);
                File.SetLastWriteTimeUtc(sheet, written);
                AssertCase(new FileInfo(sheet).Length == valid.Length && File.GetLastWriteTimeUtc(sheet) == written &&
                    !Program.SafeInstallation(), "metadata-matched signature or chunk corruption prevents launch");
                Program.SyncInstallFrom(exe, art);
                AssertCase(Program.SafeInstallation() && File.ReadAllBytes(sheet).SequenceEqual(valid) &&
                    File.GetLastWriteTimeUtc(sheet) == written, "same-version sync repairs the actual bytes");
            }
            foreach (byte[] bad in new[] { valid.Take(33).ToArray(), valid.Take(valid.Length - 12).ToArray(),
                MakeSprite(1535, 2288), MakeSprite(1536, 2287) })
            {
                File.WriteAllBytes(sheet, bad);
                AssertCase(!Program.SafeInstallation(), "incomplete or undersized sheets cannot launch");
            }
            using (var tooLarge = File.Create(sheet)) tooLarge.SetLength(Program.SpriteByteLimit + 1L);
            AssertCase(!Program.SafeInstallation(), "reject a sprite larger than 32 MiB before reading it");
            var adam7 = new byte[(25 + 25 + 49) * 286 + (49 + 97) * 572 + (97 + 193) * 1144];
            adam7[adam7.Length - 193] = 4;
            File.WriteAllBytes(sheet, SpriteFixture(SpritePayload(adam7), interlace: 1));
            AssertCase(Program.SafeInstallation(), "all seven Adam7 passes and a split zlib header and checksum");
            foreach (byte[] bad in InvalidSprites())
            {
                File.WriteAllBytes(sheet, bad);
                AssertCase(!Program.SafeInstallation(), "valid chunk CRCs cannot hide an undecodable IDAT");
                File.WriteAllBytes(sheet, valid);
                File.WriteAllBytes(sprite, bad);
                Program.SyncInstallFrom(exe, art);
                AssertCase(File.ReadAllBytes(sheet).SequenceEqual(valid) && Program.SafeInstallation(),
                    "SyncAsset must not publish an undecodable IDAT over a working sprite");
            }
            File.WriteAllBytes(sprite, valid);
            Program.SyncInstallFrom(exe, art);
            File.WriteAllBytes(sprite, valid.Take(33).ToArray());
            Program.SyncInstallFrom(exe, art);
            AssertCase(Program.SafeInstallation() && File.ReadAllBytes(sheet).SequenceEqual(valid),
                "an invalid source cannot displace a launchable installation");
            File.WriteAllBytes(sprite, valid);
            File.SetLastWriteTimeUtc(sprite, written);

            string before = Program.AppDir, original = cfg.Spritesheet;
            try
            {
                Program.AppDir = IOPath.GetDirectoryName(IOPath.GetDirectoryName(sheet));
                cfg.Spritesheet = "custom.png";
                string custom = IOPath.Combine(IOPath.GetDirectoryName(sheet), cfg.Spritesheet);
                byte[] customSheet = MakeSprite(8 * CellW, 11 * CellH);
                File.WriteAllBytes(custom, customSheet);
                // 其余损坏/锁定用例可用最小规格，此处让主图与自定义图的行数可区分。
                File.WriteAllBytes(sprite, MakeSprite(8 * CellW, 45 * CellH));
                File.WriteAllBytes(IOPath.Combine(art, cfg.Spritesheet), InvalidSprites().First());
                Program.SyncInstallFrom(exe, art);
                AssertCase(File.ReadAllBytes(custom).SequenceEqual(customSheet), "an invalid optional sprite cannot replace a valid skin");
                LoadSprites();
                AssertCase(frames.GetLength(0) == 11 && frames.GetLength(1) == 8 && frames[10, 7].IsFrozen &&
                    !loadedMotionV3 && v3Tracks.Count == 0 && v4Rig == null && ActiveAnimation("jumping").Row == 4,
                    "all 88 custom cells remain usable with basic motion");
                File.WriteAllBytes(custom, valid.Take(33).ToArray());
                AssertCase(TryLoadValidSheet(custom) == null && TryLoadValidSheet(sheet) != null,
                    "WPF agrees on corrupt custom and valid default sheets");
                LoadSprites();
                AssertCase(frames.GetLength(0) == 45 && frames.GetLength(1) == 8 && frames[44, 7].IsFrozen &&
                    loadedMotionV3 && !wardrobeV3 && cfg.Spritesheet == "custom.png",
                    "WPF falls back to 360 classic cells without rewriting the custom choice");
            }
            finally { Program.AppDir = before; cfg.Spritesheet = original; }
        }

        void CheckSpriteHandoff(string exe, string art, string assets, string[] retired, string pet, string watch)
        {
            string installed = Program.InstalledExe;
            File.WriteAllText(installed, "1.12.0");
            File.SetLastWriteTimeUtc(installed, DateTime.UtcNow.AddDays(-10));
            string classic = IOPath.Combine(assets, Program.DefaultSprite);
            string backup = IOPath.Combine(assets, "firefly-classic-custom-backup.png");
            const string workName = "firefly-classic-work-transitions.png";
            string workTarget = IOPath.Combine(assets, workName);
            string workBackup = IOPath.Combine(assets, "firefly-classic-work-transitions-custom-backup.png");
            byte[] custom = MakeSprite(8 * CellW, 12 * CellH);
            File.WriteAllBytes(classic, custom);
            File.WriteAllBytes(backup, testSprite);
            File.WriteAllBytes(IOPath.Combine(assets, "firefly-casual-rig.png"), custom);
            File.WriteAllBytes(workTarget, custom);
            string casual = IOPath.Combine(art, Program.CasualSprite);
            string military = IOPath.Combine(art, Program.MilitarySprite);
            string moments = IOPath.Combine(art, "firefly-classic-moments.png");
            byte[] rig = MakeSprite(8 * CellW, 2 * CellH);
            File.WriteAllBytes(casual, testSprite);
            File.WriteAllBytes(military, testSprite);
            File.WriteAllBytes(moments, rig);
            File.WriteAllBytes(IOPath.Combine(art, workName), rig);
            File.WriteAllBytes(IOPath.Combine(art, "firefly-classic-transitions.png"), MakeSprite(8 * CellW, 3 * CellH));
            foreach (string name in new[] { "firefly-classic-rig.png", "firefly-casual-rig.png", "firefly-military-rig.png" })
                File.WriteAllBytes(IOPath.Combine(art, name), rig);

            // 仅使用测试私有的互斥量，宿主机上真实桌宠的运行状态不影响升级断言。
            using (new Mutex(false, watch))
            {
                Program.SyncInstallFrom(exe, art, pet, watch);
                string saved = Directory.GetFiles(assets, "firefly-classic-custom-backup-*.png").Single();
                AssertCase(Program.SafeInstallation() && retired.All(File.Exists) &&
                    File.ReadAllBytes(classic).SequenceEqual(testSprite) && File.ReadAllBytes(saved).SequenceEqual(custom) &&
                    File.ReadAllBytes(backup).SequenceEqual(testSprite) &&
                    File.ReadAllBytes(IOPath.Combine(assets, "firefly-casual-rig-custom-backup.png")).SequenceEqual(custom),
                    "an old watcher keeps its sheets, and colliding custom main and companion names survive installation");
                AssertCase(File.ReadAllBytes(workTarget).SequenceEqual(rig) && File.ReadAllBytes(workBackup).SequenceEqual(custom),
                    "a new companion without a retired alias backs up a same-name user sheet on upgrade");
                using (new Mutex(false, pet))
                using (Program.MarkClassicOwner(watch))
                {
                    Program.FinishSpriteHandoff(pet, watch);
                    AssertCase(retired.All(File.Exists), "watcher takeover waits for the old pet's SafeInstallation check");
                    var pixels = new byte[(CellW + 1) * 2 * CellH];
                    pixels[1] = 1;
                    byte[] otherRig = SpriteFixture(SpritePayload(pixels), 8 * CellW, 2 * CellH);
                    File.WriteAllBytes(IOPath.Combine(art, workName), otherRig);
                    Program.SyncInstallFrom(exe, art, pet, watch);
                    AssertCase(retired.All(File.Exists) && Directory.GetFiles(assets, "*-custom-backup*.png").Length == 4 &&
                        File.ReadAllBytes(saved).SequenceEqual(custom) && File.ReadAllBytes(workBackup).SequenceEqual(custom) &&
                        File.ReadAllBytes(workTarget).SequenceEqual(otherRig),
                        "repeat sync recognizes the recorded companion and updates it without another backup");
                    // 前一次成功且目标仍有效。本次锁定、缺失或损坏的源不能沿用旧清单授权删除。
                    File.Delete(military);
                    File.WriteAllBytes(moments, new byte[] { 1, 2, 3 });
                    using (File.Open(casual, FileMode.Open, FileAccess.Read, FileShare.None))
                        Program.SyncInstallFrom(exe, art, pet, watch);
                    AssertCase(retired.All(File.Exists), "partial sync still defers while the old pet is live");
                    string rigPath = IOPath.Combine(assets, "firefly-classic-rig.png");
                    File.WriteAllBytes(rigPath, otherRig); // 尺寸与校验和都有效，但内容已不再是刚安装的图。
                    string alias = IOPath.Combine(assets, "linked-rig.png");
                    AssertCase(CreateHardLinkW(alias, IOPath.Combine(assets, "firefly-military-rig.png"), IntPtr.Zero),
                        "link an installed replacement before handoff");
                    using (Program.MarkClassicOwner(pet))
                    {
                        Program.FinishSpriteHandoff(pet, watch);
                        Program.FinishSpriteHandoff(pet, watch);
                        AssertCase(retired.Where(File.Exists).SequenceEqual(new[] { retired[2], retired[4], retired[5], retired[7], retired[8] }),
                            "handoff preserves old sheets for changed or linked targets and invalid, locked or missing sources");
                        File.Delete(alias);
                        File.WriteAllBytes(rigPath, rig);
                    }
                }
            }
            File.WriteAllBytes(military, testSprite);
            File.WriteAllBytes(moments, rig);
            Program.SyncInstallFrom(exe, art, pet, watch);
            AssertCase(!retired.Any(File.Exists) && Directory.GetFiles(assets, "*-custom-backup*.png").Length == 4,
                "all replacements arrive on retry, retiring all nine names without extra backups");

            // 反向交接，桌宠先启动。即使所有素材均已到位，也要等旧守护进程通过升级检查。
            foreach (string path in retired) File.WriteAllBytes(path, testSprite);
            using (new Mutex(false, pet))
            using (Program.MarkClassicOwner(pet))
            using (new Mutex(false, watch))
            {
                File.WriteAllBytes(IOPath.Combine(art, Program.DefaultSprite), MakeSprite(8 * CellW, 45 * CellH));
                Program.SyncInstallFrom(exe, art, pet, watch);
                Program.FinishSpriteHandoff(pet, watch);
                AssertCase(retired.All(File.Exists), "pet takeover waits for the old watcher");
                using (Program.MarkClassicOwner(watch)) Program.FinishSpriteHandoff(pet, watch);
                AssertCase(!retired.Any(File.Exists) && Directory.GetFiles(assets, "*-custom-backup*.png").Length == 4,
                    "the last owner retires all nine sheets and a registered official update creates no custom backup");
            }
        }

        void CheckInstallProtection(string root, string mode)
        {
            string data = IOPath.Combine(root, "data"), app = IOPath.Combine(data, "app"), assets = IOPath.Combine(app, "assets");
            string outside = IOPath.Combine(root, "outside"), source = IOPath.Combine(root, "plugin");
            string exe = IOPath.Combine(source, "FireflyPet.exe"), art = IOPath.Combine(source, "assets");
            string dst = IOPath.Combine(app, "FireflyPet.exe"), target = IOPath.Combine(assets, "F");
            string sprite = IOPath.Combine(art, "firefly-classic.png");
            string sheet = IOPath.Combine(assets, IOPath.GetFileName(sprite));
            string sentinel = IOPath.Combine(outside, "F"), old = dst + ".123.old";
            byte[] bytes = { 0, 91, 255, 83, 0 };
            string savedDir = Program.DataDir;
            Program.DataDir = data;
            try
            {
                Directory.CreateDirectory(art);
                File.WriteAllText(exe, "plugin executable");
                File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddDays(-2));
                if (testSprite == null) testSprite = MakeSprite(1536, 2288);
                File.WriteAllBytes(sprite, testSprite);
                File.WriteAllText(IOPath.Combine(art, "F"), "new F");
                File.WriteAllText(IOPath.Combine(art, "G"), "new G");
                Directory.CreateDirectory(outside);
                File.WriteAllBytes(sentinel, bytes);
                if (mode == "data" || mode == "app" || mode == "assets")
                {
                    string link = mode == "data" ? data : mode == "app" ? app : assets;
                    string foreignApp = mode == "data" ? IOPath.Combine(outside, "app") : outside;
                    string foreignAssets = mode == "assets" ? outside : IOPath.Combine(foreignApp, "assets");
                    string foreignOld = IOPath.Combine(foreignApp, "FireflyPet.exe.123.old");
                    Directory.CreateDirectory(foreignAssets);
                    File.WriteAllBytes(IOPath.Combine(foreignAssets, "F"), bytes);
                    File.WriteAllBytes(foreignOld, bytes);
                    Directory.CreateDirectory(link);
                    SetTestJunction(outside, link);
                    Program.SyncInstallFrom(exe, art);
                    typeof(Program).GetMethod("CleanOldBinaries", System.Reflection.BindingFlags.Static |
                        System.Reflection.BindingFlags.NonPublic).Invoke(null, null);
                    AssertCase((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0 &&
                        File.ReadAllBytes(IOPath.Combine(foreignAssets, "F")).SequenceEqual(bytes) &&
                        File.ReadAllBytes(foreignOld).SequenceEqual(bytes) && !File.Exists(IOPath.Combine(foreignAssets, "G")) &&
                        !File.Exists(dst) && !File.Exists(IOPath.Combine(outside, "pet.log")),
                        "installation and cleanup reject a junction at " + mode + " including indirect writes");
                    return;
                }
                Directory.CreateDirectory(assets);
                string pet = @"Local\FireflyPetTest-" + Guid.NewGuid().ToString("N"), watch = pet + "-watch";
                if (mode == "sprite" || mode == "handoff")
                {
                    var retired = new[] {
                        "firefly-spritesheet.png", "firefly-motion-v3.png", "firefly-motion-v3-rig.png",
                        "firefly-motion-v3-transitions.png", "firefly-motion-v3-moments.png",
                        "firefly-v3-casual.png", "firefly-v3-casual-rig.png",
                        "firefly-v3-military.png", "firefly-v3-military-rig.png"
                    }.Select(name => IOPath.Combine(assets, name)).ToArray();
                    var userSheets = new[] { "mine.PNG", "firefly-motion-v3-custom.png", "firefly-spritesheet-copy.png",
                        "firefly-v3-military-moments.png", "firefly-motion-v2.png" }
                        .Select(name => IOPath.Combine(assets, name)).ToArray();
                    foreach (string path in retired.Concat(userSheets)) File.WriteAllBytes(path, testSprite);
                    if (mode == "handoff")
                    {
                        CheckSpriteHandoff(exe, art, assets, retired, pet, watch);
                        AssertCase(userSheets.All(path => File.ReadAllBytes(path).SequenceEqual(testSprite)),
                            "handoff leaves non-retired PNGs intact");
                        return;
                    }
                    // 存在同名的有效文件不代表本次从插件同步成功。
                    File.WriteAllBytes(IOPath.Combine(assets, Program.CasualSprite), testSprite);
                    using (File.Open(sprite, FileMode.Open, FileAccess.Read, FileShare.None))
                        Program.SyncInstallFrom(exe, art, pet, watch);
                    AssertCase(!File.Exists(dst) && !File.Exists(sheet) && !Program.SafeInstallation() && retired.All(File.Exists),
                        "a failed first sprite copy keeps every retired sheet and publishes no unlaunchable EXE");
                    Program.SyncInstallFrom(exe, art, pet, watch);
                    AssertCase(Program.SafeInstallation() && File.ReadAllBytes(sheet).SequenceEqual(File.ReadAllBytes(sprite)) &&
                        retired.Where(File.Exists).SequenceEqual(retired.Skip(2)) &&
                        userSheets.All(path => File.ReadAllBytes(path).SequenceEqual(testSprite)),
                        "classic alone retires only its two predecessors, preserving unreplaced assets and custom PNGs");
                    string identity;
                    using (var installed = CheckedFile.OpenForRead(dst)) identity = CheckedFile.Identity(installed);
                    CheckSpriteContents(exe, art, sprite, sheet);
                    File.Delete(sheet);
                    AssertCase(!Program.SafeInstallation(), "a matching EXE without its sprite cannot be selected");
                    Program.SyncInstallFrom(exe, art);
                    AssertCase(Program.SafeInstallation() && File.ReadAllBytes(sheet).SequenceEqual(File.ReadAllBytes(sprite)),
                        "metadata match still repairs a missing sprite");
                    File.WriteAllBytes(sheet, new byte[0]);
                    File.SetLastWriteTimeUtc(dst, DateTime.UtcNow.AddDays(-5));
                    AssertCase(!Program.SafeInstallation(), "zero-length sprite cannot be selected");
                    Program.SyncInstallFrom(exe, art);
                    using (var installed = CheckedFile.OpenForRead(dst))
                        AssertCase(CheckedFile.Identity(installed) == identity && Program.SafeInstallation() &&
                            File.ReadAllBytes(sheet).SequenceEqual(File.ReadAllBytes(sprite)), "content match repairs assets without republishing the EXE");
                    File.Delete(sheet);
                    AssertCase(CreateHardLinkW(sheet, sentinel, IntPtr.Zero), "link required sprite");
                    Program.SyncInstallFrom(exe, art);
                    AssertCase(!Program.SafeInstallation() && File.ReadAllBytes(sentinel).SequenceEqual(bytes) &&
                        !CheckedFile.IsSingleLinkFile(sheet) && Directory.GetFiles(assets, "*.tmp").Length == 0 &&
                        Directory.GetFiles(app, "*.tmp").Length == 0, "do not replace a linked required sprite or launch through it");
                    return;
                }
                if (mode == "exe" || mode == "reparse")
                {
                    if (mode == "exe") AssertCase(CreateHardLinkW(dst, sentinel, IntPtr.Zero), "external installation executable");
                    else PlaceTestReparse(dst, sentinel);
                    Program.SyncInstallFrom(exe, art);
                    AssertCase(!Program.SafeInstallation() && File.ReadAllBytes(sentinel).SequenceEqual(bytes) &&
                        (mode == "exe" ? File.Exists(dst) && !CheckedFile.IsSingleLinkFile(dst) :
                            (File.GetAttributes(dst) & FileAttributes.ReparsePoint) != 0) &&
                        Directory.GetFiles(app, "*.old").Length == 0 && Directory.GetFiles(app, "*.tmp").Length == 0,
                        "an unsafe executable is neither installed nor moved aside");
                    return;
                }
                File.WriteAllText(dst, "previous");
                File.SetLastWriteTimeUtc(dst, DateTime.UtcNow.AddDays(-10));
                if (mode == "race")
                {
                    CheckInstallRace(exe, dst, app);
                    return;
                }
                if (mode == "mapped")
                {
                    using (var locked = File.Open(dst, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        Program.SyncInstallFrom(exe, art);
                        AssertCase(File.ReadAllText(dst) == "previous" && Directory.GetFiles(app, "*.tmp").Length == 0 &&
                            Directory.GetFiles(app, "*.old").Length == 0, "a lock denying DELETE defers the upgrade intact");
                    }
                    // A live handle with DELETE access forces the installer to retry with shared delete.
                    using (var handle = OpenTestDirectory(dst, 0x80010000u, FileShare.Read | FileShare.Delete,
                        IntPtr.Zero, 3, 0x00200000u, IntPtr.Zero))
                    using (var image = new FileStream(handle, FileAccess.Read))
                    using (var map = MemoryMappedFile.CreateFromFile(image, null, 0, MemoryMappedFileAccess.Read,
                        null, HandleInheritability.None, true))
                    using (var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                    {
                        Program.SyncInstallFrom(exe, art);
                        AssertCase(view.ReadByte(0) == (byte)'p' && view.ReadByte(1) == (byte)'r' &&
                            File.ReadAllText(dst) == "plugin executable" && Program.SafeInstallation(),
                            "the mapped old image survives while a new executable occupies the live name");
                    }
                    typeof(Program).GetMethod("CleanOldBinaries", System.Reflection.BindingFlags.Static |
                        System.Reflection.BindingFlags.NonPublic).Invoke(null, null);
                    AssertCase(Directory.GetFiles(app, "*.old").Length == 0 && Directory.GetFiles(app, "*.tmp").Length == 0,
                        "mapped image cleanup leaves no stage");
                    return;
                }
                string regularOld = dst + ".v1.11.2.old", legacyOld = IOPath.Combine(app, "FireflyPet-" + Guid.NewGuid().ToString("N") + ".old");
                File.WriteAllText(regularOld, "old");
                File.WriteAllText(legacyOld, "old");
                File.WriteAllText(IOPath.Combine(assets, "G"), "old G");
                string linkedSource = IOPath.Combine(art, "H"), kept = IOPath.Combine(assets, "H");
                string linkedAsset = IOPath.Combine(assets, "I"), lockedAsset = IOPath.Combine(assets, "J");
                string retiredLink = IOPath.Combine(assets, "firefly-motion-v3.png");
                string retiredReparse = IOPath.Combine(assets, "firefly-v3-military.png");
                if (mode == "files")
                {
                    AssertCase(CreateHardLinkW(retiredLink, sentinel, IntPtr.Zero), "retired name hard-linked outside assets");
                    PlaceTestReparse(retiredReparse, sentinel);
                    File.WriteAllBytes(IOPath.Combine(art, Program.MilitarySprite), testSprite);
                    AssertCase(CreateHardLinkW(target, sentinel, IntPtr.Zero) && CreateHardLinkW(old, sentinel, IntPtr.Zero),
                        "asset and old executable share an external identity");
                    PlaceTestReparse(dst + ".456.old", sentinel);
                    AssertCase(CreateHardLinkW(linkedSource, sentinel, IntPtr.Zero), "a linked source must never be imported");
                    File.WriteAllText(kept, "old H");
                    File.WriteAllText(IOPath.Combine(art, "I"), "new I");
                    PlaceTestReparse(linkedAsset, sentinel);
                    File.WriteAllText(IOPath.Combine(art, "J"), "new J");
                    File.WriteAllText(lockedAsset, "old J");
                    File.SetLastWriteTimeUtc(lockedAsset, DateTime.UtcNow.AddDays(-8));
                }
                else File.WriteAllText(target, "old F");
                using (var held = mode == "files" ? File.Open(lockedAsset, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                    Program.SyncInstallFrom(exe, art, pet, watch);
                AssertCase(Program.SafeInstallation() && File.ReadAllText(dst) == "plugin executable" &&
                    File.GetLastWriteTimeUtc(dst) == File.GetLastWriteTimeUtc(exe) &&
                    File.ReadAllText(IOPath.Combine(assets, "G")) == "new G" && !File.Exists(regularOld) && !File.Exists(legacyOld),
                    "normal executable, timestamp, regular assets and cleanup of both old generations");
                if (mode == "files")
                {
                    AssertCase(File.ReadAllBytes(sentinel).SequenceEqual(bytes) && File.ReadAllBytes(target).SequenceEqual(bytes) &&
                        File.Exists(retiredLink) && !CheckedFile.IsSingleLinkFile(retiredLink) &&
                        (File.GetAttributes(retiredReparse) & FileAttributes.ReparsePoint) != 0 &&
                        File.ReadAllBytes(old).SequenceEqual(bytes) && !CheckedFile.IsSingleLinkFile(target) &&
                        File.ReadAllText(kept) == "old H" && File.ReadAllText(lockedAsset) == "old J" &&
                        (File.GetAttributes(linkedAsset) & FileAttributes.ReparsePoint) != 0 &&
                        (File.GetAttributes(dst + ".456.old") & FileAttributes.ReparsePoint) != 0,
                        "unsafe sources, linked or locked assets and old binaries keep both their contents and names");
                    Program.SyncInstallFrom(exe, art);
                    AssertCase(File.ReadAllText(lockedAsset) == "new J" && File.ReadAllBytes(sentinel).SequenceEqual(bytes),
                        "matching EXE still retries a previously locked optional asset");
                }
                else
                {
                    AssertCase(File.ReadAllText(target) == "new F", "existing regular asset replaced");
                    CheckLockedSpriteUpgrade(exe, art, dst, sheet);
                    CheckSpriteFastPath(exe, art, assets);
                    CheckOptionalSpriteSync(exe, art, assets);
                    File.WriteAllText(dst, "keep newer");
                    File.SetLastWriteTimeUtc(dst, DateTime.UtcNow.AddDays(1));
                    Program.SyncInstallFrom(exe, art);
                    AssertCase(File.ReadAllText(dst) == "keep newer", "an old hook cannot downgrade the installation");
                }
                AssertCase(Directory.GetFiles(app, "*.tmp").Length == 0 && Directory.GetFiles(assets, "*.tmp").Length == 0,
                    "no installation stages left behind");
            }
            finally
            {
                Program.DataDir = savedDir;
                RemoveFixtureDirectory(data);
                RemoveFixtureDirectory(source);
                RemoveFixtureDirectory(outside);
            }
        }

        static void CheckLockedSpriteUpgrade(string exe, string art, string dst, string sheet)
        {
            string manifest = IOPath.Combine(IOPath.GetDirectoryName(dst), "FireflyPet.sprites");
            string records = File.ReadAllText(manifest);
            DateTime written = File.GetLastWriteTimeUtc(IOPath.Combine(art, Program.DefaultSprite));
            DateTime drift = written.AddMinutes(-3);
            File.WriteAllText(exe, "upgraded plugin executable");

            // A different but valid PNG must still block publication if it cannot be replaced.
            File.WriteAllBytes(sheet, MakeSprite(8 * CellW, 12 * CellH));
            File.SetLastWriteTimeUtc(sheet, drift);
            using (File.Open(sheet, FileMode.Open, FileAccess.Read, FileShare.Read))
                Program.SyncInstallFrom(exe, art);
            AssertCase(File.ReadAllText(dst) == "plugin executable", "a locked digest mismatch still blocks the upgrade");

            File.WriteAllBytes(sheet, testSprite);
            File.SetLastWriteTimeUtc(sheet, drift);
            using (File.Open(sheet, FileMode.Open, FileAccess.Read, FileShare.Read))
                Program.SyncInstallFrom(exe, art);
            AssertCase(File.ReadAllText(dst) == "upgraded plugin executable" && Program.SafeInstallation() &&
                File.GetLastWriteTimeUtc(sheet) == drift && File.ReadAllBytes(sheet).SequenceEqual(testSprite) &&
                records.Contains(Program.DefaultSprite + "=") && File.ReadAllText(manifest) == records &&
                !File.ReadAllText(manifest + ".cache").Contains(Program.DefaultSprite + "="),
                "a read-locked official sheet keeps its digest without a false stamp and permits the upgrade");
            Program.SyncInstallFrom(exe, art);
            AssertCase(File.GetLastWriteTimeUtc(sheet) == written &&
                File.ReadAllText(manifest + ".cache").Contains(Program.DefaultSprite + "="),
                "the next sync repairs and stamps the unlocked sheet");
        }

        static void CheckWarmSpriteSync(string exe, string art, string assets, string name, string manifest)
        {
            // Byte-range locks allow metadata opens but fail PNG reads. Force a new
            // ordinary file to prove the sync reached the end even after a rebuild.
            string target = IOPath.Combine(assets, name), probe = IOPath.Combine(assets, "probe");
            string records = File.ReadAllText(manifest);
            File.WriteAllText(IOPath.Combine(art, "probe"), "done");
            File.Delete(probe);
            string version;
            using (var a = File.OpenRead(IOPath.Combine(art, name)))
            using (var b = File.OpenRead(target))
            using (var c = File.OpenRead(IOPath.Combine(assets, Program.DefaultSprite)))
            {
                version = Program.InstallationVersion(b);
                a.Lock(0, 1); b.Lock(0, 1); c.Lock(0, 1);
                Program.SyncInstallFrom(exe, art);
            }
            using (var installed = CheckedFile.OpenForRead(target))
                AssertCase(File.ReadAllText(probe) == "done" && records.Contains(name + "=") &&
                    File.ReadAllText(manifest) == records && Program.InstallationVersion(installed) == version,
                    "warm sync reads no locked PNG data, preserves the inventory and does not recopy the file");
        }

        static void CheckUnstampableSprite(string exe, string source, string target, string manifest)
        {
            // Simulate a coarse volume on either side using the real open file identities.
            using (var binary = CheckedFile.OpenForRead(exe))
            using (var original = CheckedFile.OpenForRead(source))
            {
                string sourceId = CheckedFile.Identity(original);
                string version;
                using (var existing = CheckedFile.OpenForRead(target)) version = Program.InstallationVersion(existing);
                foreach (bool coarseSource in new[] { true, false })
                {
                    string from = coarseSource ? "exFAT" : "NTFS";
                    string to = coarseSource ? "NTFS" : "FAT32";
                    var cache = new Program.SpriteSyncCache(manifest + ".cache", binary, null,
                        file => CheckedFile.Identity(file) == sourceId ? from : to);
                    string record = Program.SyncAsset(source, target, false, true, null, cache);
                    using (var existing = CheckedFile.OpenForRead(target))
                        AssertCase(File.ReadAllLines(manifest).Contains(record) && Program.InstallationVersion(existing) == version,
                            "verified bytes retain their file identity and drifted timestamp on a coarse " +
                            (coarseSource ? "source" : "destination"));
                }
            }
        }

        static void CheckSpriteFastPath(string exe, string art, string assets)
        {
            AssertCase(Program.SpriteSyncCache.HasIndependentChangeTime("NTFS") &&
                Program.SpriteSyncCache.HasIndependentChangeTime("ReFS") &&
                Program.SpriteSyncCache.HasIndependentChangeTime("refs") &&
                !new[] { "FAT", "FAT32", "exFAT", "unknown", "", null }.Any(Program.SpriteSyncCache.HasIndependentChangeTime),
                "only NTFS and ReFS have trusted independent change times");

            const string name = "firefly-classic-motion48-0.png";
            string source = IOPath.Combine(art, name), target = IOPath.Combine(assets, name);
            string manifest = IOPath.Combine(IOPath.GetDirectoryName(assets), "FireflyPet.sprites");
            string cache = manifest + ".cache";
            byte[] good = MakeSprite(8 * CellW, 18 * CellH);
            File.WriteAllBytes(source, good);
            Program.SyncInstallFrom(exe, art);
            string records = File.ReadAllText(manifest);
            AssertCase(records.Contains(name + "=") && File.ReadAllBytes(target).SequenceEqual(good) &&
                new FileInfo(cache).Length <= 16 * 1024, "new dense companion acquires a bounded sync stamp");

            CheckWarmSpriteSync(exe, art, assets, name, manifest);

            DateTime written = File.GetLastWriteTimeUtc(source);
            File.Delete(target);
            Program.SyncInstallFrom(exe, art);
            AssertCase(File.ReadAllBytes(target).SequenceEqual(good), "warm sync repairs a missing dense companion");
            File.SetLastWriteTimeUtc(target, written.AddMinutes(-3));
            CheckUnstampableSprite(exe, source, target, manifest);
            Program.SyncInstallFrom(exe, art);
            AssertCase(File.GetLastWriteTimeUtc(target) == written &&
                Directory.GetFiles(assets, "*-custom-backup*.png").Length == 0,
                "timestamp repair of official bytes creates no custom backup");

            byte[] corrupt = (byte[])good.Clone();
            corrupt[corrupt.Length / 2] ^= 1;
            File.WriteAllBytes(target, corrupt);
            File.SetLastWriteTimeUtc(target, written);
            Program.SyncInstallFrom(exe, art);
            string backup = IOPath.Combine(assets, "firefly-classic-motion48-0-custom-backup.png");
            AssertCase(File.ReadAllBytes(target).SequenceEqual(good) && File.ReadAllBytes(backup).SequenceEqual(corrupt),
                "an in-place edit with restored size and mtime invalidates the stamp and saves unknown bytes");

            byte[] custom = MakeSprite(8 * CellW, 11 * CellH);
            File.WriteAllBytes(target, custom);
            Program.SyncInstallFrom(exe, art);
            string extra = Directory.GetFiles(assets, "firefly-classic-motion48-0-custom-backup-*.png").Single();
            AssertCase(File.ReadAllBytes(target).SequenceEqual(good) && File.ReadAllBytes(extra).SequenceEqual(custom) &&
                File.ReadAllBytes(backup).SequenceEqual(corrupt), "size mismatch repairs and preserves both user copies");

            var pixels = new byte[(CellW + 1) * 18 * CellH];
            pixels[1] = 1;
            byte[] upgraded = SpriteFixture(SpritePayload(pixels), CellW * 8, CellH * 18);
            File.WriteAllBytes(source, upgraded);
            File.SetLastWriteTimeUtc(source, written);
            Program.SyncInstallFrom(exe, art);
            AssertCase(File.ReadAllBytes(target).SequenceEqual(upgraded) &&
                Directory.GetFiles(assets, "*-custom-backup*.png").Length == 2,
                "changed source upgrades the recorded official version without another backup");
            var brokenSource = (byte[])upgraded.Clone();
            brokenSource[0] ^= 1;
            File.WriteAllBytes(source, brokenSource);
            File.SetLastWriteTimeUtc(source, written);
            Program.SyncInstallFrom(exe, art);
            AssertCase(File.ReadAllBytes(target).SequenceEqual(upgraded) && !File.ReadAllText(manifest).Contains(name + "="),
                "same-size, same-mtime source corruption cannot reuse an earlier success or replace good bytes");
            File.WriteAllBytes(source, upgraded);
            using (var large = File.Create(cache)) large.SetLength(16 * 1024 + 1);
            File.Delete(target);
            Program.SyncInstallFrom(exe, art);
            AssertCase(File.ReadAllBytes(target).SequenceEqual(upgraded) && new FileInfo(cache).Length <= 16 * 1024 &&
                File.ReadAllText(cache).Contains(name + "="), "verified repair rebuilds an oversized regular stamp file");
            CheckWarmSpriteSync(exe, art, assets, name, manifest);

            // Only remove the rebuilt cache now to create the separate unsafe-path fixture.
            File.Delete(cache);
            AssertCase(CreateHardLinkW(cache, backup, IntPtr.Zero), "occupy the stamp path with a linked user backup");
            File.Delete(target);
            Program.SyncInstallFrom(exe, art);
            AssertCase(!CheckedFile.IsSingleLinkFile(cache) && File.ReadAllBytes(backup).SequenceEqual(corrupt) &&
                File.ReadAllBytes(target).SequenceEqual(upgraded), "unsafe stamp is ignored without writing through the link");
            File.Delete(cache);
        }

        static bool RejectsSpriteCopy(string source, string target, bool required, bool sameVersion)
        {
            try { Program.SyncAsset(source, target, required, sameVersion); return false; }
            catch (IOException) { return true; }
        }

        void CheckOptionalSpriteSync(string exe, string art, string assets)
        {
            var rows = new Dictionary<string, int> {
                { "custom-11.png", 11 }, { Program.CasualSprite, 44 }, { Program.MilitarySprite, 44 },
                { "firefly-classic-rig.png", 2 }, { "firefly-classic-moments.png", 2 },
                { "firefly-classic-work-transitions.png", 2 },
                { "firefly-classic-transitions.png", 3 }, { "firefly-casual-rig.png", 2 },
                { "firefly-military-rig.png", 2 }
            };
            foreach (var pair in rows)
                File.WriteAllBytes(IOPath.Combine(art, pair.Key), MakeSprite(8 * CellW, pair.Value * CellH));
            Program.SyncInstallFrom(exe, art);
            foreach (var pair in rows)
            {
                string source = IOPath.Combine(art, pair.Key), target = IOPath.Combine(assets, pair.Key);
                byte[] good = File.ReadAllBytes(source);
                AssertCase(File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(good),
                    "same EXE installs missing main or exact-height companion " + pair.Key);

                // 正确的尺寸、块 CRC 和 Deflate，仅 Adler 错误。走到完整解压校验一定会抛错。
                int height = pair.Value * CellH;
                byte[] payload = SpritePayload(new byte[(CellW + 1) * height]);
                payload[payload.Length - 1] ^= 1;
                byte[] bad = SpriteFixture(payload, 8 * CellW, height);
                DateTime stamp = File.GetLastWriteTimeUtc(target);
                File.WriteAllBytes(source, bad);
                File.SetLastWriteTimeUtc(source, stamp);
                AssertCase(bad.Length == good.Length && RejectsSpriteCopy(source, target, false, true) &&
                    File.ReadAllBytes(target).SequenceEqual(good), "same metadata cannot bypass validation on change " + pair.Key);
                File.WriteAllBytes(target, bad);
                File.SetLastWriteTimeUtc(target, stamp);
                Program.SyncAsset(source, target, false, true);
                AssertCase(RejectsSpriteCopy(source, target, false, false) &&
                    (pair.Value < 11 || RejectsSpriteCopy(source, target, true, true)),
                    "identical optional bytes skip inflate only for the same version " + pair.Key);
                File.SetLastWriteTimeUtc(target, stamp.AddMinutes(-1));
                Program.SyncAsset(source, target, false, true);
                AssertCase(File.GetLastWriteTimeUtc(target) == stamp.AddMinutes(-1),
                    "timestamp drift alone does not revalidate or republish " + pair.Key);
                File.WriteAllBytes(source, good);
                File.SetLastWriteTimeUtc(source, stamp);
                File.SetLastWriteTimeUtc(target, stamp);
                Program.SyncAsset(source, target, false, true);
                AssertCase(File.ReadAllBytes(target).SequenceEqual(good), "rewind and repair changed bytes " + pair.Key);
            }
        }

        void CheckInstallRace(string exe, string dst, string app)
        {
            const string winner = "independent updater";
            string displaced = IOPath.Combine(app, "FireflyPet-" + Guid.NewGuid().ToString("N") + ".old");
            string oldVersion;
            using (var prior = CheckedFile.OpenForRead(dst)) oldVersion = Program.InstallationVersion(prior);
            Action<FileStream> copy = stage =>
            {
                using (var input = CheckedFile.OpenForRead(exe)) CheckedFile.CopyWithTime(input, stage);
            };
            // Same identity, newer contents and mtime between preflight and the handle-bound version check.
            File.WriteAllText(dst, winner);
            File.SetLastWriteTimeUtc(dst, DateTime.UtcNow.AddDays(1));
            bool refused = false;
            try { CheckedFile.WritePrivate(dst, copy, true, stage => Program.PublishInstalled(stage, dst, oldVersion)); }
            catch (IOException) { refused = true; }
            AssertCase(refused && File.ReadAllText(dst) == winner, "in-place concurrent upgrade survives revalidation");
            File.Delete(dst);
            refused = false;
            try
            {
                CheckedFile.WritePrivate(dst, copy, true, stage =>
                {
                    File.WriteAllText(dst, winner);
                    Program.PublishInstalled(stage, dst, null);
                });
            }
            catch (IOException) { refused = true; }
            AssertCase(refused && File.ReadAllText(dst) == winner, "first installation cannot overwrite an intervening creation");
            File.WriteAllText(dst, "previous");
            refused = false;
            try
            {
                CheckedFile.WritePrivate(dst, copy, true, stage =>
                {
                    using (var old = CheckedFile.OpenForInstallation(dst, true))
                    {
                        CheckedFile.Publish(old, displaced);
                        File.WriteAllText(dst, winner);
                        File.SetLastWriteTimeUtc(dst, DateTime.UtcNow.AddDays(1));
                        Program.CompleteInstallation(stage, dst, old);
                    }
                });
            }
            catch (IOException) { refused = true; }
            AssertCase(refused && File.ReadAllText(dst) == winner && File.ReadAllText(displaced) == "previous" &&
                Directory.GetFiles(app, "*.tmp").Length == 0, "both final publication and rollback preserve the competing winner");
            File.Delete(displaced);
            using (var old = CheckedFile.OpenForInstallation(dst, true))
            {
                CheckedFile.Publish(old, displaced);
                using (var unusable = CheckedFile.OpenForRead(exe))
                {
                    refused = false;
                    try { Program.CompleteInstallation(unusable, dst, old); } // lacks DELETE for the rename
                    catch (IOException) { refused = true; }
                }
            }
            AssertCase(refused && File.ReadAllText(dst) == winner && !File.Exists(displaced),
                "failed publication rolls back the verified original into a vacant destination");
        }

        void CheckAuxiliaryWrites(string root)
        {
            string sentinel = IOPath.Combine(root, "external"), png = IOPath.Combine(root, "snap.png");
            string run = IOPath.Combine(root, "ev.1234abcd.r0"), log = IOPath.Combine(root, "pet.log");
            File.WriteAllText(sentinel, "keep");
            foreach (string name in new[] { LinesFile, png, run, log + ".1" })
                AssertCase(CreateHardLinkW(name, sentinel, IntPtr.Zero), "link auxiliary file " + name);
            bool refused = false;
            try { EnsureLinesFile(LinesFile); }
            catch (CheckedFile.UnsafeFileException) { refused = true; }
            File.WriteAllText(log, new string('a', 270000));
            Program.Log("rotate");
            DeleteSortTemp(run);
            string previous = Program.SnapDir;
            try
            {
                Program.SnapDir = root;
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(
                    1, 1, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, new byte[] { 1, 2, 3, 255 }, 4)));
                SaveSnapshot("snap.png", encoder);
                AssertCase(refused && new[] { LinesFile, png, run, log + ".1", sentinel }.All(f =>
                    File.ReadAllText(f) == "keep" && !CheckedFile.IsSingleLinkFile(f)), "auxiliary paths cannot replace or delete hard links");
                File.Delete(png);
                SaveSnapshot("snap.png", encoder);
                AssertCase(File.ReadAllBytes(png).Take(4).SequenceEqual(new byte[] { 137, 80, 78, 71 }), "regular PNG export succeeds");
            }
            finally { Program.SnapDir = previous; }
            File.Delete(LinesFile);
            EnsureLinesFile(LinesFile);
            AssertCase(File.ReadAllBytes(LinesFile).Take(3).SequenceEqual(new byte[] { 239, 187, 191 }) &&
                File.ReadAllText(LinesFile) == LinesTemplate, "create the original UTF-8 BOM template");
            File.WriteAllText(LinesFile, "custom");
            EnsureLinesFile(LinesFile);
            try { CheckedFile.WritePrivate(LinesFile, file => { file.WriteByte(1); throw new IOException(); }, true); }
            catch (IOException) { }
            AssertCase(File.ReadAllText(LinesFile) == "custom" && Directory.GetFiles(root, "*.tmp").Length == 0,
                "a user edit survives template creation and a failed stage is removed by handle");
            bool swapped = false;
            refused = false;
            try
            {
                CheckedFile.WritePrivate(LinesFile, file =>
                {
                    file.WriteByte(7);
                    File.Delete(LinesFile);
                    swapped = CreateHardLinkW(LinesFile, sentinel, IntPtr.Zero);
                }, true);
            }
            catch (CheckedFile.UnsafeFileException) { refused = true; }
            AssertCase(swapped && refused && !CheckedFile.IsSingleLinkFile(LinesFile) &&
                File.ReadAllText(sentinel) == "keep" && Directory.GetFiles(root, "*.tmp").Length == 0,
                "recheck a link inserted after staging and remove only the private handle");

            string gate = eventsFile + ".lock";
            var prune = typeof(Hook).GetMethod("RemoveStaleLock", System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic);
            File.SetLastWriteTimeUtc(sentinel, DateTime.UtcNow.AddMinutes(-2));
            AssertCase(CreateHardLinkW(gate, sentinel, IntPtr.Zero), "link an expired queue lock");
            prune.Invoke(null, new object[] { gate });
            AssertCase(File.ReadAllText(gate) == "keep" && !CheckedFile.IsSingleLinkFile(gate), "an expired linked lock is not removed");
            File.Delete(gate);
            File.WriteAllText(gate, "expired");
            File.SetLastWriteTimeUtc(gate, DateTime.UtcNow.AddMinutes(-2));
            prune.Invoke(null, new object[] { gate });
            AssertCase(!File.Exists(gate), "a genuinely stale single-link lock is removable");
        }

        void CheckStorageLinks(string root)
        {
            string outside = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(root), "storage-sentinel.bin");
            byte[] sentinel = { 0, 255, 17, 49, 0, 7 };
            File.WriteAllBytes(outside, sentinel);
            AssertCase(Json.Save(statsFile, stats) && CreateHardLinkW(statsFile + ".tmp", outside, IntPtr.Zero),
                "seed a valid primary and a hard-linked ordinary stage");
            File.WriteAllText(eventsFile, TestEvent(1, "PostToolUse"));
            DrainEvents();
            SaveStats();
            AssertCase(!statsDirty && Json.Load<Stats>(statsFile).Tools == 1 && Json.Load<Stats>(statsFile + ".bak").Tools == 0 &&
                File.ReadAllBytes(outside).SequenceEqual(sentinel) && File.ReadAllBytes(statsFile + ".tmp").SequenceEqual(sentinel) &&
                !EventRecoveryBusy(), "save and acknowledge one event without truncating the linked stage");
            isClosed = true;
            File.Delete(statsFile + ".bak");
            AssertCase(CreateHardLinkW(statsFile + ".bak", outside, IntPtr.Zero), "occupy the backup slot with a hard link");
            var next = RestartPipeline(root);
            next.asyncCtx = true;
            File.WriteAllText(eventsFile, TestEvent(2, "PostToolUse"));
            next.DrainEvents();
            next.SaveStats();
            next.WaitPipeline(() => !next.eventBusy && next.statsWriter == null);
            AssertCase(!next.statsDirty && Json.Load<Stats>(statsFile).Tools == 2 && !next.EventRecoveryBusy() &&
                File.ReadAllBytes(statsFile + ".bak").SequenceEqual(sentinel) && File.ReadAllBytes(outside).SequenceEqual(sentinel),
                "the asynchronous writer preserves both unsafe slots and saves the next event once");

            AssertCase(Json.Save(configFile, new Config { PetName = "before" }) &&
                CreateHardLinkW(configFile + ".tmp", outside, IntPtr.Zero) &&
                CreateHardLinkW(configFile + ".bak", outside, IntPtr.Zero) &&
                Json.Save(configFile, new Config { PetName = "after" }) && Json.Load<Config>(configFile).PetName == "after" &&
                File.ReadAllBytes(outside).SequenceEqual(sentinel), "config stages and backups cannot write through hard links");
            string blocked = System.IO.Path.Combine(root, "blocked.json");
            AssertCase(CreateHardLinkW(blocked, outside, IntPtr.Zero) && !Json.SaveText(blocked, "{}") &&
                File.ReadAllBytes(blocked).SequenceEqual(sentinel) && File.ReadAllBytes(outside).SequenceEqual(sentinel) &&
                Directory.GetFiles(root, "*.tmp").Length == 2, "reject a linked primary and clean only private stages");
            File.Delete(outside);
        }

        void CheckLinkedRecovery(string root)
        {
            string backup = statsFile + ".bak", damaged = statsFile + ".broken", log = System.IO.Path.Combine(root, "pet.log");
            byte[] good = Encoding.UTF8.GetBytes(Json.S.Serialize(new Stats { Xp = 831, Tools = 9 }));
            File.WriteAllText(statsFile, "{damaged");
            File.WriteAllBytes(backup, good);
            AssertCase(CreateHardLinkW(damaged, backup, IntPtr.Zero), "the only valid backup also occupies .broken");
            var recovered = Json.Load<Stats>(statsFile);
            AssertCase(recovered.FromFallback && !recovered.FromTemp && !recovered.LoadPending && recovered.Xp == 831 &&
                recovered.Tools == 9 && File.ReadAllBytes(backup).SequenceEqual(good) && File.ReadAllBytes(damaged).SequenceEqual(good),
                "damage retention cannot destroy the only recoverable backup");
            File.Delete(log);
            AssertCase(CreateHardLinkW(log, backup, IntPtr.Zero) &&
                CreateHardLinkW(statsFile + ".save.tmp", backup, IntPtr.Zero), "link logging and recovery stage to the same backup");
            var next = RestartPipeline(root);
            next.SaveStats();
            AssertCase(!next.statsDirty && !next.stats.FromFallback && Json.Load<Stats>(statsFile).Xp == 831 &&
                File.ReadAllBytes(backup).SequenceEqual(good) && File.ReadAllBytes(log).SequenceEqual(good) &&
                File.ReadAllBytes(statsFile + ".save.tmp").SequenceEqual(good) && File.ReadAllBytes(damaged).SequenceEqual(good),
                "a protected promotion and its log preserve all names of the original backup");
        }

        void CheckStorageReparse(string root)
        {
            string target = System.IO.Path.Combine(root, "storage-target");
            string sentinel = System.IO.Path.Combine(target, "keep");
            Directory.CreateDirectory(target);
            try
            {
                File.WriteAllText(sentinel, "untouched");
                AssertCase(Json.Save(statsFile, new Stats { Xp = 1 }), "seed a primary before reparse tests");
                foreach (string suffix in new[] { ".tmp", ".bak", ".broken", ".save.tmp", "" })
                {
                    string path = statsFile + suffix;
                    File.Delete(path);
                    bool linked = TryTestLink(path, sentinel, 2) != 0 || TryTestLink(path, sentinel, 0) != 0;
                    if (!linked) Directory.CreateDirectory(path);
                    try
                    {
                        if (!linked) SetTestJunction(target, path);
                        if (suffix == "")
                            AssertCase(!Json.Save(statsFile, new Stats { Xp = 3 }) && !File.Exists(statsFile + ".tmp"),
                                "refuse a reparse primary and clean up the attempted stage");
                        else if (suffix == ".broken" || suffix == ".save.tmp")
                        {
                            File.WriteAllText(statsFile, "{bad");
                            File.WriteAllText(statsFile + ".bak", "{\"Xp\":123}");
                            var recovered = Json.Load<Stats>(statsFile);
                            AssertCase(recovered.FromFallback && recovered.Xp == 123 && Json.Save(statsFile, recovered) &&
                                Json.Load<Stats>(statsFile).Xp == 123, "recover from backup despite a reparse " + suffix);
                        }
                        else AssertCase(Json.Save(statsFile, new Stats { Xp = 2 }) && Json.Load<Stats>(statsFile).Xp == 2,
                            "a reparse " + suffix + " does not block a regular primary");
                        AssertCase((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 &&
                            File.ReadAllText(sentinel) == "untouched", "never follow or move the " + suffix + " reparse entry");
                    }
                    finally { if (linked) File.Delete(path); else Directory.Delete(path); }
                }
            }
            finally { File.Delete(sentinel); Directory.Delete(target); }
        }

        void CheckUnsafeSources(string root)
        {
            foreach (bool write in new[] { false, true })
            {
                bool rejected = false;
                try { CheckedFile.RequireRegular(FileAttributes.ReparsePoint | FileAttributes.Archive, 1, write); }
                catch (CheckedFile.UnsafeFileException) { rejected = true; }
                AssertCase(rejected, "handle attribute check rejects reparse points for both reads and writes");
            }
            string ack = AckFile(4), outside = System.IO.Path.Combine(root, "unrelated.txt");
            string contents = TestEvent(1, "PostToolUse", "unrelated");
            File.WriteAllText(outside, contents);
            File.WriteAllText(ack, TestEvent(2, "PostToolUse"));
            LoadReplayFiles();
            var source = replayFiles.Peek();
            using (var file = File.OpenRead(ack))
            {
                source.FileId = EventFileId(file);
                RememberReceipt(new EventCheckpoint { Batch = source.Spool, FileId = source.FileId, Offset = file.Length,
                    Fingerprint = EventFingerprint(file, file.Length, null) });
            }
            File.Delete(ack);
            // 无开发者模式或管理员权限时用目录走同一个非普通文件拒绝分支。
            bool linked = TryTestLink(ack, outside, 2) != 0 || TryTestLink(ack, outside, 0) != 0;
            if (!linked) Directory.CreateDirectory(ack);
            try
            {
                string probed;
                AssertCase(CheckedFile.ProbeEntryIdentity(ack, out probed) == CheckedFile.EntryIdentityKind.NoFile && probed == null,
                    "the identity probe never treats a link target or directory as an original file");
                AssertCase(RetireEventFile(source) && replayFiles.Count == 1 && eventReceipts.ContainsKey(source.FileId),
                    "an unsafe replacement preserves the receipt without rejoining the pending replay list");
                File.WriteAllText(eventsFile, TestEvent(3, "PostToolUse", "safe"));
                DrainEvents();
                SaveStats();
                AssertCase(stats.Tools == 1 && sessions["测试"].Project == "safe" && !queueHeld &&
                    replayFiles.Count == 0 && File.ReadAllText(outside) == contents &&
                    Json.Load<Stats>(statsFile).EventReceipts.Exists(x => x.FileId == source.FileId),
                    "runtime non-regular snapshot is skipped without following it or blocking new events");
            }
            finally { if (linked) File.Delete(ack); else Directory.Delete(ack); }
            AssertCase(FindSnapshots().Count == 0 && !eventReceipts.ContainsKey(source.FileId),
                "only a confirmed vacant slot permits pruning the missing receipt");
            if (linked)
            {
                string hold = eventsFile + ".hold";
                string own = "pid=" + queueOwnerPid + "\nexpires=1\n";
                File.WriteAllText(outside, own);
                AssertCase(TryTestLink(hold, outside, 2) != 0 || TryTestLink(hold, outside, 0) != 0, "lease link fixture");
                HoldQueuedEvents();
                ReleaseQueueHold();
                AssertCase(File.ReadAllText(outside) == own && File.Exists(hold), "lease update and release never follow a link");
                File.Delete(hold);
            }
        }

        void CheckLinkedReceipt(string root, string mode)
        {
            string snapshot = AckFile(1), extra = System.IO.Path.Combine(root, "outside-link");
            string original = TestEvent(1, "PostToolUse", "already-counted");
            byte[] bytes = Encoding.UTF8.GetBytes(original);
            retryStatsAt = DateTime.UtcNow.AddMinutes(1);
            File.WriteAllText(eventsFile, original);
            DrainEvents();
            string id = stats.EventCursor.FileId;
            AssertCase(pendingAcks.Count == 1 && File.Exists(snapshot) && stats.Tools == 1 && statsDirty,
                mode + " defer the first snapshot until stats commit");
            var pet = this;
            if (mode != "runtime")
            {
                // 只阻止刷盘后的删除。模拟进程崩溃，在新实例启动前才增加硬链接。
                using (File.OpenRead(snapshot)) SaveStats();
                AssertCase(retryDeletes.Count == 1 && !statsDirty, "sharing violation still uses the retry queue");
                isClosed = true;
                if (mode == "canonical" || mode == "retired")
                {
                    string path = mode == "canonical" ? processingFile : snapshot + ".abc12345.retire";
                    File.Move(snapshot, path);
                    snapshot = path;
                }
            }
            AssertCase(CreateHardLinkW(extra, snapshot, IntPtr.Zero) && !RegularQueueFile(snapshot),
                mode + " add an external name to the original snapshot");
            if (mode == "runtime") SaveStats();
            else
            {
                pet = RestartPipeline(root);
                pet.LoadReplayFiles();
            }
            AssertCase(pet.eventReceipts.ContainsKey(id) && pet.pendingAcks.Count == 0 && pet.retryDeletes.Count == 0 &&
                pet.replayFiles.Count == 0 && File.Exists(snapshot) && File.ReadAllBytes(extra).SequenceEqual(bytes),
                mode + " keep the receipt without retrying, replaying or deleting an unsafe snapshot");

            File.WriteAllText(eventsFile, TestEvent(2, "PostToolUse", "next"));
            pet.DrainEvents();
            pet.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(disk.Tools == 2 && disk.Xp == 2 * Growth.XpTool && disk.EventCursor.FileId != id &&
                disk.EventReceipts.Exists(x => x.FileId == id && x.Offset == bytes.Length) && pet.eventReceipts.ContainsKey(id) &&
                File.ReadAllBytes(extra).SequenceEqual(bytes) && File.Exists(snapshot) && !RegularQueueFile(snapshot) &&
                !File.Exists(eventsFile) && !File.Exists(eventsFile + ".hold") && !pet.EventRecoveryBusy(),
                mode + " new work drains and the next stats snapshot retains the older receipt");
            if (mode != "runtime")
            {
                // 旧收据已不再是 EventCursor，须单凭 EventReceipts 恢复。
                pet.isClosed = true;
                pet = RestartPipeline(root);
                pet.LoadReplayFiles();
                AssertCase(pet.eventReceipts.ContainsKey(id), mode + " preserve an unsafe non-cursor receipt at startup");
            }
            File.Delete(extra);
            using (var file = CheckedFile.OpenForRead(snapshot))
                AssertCase(EventFileId(file) == id && File.ReadAllBytes(snapshot).SequenceEqual(bytes),
                    mode + " restore exactly the same file with a single link");
            File.WriteAllText(eventsFile, TestEvent(3, "PostToolUse", "last"));
            pet.DrainEvents();
            pet.SaveStats();
            disk = Json.Load<Stats>(statsFile);
            AssertCase(disk.Tools == 3 && disk.Xp == 3 * Growth.XpTool && disk.ByAppTools["codex"] == 3 &&
                pet.sessions["测试"].Project == "last" && !pet.eventReceipts.ContainsKey(id) &&
                !disk.EventReceipts.Exists(x => x.FileId == id) && !File.Exists(snapshot) && !File.Exists(processingFile) &&
                Directory.GetFiles(root, "*.ack.*").Length == 0 && !File.Exists(eventsFile) && !pet.EventRecoveryBusy(),
                mode + " verified snapshot retires once, without rebilling the old tool or XP");
        }

        void CheckLinkedProcessing(string root)
        {
            string extra = System.IO.Path.Combine(root, "outside-link");
            retryStatsAt = DateTime.UtcNow.AddMinutes(1);
            File.WriteAllText(eventsFile, TestEvent(1, "PostToolUse"));
            var batch = ReadEventBatch();
            ApplyEventSlice(batch, false);
            string id = batch.Source.FileId;
            AssertCase(CreateHardLinkW(extra, processingFile, IntPtr.Zero) && FinishEventBatch(batch) &&
                processingSource == null && eventReceipts.ContainsKey(id), "unsafe processing file before first commit keeps its receipt");
            File.Delete(extra);
            DrainEvents();
            AssertCase(stats.Tools == 1 && statsDirty && pendingAcks.Count == 1 && File.Exists(AckFile(1)) &&
                eventReceipts.ContainsKey(id), "a restored uncommitted snapshot must still wait for its original stats write");
            SaveStats();
            AssertCase(!File.Exists(AckFile(1)) && !eventReceipts.ContainsKey(id) && Json.Load<Stats>(statsFile).Tools == 1,
                "only durable stats release the restored snapshot");

            File.WriteAllText(eventsFile, TestEvent(2, "PostToolUse"));
            batch = ReadEventBatch();
            ApplyEventSlice(batch, false);
            SaveStats();
            processingConsumedOffset = batch.Source.End = batch.End;
            AssertCase(CreateHardLinkW(extra, processingFile, IntPtr.Zero), "add a link just before canonical removal");
            ClearProcessingFile();
            AssertCase(processingSource == null && eventReceipts.ContainsKey(batch.Source.FileId) &&
                File.Exists(processingFile) && File.Exists(extra), "unsafe final removal preserves both names and the receipt");
            File.Delete(extra);
            DrainEvents();
            AssertCase(stats.Tools == 2 && stats.Xp == 2 * Growth.XpTool && eventReceipts.IsEmpty &&
                !File.Exists(processingFile) && !EventRecoveryBusy(), "restored processing file retires without a replay");
        }

        void CheckRetainedPlaceholder(string root, string slot, bool junction, int n)
        {
            string target = junction ? System.IO.Path.Combine(root, "retained-target") : slot;
            string sentinel = System.IO.Path.Combine(target, "keep.txt");
            Directory.CreateDirectory(slot);
            try
            {
                Directory.CreateDirectory(target);
                File.WriteAllText(sentinel, "untouched");
                if (junction) SetTestJunction(target, slot);
                var disk = Json.Load<Stats>(statsFile);
                var pet = RestartPipeline(root);
                AssertCase(pet.eventReceipts.Count == MaxPendingAcks + 1 && pet.eventReceipts.ContainsKey(disk.EventCursor.FileId),
                    "restart loads the full receipt list and the separate cursor");
                pet.LoadReplayFiles();
                AssertCase(pet.eventReceipts.Count == MaxPendingAcks && !pet.eventReceipts.ContainsKey(disk.EventCursor.FileId) &&
                    disk.EventReceipts.All(r => pet.eventReceipts.ContainsKey(r.FileId)) && pet.replayFiles.Count == 0,
                    "an unrelated directory or junction cannot prevent pruning only the retired cursor");
                File.WriteAllText(eventsFile, TestEvent(n, "PostToolUse"));
                pet.DrainEvents();
                pet.SaveStats();
                var after = Json.Load<Stats>(statsFile);
                AssertCase(after.Tools == disk.Tools + 1 && after.Xp == disk.Xp + Growth.XpTool &&
                    after.EventReceipts.Count == MaxPendingAcks && disk.EventReceipts.All(r => pet.eventReceipts.ContainsKey(r.FileId)) &&
                    !File.Exists(eventsFile) && !File.Exists(eventsFile + ".hold") && !pet.EventRecoveryBusy() &&
                    Directory.Exists(slot) && ((File.GetAttributes(slot) & FileAttributes.ReparsePoint) != 0) == junction &&
                    File.ReadAllText(sentinel) == "untouched", "live input drains immediately with an occupied slot " + slot);
                pet.isClosed = true;
            }
            finally
            {
                if (junction) Directory.Delete(slot);
                File.Delete(sentinel);
                Directory.Delete(target);
            }
        }

        void CheckOversizedReceipts(string root, bool fallback)
        {
            var seed = new Stats { Tools = 1, Xp = Growth.XpTool, EventCursor = null,
                EventReceipts = new List<EventCheckpoint>() };
            for (int i = 1; i <= MaxPendingAcks + 1; ++i)
                seed.EventReceipts.Add(new EventCheckpoint { FileId = i.ToString("X24"), Batch = i, Spool = i,
                    Offset = 11, Fingerprint = "missing" });
            int spool = MaxPendingAcks + 2;
            string active = fallback ? AckFile(spool) : processingFile + ".aabbccdd.retire";
            File.WriteAllText(active, TestEvent(1, "PostToolUse", "already-applied") + "\n");
            EventCheckpoint live;
            using (var file = File.OpenRead(active))
                live = new EventCheckpoint { Batch = spool, Spool = spool, FileId = EventFileId(file),
                    Offset = file.Length, Fingerprint = EventFingerprint(file, file.Length, null) };
            seed.EventReceipts.Insert(fallback ? seed.EventReceipts.Count : 0, live);
            File.AppendAllText(active, TestEvent(2, "PostToolUse", "tail") + "\n");
            File.WriteAllText(statsFile + (fallback ? ".bak" : ""), Json.S.Serialize(seed));
            var pet = RestartPipeline(root);
            AssertCase(pet.stats.FromFallback == fallback && !pet.stats.LoadPending && File.Exists(statsFile) != fallback &&
                pet.eventReceipts.Count == 1 && pet.eventReceipts[live.FileId].Offset == live.Offset &&
                pet.stats.EventReceipts.Count <= MaxPendingAcks, "reconcile all 66 receipts by identity before promotion");
            pet.isClosed = true; // Inspect the promotion itself before an automatic poll can advance the offset.
            if (!fallback) pet.MarkStatsDirty();
            pet.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(File.Exists(statsFile) && !disk.FromFallback && disk.EventCursor == null &&
                disk.EventReceipts.Count == 1 && disk.EventReceipts[0].FileId == live.FileId &&
                disk.EventReceipts[0].Offset == live.Offset && disk.EventReceipts[0].Fingerprint == live.Fingerprint,
                "a bounded primary keeps the live prefix independently of the cursor");
            pet = RestartPipeline(root);
            pet.DrainEvents();
            pet.SaveStats();
            AssertCase(pet.stats.Tools == 2 && pet.stats.Xp == 2 * Growth.XpTool &&
                pet.sessions["测试"].Project == "tail" && !File.Exists(active) &&
                Json.Load<Stats>(statsFile).EventReceipts.Count <= MaxPendingAcks,
                "the verified prefix is skipped while its uncommitted tail is applied exactly once");
        }

        void CheckCompetingReceipts(string root, string mode)
        {
            const int spool = 66;
            string path = AckFile(spool);
            bool further = mode == "further-cursor" || mode == "further-receipt" || mode == "partial";
            if (mode == "spool") path += ".abcdef12.retire";
            string first = further ? TestEvent(0, "PreToolUse") + "\n" : "";
            File.WriteAllText(path, first + TestEvent(1, "PostToolUse", "already-applied") + "\n");
            EventCheckpoint good, rival;
            using (var file = File.OpenRead(path))
            {
                good = new EventCheckpoint { FileId = EventFileId(file), Batch = spool, Spool = spool,
                    Offset = file.Length, Fingerprint = EventFingerprint(file, file.Length, null) };
                rival = new EventCheckpoint { FileId = good.FileId, Batch = spool + 1, Spool = spool,
                    Offset = good.Offset, Fingerprint = EventFingerprint(file, 0, null) };
                if (further)
                {
                    rival.Offset = Encoding.UTF8.GetByteCount(first);
                    rival.Fingerprint = EventFingerprint(file, rival.Offset, null);
                }
            }
            File.AppendAllText(path, TestEvent(2, "PostToolUse", "tail") + "\n");
            if (mode == "spool" || mode == "range" || mode == "rows" || mode == "partial" || mode == "ambiguous")
            {
                using (var file = File.OpenRead(path))
                {
                    rival.Fingerprint = EventFingerprint(file, file.Length, null);
                    rival.Offset = file.Length;
                    if (mode == "spool") rival.Spool = spool + 1;
                    else if (mode == "range") { rival.Limit = file.Length + 1; rival.Rows = 1; }
                    else
                    {
                        rival.Limit = file.Length;
                        rival.Offset = mode == "rows" ? good.Offset : 0;
                        rival.Rows = mode == "rows" ? 2 : 1;
                        if (mode == "partial")
                        {
                            good.Offset = 0;
                            good.Limit = rival.Limit;
                            good.Fingerprint = rival.Fingerprint;
                            good.Rows = 2;
                        }
                    }
                }
            }
            bool goodCursor = mode == "stale-receipt" || mode == "further-cursor";
            var seed = new Stats { Tools = 1, Xp = Growth.XpTool, EventCursor = goodCursor ? good : rival,
                EventReceipts = new List<EventCheckpoint>() };
            // Reproduce both the oversized fallback and the small-list insertion path.
            if (mode == "stale-cursor" || mode == "locked")
                for (int i = 1; i < spool; ++i)
                    seed.EventReceipts.Add(new EventCheckpoint { FileId = i.ToString("X24"), Batch = i,
                        Spool = i, Offset = 11, Fingerprint = "missing" });
            seed.EventReceipts.Add(goodCursor ? rival : good);
            string backup = statsFile + ".bak", original = Json.S.Serialize(seed);
            File.WriteAllText(backup, original);
            PetWindow pet;
            if (mode == "locked")
            {
                using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    pet = RestartPipeline(root);
                    pet.SaveStats();
                    AssertCase(pet.stats.LoadPending && pet.eventReceipts.IsEmpty && pet.stats.EventReceipts.Count == spool &&
                        !File.Exists(statsFile) && File.ReadAllText(backup) == original,
                        "a locked conflicting prefix defers promotion without losing either recovery candidate");
                }
                pet.ResumeStats(Json.Load<Stats>(statsFile));
            }
            else pet = RestartPipeline(root);
            if (mode == "ambiguous")
            {
                pet.SaveStats();
                AssertCase(pet.stats.LoadPending && pet.eventReceipts.IsEmpty && !File.Exists(statsFile) &&
                    File.ReadAllText(backup) == original && File.Exists(path),
                    "a partial sorted slice overlapping a byte offset cannot be promoted by guessing");
                return;
            }
            AssertCase(!pet.stats.LoadPending && pet.stats.FromFallback && pet.eventReceipts.Count == 1 &&
                pet.eventReceipts[good.FileId].Fingerprint == good.Fingerprint && pet.stats.EventCursor.Offset == good.Offset,
                mode + " verifies the competing file, spool, range and fingerprint before promotion");
            pet.isClosed = true;
            pet.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(File.Exists(statsFile) && !disk.FromFallback && disk.EventReceipts.Count == 0 &&
                disk.EventCursor.FileId == good.FileId && disk.EventCursor.Spool == spool &&
                disk.EventCursor.Offset == good.Offset && disk.EventCursor.Limit == good.Limit &&
                disk.EventCursor.Rows == good.Rows && disk.EventCursor.Fingerprint == good.Fingerprint,
                mode + " promotes exactly one verified prefix");
            pet = RestartPipeline(root);
            pet.DrainEvents();
            pet.SaveStats();
            AssertCase(pet.stats.Tools == 2 && pet.stats.Xp == 2 * Growth.XpTool && pet.sessions["测试"].Project == "tail" &&
                Json.Load<Stats>(statsFile).Tools == 2 && !File.Exists(path) && !pet.EventRecoveryBusy(),
                mode + " restart skips the applied prefix and consumes the tail exactly once");
        }

        void CheckCompetingLineBoundary(string root, string mode)
        {
            const int spool = 66;
            string path = AckFile(spool);
            bool aligned = mode == "aligned";
            string newline = aligned ? "\r\n" : "\n";
            string a = WireTestEvent(1, "PostToolUse", "A") + newline;
            string b = WireTestEvent(2, "PreToolUse", "B") + newline;
            string c = SourceEvent("PostToolUse", "row-c", "claude", "", at - 30000 + 3) + newline;
            string d = WireTestEvent(4, "PostToolUse", "D") + newline;
            if (mode == "broken") b = b.Substring(1);
            if (mode == "gap") b += "{bad\n";
            if (mode == "oversized") b += new string(' ', MaxEventLineBytes + 1) + "\n";
            File.WriteAllText(path, a + b + c + d, new UTF8Encoding(false));
            EventCheckpoint good, rival;
            using (var file = File.OpenRead(path))
            {
                long offset = Encoding.UTF8.GetByteCount(a);
                long limit = mode == "limit" ? Encoding.UTF8.GetByteCount(a + b + c) + 1 : file.Length;
                good = new EventCheckpoint { FileId = EventFileId(file), Batch = spool, Spool = spool,
                    Offset = offset, Fingerprint = EventFingerprint(file, offset, null) };
                rival = new EventCheckpoint { FileId = good.FileId, Batch = spool + 1, Spool = spool,
                    Offset = mode == "offset" ? offset + 1 : offset, Limit = limit,
                    Rows = mode == "gap" || mode == "oversized" ? 2 : 1,
                    Fingerprint = EventFingerprint(file, limit, null) };
            }
            File.WriteAllText(statsFile, Json.S.Serialize(new Stats { Tools = 1, Xp = Growth.XpTool,
                ByAppTools = new Dictionary<string, int> { { "codex", 1 } },
                EventCursor = rival, EventReceipts = new List<EventCheckpoint> { good } }));
            var pet = RestartPipeline(root);
            var expected = aligned ? rival : good;
            var selected = pet.stats.EventCursor;
            AssertCase(!pet.stats.LoadPending && pet.eventReceipts.Count == 1 &&
                selected.Offset == expected.Offset && selected.Limit == expected.Limit && selected.Rows == expected.Rows &&
                selected.Fingerprint == expected.Fingerprint && pet.eventReceipts[good.FileId] == selected,
                mode + " chooses only a verified physical range before applying any rows");
            pet.DrainEvents();
            pet.SaveStats();
            AssertCase(pet.stats.Tools == 3 && pet.stats.Xp == 3 * Growth.XpTool && pet.sessions["测试"].Project == "D" &&
                pet.stats.ByAppTools["claude"] == 1 && pet.stats.ByAppTools["codex"] == 2 &&
                Json.Load<Stats>(statsFile).Tools == 3 && !File.Exists(path) && !pet.EventRecoveryBusy(),
                mode + " skips A and bills both C and D once");
        }

        void CheckCompetingBlankPrefix(string root, bool whitespace)
        {
            string path = AckFile(66);
            File.WriteAllText(path, WireTestEvent(1, "PostToolUse", "A") + "\n", new UTF8Encoding(false));
            var first = ReadEventBatch();
            ApplyEventSlice(first, false);
            SaveStats();
            var full = Json.Load<Stats>(statsFile).EventCursor;
            AssertCase(full.Limit == 0 && full.Offset == new FileInfo(path).Length && stats.Tools == 1,
                "first durable receipt covers only A");
            using (var output = File.AppendText(path))
            {
                output.Write(whitespace ? " \t\r\n" : "\n");
                for (int i = 1; i <= 17; ++i)
                    output.Write(WireTestEvent(i + 1, "PostToolUse", "tool-" + i) + "\n");
            }
            AssertCase(FinishEventBatch(first), "resume after A in the same physical snapshot");
            var batch = ReadEventBatch();
            AssertCase(batch.Start == full.Offset && batch.Next == 0 && batch.Rows.Count == 17,
                "the reader skips the blank line without changing the byte range");
            // Use the real writer with a fixed row budget, independent of machine speed.
            ApplyEventRows(batch, 16, false);
            isClosed = true;
            SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            var slice = disk.EventCursor;
            AssertCase(disk.Tools == 17 && disk.Xp == 17 * Growth.XpTool && slice.FileId == full.FileId &&
                slice.Rows == 16 && slice.Offset == full.Offset && slice.Limit == new FileInfo(path).Length,
                "persist the 16 applied tool events and their partial receipt");
            disk.EventReceipts = new List<EventCheckpoint> { full };
            File.WriteAllText(statsFile, Json.S.Serialize(disk));
            var pet = RestartPipeline(root);
            var selected = pet.stats.EventCursor;
            AssertCase(!pet.stats.LoadPending && pet.eventReceipts.Count == 1 && pet.eventReceipts[full.FileId] == selected &&
                selected.Rows == 16 && selected.Offset == slice.Offset && selected.Limit == slice.Limit &&
                selected.Fingerprint == slice.Fingerprint, "the writer's partial receipt wins over the old full receipt");
            pet.DrainEvents();
            pet.SaveStats();
            disk = Json.Load<Stats>(statsFile);
            AssertCase(pet.stats.Tools == 18 && pet.stats.Xp == 18 * Growth.XpTool && pet.sessions["测试"].Project == "tool-17" &&
                disk.Tools == 18 && disk.Xp == 18 * Growth.XpTool && !File.Exists(path) && !pet.EventRecoveryBusy(),
                "restart bills only the last tool and its XP");
        }

        void CheckCompetingSliceTail(string root, string mode)
        {
            const int spool = 66;
            string path = AckFile(spool);
            string a = WireTestEvent(1, "PostToolUse", "A") + "\n";
            string b = WireTestEvent(2, "PreToolUse", "B") + "\n";
            string c = WireTestEvent(3, "PostToolUse", "C") + "\n";
            string slice = a + b + c + (mode == "bad-tail" ? "\n{bad\n" : "");
            bool remaining = mode == "remaining";
            File.WriteAllText(path, slice + (mode == "past-limit" ? WireTestEvent(4, "PreToolUse") + "\n" : ""),
                new UTF8Encoding(false));
            EventCheckpoint good, rival;
            using (var file = File.OpenRead(path))
            {
                long offset = Encoding.UTF8.GetByteCount(a), limit = Encoding.UTF8.GetByteCount(slice);
                good = new EventCheckpoint { FileId = EventFileId(file), Batch = spool, Spool = spool,
                    Offset = offset, Fingerprint = EventFingerprint(file, offset, null) };
                rival = new EventCheckpoint { FileId = good.FileId, Batch = spool + 1, Spool = spool,
                    Offset = remaining ? offset : Encoding.UTF8.GetByteCount(a + b), Limit = limit, Rows = 1,
                    Fingerprint = EventFingerprint(file, limit, null) };
            }
            File.WriteAllText(statsFile, Json.S.Serialize(new Stats { Tools = 1, Xp = Growth.XpTool,
                EventCursor = rival, EventReceipts = new List<EventCheckpoint> { good } }));
            var pet = RestartPipeline(root);
            var expected = remaining ? rival : good;
            var selected = pet.stats.EventCursor;
            AssertCase(!pet.stats.LoadPending && pet.eventReceipts.Count == 1 &&
                pet.eventReceipts[good.FileId] == selected && selected.Offset == expected.Offset &&
                selected.Limit == expected.Limit && selected.Rows == expected.Rows &&
                selected.Fingerprint == expected.Fingerprint, mode + " partial receipt requires one more valid row in range");
            pet.DrainEvents();
            pet.SaveStats();
            AssertCase(pet.stats.Tools == 2 && pet.stats.Xp == 2 * Growth.XpTool &&
                Json.Load<Stats>(statsFile).Tools == 2 && !File.Exists(path) && !pet.EventRecoveryBusy(),
                mode + " skips A and replays C exactly once");
        }

        void CheckRetiredConflict(string root, string mode)
        {
            const int spool = 77;
            bool missing = mode == "missing-list" || mode.EndsWith("missing", StringComparison.Ordinal);
            bool replacement = mode.EndsWith("replacement", StringComparison.Ordinal);
            bool retire = mode.StartsWith("retire-", StringComparison.Ordinal);
            string path = retire || mode.StartsWith("canonical-", StringComparison.Ordinal) ? processingFile : AckFile(spool);
            if (retire || mode == "linked") path += ".abcdef12.retire";
            string prefix = WireTestEvent(1, "PostToolUse", "A") + "\n";
            string snapshot = prefix + WireTestEvent(2, "PostToolUse", "B") + "\n";
            string live = SourceEvent("PostToolUse", "unrelated", "claude", "", at - 20000) + "\n";
            File.WriteAllText(path, snapshot, new UTF8Encoding(false));
            File.WriteAllText(eventsFile, live);
            EventCheckpoint good, rival;
            using (var file = File.OpenRead(path))
            {
                long offset = Encoding.UTF8.GetByteCount(prefix);
                good = new EventCheckpoint { FileId = EventFileId(file), Batch = spool, Spool = spool,
                    Offset = offset, Fingerprint = EventFingerprint(file, offset, null) };
                rival = new EventCheckpoint { FileId = good.FileId, Batch = spool + 1, Spool = spool,
                    Offset = file.Length, Fingerprint = EventFingerprint(file, 0, null) };
            }
            var seed = new Stats { Tools = 1, Xp = Growth.XpTool, EventCursor = rival,
                EventReceipts = new List<EventCheckpoint> { good } };
            if (mode == "missing-list")
            {
                seed.EventCursor = null;
                seed.EventReceipts.Add(rival);
            }
            string original = Json.S.Serialize(seed);
            File.WriteAllText(statsFile, original);
            PetWindow pet;
            if (missing)
            {
                File.Delete(path);
                pet = RestartPipeline(root);
                AssertCase(!pet.stats.LoadPending && pet.stats.EventCursor == null && pet.restartCursor == null &&
                    pet.stats.EventReceipts.Count == 0 && pet.eventReceipts.IsEmpty && pet.statsDirty,
                    mode + " removes only the retired conflict before polling");
                pet.SaveStats();
                var cleaned = Json.Load<Stats>(statsFile);
                AssertCase(!pet.statsDirty && !cleaned.LoadPending && cleaned.EventCursor == null &&
                    cleaned.EventReceipts.Count == 0 && cleaned.Tools == 1 && File.ReadAllText(eventsFile) == live,
                    "retirement alone persists without waiting for another reward");
            }
            else
            {
                string other = IOPath.Combine(root, "other-file"), target = IOPath.Combine(root, "junction-target");
                if (mode == "linked") AssertCase(CreateHardLinkW(other, path, IntPtr.Zero), "link the .retire snapshot");
                if (mode == "invalid") File.WriteAllText(path, WireTestEvent(1, "PostToolUse", "Z") + "\n" + snapshot);
                if (mode == "junction" || replacement) File.Move(path, other);
                try
                {
                    if (mode == "junction")
                    {
                        Directory.CreateDirectory(target);
                        Directory.CreateDirectory(path);
                        SetTestJunction(target, path);
                    }
                    if (replacement)
                    {
                        File.WriteAllText(path, snapshot, new UTF8Encoding(false));
                        using (var file = File.OpenRead(path))
                            AssertCase(EventFileId(file) != good.FileId, mode + " replaces identity with identical bytes");
                    }
                    using (var held = mode == "locked" ? File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
                    {
                        pet = RestartPipeline(root);
                        pet.DrainEvents();
                        pet.SaveStats();
                        AssertCase(pet.stats.LoadPending && pet.eventReceipts.IsEmpty && pet.stats.EventReceipts.Count == 1 &&
                            pet.stats.EventReceipts[0].Fingerprint == good.Fingerprint &&
                            pet.stats.EventCursor.Fingerprint == rival.Fingerprint && pet.stats.Tools == 1 &&
                            pet.stats.Xp == Growth.XpTool && File.ReadAllText(statsFile) == original &&
                            File.ReadAllText(eventsFile) == live, mode + " defers without dropping either candidate or billing live input");
                        if (replacement) AssertCase(File.ReadAllText(path) == snapshot, mode + " leaves the replacement intact");
                    }
                }
                finally
                {
                    if (mode == "linked") File.Delete(other);
                    if (mode == "invalid") File.WriteAllText(path, snapshot, new UTF8Encoding(false));
                    if (mode == "junction") { Directory.Delete(path); Directory.Delete(target); }
                    if (replacement) File.Delete(path);
                    if (mode == "junction" || replacement) File.Move(other, path);
                }
            }
            pet.DrainEvents();
            pet.SaveStats();
            int expected = missing ? 2 : 3;
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(!pet.stats.LoadPending && !pet.EventRecoveryBusy() && !File.Exists(eventsFile) && !File.Exists(path) &&
                pet.stats.Tools == expected && disk.Tools == expected && disk.Xp == expected * Growth.XpTool &&
                disk.ByAppTools["claude"] == 1 && (missing || pet.sessions["测试"].Project == "B") &&
                (disk.EventCursor == null || disk.EventCursor.FileId != good.FileId) &&
                disk.EventReceipts.All(x => x.FileId != good.FileId), mode + " consumes the unrelated event and any verified tail once");
            pet.isClosed = true;
            pet = RestartPipeline(root);
            pet.DrainEvents();
            AssertCase(!pet.stats.LoadPending && !pet.EventRecoveryBusy() && pet.stats.Tools == expected &&
                pet.stats.Xp == expected * Growth.XpTool, mode + " remains unblocked on the next restart");
        }

        void CheckIndependentSnapshot(string root, string mode)
        {
            bool retire = mode.StartsWith("retire-", StringComparison.Ordinal);
            if (retire) mode = mode.Substring("retire-".Length);
            bool receipt = mode == "receipt" || mode == "legacy" || mode == "ambiguous";
            bool valid = mode == "cursor" || mode == "receipt" || mode == "legacy";
            string path = retire ? processingFile + ".abcdef12.retire" : processingFile;
            string other = IOPath.Combine(root, "other-file");
            string prefix = WireTestEvent(1, "PostToolUse", "already counted") + "\n";
            string snapshot = prefix + WireTestEvent(2, "PostToolUse", "tail") + "\n";
            long offset = Encoding.UTF8.GetByteCount(prefix);
            // Allocate both identities before removing A. Even identical bytes
            // cannot prove B belongs to spool 78 without its own checkpoint.
            File.WriteAllText(AckFile(77), snapshot, new UTF8Encoding(false));
            File.WriteAllText(path, snapshot, new UTF8Encoding(false));
            var seed = new Stats { Tools = 1, Xp = Growth.XpTool, EventReceipts = new List<EventCheckpoint>() };
            string retiredId;
            using (var file = File.OpenRead(AckFile(77)))
            {
                retiredId = EventFileId(file);
                seed.EventReceipts.Add(new EventCheckpoint { FileId = retiredId, Batch = 77, Spool = 77,
                    Offset = offset, Fingerprint = EventFingerprint(file, offset, null) });
                seed.EventReceipts.Add(new EventCheckpoint { FileId = retiredId, Batch = 79, Spool = 77,
                    Offset = file.Length, Fingerprint = EventFingerprint(file, file.Length, null) });
            }
            File.Delete(AckFile(77));
            if (mode == "overlap") seed.EventReceipts[1].Spool = 78;
            EventCheckpoint checkpoint;
            using (var file = File.OpenRead(path))
            {
                if (mode == "offset") offset -= 3; // correct hash, inside a record
                checkpoint = new EventCheckpoint { FileId = EventFileId(file), Batch = 78,
                    Spool = mode == "legacy" ? 0 : mode == "same-spool" ? 77 : 78,
                    Offset = offset, Fingerprint = EventFingerprint(file, mode == "hash" ? 0 : offset, null) };
                AssertCase(checkpoint.FileId != retiredId, "independent snapshot identity");
                if (mode == "wrong-id") checkpoint.FileId = retiredId;
                if (mode == "ambiguous" || mode == "partial")
                {
                    var rival = new EventCheckpoint { FileId = checkpoint.FileId, Batch = 80, Spool = 78,
                        Offset = 0, Limit = file.Length, Rows = 2, Fingerprint = EventFingerprint(file, file.Length, null) };
                    if (mode == "partial") checkpoint = rival; // no remaining row in this slice
                    else seed.EventReceipts.Add(rival);
                }
            }
            if (receipt) seed.EventReceipts.Insert(mode == "legacy" ? 0 : seed.EventReceipts.Count, checkpoint);
            else if (mode != "unverified") seed.EventCursor = checkpoint;
            string original = Json.S.Serialize(seed);
            File.WriteAllText(statsFile, original);
            PetWindow pet;
            try
            {
                if (mode == "linked") AssertCase(CreateHardLinkW(other, path, IntPtr.Zero), "link B");
                if (mode == "reparse")
                {
                    File.Move(path, other);
                    PlaceTestReparse(path, other);
                }
                using (var held = mode == "locked" ? File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
                {
                    pet = RestartPipeline(root);
                    if (!valid)
                    {
                        pet.DrainEvents();
                        pet.SaveStats();
                        AssertCase(pet.stats.LoadPending && pet.eventReceipts.IsEmpty &&
                            pet.stats.EventReceipts.Count == seed.EventReceipts.Count && File.ReadAllText(statsFile) == original &&
                            pet.stats.Tools == 1 && pet.stats.Xp == Growth.XpTool && PathOccupied(path),
                            mode + " must preserve both retired candidates and defer replay");
                        return;
                    }
                }
            }
            finally
            {
                if (mode == "reparse")
                {
                    if (Directory.Exists(path)) Directory.Delete(path);
                    else File.Delete(path);
                }
                if (mode == "linked") File.Delete(other);
            }
            AssertCase(!pet.stats.LoadPending && pet.statsDirty && pet.eventReceipts.Count == 1 &&
                pet.stats.EventReceipts.Count == (receipt ? 1 : 0) && pet.eventReceipts.ContainsKey(checkpoint.FileId) &&
                !pet.eventReceipts.ContainsKey(retiredId) && pet.restartCursor == pet.stats.EventCursor &&
                (receipt ? pet.stats.EventCursor == null : pet.stats.EventCursor == pet.eventReceipts[checkpoint.FileId]),
                mode + " prunes only the absent group and keeps B in its original checkpoint slot");
            pet.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            var kept = receipt ? disk.EventReceipts.Single() : disk.EventCursor;
            AssertCase(kept != null && kept.FileId == checkpoint.FileId && ReceiptSpool(kept) == 78 &&
                kept.Offset == offset && kept.Fingerprint == checkpoint.Fingerprint && disk.Tools == 1 &&
                disk.EventReceipts.All(x => x.FileId != retiredId), "save only the verified prefix before replay");
            pet.DrainEvents();
            pet.SaveStats();
            AssertCase(!pet.EventRecoveryBusy() && !File.Exists(path) && pet.sessions["测试"].Project == "tail" &&
                pet.stats.Tools == 2 && pet.stats.Xp == 2 * Growth.XpTool, "only B's tail earns XP");
            pet.isClosed = true;
            pet = RestartPipeline(root);
            pet.DrainEvents();
            AssertCase(!pet.stats.LoadPending && !pet.EventRecoveryBusy() && pet.stats.Tools == 2 &&
                pet.stats.Xp == 2 * Growth.XpTool, "neither the conflict nor the tail returns on restart");
        }

        void CheckLiveReceiptOverflow(string root)
        {
            var receipts = new List<EventCheckpoint>();
            for (int i = 1; i <= MaxPendingAcks + 1; ++i)
            {
                string path = AckFile(i);
                File.WriteAllText(path, TestEvent(i, "PostToolUse") + "\n");
                using (var file = File.OpenRead(path))
                    receipts.Add(new EventCheckpoint { Batch = i, Spool = i, FileId = EventFileId(file),
                        Offset = file.Length, Fingerprint = EventFingerprint(file, file.Length, null) });
            }
            string backup = statsFile + ".bak";
            string snapshot = Json.S.Serialize(new Stats { Tools = receipts.Count, EventReceipts = receipts });
            File.WriteAllText(backup, snapshot);
            var pet = RestartPipeline(root);
            pet.SaveStats();
            AssertCase(pet.stats.LoadPending && pet.eventReceipts.Count == 0 &&
                !File.Exists(statsFile) && File.ReadAllText(backup) == snapshot,
                "never promote a subset when all 65 non-cursor offsets are still in use");

            File.Delete(AckFile(1)); // One receipt can now be retired without losing any replay prefix.
            pet.ResumeStats(Json.Load<Stats>(statsFile));
            pet.RememberReceipt(receipts[0]);
            AssertCase(!pet.stats.LoadPending && pet.eventReceipts.Count == MaxPendingAcks &&
                !pet.eventReceipts.ContainsKey(receipts[0].FileId), "direct insertion cannot reintroduce a missing 65th receipt");
            pet.isClosed = true;
            pet.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(!disk.FromFallback && disk.EventCursor == null && disk.EventReceipts.Count == MaxPendingAcks &&
                receipts.Skip(1).All(r => disk.EventReceipts.Exists(x => x.FileId == r.FileId &&
                    x.Offset == r.Offset && x.Fingerprint == r.Fingerprint)),
                "retry promotes all 64 live offsets once capacity is available");
        }

        Stats SeedRetainedReceipts(string prefix, bool numbered)
        {
            // 已落盘的 64 份收据都暂不可删。正常批次仍可借助独立的 EventCursor 落盘并退役。
            var saved = new Stats { Tools = MaxPendingAcks, Xp = MaxPendingAcks * Growth.XpTool,
                EventReceipts = new List<EventCheckpoint>() };
            for (int i = 1; i <= MaxPendingAcks; ++i)
            {
                string path = !numbered && i == 1 ? processingFile :
                    !numbered && i == 2 ? processingFile + ".aabbccdd.retire" : AckFile(i);
                File.WriteAllText(path, TestEvent(i, "PostToolUse"));
                using (var file = File.OpenRead(path))
                    saved.EventReceipts.Add(new EventCheckpoint { Batch = i, Spool = i, FileId = EventFileId(file),
                        Offset = file.Length, Fingerprint = EventFingerprint(file, file.Length, null) });
                AssertCase(CreateHardLinkW(prefix + i, path, IntPtr.Zero), "temporarily link snapshot " + i);
            }
            AssertCase(Json.Save(statsFile, saved), "seed the maximum retained receipt set");
            return saved;
        }

        void CheckRetainedReplacement(string root)
        {
            string prefix = System.IO.Path.Combine(root, "outside-");
            var saved = SeedRetainedReceipts(prefix, true);
            var pet = RestartPipeline(root);
            string slot = AckFile(MaxPendingAcks + 1), staged = System.IO.Path.Combine(root, "replacement");
            pet.retryStatsAt = DateTime.UtcNow.AddMinutes(1);
            File.WriteAllText(eventsFile, TestEvent(100, "PostToolUse"));
            pet.DrainEvents();
            AssertCase(pet.pendingAcks.Count == 1 && pet.pendingAcks.Peek().Path == slot && File.Exists(slot),
                "the separate cursor owns numbered snapshot 65 before commit");
            // 原件仍在时创建换件，保证两者的 FileId 不可能复用。
            File.WriteAllText(staged, SourceEvent("PostToolUse", "replacement", "claude", "", at - 29000));
            pet.SaveStats();
            pet.isClosed = true;
            var disk = Json.Load<Stats>(statsFile);
            string retired = disk.EventCursor.FileId;
            AssertCase(disk.EventReceipts.Count == MaxPendingAcks && disk.EventCursor.Spool == MaxPendingAcks + 1 &&
                disk.Tools == MaxPendingAcks + 1 && !File.Exists(slot) && !pet.eventReceipts.ContainsKey(retired),
                "the durable cursor retires its original while all 64 linked snapshots remain");
            File.Move(staged, slot);
            string replacement;
            AssertCase(CheckedFile.ProbeEntryIdentity(slot, out replacement) == CheckedFile.EntryIdentityKind.RegularFile &&
                replacement != retired && RegularQueueFile(slot), "a different single-link file occupies the same numbered slot");
            pet = RestartPipeline(root);
            AssertCase(pet.eventReceipts.Count == MaxPendingAcks + 1 && pet.eventReceipts.ContainsKey(retired),
                "restart initially restores 64 receipts plus the deleted cursor");
            File.WriteAllText(eventsFile, SourceEvent("PostToolUse", "live", "codex", "", at - 28000));
            pet.LoadReplayFiles();
            AssertCase(pet.eventReceipts.Count == MaxPendingAcks && !pet.eventReceipts.ContainsKey(retired) &&
                saved.EventReceipts.All(r => pet.eventReceipts[r.FileId].Fingerprint == r.Fingerprint) &&
                pet.replayFiles.Count == 1 && pet.replayFiles.Peek().Path == slot,
                "prune only the deleted identity and queue its replacement");
            pet.DrainEvents();
            pet.SaveStats();
            var after = Json.Load<Stats>(statsFile);
            AssertCase(after.Tools == MaxPendingAcks + 3 && after.Xp == after.Tools * Growth.XpTool &&
                after.ByAppTools["claude"] == 1 && after.ByAppTools["codex"] == 2 &&
                after.EventReceipts.Count == MaxPendingAcks && saved.EventReceipts.All(r => after.EventReceipts.Exists(x =>
                    x.FileId == r.FileId && x.Fingerprint == r.Fingerprint && x.Offset == r.Offset)) &&
                !File.Exists(slot) && !File.Exists(eventsFile) && !File.Exists(eventsFile + ".hold") && !pet.EventRecoveryBusy(),
                "replacement and live queue each drain once without losing any linked receipt");
            for (int i = 1; i <= MaxPendingAcks; ++i)
            {
                string id;
                AssertCase(CheckedFile.ProbeEntryIdentity(AckFile(i), out id) == CheckedFile.EntryIdentityKind.RegularFile &&
                    id == saved.EventReceipts[i - 1].FileId && File.ReadAllText(prefix + i) == TestEvent(i, "PostToolUse"),
                    "preserve linked snapshot and external sentinel " + i);
                File.Delete(prefix + i);
            }
            pet.isClosed = true;
            pet = RestartPipeline(root);
            pet.DrainEvents();
            AssertCase(pet.stats.Tools == after.Tools && pet.stats.Xp == after.Xp && pet.eventReceipts.IsEmpty &&
                Directory.GetFiles(root, "*.ack.*").Length == 0 && !File.Exists(eventsFile + ".hold") && !pet.EventRecoveryBusy(),
                "all 64 originals retire after unlink without replaying any tools");
        }

        void CheckRetainedLimit(string root)
        {
            string prefix = System.IO.Path.Combine(root, "outside-");
            var saved = SeedRetainedReceipts(prefix, false);
            var pet = RestartPipeline(root);
            File.WriteAllText(eventsFile, TestEvent(100, "PostToolUse"));
            pet.DrainEvents();
            pet.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(disk.Tools == MaxPendingAcks + 1 && disk.EventReceipts.Count == MaxPendingAcks &&
                saved.EventReceipts.All(r => disk.EventReceipts.Exists(x => x.FileId == r.FileId)) &&
                !pet.EventRecoveryBusy() && !File.Exists(eventsFile), "a full receipt list neither evicts a live receipt nor blocks new work");
            pet.isClosed = true;
            CheckRetainedPlaceholder(root, processingFile + ".deadbeef.retire", false, 101);
            // 只移动测试夹具的一个名称，腾出主路径；同一批 64 个 FileId 和外部硬链接全程保留。
            File.Move(processingFile, AckFile(1));
            CheckRetainedPlaceholder(root, processingFile, false, 102);
            CheckRetainedPlaceholder(root, processingFile, true, 103);
            File.Move(AckFile(1), processingFile);
            disk = Json.Load<Stats>(statsFile);
            AssertCase(disk.Tools == MaxPendingAcks + 4 && saved.EventReceipts.All(r =>
                disk.EventReceipts.Exists(x => x.FileId == r.FileId && x.Fingerprint == r.Fingerprint)),
                "all original hard-linked receipts survive each occupied-slot restart");
            pet = RestartPipeline(root);
            pet.LoadReplayFiles();
            AssertCase(pet.eventReceipts.Count == MaxPendingAcks && !pet.eventReceipts.ContainsKey(disk.EventCursor.FileId),
                "prune only the cursor for the deleted file after restart");
            pet.retryStatsAt = DateTime.UtcNow.AddMinutes(1);
            File.WriteAllText(eventsFile, TestEvent(104, "PostToolUse"));
            pet.DrainEvents();
            AssertCase(pet.pendingAcks.Count == 1, "the current batch still waits for a durable write");
            string current = pet.pendingAcks.Peek().Path;
            using (File.OpenRead(current)) pet.SaveStats();
            pet.isClosed = true;
            pet = RestartPipeline(root);
            pet.DrainEvents();
            AssertCase(pet.stats.Tools == disk.Tools + 1 && pet.eventReceipts.Count == MaxPendingAcks &&
                !File.Exists(current) && !pet.EventRecoveryBusy(), "recover the separate cursor even when every receipt slot is occupied");
            for (int i = 1; i <= MaxPendingAcks; ++i) File.Delete(prefix + i);
            File.WriteAllText(eventsFile, TestEvent(105, "PostToolUse"));
            pet.DrainEvents();
            pet.SaveStats();
            AssertCase(pet.stats.Tools == disk.Tools + 2 && pet.stats.Xp == (disk.Tools + 2) * Growth.XpTool &&
                pet.eventReceipts.IsEmpty && Directory.GetFiles(root, "*.ack.*").Length == 0 && !pet.EventRecoveryBusy(),
                "restored receipts all retire without replay before the next live event");
        }

        void CheckExtremeBatch(string root)
        {
            string high = AckFile(long.MaxValue);
            File.WriteAllText(high, TestEvent(1, "PostToolUse") + "\n");
            var saved = new Stats { Tools = 1, Xp = Growth.XpTool };
            using (var file = File.OpenRead(high))
                saved.EventCursor = new EventCheckpoint { Batch = long.MaxValue, Offset = file.Length,
                    FileId = EventFileId(file), Fingerprint = EventFingerprint(file, file.Length, null) };
            saved.EventReceipts = new System.Collections.Generic.List<EventCheckpoint> {
                new EventCheckpoint { Batch = long.MaxValue - 1, FileId = "unknown" }
            };
            AssertCase(Json.Save(statsFile, saved), "seed oversized persisted watermarks");
            File.AppendAllText(high, TestEvent(4, "PostToolUse"));
            File.WriteAllText(AckFile(11), TestEvent(2, "PostToolUse"));
            File.WriteAllText(AckFile(long.MaxValue - 1), TestEvent(3, "PostToolUse"));
            File.WriteAllText(eventsFile, TestEvent(5, "PostToolUse"));
            var next = RestartPipeline(root);
            next.LoadReplayFiles();
            var order = next.replayFiles.ToArray();
            AssertCase(order.Length == 3 && order[0].Spool == 11 && order[1].Spool == long.MaxValue - 1 &&
                order[2].Spool == long.MaxValue, "all legacy spools are ordered numerically in epoch zero");
            next.DrainEvents();
            next.SaveStats();
            AssertCase(next.stats.Tools == 5 && next.stats.Xp == 5 * Growth.XpTool &&
                next.stats.EventCursor.BatchEpoch == "1" && next.stats.EventCursor.Batch > 0 &&
                next.stats.EventCursor.Batch < MaxRecoveredBatch &&
                !next.queueHeld && !File.Exists(eventsFile) && Directory.GetFiles(root, "*.ack.*").Length == 0,
                "oversized spool identities retain verified offsets but never overflow the logical cursor");
        }

        void CheckExtremeReplayOrder(string root)
        {
            CheckEpochRestart(root, "", long.MaxValue, "1");
            new PetWindow(root).CheckEpochRestart(root, "", MaxRecoveredBatch - 2, "1");
            new PetWindow(root).CheckEpochRestart(root, "", MaxRecoveredBatch - 1, "1");
            new PetWindow(root).CheckEpochRestart(root, "", MaxRecoveredBatch, "1");
            new PetWindow(root).CheckEpochRestart(root, "9", MaxRecoveredBatch, "10");
            new PetWindow(root).CheckEpochRestart(root, "9223372036854775807", MaxRecoveredBatch, "9223372036854775808");
            new PetWindow(root).CheckRuntimeEpoch(root);
        }

        void CheckRuntimeEpoch(string root)
        {
            AssertCase(Json.Save(statsFile, stats), "seed stats before runtime epoch change");
            retryStatsAt = DateTime.UtcNow.AddMinutes(1);
            File.WriteAllText(eventsFile, TestEvent(0, "PostToolUse"));
            DrainEvents();
            File.WriteAllText(SpoolPath("9", long.MaxValue), TestEvent(1, "UserPromptSubmit"));
            File.WriteAllText(eventsFile, TestEvent(2, "Stop"));
            DrainEvents();
            AssertCase(pendingAcks.Count == 3 && stats.Tools == 1 && stats.Completes == 1 &&
                File.Exists(AckFile(1)) && File.Exists(SpoolPath("10", 1)),
                "late high spool precedes live input without replaying the pending local batch");
            isClosed = true;
            var next = RestartPipeline(root);
            next.DrainEvents();
            AssertCase(next.stats.Tools == 1 && next.stats.Prompts == 1 && next.stats.Completes == 1 &&
                next.stats.Xp == Growth.XpTool + Growth.XpPrompt + Growth.XpComplete &&
                Directory.GetFiles(root, "*.ack.*").Length == 0, "runtime epoch survives a crash with spool one in two epochs");
        }

        void CheckEpochRestart(string root, string epoch, long spool, string following)
        {
            // H-2 的第一次新认领仍在旧纪元，第二次才进位。
            bool oneLeft = spool == MaxRecoveredBatch - 2;
            long toolSpool = oneLeft ? 1 : 2;
            string high = SpoolPath(epoch, spool), tool = SpoolPath(following, toolSpool);
            string stop = oneLeft ? SpoolPath(epoch, spool + 1) : SpoolPath(following, 1);
            AssertCase(Json.Save(statsFile, stats), "seed empty stats before replay failure");
            File.WriteAllText(high, TestEvent(1, "UserPromptSubmit"));
            using (File.Open(statsFile + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                DrainEvents();
                AssertCase(statsDirty && statsBackoff == 2 && pendingAcks.Count == 1 && File.Exists(high),
                    "failed stats write retains the historical prompt at its physical spool");
                retryStatsAt = DateTime.UtcNow.AddMinutes(1);
                File.WriteAllText(eventsFile, TestEvent(2, "Stop"));
                DrainEvents();
                File.WriteAllText(eventsFile, TestEvent(3, "PostToolUse"));
                DrainEvents();
                AssertCase(pendingAcks.Count == 3 && File.Exists(stop) && File.Exists(tool) && File.Exists(high) &&
                    stats.Completes == 1 && Json.Load<Stats>(statsFile).Prompts == 0, "both batches retained after " + high);
            }
            isClosed = true; // 不执行关闭补存
            var next = RestartPipeline(root);
            next.LoadReplayFiles();
            var order = next.replayFiles.ToArray();
            AssertCase(order.Length == 3 && order[0].Path == high && order[1].Path == stop && order[2].Path == tool,
                "historical prompt precedes stop and tool after epoch carry");
            using (File.OpenRead(tool)) next.DrainEvents(); // 统计已提交，删除最后一份快照之前再次崩溃
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(disk.Prompts == 1 && disk.Completes == 1 && disk.Tools == 1 &&
                disk.Xp == Growth.XpPrompt + Growth.XpComplete + Growth.XpTool &&
                next.activityTasks.Count == 1 && next.activityTasks[0].Elapsed == TimeSpan.FromMilliseconds(1) &&
                disk.EventCursor.Epoch == following && disk.EventCursor.Spool == toolSpool && File.Exists(tool),
                "crash replay preserves prompt before stop and persists the new epoch receipt");
            next.isClosed = true;
            var last = RestartPipeline(root);
            last.DrainEvents();
            AssertCase(last.stats.Tools == 1 && last.stats.Xp == disk.Xp && !last.queueHeld &&
                Directory.GetFiles(root, "*.ack.*").Length == 0, "another restart skips the verified epoch receipt");
            last.retryStatsAt = DateTime.UtcNow.AddMinutes(1);
            File.WriteAllText(eventsFile, TestEvent(4, "PostToolUse"));
            last.DrainEvents();
            AssertCase(last.stats.EventCursor.Epoch == "" && File.Exists(AckFile(last.stats.EventCursor.Spool)) &&
                last.stats.EventCursor.BatchEpoch == disk.EventCursor.BatchEpoch && last.stats.EventCursor.Batch > disk.EventCursor.Batch,
                "empty backlog restores legacy file names without rewinding logical receipts");
            last.SaveStats();
            last.DrainEvents();
            AssertCase(Directory.GetFiles(root, "*.ack.*").Length == 0, "legacy spool retired after epoch reset");
        }

        sealed class StorageLengthProbe : MemoryStream
        {
            readonly long reported;
            int calls;
            public StorageLengthProbe(long length) : base(new byte[9]) { reported = length; }
            public override long Length { get { return calls++ == 0 ? reported : base.Length; } }
        }

        void CheckOversizedRecovery(string root, string mode)
        {
            using (var huge = new StorageLengthProbe(2147483648L))
                AssertCase(CheckedFile.ReadBounded(huge, Json.MaxStorageBytes) == null && huge.Position == 0,
                    "a 2 GiB length is rejected before narrowing, allocation or reads");
            using (var growing = new StorageLengthProbe(8))
                AssertCase(CheckedFile.ReadBounded(growing, 8) == null && growing.Position == 9,
                    "a growing stream is stopped at the single lookahead byte");
            using (var boundary = new MemoryStream(new byte[8]))
                AssertCase(CheckedFile.ReadBounded(boundary, 8).Length == 8, "the exact limit is valid");
            long size = Json.MaxStorageBytes + 1024L;
            using (var large = File.Create(statsFile)) large.SetLength(size);
            string backup = statsFile + ".bak", fallback = mode == "temp" ? statsFile + ".tmp" : backup;
            if (mode == "temp") using (var large = File.Create(backup)) large.SetLength(size);
            string original = Json.S.Serialize(new Stats { Xp = 831, Tools = 9 });
            File.WriteAllText(fallback, original);
            var next = RestartPipeline(root);
            AssertCase(next.stats.FromFallback && next.stats.FromTemp == (mode == "temp") && !next.stats.LoadPending &&
                next.stats.Xp == 831 && next.stats.Tools == 9 && next.stats.ObservedPrimary.Size == size,
                "an oversized primary immediately yields to a usable backup or temporary snapshot");
            if (mode == "changed")
                File.WriteAllText(statsFile, Json.S.Serialize(new Stats { Xp = 900, Tools = 20 }));
            File.WriteAllText(eventsFile, TestEvent(3, "PostToolUse"));
            next.DrainEvents();
            next.SaveStats();
            next.DrainEvents();
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(!next.stats.LoadPending && !next.stats.FromFallback && !next.queueHeld &&
                !File.Exists(eventsFile) && !File.Exists(eventsFile + ".hold") && !File.Exists(statsFile + ".save.tmp") &&
                disk.Tools == (mode == "changed" ? 21 : 10) && disk.Xp == (mode == "changed" ? 901 : 832),
                "recovery resumes real event delivery once, honoring a concurrent primary repair");
            if (mode == "changed") AssertCase(!File.Exists(statsFile + ".broken"), "a repaired primary is never quarantined");
            else AssertCase(new FileInfo(statsFile + ".broken").Length == size,
                "rename retains the large original without reading or copying its bytes");

            using (var oversized = File.Create(configFile)) oversized.SetLength(MaxConfigBytes + 1L);
            File.WriteAllText(configFile + ".bak", "{\"AutoStart\":false}");
            AssertCase(!Json.Load<Config>(configFile).AutoStart, "a bounded config load can use its backup");
            using (var oversized = File.Create(LinesFile)) oversized.SetLength(1024 * 1024 + 1L);
            bool rejected = false;
            try { ReadLinesFile().FirstOrDefault(); }
            catch (InvalidDataException) { rejected = true; }
            AssertCase(rejected, "a single oversized line is refused before ReadLine allocates");
        }

        void CheckPrimaryChanged(string root, bool damaged)
        {
            string backup = statsFile + (damaged ? ".bak" : ".tmp");
            string old = Json.S.Serialize(new Stats { Xp = 11 });
            File.WriteAllText(backup, old);
            if (damaged) File.WriteAllText(statsFile, "{broken");
            var next = RestartPipeline(root);
            AssertCase(next.stats.FromFallback && next.stats.Xp == 11, "fallback observed before external restore");
            string restored = Json.S.Serialize(new Stats { Xp = 888, Tools = 17 });
            File.WriteAllText(statsFile, restored);
            next.asyncCtx = damaged;
            using (File.OpenRead(statsFile)) next.DrainEvents();
            AssertCase(!next.stats.FromFallback && !next.stats.LoadPending && !next.statsDirty &&
                next.stats.Xp == 888 && next.stats.Tools == 17 && File.ReadAllText(statsFile) == restored &&
                File.ReadAllText(backup) == old && !File.Exists(statsFile + ".save.tmp"),
                "valid primary restored before promotion wins, independent stage removed");
        }

        void CheckFailedPromotion(string root)
        {
            File.WriteAllText(statsFile, "{broken");
            string original = Json.S.Serialize(new Stats { Xp = 456 });
            File.WriteAllText(statsFile + ".tmp", original);
            var next = RestartPipeline(root);
            using (File.OpenRead(statsFile))
            {
                next.SaveStats();
                AssertCase(next.statsDirty && next.stats.FromTemp && !File.Exists(statsFile + ".save.tmp") &&
                    File.ReadAllText(statsFile + ".tmp") == original && File.ReadAllText(statsFile) == "{broken",
                    "locked replacement removes only this attempt's protected stage");
            }
            next.FlushDirtyStats(true);
            AssertCase(!next.stats.FromFallback && Json.Load<Stats>(statsFile).Xp == 456 &&
                File.ReadAllText(statsFile + ".tmp") == original, "unchanged corrupt primary can be repaired");
        }

        void CheckPendingRewards(string root)
        {
            Json.Save(statsFile, new Stats { Xp = 123, Pats = 7, Balls = 2, GameBest = 5,
                TodayPats = Growth.PatsPerDay - 1, TodayPlayXp = Growth.PlayXpPerDay - 1 });
            PetWindow next = null;
            try
            {
                using (File.Open(statsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    next = RestartPipeline(root);
                    next.ShowInTaskbar = next.ShowActivated = false;
                    next.Left = next.Top = -10000;
                    next.Show();
                    AssertCase(next.IsVisible && !next.perched && next.stats.LoadPending, "visible while primary is locked");
                    next.OnClick();
                    next.StartGame();
                    AssertCase(!next.gameOn, "visible pet cannot start a game during recovery");
                    next.ThrowBall();
                    AssertCase(!next.ballOn && next.ball == null, "throw blocked before CatchBall can reset ballOn");
                    next.CatchBall();
                    AssertCase(next.PlayXp(10) == 0, "no award while loading");
                    next.gameOn = true; next.gameScore = 15; next.EndGame(true);
                    AssertCase(next.stats.Pats == 0 && next.stats.Balls == 0 && next.stats.GameBest == 0 &&
                        next.stats.Xp == 0 && !next.statsDirty && next.bubbleText.Text.Contains("存档同步中"),
                        "no fake feedback or transient progress");
                }
                next.DrainEvents();
                AssertCase(!next.stats.LoadPending && next.stats.Xp == 123 && next.stats.Pats == 7 &&
                    next.stats.Balls == 2 && next.stats.GameBest == 5, "restore real progress before interactions");
                next.StartGame();
                AssertCase(next.gameOn, "same visible pet can start a game after recovery");
                next.EndGame(false);
                next.ThrowBall();
                AssertCase(next.ballOn && next.ball.IsVisible, "same visible pet can throw after recovery");
                next.EndBall();
                next.OnClick();
                AssertCase(next.stats.TodayPats == Growth.PatsPerDay && next.PlayXp(5) == 1 && next.PlayXp(1) == 0 &&
                    next.stats.Xp == 123 + Growth.XpPat + 1, "use remaining real reward quotas once");
            }
            finally
            {
                if (next != null) { next.CloseFloats(); next.Close(); }
            }
        }

        void CheckFirstSliceRestart(string root, bool closing)
        {
            asyncCtx = true;
            using (var output = File.CreateText(eventsFile))
                for (int i = 0; i < 40; i++)
                    output.WriteLine(Json.S.Serialize(new { ev = "Stop", sid = "legacy", ts = at - 30000 + i }));
            PollEvents();
            AssertCase(eventWorker.Wait(5000), "legacy batch read");
            PumpPipeline();
            int rows = applyingBatch.Next;
            if (closing) isClosed = true;
            SaveStats();
            if (!closing) AssertCase(statsWriter.Wait(5000), "first slice physically committed");
            isClosed = true; // 后续 Dispatcher 回调不再执行，直接从磁盘启动另一个实例
            var disk = Json.Load<Stats>(statsFile);
            var cursor = disk.EventCursor;
            AssertCase(rows > 0 && rows <= 16 && cursor.Rows == rows && cursor.ClosedTurns == null &&
                disk.TurnStates.Count == 1 && disk.TurnStates[TurnDigest("", "legacy", "")].Closed &&
                cursor.Limit == new FileInfo(processingFile).Length, "partial receipt shares one durable terminal state");
            var next = RestartPipeline(root);
            next.DrainEvents();
            AssertCase(next.stats.Completes == 1 && next.stats.Xp == Growth.XpComplete && !File.Exists(processingFile),
                "first-slice restart never charges another legacy Stop");
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "UserPromptSubmit", sid = "legacy", ts = at }) + "\n" +
                Json.S.Serialize(new { ev = "Stop", sid = "legacy", ts = at + 1 }));
            next.DrainEvents();
            AssertCase(next.stats.Completes == 2 && next.stats.Xp == 2 * Growth.XpComplete + Growth.XpPrompt,
                "new prompt reopens the restored legacy turn");
        }

        void CheckBoundedReplay(string root)
        {
            string pad = new string('x', 4096) + "跨界";
            using (var writer = File.CreateText(eventsFile))
            {
                for (int i = 0; i < 650; i++) writer.WriteLine(TestEvent(i, "PostToolUse", pad));
                writer.Write(TestEvent(651, "PostToolUse", "最后一条"));
            }
            var first = ReadEventBatch();
            AssertCase(first.More && first.Rows.Count > 0 && first.Rows.Count < 650 && EventRecoveryBusy(),
                "large file split at complete lines and prevents memory restart");
            ApplyEventSlice(first, false);
            AssertCase(FinishEventBatch(first) && Json.Load<Stats>(statsFile).EventCursor.Offset == first.End &&
                new FileInfo(processingFile).Length > first.End && EventRecoveryBusy(), "first range committed before restart");
            var held = first.Source.Reader;
            OnClosed(EventArgs.Empty);
            AssertCase(held != null && !held.CanRead && first.Source.Reader == null && first.Source.HashState == null,
                "shutdown releases the protected range and its hash cache");
            var next = RestartPipeline(root);
            long position = first.End;
            int segments = 1;
            for (;;)
            {
                var batch = next.ReadEventBatch();
                if (batch == null) break;
                AssertCase(batch.Start == position && batch.End > position && batch.Rows.Count <= MaxEventRows &&
                    batch.End - batch.Start < MaxEventChars + 16384, "contiguous bounded replay range");
                position = batch.End;
                ++segments;
                next.ApplyEventSlice(batch, false);
                AssertCase(next.FinishEventBatch(batch), "advance bounded range");
            }
            next.SaveStats();
            AssertCase(segments >= 3 && next.stats.Tools == 651 && next.stats.Xp == 651 * Growth.XpTool &&
                next.sessions["测试"].Project == "最后一条" && !File.Exists(processingFile) && !next.EventRecoveryBusy(),
                "advance across restart including unterminated UTF-8 tail and re-enable idle restart");
        }

        void CheckFingerprint(string root, bool restart)
        {
            string old = TestEvent(1, "PostToolUse", "old"), replacement = TestEvent(2, "PostToolUse", "new");
            File.WriteAllText(eventsFile, old);
            DrainEvents();
            string ack = AckFile(1);
            var cp = stats.EventCursor;
            if (restart) using (File.OpenRead(ack)) SaveStats();
            File.WriteAllText(ack, replacement);
            using (var fs = File.OpenRead(ack))
                AssertCase(EventFileId(fs) == cp.FileId && fs.Length == cp.Offset &&
                    EventFingerprint(fs, fs.Length, null) != cp.Fingerprint, "in-place replacement keeps ID and length only");
            PetWindow next = this;
            if (restart)
            {
                isClosed = true;
                next = RestartPipeline(root);
            }
            else
            {
                SaveStats();
                AssertCase(File.ReadAllText(ack) == replacement, "retirement retains changed bytes");
            }
            next.DrainEvents();
            AssertCase(next.stats.Tools == 2 && next.stats.EventCursor.Batch > cp.Batch &&
                next.sessions["测试"].Project == "new" && !File.Exists(ack), "changed snapshot replayed as new batch");
        }

        void CheckRetirement(string root)
        {
            File.WriteAllText(processingFile, TestEvent(1, "PostToolUse", "old"));
            var batch = ReadEventBatch();
            ApplyEventSlice(batch, false);
            bool denied = false;
            using (var handle = CheckedFile.OpenForRemoval(processingFile))
            {
                try { File.Move(processingFile, processingFile + ".moved"); }
                catch (IOException) { denied = true; }
                catch (UnauthorizedAccessException) { denied = true; }
            }
            AssertCase(denied, "removal handle excludes path substitution");
            File.WriteAllText(processingFile, TestEvent(2, "PostToolUse", "new"));
            AssertCase(!FinishEventBatch(batch) && File.Exists(processingFile), "canonical cleanup retains changed file");
            DrainEvents();
            AssertCase(stats.Tools == 2 && sessions["测试"].Project == "new", "replacement consumed instead of deleted");
            File.WriteAllText(eventsFile, TestEvent(3, "PostToolUse"));
            DrainEvents();
            string ack = AckFile(stats.EventCursor.Spool);
            using (File.OpenRead(ack)) SaveStats();
            string known = ack + "." + Guid.NewGuid().ToString("N") + ".retire";
            string unknown = processingFile + "." + Guid.NewGuid().ToString("N") + ".retire";
            File.Move(ack, known);
            File.WriteAllText(unknown, TestEvent(4, "PostToolUse"));
            isClosed = true;
            var next = RestartPipeline(root);
            next.DrainEvents();
            AssertCase(next.stats.Tools == 4 && !File.Exists(known) && !File.Exists(unknown),
                "orphan retirement files verified individually, only unknown data applied");
        }

        // 三次进程生命周期：首片落盘，恢复后的整批补存失败，再按原收据续读。
        void CheckRepeatedRestart(string root)
        {
            asyncCtx = true;
            using (var output = File.CreateText(eventsFile))
                for (int i = 0; i < 40; ++i) output.WriteLine(TestEvent(i, "PostToolUse"));
            PollEvents();
            AssertCase(eventWorker.Wait(5000), "tool batch ready before first crash");
            PumpPipeline();
            SaveStats();
            AssertCase(statsWriter.Wait(5000), "tool prefix persisted");
            isClosed = true;
            var first = Json.Load<Stats>(statsFile);
            var cp = first.EventCursor;
            AssertCase(cp.Rows > 0 && cp.Rows <= 16 && cp.Offset == 0 && cp.Limit > 0 &&
                first.Tools == cp.Rows && first.Xp == cp.Rows * Growth.XpTool, "only first slice committed");

            var second = RestartPipeline(root);
            using (File.Open(statsFile + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                second.DrainEvents();
                AssertCase(second.statsDirty && second.statsBackoff > 1 && second.stats.Tools == 40 &&
                    second.stats.EventCursor.Batch > cp.Batch && second.stats.EventCursor.Spool == cp.Spool &&
                    second.pendingAcks.Count == 1 && File.Exists(AckFile(cp.Spool)) && !File.Exists(processingFile) &&
                    Json.Load<Stats>(statsFile).Tools == cp.Rows, "failed recovery save keeps original spool and disk receipt");
                second.isClosed = true;
            }
            var third = RestartPipeline(root);
            third.DrainEvents();
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(third.stats.Tools == 40 && disk.Tools == 40 && disk.Xp == 40 * Growth.XpTool &&
                disk.EventCursor.Rows == 0 && disk.EventCursor.Offset == cp.Limit &&
                Directory.GetFiles(root, "*.ack.*").Length == 0, "third start bills each tool and XP once");
        }

        void CheckCrossSourceTurns(string root)
        {
            asyncCtx = true;
            long t = at - 30000;
            using (var output = File.CreateText(eventsFile))
            {
                output.WriteLine(Json.S.Serialize(new { ev = "Stop", sid = "first-only", ts = t }));
                for (int i = 1; i < 40; ++i) output.WriteLine(TestEvent(i, "PreToolUse"));
            }
            PollEvents();
            AssertCase(eventWorker.Wait(5000), "cross-source prefix ready");
            PumpPipeline();
            SaveStats();
            AssertCase(statsWriter.Wait(5000) && stats.EventCursor.Rows > 0 && stats.EventCursor.Rows <= 16 &&
                stats.Completes == 1, "legacy terminal committed before unrelated tail");
            isClosed = true;
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "Stop", sid = "first-only", ts = t + 41 }));
            var next = RestartPipeline(root);
            next.DrainEvents();
            AssertCase(next.stats.Completes == 1 && next.stats.Xp == Growth.XpComplete &&
                !File.Exists(eventsFile) && !File.Exists(processingFile), "no repeated terminal across unrelated tail and new file");
            next.isClosed = true;
            next.SaveStats();
            var later = RestartPipeline(root);
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "Stop", sid = "first-only", ts = t + 42 }));
            later.DrainEvents();
            AssertCase(later.stats.Completes == 1 && later.stats.Xp == Growth.XpComplete,
                "terminal survives removal of all originating receipts");
        }

        void CheckCompletedSourceAlias(string root)
        {
            long t = at - 30000;
            const string sid = "source-alias";
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn = "A", ts = t }),
                Json.S.Serialize(new { ev = "PreToolUse", sid, turn = "A", app = "codex", ts = t + 1 }),
                Json.S.Serialize(new { ev = "Stop", sid, app = "codex", ts = t + 2 })
            });
            DrainEvents();
            SaveStats();
            string original = TurnDigest("", sid, "A");
            AssertCase(stats.Completes == 1 && sessions[sid].CurrentTurnHash == original &&
                stats.RecentTurns.Contains(original) && stats.RecentTurns.Contains(TurnDigest("codex", sid, "A")),
                "turnless stop remembers both original and completed app identities");
            isClosed = true;
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn = "B", app = "codex", ts = t + 3 }),
                Json.S.Serialize(new { ev = "Stop", sid, turn = "A", app = "codex", ts = t + 4 }),
                Json.S.Serialize(new { ev = "Stop", sid, turn = "A", app = "claude", ts = t + 5 })
            });
            var next = RestartPipeline(root);
            next.DrainEvents();
            AssertCase(next.stats.Prompts == 2 && next.stats.Completes == 1 &&
                next.stats.Xp == 2 * Growth.XpPrompt + Growth.XpComplete &&
                next.sessions[sid].CurrentTurn == "B" && !next.sessions[sid].TurnClosed,
                "late explicit callbacks from either source never rebill A or close B in the next file");
        }

        void CheckAliasBeforeStop(string root)
        {
            const string sid = "source-restart", turn = "private-before-stop-A";
            long t = at - 30000;
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, ts = t }),
                Json.S.Serialize(new { ev = "PreToolUse", sid, turn, app = "codex", ts = t + 1 })
            });
            DrainEvents();
            SaveStats();
            isClosed = true;
            var next = RestartPipeline(root);
            string original = TurnDigest("", sid, turn), alias = TurnDigest("codex", sid, turn);
            var saved = next.stats.TurnStates[TurnDigest("", sid, "")];
            AssertCase(saved.TurnHash == original && saved.AliasHash == alias && !saved.Closed &&
                !File.ReadAllText(statsFile).Contains(turn), "open turn persists both fingerprints without raw turn text");
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "Stop", sid, app = "codex", ts = t + 2 }));
            next.DrainEvents();
            AssertCase(next.stats.Completes == 1 && next.stats.RecentTurns.Contains(alias) &&
                next.stats.RecentTurns.Contains(original) && next.sessions[sid].CurrentTurn == "",
                "turnless completion after restart registers both sources without a plaintext turn");
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn = "B", app = "codex", ts = t + 3 }),
                Json.S.Serialize(new { ev = "Stop", sid, turn, app = "codex", ts = t + 4 }),
                Json.S.Serialize(new { ev = "Stop", sid, turn, app = "claude", ts = t + 5 })
            });
            next.DrainEvents();
            AssertCase(next.stats.Prompts == 2 && next.stats.Completes == 1 &&
                next.stats.Xp == 2 * Growth.XpPrompt + Growth.XpComplete &&
                next.sessions[sid].CurrentTurn == "B" && !next.sessions[sid].TurnClosed &&
                next.sessions[sid].TurnAliasHash == "", "late callbacks cannot bill A twice or leak its alias into B");
        }

        void CheckCallbackAlias(string root, string callback)
        {
            const string sid = "restored-callback", turn = "private-restored-A";
            long t = at - 30000;
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, ts = t }));
            DrainEvents();
            SaveStats();
            isClosed = true;
            var middle = RestartPipeline(root);
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = callback, sid, turn, app = "codex", ts = t + 1 }));
            middle.DrainEvents();
            middle.SaveStats();
            middle.isClosed = true;
            var next = RestartPipeline(root);
            var saved = next.stats.TurnStates[TurnDigest("", sid, "")];
            AssertCase(saved.TurnHash == TurnDigest("", sid, turn) && saved.AliasHash == TurnDigest("codex", sid, turn) &&
                !File.ReadAllText(statsFile).Contains(turn), callback + " restores a verified source alias without persisting turn text");
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "Stop", sid, app = "codex", ts = t + 2 }),
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn = "B", app = "codex", ts = t + 3 }),
                Json.S.Serialize(new { ev = "Stop", sid, turn, app = "codex", ts = t + 4 })
            });
            next.DrainEvents();
            AssertCase(next.stats.Tools == 1 && next.stats.Prompts == 2 && next.stats.Completes == 1 &&
                next.stats.Xp == 2 * Growth.XpPrompt + Growth.XpComplete + (callback == "PostToolUse" ? Growth.XpTool : 0) &&
                next.sessions[sid].CurrentTurn == "B" && !next.sessions[sid].TurnClosed,
                callback + " survives two restarts without double completion or XP");
        }

        void CheckLateCallbackAlias(string root, string callback)
        {
            const string sid = "closed-callback", turn = "private-closed-A";
            long t = (long)(Program.Today.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, ts = t }));
            DrainEvents();
            SaveStats();
            isClosed = true;
            var middle = RestartPipeline(root);
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "Stop", sid, ts = t + 2 }));
            middle.DrainEvents();
            AssertCase(middle.sessions[sid].TurnClosed && middle.sessions[sid].CurrentTurn == "" &&
                middle.stats.RecentTurns.Contains(TurnDigest("", sid, turn)), "turnless stop closes restored prompt");
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = callback, sid, turn = "B", app = "codex", ts = t + 3 }),
                Json.S.Serialize(new { ev = callback, sid, turn, app = " Codex ", ts = t + 4 })
            });
            middle.DrainEvents();
            middle.SaveStats();
            middle.isClosed = true;
            var next = RestartPipeline(root);
            var closed = next.stats.TurnStates[TurnDigest("", sid, "")];
            AssertCase(closed.Closed && closed.StateTs == t + 2 && closed.TurnHash == TurnDigest("", sid, turn) &&
                closed.DefaultHash == HashTurn("", sid, turn) && next.stats.RecentTurns.Contains(closed.DefaultHash) &&
                next.stats.RecentTurns.Contains(TurnDigest("codex", sid, turn)) &&
                !next.stats.RecentTurns.Contains(TurnDigest("codex", sid, "B")) && !File.ReadAllText(statsFile).Contains(turn),
                callback + " records only the verified closed turn as a digest");
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn = "B", app = "codex", ts = t + 5 }),
                Json.S.Serialize(new { ev = "Stop", sid, turn, app = "codex", ts = t + 6 })
            });
            next.DrainEvents();
            bool sub = callback == "SubagentStop";
            if (!sub)
                AssertCase(next.stats.ByAppTools["codex"] == 2 && next.stats.TodayByAppTools["codex"] == 2 &&
                    !next.stats.ByAppTools.ContainsKey("claude") && !next.stats.TodayByAppTools.ContainsKey("claude"),
                    callback + " uses the explicit normalized app for both daily and lifetime tools");
            int xp = sub ? Growth.XpSubagent : callback == "PostToolUse" ? Growth.XpTool : 0;
            AssertCase(next.stats.Tools == (sub ? 0 : 2) && next.stats.Prompts == 2 && next.stats.Completes == 1 &&
                next.stats.Xp == 2 * Growth.XpPrompt + Growth.XpComplete + 2 * xp &&
                next.sessions[sid].CurrentTurn == "B" && !next.sessions[sid].TurnClosed && next.sessions[sid].TurnAliasHash == "",
                callback + " after stop neither rebills A nor closes B");
        }

        void CheckLateAfterNewTurn(string root, string callback)
        {
            const string sid = "late-source", turn = "private-late-A";
            string key = TurnDigest("", sid, ""), alias = TurnDigest("codex", sid, turn);
            long t = at - 30000;
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, ts = t }));
            DrainEvents();
            SaveStats();
            isClosed = true;
            var middle = RestartPipeline(root);
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "Stop", sid, ts = t + 1 }),
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn = "B", app = "codex", ts = t + 2 })
            });
            middle.DrainEvents();
            middle.SaveStats();
            middle.isClosed = true;
            var next = RestartPipeline(root);
            AssertCase(next.stats.RecentTurns.Contains(HashTurn("", sid, turn)) && !next.stats.RecentTurns.Contains(alias) &&
                next.stats.TurnStates[key].TurnHash == TurnDigest("codex", sid, "B"), "B starts before A acquires an alias");
            if (callback != "")
            {
                File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = callback, sid, turn, app = "codex",
                    cwd = "old", tp = "old", tool = "Bash", ts = t + 3 }));
                next.DrainEvents();
                AssertCase(next.stats.RecentTurns.Contains(alias) && next.sessions[sid].Commands == 0 &&
                    next.sessions[sid].Project == "" && next.sessions[sid].Transcript == "",
                    callback + " recognizes the closed A without changing B's work");
            }
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "Stop", sid, turn, app = "codex", ts = t + 4 }));
            next.DrainEvents();
            next.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            var state = disk.TurnStates[key];
            int xp = callback == "SubagentStop" ? Growth.XpSubagent : callback == "PostToolUse" ? Growth.XpTool : 0;
            AssertCase(disk.Prompts == 2 && disk.Completes == 1 && disk.RecentTurns.Contains(alias) &&
                disk.Xp == 2 * Growth.XpPrompt + Growth.XpComplete + xp && !File.ReadAllText(statsFile).Contains(turn) &&
                !state.Closed && state.TurnHash == TurnDigest("codex", sid, "B") && state.StateTs == t + 2 &&
                state.DefaultHash == "" && state.AliasHash == "", callback + " late stop records A without changing B or completion XP");
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "Stop", sid, turn = "B", app = "codex", ts = t + 5 }));
            next.DrainEvents();
            AssertCase(next.stats.Completes == 2 && next.stats.Xp == disk.Xp + Growth.XpComplete,
                "the real B completion still settles exactly once");
        }

        void CheckDistinctSources(string root)
        {
            const string sid = "two-apps", turn = "private-shared-turn";
            long t = at - 30000;
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, app = "claude", ts = t }),
                Json.S.Serialize(new { ev = "Stop", sid, ts = t + 1 })
            });
            DrainEvents();
            SaveStats();
            isClosed = true;
            var next = RestartPipeline(root);
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, app = "codex", ts = t + 2 }),
                Json.S.Serialize(new { ev = "PostToolUse", sid, turn, ts = t + 3 }),
                Json.S.Serialize(new { ev = "Stop", sid, turn, app = "claude", ts = t + 4 }),
                Json.S.Serialize(new { ev = "Stop", sid, turn, app = "codex", ts = t + 5 })
            });
            next.DrainEvents();
            AssertCase(next.stats.Prompts == 2 && next.stats.Completes == 2 && next.stats.ByAppTools["codex"] == 1 &&
                next.stats.ByAppCompletes["claude"] == 1 && next.stats.ByAppCompletes["codex"] == 1 &&
                !next.stats.RecentTurns.Contains(HashTurn("", sid, turn)) && !File.ReadAllText(statsFile).Contains(turn) &&
                next.stats.Xp == 2 * (Growth.XpPrompt + Growth.XpComplete) + Growth.XpTool,
                "explicit Claude and Codex may reuse a turn id, absent tool app inherits Codex");
        }

        void CheckInterleavedSources(string root, string mode)
        {
            const string sid = "interleaved", turn = "private-shared-A";
            string claude = TurnDigest("claude", sid, turn), codex = TurnDigest("codex", sid, turn);
            bool unkeyed = mode == "unkeyed";
            string terminal = mode == "StopFailure" || mode == "TaskCanceled" ? mode : "Stop";
            long t = (long)(Program.Today.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, app = "claude", ts = t }),
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn = unkeyed ? "" : turn, app = "codex", ts = t + 1 })
            });
            DrainEvents();
            var pet = this;
            if (mode == "restart" || unkeyed)
            {
                SaveStats();
                isClosed = true;
                pet = RestartPipeline(root);
            }
            string first = mode == "full"
                ? Json.S.Serialize(new { ev = terminal, sid, turn, app = " Claude ", ts = t + 2 })
                : Json.S.Serialize(new { ev = terminal, sid, app = "claude", ts = t + 2 });
            File.WriteAllText(eventsFile, first);
            pet.DrainEvents();
            var active = pet.sessions[sid];
            int done = terminal == "Stop" ? 1 : 0;
            AssertCase(pet.stats.Prompts == 2 && pet.stats.Completes == done &&
                pet.stats.Failures == (terminal == "StopFailure" ? 1 : 0) &&
                pet.stats.Xp == 2 * Growth.XpPrompt + done * Growth.XpComplete &&
                !active.TurnClosed && active.App == "codex" && active.CurrentTurnHash == (unkeyed ? "" : codex) &&
                active.PromptAt.HasValue && active.PromptTs == t + 1 && active.StateTs == t + 1 &&
                pet.stats.RecentTurns.Contains(claude) && !pet.stats.RecentTurns.Contains(codex),
                mode + " settles only Claude and leaves the Codex submission active");
            string last = Json.S.Serialize(new { ev = "Stop", sid, turn, app = "codex", ts = t + 3 });
            File.WriteAllText(eventsFile, last);
            pet.DrainEvents();
            File.WriteAllLines(eventsFile, new[] { first, last }); // 重复投递不能再次结算
            pet.DrainEvents();
            pet.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(active.TurnClosed && active.StateTs == t + 3 && disk.RecentTurns.Contains(codex) &&
                disk.Completes == done + 1 && disk.TodayCompletes == done + 1 &&
                disk.Failures == (terminal == "StopFailure" ? 1 : 0) &&
                disk.Xp == 2 * Growth.XpPrompt + (done + 1) * Growth.XpComplete && !File.ReadAllText(statsFile).Contains(turn),
                mode + " Codex closes on its own stop with exactly one completion reward");
            AssertCase(disk.ByAppCompletes["codex"] == 1 && disk.TodayByAppCompletes["codex"] == 1 &&
                (done == 1 ? disk.ByAppCompletes["claude"] == 1 && disk.TodayByAppCompletes["claude"] == 1 :
                    !disk.ByAppCompletes.ContainsKey("claude") && !disk.TodayByAppCompletes.ContainsKey("claude")),
                mode + " daily and lifetime completions follow each explicit event source");
        }

        static string SourceEvent(string ev, string sid, string app, string turn, long ts)
        {
            return turn.Length == 0 ? Json.S.Serialize(new { ev, sid, app, ts }) :
                Json.S.Serialize(new { ev, sid, app, turn, ts });
        }

        void AssertTurnIndex(string label)
        {
            AssertCase(turnRecency.Count == stats.TurnStates.Count && turnRecency.Count <= MaxTurnStates &&
                stats.TurnStates.All(x => x.Value.Recency.List == turnRecency && x.Value.Recency.Value == x.Key) &&
                turnAliases.Count == stats.TurnStates.Count(x => !string.IsNullOrEmpty(x.Value.AliasHash)) &&
                turnAliases.All(x => stats.TurnStates[x.Value].AliasHash == x.Key) &&
                turnDefaults.Count == stats.TurnStates.Count(x => !string.IsNullOrEmpty(x.Value.DefaultHash)) &&
                turnDefaults.All(x => stats.TurnStates[x.Value].DefaultHash == x.Key) && stats.RecentTurns.Count <= 256, label);
        }

        void DeliverTurnBatch(params string[] rows)
        {
            File.WriteAllLines(eventsFile, rows);
            DrainEvents();
            AssertCase(!File.Exists(eventsFile) && !File.Exists(processingFile), "turn batch fully consumed");
            AssertTurnIndex("each delivery leaves recency, alias and default ownership consistent");
        }

        PetWindow RestartAfterTurns(string root)
        {
            SaveStats();
            AssertCase(!statsDirty && !File.ReadAllText(statsFile).Contains("private-"), "persist only turn digests before restart");
            isClosed = true;
            var pet = RestartPipeline(root);
            pet.AssertTurnIndex("restored turn indexes");
            return pet;
        }

        void CheckDisplacedStart(string root, string mode)
        {
            const string sid = "displaced-start", turn = "private-source-A";
            long t = at - 30000;
            string start = Json.S.Serialize(new { ev = "SessionStart", sid, app = "codex", source = "startup", ts = t });
            string key = TurnDigest("codex", sid, turn), slot = HashTurn("@codex", sid, "");
            string main = TurnDigest("", sid, ""), x = TurnDigest("claude", sid, "X");
            DeliverTurnBatch(start, SourceEvent("UserPromptSubmit", sid, "codex", "", t),
                Json.S.Serialize(new { ev = "PostToolUse", sid, app = "codex", turn, tool = "Bash", ts = t }),
                SourceEvent("UserPromptSubmit", sid, "claude", "X", t + 2));
            var pet = mode == "restart" ? RestartAfterTurns(root) : this;
            var displaced = pet.stats.TurnStates[slot];
            AssertCase(displaced.PromptTs == t && displaced.StateTs == t && displaced.TurnHash == key &&
                !displaced.Closed && pet.stats.TurnStates[main].TurnHash == x, "tool-bound A is in the displaced Codex slot");
            if (mode == "distinct")
            {
                pet.DeliverTurnBatch(SourceEvent("SessionStart", sid, "codex", "D", t));
                AssertCase(pet.stats.TurnStates[slot].TurnHash == TurnDigest("codex", sid, "D") &&
                    pet.stats.TurnStates[key].PromptTs == t, "a distinct numbered start in the same tick can displace A");
                pet.DeliverTurnBatch(SourceEvent("Stop", sid, "codex", turn, t + 3),
                    SourceEvent("Stop", sid, "codex", "", t + 4));
                AssertCase(pet.stats.Completes == 2 && pet.stats.Xp == 27 && pet.stats.TurnStates[slot].Closed &&
                    pet.stats.TurnStates[key].Closed, "two distinct turns remain independently payable");
                return;
            }
            pet.DeliverTurnBatch(start);
            AssertCase(Object.ReferenceEquals(displaced, pet.stats.TurnStates[slot]) && !pet.stats.TurnStates.ContainsKey(key) &&
                displaced.TurnHash == key && displaced.PromptTs == t && !displaced.Closed && pet.stats.Sessions == 2 &&
                pet.stats.TurnStates[main].StateTs == t + 2 && pet.stats.TurnStates[main].TurnHash == x,
                "an unnumbered replay neither archives the displaced turn nor takes over X");
            pet.DeliverTurnBatch(SourceEvent("Stop", sid, "codex", turn, t + 3));
            if (mode == "closed")
                pet.DeliverTurnBatch(SourceEvent("SessionStart", sid, "codex", "", t + 3),
                    SourceEvent("SessionStart", sid, "codex", turn, t + 3));
            pet.DeliverTurnBatch(SourceEvent("Stop", sid, "codex", "", t + 4));
            AssertCase(pet.stats.Prompts == 2 && pet.stats.Tools == 1 && pet.stats.Completes == 1 && pet.stats.Xp == 17 &&
                pet.stats.TurnStates[slot].Closed && pet.stats.TurnStates[slot].TurnHash == key &&
                !pet.sessions[sid].TurnClosed && pet.sessions[sid].CurrentTurnHash == x &&
                pet.sessions[sid].StateTs == t + 2 && pet.sessions[sid].State == "running",
                "both terminals close only A once and X remains active");
            pet.DeliverTurnBatch(SourceEvent("SessionStart", sid, "codex", "", t + 5));
            AssertCase(!pet.sessions[sid].TurnClosed && pet.sessions[sid].CurrentTurnHash == "" &&
                pet.sessions[sid].TurnStartTs == t + 5, "a genuinely later startup remains eligible");
        }

        void CheckEndedUnnumbered(string root, bool restart)
        {
            const string sid = "ended-without-turn";
            long t = at - 30000;
            string main = TurnDigest("", sid, "");
            string late = SourceEvent("UserPromptSubmit", sid, "codex", "", t + 1);
            DeliverTurnBatch(SourceEvent("SessionEnd", sid, "codex", "", t + 2));
            DeliverTurnBatch(late);
            AssertCase(stats.Prompts == 1 && stats.Xp == 3 && !sessions.ContainsKey(sid) &&
                stats.TurnStates[main].PromptTs == t + 1 && stats.TurnStates[main].EndedTs == t + 2,
                "the first unnumbered late submission earns prompt XP without reviving the session");
            var pet = restart ? RestartAfterTurns(root) : this;
            long before = pet.statsMutationSeq;
            pet.DeliverTurnBatch(late);
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 1 && pet.stats.Xp == 3 &&
                !pet.sessions.ContainsKey(sid) && pet.stats.TurnStates[main].EndedTs == t + 2,
                "an identical unnumbered replay is inert across batch and process boundaries");
            pet.DeliverTurnBatch(SourceEvent("PreToolUse", sid, "codex", "", t + 1));
            AssertCase(!pet.sessions.ContainsKey(sid), "the persisted end also suppresses a late visual callback");
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "codex", "", t + 5));
            pet.DeliverTurnBatch(late);
            AssertCase(pet.stats.Prompts == 2 && pet.stats.Xp == 6 && pet.sessions[sid].State == "running" &&
                pet.sessions[sid].PromptTs == t + 5 && pet.stats.TurnStates[main].EndedTs == 0 &&
                !pet.endedSessions.ContainsKey(sid), "a later unnumbered prompt starts a new task and old replay stays inert");
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "claude", "", t + 5));
            AssertCase(pet.stats.Prompts == 3 && pet.stats.Xp == 9, "distinct sources may submit in the same millisecond");
        }

        void CheckDisplacedUnnumbered(string root, string mode)
        {
            const string sid = "on-time-without-turn";
            long t = at - 30000;
            string main = TurnDigest("", sid, "");
            string first = SourceEvent("UserPromptSubmit", sid, "codex", "", t + 1);
            string fact = HashTurn("#prompt-codex", sid, (t + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            DeliverTurnBatch(first);
            if (mode != "direct")
            {
                DeliverTurnBatch(SourceEvent("SessionEnd", sid, "codex", "", t + 2));
                AssertCase(!sessions.ContainsKey(sid) && stats.TurnStates.ContainsKey(fact) &&
                    stats.TurnStates[main].EndedTs == t + 2, "ending preserves the exact on-time submission");
            }
            DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "codex", "", t + 5));
            var pet = mode == "restart" ? RestartAfterTurns(root) : this;
            long before = pet.statsMutationSeq;
            pet.DeliverTurnBatch(first);
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 2 && pet.stats.Xp == 6 &&
                pet.stats.TurnStates[main].PromptTs == t + 5 && pet.stats.TurnStates[main].EndedTs == 0 &&
                (mode == "restart" || pet.sessions[sid].PromptTs == t + 5) &&
                pet.stats.TurnStates[fact].PromptTs == t + 1 && pet.stats.RecentTurns.Count == 0,
                mode + " replay cannot rebill the displaced prompt or regress the main checkpoint");
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, " Codex ", "", t + 1));
            AssertCase(pet.statsMutationSeq == before, "normalized source reuses the same prompt fact");
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "claude", "", t + 1));
            AssertCase(pet.stats.Prompts == 3 && pet.stats.Xp == 9 && pet.sessions[sid].PromptTs == t + 5,
                "another source can submit at the old timestamp without taking the main slot");
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "codex", "", t + 8));
            AssertCase(pet.stats.Prompts == 4 && pet.stats.Xp == 12 && pet.sessions[sid].PromptTs == t + 8,
                "the next on-time prompt from the original source is payable");
        }

        void CheckBoundUnnumbered(string root, string mode)
        {
            const string sid = "bound-unnumbered", turn = "private-bound-X";
            long t = at - 30000;
            string first = SourceEvent("UserPromptSubmit", sid, "codex", "", t);
            string main = TurnDigest("", sid, ""), fact = PromptFactKey(sid, "codex", t);
            string key = TurnDigest("codex", sid, turn);
            DeliverTurnBatch(first);
            DeliverTurnBatch(Json.S.Serialize(new { ev = "PostToolUse", sid, app = "codex", tool = "Bash",
                turnV1 = TurnFingerprints.Encode(sid, turn, "codex"), ts = t + 1 }));
            AssertCase(stats.TurnStates[main].TurnHash == key && stats.TurnStates[fact].PromptTs == t &&
                stats.TurnStates[fact].Closed && stats.TurnStates[fact].TurnHash == "" &&
                stats.Prompts == 1 && stats.Tools == 1 && stats.Xp == 4, "binding preserves the original submission");
            if (mode.StartsWith("end-", StringComparison.Ordinal))
            {
                DeliverTurnBatch(SourceEvent("SessionEnd", sid, "codex", "", t + 1));
                AssertCase(!sessions.ContainsKey(sid) && stats.TurnStates[main].EndedTs == t + 1 &&
                    stats.TurnStates.ContainsKey(fact), "ending the bound turn preserves its unnumbered fact");
            }
            DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "codex", "", t + 2));
            var pet = mode.EndsWith("restart", StringComparison.Ordinal) ? RestartAfterTurns(root) : this;
            long before = pet.statsMutationSeq;
            pet.DeliverTurnBatch(first);
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, " Codex ", "", t));
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 2 && pet.stats.Tools == 1 &&
                pet.stats.Xp == 7 && pet.stats.TurnStates[main].PromptTs == t + 2 &&
                pet.stats.TurnStates[main].EndedTs == 0 && pet.stats.TurnStates[key].TurnHash == key &&
                pet.stats.TurnStates[fact].PromptTs == t && pet.stats.RecentTurns.Count == 0,
                mode + " replay cannot rebill a prompt after a tool supplied its turn id");
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "claude", "", t));
            AssertCase(pet.stats.Prompts == 3 && pet.stats.Tools == 1 && pet.stats.Xp == 10 &&
                pet.stats.TurnStates[main].PromptTs == t + 2, "another source may still submit at the original tick");
        }

        void CheckLateUnnumbered(string root, bool restart)
        {
            const string sid = "late-without-turn";
            long t = at - 30000;
            string main = TurnDigest("", sid, "");
            string late = SourceEvent("UserPromptSubmit", sid, "codex", "", t + 1);
            DeliverTurnBatch(SourceEvent("SessionEnd", sid, "codex", "", t + 2));
            DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "codex", "", t + 5));
            AssertCase(stats.TurnStates[main].EndedTs == 0 && !endedSessions.ContainsKey(sid),
                "the newer task has cleared SessionEnd before the first late delivery");
            DeliverTurnBatch(late);
            AssertCase(stats.Prompts == 2 && stats.Xp == 6 && sessions[sid].PromptTs == t + 5,
                "the first late delivery earns XP without replacing the newer task");
            var pet = restart ? RestartAfterTurns(root) : this;
            long before = pet.statsMutationSeq;
            pet.DeliverTurnBatch(late);
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 2 && pet.stats.Xp == 6 &&
                pet.stats.TurnStates[main].PromptTs == t + 5, "late replay is inert, restart=" + restart);
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, " Codex ", "", t + 1));
            AssertCase(pet.statsMutationSeq == before, "source normalization preserves the late submission key");
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "claude", "", t + 1));
            AssertCase(pet.stats.Prompts == 3 && pet.stats.Xp == 9, "a distinct source can submit at the same tick");
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "codex", "", t + 6));
            AssertCase(pet.stats.Prompts == 4 && pet.stats.Xp == 12 && pet.sessions[sid].PromptTs == t + 6,
                "a genuinely newer submission remains eligible");
        }

        void CheckEndedSubmission(string root, bool restart)
        {
            const string sid = "end-before-submit", turn = "private-ended-A";
            long t = at - 30000;
            string prompt = Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, ts = t + 1 });
            string main = TurnDigest("", sid, "");
            DeliverTurnBatch(SourceEvent("SessionEnd", sid, "codex", "", t + 2));
            var end = endedSessions[sid];
            DeliverTurnBatch(prompt, prompt);
            var saved = stats.TurnStates[main];
            AssertCase(!sessions.ContainsKey(sid) && endedSessions[sid] == end && stats.Prompts == 1 && stats.Xp == 3 &&
                saved.PromptTs == t + 1 && saved.StateTs == t + 1 && saved.TurnHash == TurnDigest("", sid, turn) &&
                saved.DefaultHash == HashTurn("", sid, turn), "accepted late prompt is persisted without visually reopening the session");
            var pet = restart ? RestartAfterTurns(root) : this;
            long before = pet.statsMutationSeq;
            pet.DeliverTurnBatch(prompt);
            pet.DeliverTurnBatch(prompt, SourceEvent("UserPromptSubmit", sid, "codex", turn, t + 3));
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 1 && pet.stats.Xp == 3 &&
                !pet.sessions.ContainsKey(sid) && (restart || pet.endedSessions[sid] == end) &&
                pet.stats.TurnStates[main].PromptTs == t + 1, "ended redelivery remains idempotent across batches and restart");
            if (restart) return;
            // An even earlier submission cannot take the main slot. Its history must be independently durable.
            const string earlier = "private-ended-B";
            string late = Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn = earlier, ts = t });
            string history = TurnDigest("claude", sid, earlier);
            DeliverTurnBatch(late, late);
            AssertCase(!sessions.ContainsKey(sid) && stats.TurnStates[history].PromptTs == t &&
                stats.TurnStates[history].StateTs == t && stats.TurnStates[main].PromptTs == t + 1 &&
                stats.Prompts == 2 && stats.Xp == 6, "an earlier ended submission records its own timestamp");
            pet = RestartAfterTurns(root);
            pet.DeliverTurnBatch(late, prompt);
            AssertCase(!pet.sessions.ContainsKey(sid) && pet.stats.Prompts == 2 && pet.stats.Xp == 6 &&
                pet.stats.TurnStates[history].PromptTs == t, "both ended checkpoints reject replay after recovery");
        }

        string ProducePrivateTool()
        {
            var handle = typeof(Hook).GetMethod("Handle", System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Static);
            handle.Invoke(null, new object[] { Json.S.Serialize(new { hook_event_name = "PostToolUse",
                session_id = "privacy", app = "codex", turn_id = "private-turn-1", tool_name = "Bash" }) });
            string line = File.ReadAllText(eventsFile);
            AssertCase(!line.Contains("private-turn-1") && !line.Contains("\"turn\"") &&
                TurnFingerprints.Valid(Json.Str(Json.Parse(line), "turnV1")), "real Hook.Handle writes only versioned fingerprints");
            return line;
        }

        void CheckWireTurns(string root, bool legacyFirst)
        {
            const string sid = "privacy", turn = "private-turn-1";
            long t = at - 30000;
            var tool = Json.Parse(ProducePrivateTool());
            string token = Json.Str(tool, "turnV1");
            File.Delete(eventsFile);
            foreach (string domain in new[] { "", "claude", "codex", "antigravity" })
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(domain + "\0" + sid + "\0" + turn));
                string expected = BitConverter.ToString(bytes, 0, 16).Replace("-", "");
                AssertCase(HashTurn(domain, sid, turn) == expected && HashTurn(domain, sid, token) == expected,
                    "stored and legacy digests agree for " + domain);
            }
            string raw = Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, ts = t });
            string encoded = Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turnV1 = token, ts = t });
            tool["ts"] = t + 1;
            DeliverTurnBatch(legacyFirst ? raw : encoded, Json.S.Serialize(tool));
            AssertCase(sessions[sid].Commands == 1 && sessions[sid].TurnAliasHash == TurnDigest("codex", sid, turn),
                "mixed wire formats attribute work to one default turn");
            var pet = RestartAfterTurns(root);
            pet.DeliverTurnBatch(legacyFirst ? encoded : raw);
            pet.DeliverTurnBatch(Json.S.Serialize(new { ev = "Stop", sid, turnV1 = token, app = "antigravity", ts = t + 2 }),
                SourceEvent("Stop", sid, "codex", turn, t + 3));
            AssertCase(pet.stats.Prompts == 1 && pet.stats.Tools == 1 && pet.stats.Completes == 1 && pet.stats.Xp == 14 &&
                pet.stats.RecentTurns.Contains(TurnDigest("claude", sid, turn)) &&
                pet.stats.RecentTurns.Contains(TurnDigest("codex", sid, turn)), "raw and encoded ids deduplicate across a restart");
            pet.DeliverTurnBatch(Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turnV1 = "fp1:bad", ts = t + 4 }));
            AssertCase(pet.stats.Prompts == 1, "malformed tokens cannot create an unnumbered submission");
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "codex", token, t + 5));
            AssertCase(pet.stats.Prompts == 2 && pet.sessions[sid].CurrentTurnHash ==
                TurnDigest("codex", sid, TurnFingerprints.Encode(sid, token, "codex")),
                "a token-shaped legacy raw id stays distinct from the encoded event");
        }

        void CheckLegacySlotMerge(string root, bool triple)
        {
            const string sid = "legacy-pair", turn = "private-legacy-A";
            long t = at - 30000;
            string main = TurnDigest("", sid, ""), key = TurnDigest("codex", sid, turn), slot = HashTurn("@codex", sid, "");
            var disk = new Stats { Xp = 3, Prompts = 1, TurnStates = new Dictionary<string, TurnCheckpoint> {
                { main, new TurnCheckpoint { App = "codex", ExplicitApp = true, TurnHash = key,
                    StartTs = t, StateTs = t + 2 } },
                { slot, new TurnCheckpoint { App = "codex", ExplicitApp = true, TurnHash = key,
                    StartTs = t + 1, PromptTs = t + 1, StateTs = t + 1 } }
            } };
            if (triple)
                disk.TurnStates.Add(key, new TurnCheckpoint { App = "codex", TurnHash = key, StateTs = t,
                    AliasHash = TurnDigest("claude", sid, turn), AliasApp = "claude", DefaultHash = HashTurn("", sid, turn) });
            AssertCase(Json.Save(statsFile, disk), "seed a weak main start and a stronger source submission");
            var pet = RestartPipeline(root);
            pet.AssertTurnIndex("legacy duplicate slots have one owner per digest");
            AssertCase(new[] { main, slot }.All(k => pet.stats.TurnStates[k].PromptTs == t + 1 &&
                pet.stats.TurnStates[k].StartTs == t + 1 && pet.stats.TurnStates[k].StateTs == t + 2) &&
                !pet.stats.TurnStates.ContainsKey(key), "both legacy slots inherit submission and the latest state clock");
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "codex", "B", t + 3));
            long before = pet.statsMutationSeq;
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "codex", turn, t + 1));
            AssertCase(before == pet.statsMutationSeq && pet.stats.Prompts == 2 && pet.stats.Xp == 6 &&
                pet.stats.TurnStates[key].PromptTs == t + 1 && !pet.stats.TurnStates[key].Closed &&
                (!triple || (pet.turnAliases[TurnDigest("claude", sid, turn)] == key && pet.turnDefaults[HashTurn("", sid, turn)] == key)),
                "leaving A cannot archive just its weak start or bill it again");
            pet.DeliverTurnBatch(SourceEvent("Stop", sid, "codex", turn, t + 4), SourceEvent("Stop", sid, "codex", turn, t + 5));
            AssertCase(pet.stats.Completes == 1 && pet.stats.Xp == 16 && pet.stats.TurnStates[key].Closed &&
                pet.sessions[sid].CurrentTurn == "B" && !pet.sessions[sid].TurnClosed && pet.sessions[sid].StateTs == t + 3,
                "late A closes once, leaving B active");
        }

        void CheckImplicitHistory(string root, bool restart, string terminal)
        {
            const string sid = "implicit-late", turn = "private-delayed-A";
            long t = at - 30000;
            string key = TurnDigest("claude", sid, turn), marker = HashTurn("", sid, turn);
            string submit = Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, ts = t + 2 });
            DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "claude", "X", t + 8));
            DeliverTurnBatch(submit, submit);
            var prior = stats.TurnStates[key];
            AssertCase(stats.Prompts == 2 && stats.Xp == 6 && !prior.Closed && !prior.ExplicitApp &&
                prior.TurnHash == key && prior.DefaultHash == marker && turnDefaults[marker] == key &&
                prior.StartTs == t + 2 && prior.PromptTs == t + 2 && prior.StateTs == t + 2,
                "one out-of-order implicit submission, including redelivery within its first batch");
            var pet = restart ? RestartAfterTurns(root) : this;
            long before = pet.statsMutationSeq;
            pet.DeliverTurnBatch(submit);
            pet.DeliverTurnBatch(submit, SourceEvent("UserPromptSubmit", sid, "claude", turn, t + 9),
                SourceEvent("UserPromptSubmit", sid, "codex", turn, t + 10));
            AssertCase(before == pet.statsMutationSeq && pet.stats.Prompts == 2 && pet.stats.Xp == 6,
                "implicit and explicit redeliveries cannot charge A again, restart=" + restart);
            string finish = Json.S.Serialize(new { ev = terminal, sid, turn, ts = t + 11 });
            pet.DeliverTurnBatch(finish, finish, SourceEvent("Stop", sid, "claude", turn, t + 12));
            int done = terminal == "Stop" ? 1 : 0;
            var current = pet.sessions[sid];
            AssertCase(pet.stats.Completes == done && pet.stats.Failures == (terminal == "StopFailure" ? 1 : 0) &&
                pet.stats.Xp == 6 + 10 * done && pet.stats.TurnStates[key].Closed && pet.stats.RecentTurns.Contains(marker) &&
                current.CurrentTurnHash == TurnDigest("claude", sid, "X") && !current.TurnClosed && current.PromptAt.HasValue &&
                current.PromptTs == t + 8 && current.StateTs == t + 8, terminal + " closes only A, independently of X");
            pet.DeliverTurnBatch(SourceEvent("Stop", sid, "claude", "", t + 13));
            AssertCase(current.TurnClosed && pet.stats.Completes == done + 1 && pet.stats.Xp == 16 + 10 * done,
                "the unnumbered terminal still belongs to X");
        }

        void CheckDefaultReplay(string root, bool restart)
        {
            const string sid = "third-app", turn = "private-third-A";
            long t = at - 30000;
            string key = TurnDigest("", sid, turn), alias = TurnDigest("codex", sid, turn), marker = HashTurn("", sid, turn);
            string main = TurnDigest("", sid, ""), b = TurnDigest("antigravity", sid, "B");
            DeliverTurnBatch(Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, ts = t }));
            DeliverTurnBatch(SourceEvent("PreToolUse", sid, "codex", turn, t + 1));
            DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "antigravity", "B", t + 2));
            var pet = restart ? RestartAfterTurns(root) : this;
            long before = pet.statsMutationSeq;
            pet.DeliverTurnBatch(Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, ts = t + 3 }));
            pet.DeliverTurnBatch(SourceEvent("PreToolUse", sid, "codex", turn, t + 4));
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 2 && pet.stats.Xp == 6 &&
                pet.stats.TurnStates.Count == 2 && pet.turnAliases[alias] == key && pet.turnDefaults[marker] == key &&
                pet.stats.TurnStates[key].PromptTs == t && pet.stats.TurnStates[main].TurnHash == b &&
                pet.stats.TurnStates[main].StateTs == t + 2 && !pet.stats.TurnStates[main].Closed,
                "a third app cannot create another default A or steal its alias");
            pet.DeliverTurnBatch(Json.S.Serialize(new { ev = "Stop", sid, turn, ts = t + 5 }));
            AssertCase(pet.stats.Completes == 1 && pet.stats.Xp == 16 && pet.stats.TurnStates[key].Closed &&
                pet.stats.RecentTurns.Contains(key) && pet.stats.RecentTurns.Contains(alias) && pet.stats.RecentTurns.Contains(marker) &&
                !pet.sessions[sid].TurnClosed && pet.sessions[sid].CurrentTurnHash == b, "default lookup settles the canonical A, not B");
            for (int i = 0; i < 256; ++i) pet.RememberRecentTurn(TurnDigest("codex", "fill-" + i, turn));
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "antigravity", "", t + 6));
            before = pet.statsMutationSeq;
            pet.DeliverTurnBatch(Json.S.Serialize(new { ev = "PreToolUse", sid, turn, ts = t + 7 }),
                Json.S.Serialize(new { ev = "Stop", sid, turn, ts = t + 8 }),
                Json.S.Serialize(new { ev = "SessionEnd", sid, turn, ts = t + 9 }));
            AssertCase(pet.statsMutationSeq == before && pet.stats.Completes == 1 && pet.stats.Xp == 19 &&
                pet.sessions[sid].CurrentTurnHash == "" && !pet.sessions[sid].TurnClosed && pet.sessions[sid].StateTs == t + 6,
                "after recent eviction default history still protects a new unnumbered turn");
        }

        void CheckDuplicateOwners(string root)
        {
            const string sid = "duplicate-index", turn = "private-duplicate";
            string first = TurnDigest("claude", sid, turn), second = TurnDigest("antigravity", sid, turn);
            string alias = TurnDigest("codex", sid, turn), marker = HashTurn("", sid, turn);
            var disk = new Stats { TurnStates = new Dictionary<string, TurnCheckpoint> {
                { first, new TurnCheckpoint { TurnHash = first, App = "claude", StateTs = 1, PromptTs = 1,
                    AliasHash = alias, AliasApp = "codex", DefaultHash = marker } },
                { second, new TurnCheckpoint { TurnHash = second, App = "antigravity", StateTs = 2, PromptTs = 2,
                    AliasHash = alias, AliasApp = "codex", DefaultHash = marker } }
            } };
            AssertCase(Json.Save(statsFile, disk), "legacy two-owner fixture");
            var pet = RestartPipeline(root);
            pet.AssertTurnIndex("two legacy primary digests cannot own the same alias or default");
            AssertCase(pet.turnAliases[alias] == second && pet.turnDefaults[marker] == second &&
                string.IsNullOrEmpty(pet.stats.TurnStates[first].AliasApp) && pet.stats.TurnStates[first].PromptTs == 1,
                "newest owner wins without deleting the older prompt");
            pet.StoreTurnState(first, new TurnCheckpoint { App = "claude", TurnHash = first, StateTs = 3,
                AliasHash = alias, AliasApp = "codex", DefaultHash = marker });
            pet.AssertTurnIndex("runtime transfer cleans up both old fields");
            AssertCase(pet.turnAliases[alias] == first && pet.turnDefaults[marker] == first &&
                string.IsNullOrEmpty(pet.stats.TurnStates[second].AliasApp), "ownership transfers in both directions");
            pet.MarkStatsDirty();
            pet = pet.RestartAfterTurns(root);
            long t = at - 30000;
            pet.DeliverTurnBatch(SourceEvent("Stop", sid, "codex", turn, t));
            AssertCase(pet.stats.TurnStates[first].Closed && pet.stats.Completes == 1 && pet.stats.Xp == 10,
                "the unique alias settles its current owner");
            for (int i = 0; i < 256; ++i) pet.RememberRecentTurn(TurnDigest("codex", "fill-" + i, turn));
            long before = pet.statsMutationSeq;
            pet.DeliverTurnBatch(SourceEvent("Stop", sid, "antigravity", turn, t + 1),
                Json.S.Serialize(new { ev = "StopFailure", sid, turn, ts = t + 2 }));
            AssertCase(before == pet.statsMutationSeq && pet.stats.Completes == 1 && pet.stats.Failures == 0 && pet.stats.Xp == 10,
                "former primary and missing app cannot settle the same default turn after recent eviction");
            pet.RemoveTurnState(second, pet.stats.TurnStates[second]);
            AssertCase(pet.turnAliases[alias] == first && pet.turnDefaults[marker] == first, "removing a former owner preserves both mappings");
            pet.RemoveTurnState(first, pet.stats.TurnStates[first]);
            pet.AssertTurnIndex("removing the last owner releases both indexes");
        }

        void CheckBoundStart(string root, string mode)
        {
            const string sid = "bound-start", turn = "private-bound-A";
            long t = at - 30000;
            string start = Json.S.Serialize(new { ev = "SessionStart", sid, app = "codex", source = "startup", ts = t });
            DeliverTurnBatch(start, SourceEvent("UserPromptSubmit", sid, "codex", "", t),
                Json.S.Serialize(new { ev = "PostToolUse", sid, app = "codex", turn, tool = "Bash", ts = t }));
            var prompt = sessions[sid].PromptAt;
            string key = TurnDigest("codex", sid, turn);
            string fact = PromptFactKey(sid, "codex", t);
            AssertCase(prompt.HasValue && sessions[sid].State == "running" && sessions[sid].Commands == 1 &&
                sessions[sid].CurrentTurnHash == key && stats.Tools == 1 && stats.Xp == 4, "same-tick tool binds the first id");
            var pet = mode == "restart" ? RestartAfterTurns(root) : this;
            long before = pet.statsMutationSeq;
            pet.DeliverTurnBatch(SourceEvent("UserPromptSubmit", sid, "codex", "", t));
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 1 && pet.stats.Xp == 4,
                "same-tick replay is inert after binding");
            pet.DeliverTurnBatch(mode == "early" ? Json.S.Serialize(new { ev = "SessionStart", sid, source = "startup", ts = t - 1 }) : start);
            var current = pet.sessions[sid];
            int commands = mode == "restart" ? 0 : 1; // 工作明细仅存内存，重启后仍恢复工具总数及回合边界。
            AssertCase(current.State == "running" && current.PromptTs == t && current.PromptAt == prompt && current.StateTs == t &&
                current.CurrentTurnHash == key && !current.TurnClosed && pet.stats.Sessions == 2 &&
                pet.stats.TurnStates.Count == 2 && !pet.stats.TurnStates.ContainsKey(key) &&
                pet.stats.TurnStates[TurnDigest("", sid, "")].TurnHash == key &&
                pet.stats.TurnStates[fact].Closed && pet.stats.TurnStates[fact].TurnHash == "" &&
                pet.stats.TurnStates[fact].PromptTs == t &&
                current.Commands == commands, "an unnumbered replay cannot detach the newly bound id");
            pet.DeliverTurnBatch(SourceEvent("Stop", sid, "codex", turn, t + 1), SourceEvent("Stop", sid, "codex", "", t + 2));
            AssertCase(current.TurnClosed && current.StateTs == t + 1 && pet.stats.Prompts == 1 &&
                pet.stats.Tools == 1 && pet.stats.Completes == 1 && pet.stats.Xp == 14 &&
                pet.activityTasks.Count == 1 && pet.activityTasks[0].Commands == commands, "numbered and unnumbered stops settle exactly one task");
            pet.DeliverTurnBatch(SourceEvent("SessionStart", sid, "codex", "", t + 3));
            AssertCase(!current.TurnClosed && current.CurrentTurnHash == "" && current.State == "idle" &&
                current.TurnStartTs == t + 3 && current.PromptTs == 0, "a later real start still opens a fresh session");
        }

        void CheckOpenStart(string root, string mode)
        {
            const string sid = "open-start", turn = "private-open-A";
            long t = at - 1000;
            string start = Json.S.Serialize(new { ev = "SessionStart", sid, app = "codex", turn, source = "startup", ts = t });
            DeliverTurnBatch(start, SourceEvent("UserPromptSubmit", sid, "codex", turn, t + 1));
            bool waiting = mode == "waiting";
            if (waiting)
            {
                DeliverTurnBatch(SourceEvent("SubagentStart", sid, "codex", turn, t + 1),
                    Json.S.Serialize(new { ev = "Notification", sid, app = "codex", turn, ntype = "permission_prompt",
                        msg = "确认这条命令吗？", ts = t + 1 }));
                AssertCase(sessions[sid].State == "waiting" && bubbleSticky && stickySid == sid &&
                    !string.IsNullOrEmpty(sessions[sid].WaitMessage) && sessions[sid].Subagents == 1, "real authorization owns the bubble");
            }
            var prompt = sessions[sid].PromptAt;
            string text = bubbleText.Text, message = sessions[sid].WaitMessage;
            var pet = mode == "restart" ? RestartAfterTurns(root) : this;
            pet.DeliverTurnBatch(Json.S.Serialize(new { ev = "SessionStart", sid, app = "codex", turn, source = "startup", ts = t + 2 }));
            var current = pet.sessions[sid];
            AssertCase(current.State == (waiting ? "waiting" : "running") && current.PromptTs == t + 1 &&
                prompt.HasValue && current.PromptAt == prompt && current.StateTs == t + 1 && current.TurnStartTs == t + 1 &&
                !current.TurnClosed && current.CurrentTurnHash == TurnDigest("codex", sid, turn) &&
                pet.stats.Sessions == 2 && pet.stats.Prompts == 1 && pet.stats.Xp == 3, "updated startup timestamp preserves " + mode);
            if (waiting)
            {
                AssertCase(pet.bubbleSticky && pet.stickySid == sid && pet.bubbleText.Text == text &&
                    current.WaitMessage == message && !current.WaitVisited && current.Subagents == 1, "waiting bubble and live work are unchanged");
                int gen = current.CtxGen;
                pet.DeliverTurnBatch(Json.S.Serialize(new { ev = "SessionStart", sid, app = "codex", turn, source = "compact", ts = t + 2 }));
                AssertCase(current.CtxGen == gen + 1 && current.State == "waiting" && pet.bubbleSticky && pet.stickySid == sid &&
                    current.PromptAt == prompt && current.Subagents == 1, "same-turn compaction resets only context while waiting");
            }
            pet.DeliverTurnBatch(Json.S.Serialize(new { ev = "SessionStart", sid, app = "codex", source = "startup", ts = t + 3 }));
            AssertCase(current.State == "idle" && !current.PromptAt.HasValue && current.PromptTs == 0 &&
                current.CurrentTurnHash == "" && current.TurnStartTs == t + 3 && !pet.bubbleSticky,
                "a later unnumbered startup still clears the task and its waiting bubble");
        }

        void CheckStartHandoff(string root, bool restart, bool promptFirst)
        {
            const string sid = "handoff", b = "private-handoff-B";
            string slot = HashTurn("@codex", sid, ""), key = TurnDigest("codex", sid, b);
            long t = at - 30000;
            string start = SourceEvent("SessionStart", sid, "codex", b, t + 5);
            string prompt = SourceEvent("UserPromptSubmit", sid, "codex", b, t + 2);
            // 每步单独入队，不能让批内时间排序掩盖乱序启动。
            foreach (string row in new[] { SourceEvent("UserPromptSubmit", sid, "claude", "X", t + 8),
                promptFirst ? prompt : start, promptFirst ? start : prompt })
            {
                File.WriteAllText(eventsFile, row);
                DrainEvents();
            }
            var prior = stats.TurnStates[slot];
            AssertCase(prior.TurnHash == key && prior.PromptTs == t + 2 && prior.StateTs == t + 5 && !prior.Closed &&
                !stats.TurnStates.ContainsKey(key), "both arrival orders upgrade B in its source slot without a second record");
            File.WriteAllText(eventsFile, SourceEvent("UserPromptSubmit", sid, "codex", "C", t + 6));
            DrainEvents();
            var pet = this;
            if (restart)
            {
                SaveStats();
                isClosed = true;
                pet = RestartPipeline(root);
            }
            long before = pet.statsMutationSeq;
            File.WriteAllText(eventsFile, prompt);
            pet.DrainEvents();
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 3 && pet.stats.Xp == 9 &&
                pet.stats.TurnStates[key].PromptTs == t + 2 && pet.stats.TurnStates[key].StateTs == t + 5 &&
                !pet.stats.TurnStates[key].Closed && pet.stats.TurnStates[slot].TurnHash == TurnDigest("codex", sid, "C"),
                "C displaces the complete B checkpoint and a cross-batch B replay earns no XP");
            File.WriteAllText(eventsFile, SourceEvent("Stop", sid, "codex", b, t + 9));
            pet.DrainEvents();
            AssertCase(pet.stats.Completes == 1 && pet.stats.Xp == 19 && pet.stats.TurnStates[key].Closed &&
                !pet.stats.TurnStates[slot].Closed && pet.sessions[sid].StateTs == t + 8 && !pet.sessions[sid].TurnClosed,
                "B settles once without closing C or X");
            // 旧版存在启动槽和历史记录并存的存档，迁移时不得回退已关闭状态。
            pet.StoreTurnState(key, new TurnCheckpoint { App = "codex", ExplicitApp = true, TurnHash = key,
                StartTs = t + 5, StateTs = t + 5 });
            var merged = pet.stats.TurnStates[key];
            AssertCase(merged.Closed && merged.PromptTs == t + 2 && merged.StateTs == t + 9,
                "a weaker historical write cannot reopen a closed submission");
            pet.AssertTurnIndex("source handoff preserves checkpoint order");
        }

        void CheckHistoricalAlias(string root, bool restart, string terminal)
        {
            const string sid = "history-alias", turn = "private-alias-A";
            string original = TurnDigest("", sid, turn), alias = TurnDigest("codex", sid, turn);
            long t = at - 30000;
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, ts = t }),
                SourceEvent("PreToolUse", sid, "codex", turn, t + 1),
                SourceEvent("UserPromptSubmit", sid, "codex", "", t + 2)
            });
            DrainEvents();
            var pet = this;
            if (restart)
            {
                SaveStats();
                isClosed = true;
                pet = RestartPipeline(root);
            }
            pet.AssertTurnIndex("the historical alias follows A through replacement and reload");
            AssertCase(pet.turnAliases[alias] == original && !pet.stats.TurnStates[original].Closed,
                "the Codex alias resolves to the original digest");
            long before = pet.statsMutationSeq;
            File.WriteAllText(eventsFile, SourceEvent("UserPromptSubmit", sid, "codex", turn, t + 3));
            pet.DrainEvents();
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 2 && pet.stats.Xp == 6,
                "redelivery through an alias cannot charge another prompt");
            File.WriteAllText(eventsFile, SourceEvent(terminal, sid, "codex", turn, t + 3));
            pet.DrainEvents();
            var active = pet.sessions[sid];
            var history = pet.stats.TurnStates[original];
            AssertCase(history.Closed && history.TurnHash == original && history.AliasHash == alias &&
                history.StateTs == t + 3 && pet.stats.RecentTurns.Contains(original) && pet.stats.RecentTurns.Contains(alias) &&
                pet.stats.RecentTurns.Contains(HashTurn("", sid, turn)) && !active.TurnClosed && active.CurrentTurnHash == "" &&
                active.PromptAt.HasValue && active.PromptTs == t + 2 && active.StateTs == t + 2,
                terminal + " closes the original and all its identities, leaving the unkeyed prompt active");
            File.WriteAllText(eventsFile, SourceEvent("Stop", sid, "codex", "", t + 4));
            pet.DrainEvents();
            pet.SaveStats();
            int done = terminal == "Stop" ? 2 : 1;
            AssertCase(active.TurnClosed && active.StateTs == t + 4 && pet.stats.Prompts == 2 && pet.stats.Completes == done &&
                pet.stats.ByAppCompletes["codex"] == done && pet.stats.Failures == (terminal == "StopFailure" ? 1 : 0) &&
                pet.stats.Xp == (done == 2 ? 26 : 16) && !File.ReadAllText(statsFile).Contains(turn),
                "the real unkeyed completion still earns its reward after " + terminal);
            for (int i = 0; i < 256; ++i) pet.RememberRecentTurn(TurnDigest("codex", "fill-" + i, turn));
            before = pet.statsMutationSeq;
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("Stop", sid, "codex", turn, t + 5), SourceEvent("StopFailure", sid, "claude", turn, t + 6),
                SourceEvent("UserPromptSubmit", sid, "codex", turn, t + 7)
            });
            pet.DrainEvents();
            AssertCase(before == pet.statsMutationSeq && pet.turnAliases[alias] == original,
                "both identities remain closed after recent digests expire");
            pet.AssertTurnIndex("historical settlement retains the canonical record");
        }

        void CheckAliasedStart(string root)
        {
            const string turn = "private-start-alias";
            long t = at - 30000;
            var rows = new List<string>();
            string[] ids = { "current-start", "archived-start" };
            foreach (string sid in ids)
            {
                rows.Add(Json.S.Serialize(new { ev = "SessionStart", sid, turn, ts = t }));
                rows.Add(SourceEvent("PreToolUse", sid, "codex", turn, t + 1));
            }
            rows.Add(SourceEvent("SessionStart", ids[1], "codex", "intermediate", t + 2));
            File.WriteAllLines(eventsFile, rows);
            DrainEvents();
            SaveStats();
            isClosed = true;
            var next = RestartPipeline(root);
            rows.Clear();
            foreach (string sid in ids)
            {
                rows.Add(SourceEvent("UserPromptSubmit", sid, "codex", turn, t + 3));
                rows.Add(SourceEvent("UserPromptSubmit", sid, "codex", "", t + 4));
                rows.Add(SourceEvent("UserPromptSubmit", sid, "claude", turn, t + 5));
                rows.Add(SourceEvent("Stop", sid, "codex", turn, t + 6));
            }
            File.WriteAllLines(eventsFile, rows);
            next.DrainEvents();
            foreach (string sid in ids)
            {
                string original = TurnDigest("claude", sid, turn), alias = TurnDigest("codex", sid, turn);
                var saved = next.stats.TurnStates[original];
                AssertCase(saved.PromptTs == t + 3 && saved.Closed && saved.AliasHash == alias &&
                    next.turnAliases[alias] == original && next.sessions[sid].PromptTs == t + 4 &&
                    !next.sessions[sid].TurnClosed, sid + " keeps both identities through promotion and displacement");
            }
            AssertCase(next.stats.Prompts == 4 && next.stats.Completes == 2 && next.stats.Xp == 32,
                "promoted starts cannot be charged again via the original app");
            next.AssertTurnIndex("a promoted alias has only one owner");
        }

        void CheckHistoricalCallbacks(string root, bool restart, string mode)
        {
            const string sid = "old-tools", a = "private-old-work", fresh = "private-current-work";
            long t = at - 30000;
            var rows = new List<string>();
            if (mode == "alias")
            {
                rows.Add(Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn = a, ts = t }));
                rows.Add(SourceEvent("PreToolUse", sid, "codex", a, t));
            }
            else rows.Add(SourceEvent("UserPromptSubmit", sid, "codex", a, t));
            if (mode == "slot") rows.Add(SourceEvent("SessionStart", sid, "claude", "X", t));
            rows.Add(SourceEvent("UserPromptSubmit", sid, "codex", "", t + 1));
            File.WriteAllLines(eventsFile, rows);
            DrainEvents();
            var pet = this;
            if (restart)
            {
                SaveStats();
                isClosed = true;
                pet = RestartPipeline(root);
            }
            File.WriteAllLines(eventsFile, new[] {
                Json.S.Serialize(new { ev = "PostToolUse", sid, app = "codex", turn = a, ts = t + 2, tool = "Bash", cwd = "old" }),
                Json.S.Serialize(new { ev = "PreToolUse", sid, app = "codex", turn = a, ts = t + 2, tool = "Bash", tp = "old" }),
                Json.S.Serialize(new { ev = "PostToolUseFailure", sid, app = "codex", turn = a, ts = t + 2, tool = "Edit", detail = "old.cs" }),
                SourceEvent("SubagentStart", sid, "codex", a, t + 2)
            });
            pet.DrainEvents();
            var current = pet.sessions[sid];
            AssertCase(current.Commands == 0 && current.Files.Count == 0 && current.Subagents == 0 && string.IsNullOrEmpty(current.LastTool) &&
                current.Project == "" && current.Transcript == "" && current.PromptAt.HasValue && current.StateTs == t + 1 &&
                current.State == "running" && current.Last == current.PromptAt.Value &&
                current.CurrentTurnHash == "" && !current.TurnClosed && pet.stats.Tools == 2 && pet.stats.Xp == 6 + Growth.XpTool,
                mode + " old callbacks affect only global tool statistics");
            long before = pet.statsMutationSeq;
            File.WriteAllText(eventsFile, SourceEvent("SessionEnd", sid, "codex", a, t + 3));
            pet.DrainEvents();
            AssertCase(pet.statsMutationSeq == before && pet.sessions[sid] == current && !pet.endedSessions.ContainsKey(sid) &&
                current.StateTs == t + 1 && current.PromptTs == t + 1, "old SessionEnd cannot remove the current unkeyed session");
            File.WriteAllText(eventsFile, Json.S.Serialize(new { ev = "PostToolUse", sid, app = "codex", turn = fresh,
                ts = t + 3, tool = "Bash", cwd = "new" }));
            pet.DrainEvents();
            AssertCase(current.Commands == 1 && current.Project == "new" && current.StateTs == t + 3 &&
                current.CurrentTurnHash == TurnDigest("codex", sid, fresh), "a first unseen tool id binds to current work");
            File.WriteAllText(eventsFile, SourceEvent("Stop", sid, "codex", "", t + 4));
            pet.DrainEvents();
            AssertCase(current.TurnClosed && pet.stats.Prompts == 2 && pet.stats.Completes == 1 && pet.stats.Tools == 3 &&
                pet.stats.Xp == 16 + 2 * Growth.XpTool && pet.activityTasks[0].Commands == 1 && pet.activityTasks[0].Files == 0 &&
                pet.stats.RecentTurns.Contains(TurnDigest("codex", sid, fresh)), "only the current command reaches the task summary");
        }

        void CheckRepeatedStart(string root, bool restart)
        {
            const string sid = "repeat-start", turn = "private-same-ms";
            long t = at - 30000;
            string start = Json.S.Serialize(new { ev = "SessionStart", sid, app = "codex", turn, source = "startup", ts = t });
            File.WriteAllLines(eventsFile, new[] { start, SourceEvent("UserPromptSubmit", sid, "codex", turn, t) });
            DrainEvents();
            AssertCase(sessions[sid].State == "running" && stats.Sessions == 1, "same-millisecond prompt starts work");
            var pet = this;
            if (restart)
            {
                SaveStats();
                isClosed = true;
                pet = RestartPipeline(root);
            }
            File.WriteAllText(eventsFile, start);
            pet.DrainEvents();
            var current = pet.sessions[sid];
            AssertCase(current.State == "running" && !current.TurnClosed && current.PromptAt.HasValue &&
                current.StateTs == t && current.PromptTs == t && current.CurrentTurnHash == TurnDigest("codex", sid, turn) &&
                pet.stats.Sessions == 2 && pet.stats.Prompts == 1 && pet.stats.Xp == 3,
                "a replayed startup counts without resetting running work, restart=" + restart);
            File.WriteAllText(eventsFile, SourceEvent("SessionStart", sid, "codex", "next", t + 1));
            pet.DrainEvents();
            AssertCase(current.State == "idle" && current.PromptTs == 0 && !current.PromptAt.HasValue &&
                current.TurnStartTs == t + 1, "a genuinely new SessionStart still resets the work boundary");
            string unkeyed = Json.S.Serialize(new { ev = "SessionStart", sid, app = "codex", source = "startup", ts = t + 2 });
            File.WriteAllLines(eventsFile, new[] { unkeyed, SourceEvent("UserPromptSubmit", sid, "codex", "", t + 2) });
            pet.DrainEvents();
            File.WriteAllText(eventsFile, unkeyed);
            pet.DrainEvents();
            AssertCase(current.State == "running" && current.PromptTs == t + 2 && current.PromptAt.HasValue &&
                current.CurrentTurnHash == "" && pet.stats.Sessions == 4 && pet.stats.Prompts == 2 && pet.stats.Xp == 6,
                "same-time startup redelivery also leaves an unkeyed submission active");
        }

        void CheckTurnAliasLimit(string root)
        {
            const string sid = "old-split", turn = "private-split";
            string hash = TurnDigest("claude", sid, turn), alias = TurnDigest("codex", sid, turn);
            string slot = HashTurn("@claude", sid, "");
            var split = new Stats { TurnStates = new Dictionary<string, TurnCheckpoint> {
                { hash, new TurnCheckpoint { App = "claude", TurnHash = hash, AliasApp = "codex", AliasHash = alias,
                    DefaultHash = HashTurn("", sid, turn), PromptTs = 2, StartTs = 2, StateTs = 4, Closed = true } },
                { slot, new TurnCheckpoint { App = "claude", TurnHash = hash, StartTs = 5, StateTs = 5 } }
            } };
            AssertCase(Json.Save(statsFile, split), "seed a legacy duplicate start slot and closed historical record");
            var next = RestartPipeline(root);
            var saved = next.stats.TurnStates[slot];
            AssertCase(next.stats.TurnStates.Count == 1 && saved.Closed && saved.PromptTs == 2 && saved.StateTs == 5 &&
                next.turnAliases[alias] == slot && saved.AliasApp == "codex", "load merges closure, timestamp and alias into the source slot");
            File.WriteAllText(eventsFile, SourceEvent("Stop", sid, "codex", turn, at - 30000));
            next.DrainEvents();
            AssertCase(next.stats.Completes == 0 && next.sessions.Count == 0, "an alias can find a closed foreign source slot");
            for (int i = 0; i < MaxTurnStates; ++i)
            {
                string id = "alias-bound-" + i;
                string key = TurnDigest("claude", id, turn);
                next.StoreTurnState(key, new TurnCheckpoint { App = "claude", TurnHash = key, StateTs = i + 10,
                    AliasApp = "codex", AliasHash = TurnDigest("codex", id, turn), DefaultHash = HashTurn("", id, turn) });
            }
            AssertCase(next.turnAliases.Count == MaxTurnStates && next.turnDefaults.Count == MaxTurnStates &&
                !next.turnAliases.ContainsKey(alias) && !next.turnDefaults.ContainsKey(HashTurn("", sid, turn)) &&
                !next.stats.TurnStates.ContainsKey(slot), "eviction drops exactly the oldest alias and slot");
            next.AssertTurnIndex("bounded alias index and recency list agree after eviction");
            next.MarkStatsDirty();
            next.SaveStats();
            next.isClosed = true;
            var last = RestartPipeline(root);
            AssertCase(last.turnAliases.Count == MaxTurnStates && last.turnDefaults.Count == MaxTurnStates && !File.ReadAllText(statsFile).Contains(turn),
                "rebuild the full in-memory alias index using digests only");
            string oldest = last.turnRecency.First.Value;
            string dropped = last.stats.TurnStates[oldest].AliasHash;
            last.RemoveTurnState(oldest, last.stats.TurnStates[oldest]);
            AssertCase(!last.turnAliases.ContainsKey(dropped), "explicit removal drops the matching index entry");
            last.AssertTurnIndex("restored alias index agrees with the remaining checkpoints");
        }

        void CheckConsecutivePrompts(string root, bool switchSource, bool restart)
        {
            const string sid = "consecutive", a = "private-first-A", b = "private-second-B";
            string app = switchSource ? "claude" : "codex", last = switchSource ? "private-X" : "private-C";
            long t = at - 30000;
            string first = SourceEvent("UserPromptSubmit", sid, "codex", a, t);
            string second = SourceEvent("UserPromptSubmit", sid, "codex", b, t + 1);
            string third = SourceEvent("UserPromptSubmit", sid, app, last, t + 2);
            string keyA = TurnDigest("codex", sid, a), keyB = TurnDigest("codex", sid, b);
            string savedB = switchSource ? HashTurn("@codex", sid, "") : keyB;
            File.WriteAllLines(eventsFile, new[] { first, second, third });
            DrainEvents();
            AssertCase(stats.Prompts == 3 && stats.Xp == 9 && stats.RecentTurns.Count == 0 &&
                stats.TurnStates[keyA].PromptTs == t && !stats.TurnStates[keyA].Closed &&
                stats.TurnStates[savedB].TurnHash == keyB && !stats.TurnStates[savedB].Closed,
                "consecutive submissions retain open A and B without settling either");
            var pet = this;
            if (restart)
            {
                SaveStats();
                isClosed = true;
                pet = RestartPipeline(root);
            }
            long before = pet.statsMutationSeq;
            File.WriteAllLines(eventsFile, new[] { first, second, third, SourceEvent("UserPromptSubmit", sid, " Codex ", a, t + 3) });
            pet.DrainEvents();
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 3 && pet.stats.Xp == 9 &&
                (!restart || pet.sessions.Count == 0), "original and retimestamped prompts cannot score or revive a session");
            string stopA = SourceEvent("Stop", sid, "codex", a, t + 4);
            File.WriteAllText(eventsFile, stopA);
            pet.DrainEvents();
            var active = pet.sessions[sid];
            AssertCase(pet.stats.Completes == 1 && pet.stats.Xp == 19 && pet.stats.TurnStates[keyA].Closed &&
                pet.stats.RecentTurns.Contains(keyA) && !pet.stats.TurnStates[savedB].Closed &&
                active.CurrentTurnHash == TurnDigest(app, sid, last) && active.PromptAt.HasValue &&
                active.PromptTs == t + 2 && active.StateTs == t + 2 && !active.TurnClosed,
                "late A settles alone while B and " + last + " remain open");
            File.WriteAllLines(eventsFile, new[] {
                stopA, SourceEvent("Stop", sid, "codex", switchSource ? "" : b, t + 5),
                SourceEvent("Stop", sid, app, last, t + 6), SourceEvent("StopFailure", sid, "codex", b, t + 7)
            });
            pet.DrainEvents();
            pet.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(disk.Prompts == 3 && disk.Completes == 3 && disk.Xp == 39 && disk.Failures == 0 &&
                disk.ByAppCompletes["codex"] == (switchSource ? 2 : 3) && (!switchSource || disk.ByAppCompletes["claude"] == 1) &&
                disk.TurnStates[savedB].Closed && disk.TurnStates[TurnDigest("", sid, "")].Closed &&
                disk.RecentTurns.Count == 3 && !File.ReadAllText(statsFile).Contains("private-"),
                "all three prompts and completions count exactly once, restart=" + restart);
        }

        void CheckUnkeyedOverwrite(string root)
        {
            const string sid = "overwrite", a = "private-overwritten-A", b = "private-overwritten-B";
            long t = at - 30000;
            string first = SourceEvent("UserPromptSubmit", sid, "codex", a, t - 1);
            string second = SourceEvent("UserPromptSubmit", sid, "codex", b, t + 2);
            File.WriteAllLines(eventsFile, new[] {
                first, Json.S.Serialize(new { ev = "SessionStart", source = "startup", sid, app = "codex", turn = a, ts = t }),
                SourceEvent("SessionStart", sid, "codex", b, t + 1),
                SourceEvent("SessionStart", sid, "codex", "", t + 1), second,
                SourceEvent("UserPromptSubmit", sid, "codex", "", t + 3)
            });
            DrainEvents();
            File.WriteAllLines(eventsFile, new[] { first, second, SourceEvent("Stop", sid, "codex", "", t + 4) });
            DrainEvents();
            SaveStats();
            isClosed = true;
            var next = RestartPipeline(root);
            AssertCase(next.stats.Sessions == 1 && next.stats.Prompts == 3 && next.stats.Completes == 1 && next.stats.Xp == 19 &&
                !next.stats.TurnStates[TurnDigest("codex", sid, a)].Closed &&
                !next.stats.TurnStates[TurnDigest("codex", sid, b)].Closed,
                "SessionStart and an unkeyed prompt preserve the two displaced submissions");
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("TaskCanceled", sid, "codex", a, t + 5), SourceEvent("StopFailure", sid, "codex", b, t + 6),
                SourceEvent("Stop", sid, "codex", a, t + 7), SourceEvent("Stop", sid, "codex", b, t + 8)
            });
            next.DrainEvents();
            next.UpdateChip();
            var main = next.stats.TurnStates[TurnDigest("", sid, "")];
            AssertCase(next.stats.Completes == 1 && next.stats.Failures == 1 && next.stats.Xp == 19 &&
                next.stats.TurnStates[TurnDigest("codex", sid, a)].Closed && next.stats.TurnStates[TurnDigest("codex", sid, b)].Closed &&
                main.Closed && main.TurnHash == "" && main.StateTs == t + 4 && next.sessions.Count == 0 && next.lastChipCount == 0,
                "late terminals settle behind a closed unkeyed turn without restoring a visible session");

            // 迟到的启动先占来源槽，首次提交接管主轮。同来源推进后再切换，旧启动不能盖掉 C 的提交时间。
            const string c = "private-promoted-C";
            string third = SourceEvent("UserPromptSubmit", sid, "codex", c, t + 9);
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("SessionStart", sid, "codex", c, t + 2), third,
                SourceEvent("UserPromptSubmit", sid, "codex", "", t + 10),
                SourceEvent("SessionStart", sid, "claude", "", t + 11)
            });
            next.DrainEvents();
            long before = next.statsMutationSeq;
            File.WriteAllText(eventsFile, third);
            next.DrainEvents();
            AssertCase(next.statsMutationSeq == before && next.stats.Prompts == 5 && next.stats.Xp == 25 &&
                next.stats.TurnStates[TurnDigest("codex", sid, c)].PromptTs == t + 9 &&
                next.turnRecency.Count == next.stats.TurnStates.Count, "a promoted source start cannot overwrite submitted C");
        }

        void CheckUnkeyedHistory(string root, string terminal, bool restart)
        {
            const string sid = "unkeyed-history", b = "private-history-B", c = "private-slot-C", fresh = "private-new";
            string key = TurnDigest("codex", sid, b), slot = HashTurn("@codex", sid, ""), main = TurnDigest("", sid, "");
            long t = at - 30000;
            // 单独投递 X，避免批内排序把 B、C 提前到 X 之前。
            File.WriteAllText(eventsFile, SourceEvent("UserPromptSubmit", sid, "claude", "X", t + 8));
            DrainEvents();
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("UserPromptSubmit", sid, "codex", b, t + 2),
                SourceEvent("UserPromptSubmit", sid, "codex", c, t + 5),
                SourceEvent("UserPromptSubmit", sid, "codex", "", t + 9)
            });
            DrainEvents();
            var pet = this;
            if (restart)
            {
                SaveStats();
                isClosed = true;
                pet = RestartPipeline(root);
            }
            AssertCase(pet.stats.Prompts == 4 && pet.stats.Xp == 12 && !pet.stats.TurnStates[key].Closed &&
                pet.stats.TurnStates[slot].TurnHash == TurnDigest("codex", sid, c) && pet.stats.TurnStates[main].TurnHash == "",
                "B is historical, C owns the source slot and the new main turn has no id");
            string late = Json.S.Serialize(new { ev = terminal, sid, app = "codex", turn = b, ts = t + 10, cwd = "old", tp = "old" });
            File.WriteAllText(eventsFile, late);
            pet.DrainEvents();
            int done = terminal == "Stop" ? 1 : 0, failures = terminal == "StopFailure" ? 1 : 0;
            var active = pet.sessions[sid];
            AssertCase(pet.stats.Completes == done && pet.stats.Failures == failures && pet.stats.Xp == 12 + 10 * done &&
                pet.stats.TurnStates[key].Closed && pet.stats.TurnStates[key].StateTs == t + 10 &&
                pet.stats.RecentTurns.Contains(key) && !pet.stats.TurnStates[slot].Closed &&
                !active.TurnClosed && active.CurrentTurnHash == "" && active.PromptAt.HasValue && active.PromptTs == t + 9 &&
                active.StateTs == t + 9 && active.Project == "" && active.Transcript == "",
                terminal + " closes B only, without binding B or changing the current work");
            long before = pet.statsMutationSeq;
            File.WriteAllLines(eventsFile, new[] { late, SourceEvent("Stop", sid, "codex", b, t + 10) });
            pet.DrainEvents();
            AssertCase(pet.statsMutationSeq == before && !active.TurnClosed, "recent B redelivery leaves the main turn open");
            File.WriteAllText(eventsFile, SourceEvent("Stop", sid, "codex", "", t + 11));
            pet.DrainEvents();
            AssertCase(active.TurnClosed && active.CurrentTurnHash == "" && active.StateTs == t + 11 &&
                pet.stats.Prompts == 4 && pet.stats.Completes == done + 1 && pet.stats.ByAppCompletes["codex"] == done + 1 &&
                pet.stats.Failures == failures && pet.stats.Xp == 22 + 10 * done,
                "the real unkeyed stop earns its own completion and XP after " + terminal);

            // 淘汰近期指纹后，已关闭的 B 和仍开放的来源槽 C 也不能绑定到下一轮。
            for (int i = 0; i < 256; ++i) pet.RememberRecentTurn(TurnDigest("codex", "fill-" + i, b));
            File.WriteAllText(eventsFile, SourceEvent("UserPromptSubmit", sid, "codex", "", t + 12));
            pet.DrainEvents();
            if (restart)
            {
                pet.SaveStats();
                pet.isClosed = true;
                pet = RestartPipeline(root);
            }
            before = pet.statsMutationSeq;
            File.WriteAllText(eventsFile, SourceEvent("Stop", sid, "codex", b, t + 13));
            pet.DrainEvents();
            AssertCase(!pet.stats.RecentTurns.Contains(key) && pet.statsMutationSeq == before,
                "closed history rejects B after recent digest eviction");
            File.WriteAllText(eventsFile, SourceEvent("Stop", sid, restart ? "" : "codex", c, t + 14));
            pet.DrainEvents();
            AssertCase(pet.stats.TurnStates[slot].Closed && pet.stats.Completes == done + 2 &&
                pet.stats.RecentTurns.Contains(TurnDigest("codex", sid, c)) && !pet.stats.RecentTurns.Contains(HashTurn("", sid, c)) &&
                !pet.sessions[sid].TurnClosed && pet.sessions[sid].CurrentTurnHash == "" && pet.sessions[sid].StateTs == t + 12,
                "an exact source-slot hit closes only C");
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("Stop", sid, "codex", fresh, t + 15), SourceEvent("Stop", sid, "codex", "", t + 16)
            });
            pet.DrainEvents();
            pet.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            AssertCase(disk.TurnStates[main].Closed && disk.TurnStates[main].TurnHash == TurnDigest("codex", sid, fresh) &&
                disk.TurnStates[main].StateTs == t + 15 && disk.Prompts == 5 && disk.Completes == done + 3 &&
                disk.Failures == failures && disk.Xp == 45 + 10 * done && disk.RecentTurns.Count == 256 &&
                disk.TurnStates.Count <= MaxTurnStates && !File.ReadAllText(statsFile).Contains("private-"),
                "a genuinely new id binds and closes the unkeyed main turn once, restart=" + restart);
        }

        void CheckLateDisplacedTurn(string root, bool restart, bool example)
        {
            const string a = "private-older-A", b = "private-open-B";
            long t = (long)(Program.Today.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            var terminals = new[] { "Stop", "StopFailure", "TaskCanceled" };
            var starts = new List<string>();
            var late = new List<string>();
            var finish = new List<string>();
            var replay = new List<string>();
            var owners = new Dictionary<string, string>();
            int oldDone = 0, oldFailures = 0, newDone = 0, newFailures = 0;
            foreach (string owner in new[] { "claude", "codex" })
            foreach (string oldEnd in terminals)
            foreach (string newEnd in terminals)
            foreach (string supplied in new[] { "", b })
            {
                if (example && (owner != "claude" || oldEnd != "Stop" || newEnd != "Stop" || supplied.Length > 0)) continue;
                string sid = "late-pair-" + owners.Count;
                string current = owner == "claude" ? "codex" : "claude";
                owners.Add(sid, owner);
                starts.Add(SourceEvent("UserPromptSubmit", sid, owner, a, t));
                starts.Add(SourceEvent("UserPromptSubmit", sid, owner, b, t + 1));
                starts.Add(SourceEvent("UserPromptSubmit", sid, current, b, t + 2));
                starts.Add(SourceEvent("Stop", sid, current, "", t + 3));
                string row = Json.S.Serialize(new { ev = oldEnd, sid, app = owner, turn = a, ts = t + 4, cwd = "old", tp = "old" });
                late.Add(row);
                finish.Add(SourceEvent(newEnd, sid, owner, supplied, t + 5));
                replay.Add(row);
                replay.Add(SourceEvent(newEnd, sid, owner, "", t + 5));
                replay.Add(SourceEvent("Stop", sid, owner, "", t + 6));
                replay.Add(SourceEvent("StopFailure", sid, owner, b, t + 7));
                if (oldEnd == "Stop") ++oldDone;
                if (oldEnd == "StopFailure") ++oldFailures;
                if (newEnd == "Stop") ++newDone;
                if (newEnd == "StopFailure") ++newFailures;
            }
            File.WriteAllLines(eventsFile, starts);
            DrainEvents();
            File.WriteAllLines(eventsFile, late);
            DrainEvents();
            int count = owners.Count, prompts = 3 * count, done = count + oldDone;
            AssertCase(stats.Prompts == prompts && stats.Completes == done && stats.Failures == oldFailures &&
                stats.Xp == prompts * Growth.XpPrompt + done * Growth.XpComplete, "late A settles independently of both B turns");
            foreach (var pair in owners)
            {
                var main = sessions[pair.Key];
                string active = pair.Value == "claude" ? "codex" : "claude";
                var saved = stats.TurnStates[HashTurn("@" + pair.Value, pair.Key, "")];
                AssertCase(main.TurnClosed && main.App == active && main.TurnApp == active && main.StateTs == t + 3 &&
                    main.CurrentTurnHash == TurnDigest(active, pair.Key, b) && main.Project == "" && main.Transcript == "" &&
                    !saved.Closed && saved.PromptTs == t + 1 && saved.TurnHash == TurnDigest(pair.Value, pair.Key, b) &&
                    stats.RecentTurns.Contains(TurnDigest(pair.Value, pair.Key, a)), pair.Key + " preserves closed main and open B");
            }
            var pet = this;
            if (restart)
            {
                SaveStats();
                isClosed = true;
                pet = RestartPipeline(root);
                AssertCase(!File.ReadAllText(statsFile).Contains("private-"), "no plaintext A or B in the restart snapshot");
            }
            File.WriteAllLines(eventsFile, finish);
            pet.DrainEvents();
            done += newDone;
            if (example)
                AssertCase(pet.stats.Prompts == 3 && pet.stats.Completes == 3 && pet.stats.Xp == 39 &&
                    pet.stats.ByAppCompletes["claude"] == 2 && pet.stats.ByAppCompletes["codex"] == 1,
                    "Claude A/B plus Codex B each receive one prompt and one completion reward");
            foreach (var pair in owners)
                AssertCase(pet.stats.TurnStates[HashTurn("@" + pair.Value, pair.Key, "")].Closed &&
                    pet.stats.RecentTurns.Contains(TurnDigest(pair.Value, pair.Key, b)), pair.Key + " settles B with or without turn");
            long before = pet.statsMutationSeq;
            File.WriteAllLines(eventsFile, replay);
            pet.DrainEvents();
            int claudeDone = example ? 2 : done / 2, codexDone = done - claudeDone;
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == prompts && pet.stats.TodayPrompts == prompts &&
                pet.stats.Completes == done && pet.stats.TodayCompletes == done && pet.stats.Failures == oldFailures + newFailures &&
                pet.stats.Xp == prompts * Growth.XpPrompt + done * Growth.XpComplete &&
                pet.stats.ByAppCompletes["claude"] == claudeDone && pet.stats.ByAppCompletes["codex"] == codexDone &&
                pet.stats.TodayByAppCompletes["claude"] == claudeDone && pet.stats.TodayByAppCompletes["codex"] == codexDone,
                "late A and both B terminals settle exactly once in either source order, restart=" + restart);
        }

        void CheckLateAfterBothClosed(string root)
        {
            long t = at - 30000;
            var starts = new List<string>();
            var late = new List<string>();
            foreach (string sid in new[] { "switched-back", "still-displaced" })
            {
                starts.Add(SourceEvent("UserPromptSubmit", sid, "codex", "A", t));
                starts.Add(SourceEvent("UserPromptSubmit", sid, "codex", "B", t + 1));
                starts.Add(SourceEvent("UserPromptSubmit", sid, "claude", "B", t + 2));
                starts.Add(SourceEvent("Stop", sid, "claude", "", t + 3));
                starts.Add(SourceEvent("Stop", sid, "codex", sid == "switched-back" ? "B" : "", t + 4));
                late.Add(SourceEvent("StopFailure", sid, "codex", "A", t + 5));
                late.Add(SourceEvent("Stop", sid, "codex", "", t + 6));
            }
            File.WriteAllLines(eventsFile, starts);
            DrainEvents();
            SaveStats();
            isClosed = true;
            var next = RestartPipeline(root);
            next.UpdateChip();
            AssertCase(next.sessions.Count == 0 && next.lastChipCount == 0, "no active sessions on restart after both sources closed");
            File.WriteAllLines(eventsFile, late);
            next.DrainEvents();
            next.UpdateChip();
            AssertCase(next.sessions.Count == 0 && next.lastChipCount == 0, "independent late settlements cannot revive closed UI sessions");
            foreach (string sid in new[] { "switched-back", "still-displaced" })
            {
                var main = next.stats.TurnStates[TurnDigest("", sid, "")];
                var prior = next.stats.TurnStates[HashTurn("@codex", sid, "")];
                bool switched = sid == "switched-back";
                AssertCase(main.Closed && main.TurnHash == TurnDigest(switched ? "codex" : "claude", sid, "B") &&
                    main.StateTs == t + (switched ? 4 : 3) && prior.Closed && prior.PromptTs == t + 1 &&
                    prior.TurnHash == TurnDigest("codex", sid, "B") && next.stats.RecentTurns.Contains(TurnDigest("codex", sid, "A")),
                    sid + " preserves both closed B checkpoints when A arrives last");
            }
            AssertCase(next.stats.Prompts == 6 && next.stats.Completes == 4 && next.stats.Failures == 2 &&
                next.stats.Xp == 6 * Growth.XpPrompt + 4 * Growth.XpComplete, "late failures count without reopening either B");
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("Stop", "switched-back", "codex", "older", t + 7),
                SourceEvent("TaskCanceled", "still-displaced", "codex", "older", t + 7)
            });
            next.DrainEvents();
            next.UpdateChip();
            AssertCase(next.sessions.Count == 0 && next.lastChipCount == 0 && next.stats.Completes == 5 &&
                next.stats.RecentTurns.Contains(TurnDigest("codex", "still-displaced", "older")),
                "settling an older completion or cancellation also leaves the chip empty");
            File.WriteAllText(eventsFile, SourceEvent("UserPromptSubmit", "switched-back", "codex", "new", t + 8));
            next.DrainEvents();
            next.UpdateChip();
            AssertCase(next.sessions.Count == 1 && next.lastChipCount == 1 && !next.sessions["switched-back"].TurnClosed,
                "a genuine new submission still creates a visible session");
        }

        void CheckOutOfOrderPrompt(string root, bool restart)
        {
            const string sid = "out-of-order", turn = "private-late-B";
            long t = (long)(Program.Today.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            string slot = HashTurn("@claude", sid, ""), main = TurnDigest("", sid, "");
            string submit = Json.S.Serialize(new { ev = "UserPromptSubmit", sid, app = "claude", turn, ts = t + 2, cwd = "old", tp = "old" });
            string stop = SourceEvent("Stop", sid, "claude", "", t + 4);
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("UserPromptSubmit", sid, "claude", "A", t),
                SourceEvent("Stop", sid, "claude", "A", t + 1),
                SourceEvent("UserPromptSubmit", sid, "codex", "X", t + 3)
            });
            DrainEvents();
            var active = sessions[sid];
            AssertCase(stats.TurnStates[slot].Closed && stats.TurnStates[slot].TurnHash == TurnDigest("claude", sid, "A"),
                "Claude A is closed before the delayed submission");
            File.WriteAllText(eventsFile, submit);
            DrainEvents();
            var saved = stats.TurnStates[slot];
            AssertCase(saved.ExplicitApp && saved.App == "claude" && !saved.Closed && saved.TurnHash == TurnDigest("claude", sid, turn) &&
                saved.StartTs == t + 2 && saved.StateTs == t + 2 && saved.PromptTs == t + 2 &&
                sessions[sid] == active && active.App == "codex" && active.CurrentTurn == "X" && !active.TurnClosed &&
                active.PromptTs == t + 3 && active.StateTs == t + 3 && active.Project == "" && active.Transcript == "",
                "Claude B advances only its own checkpoint and leaves Codex X intact");
            var pet = this;
            if (restart)
            {
                SaveStats();
                isClosed = true;
                pet = RestartPipeline(root);
                AssertCase(!File.ReadAllText(statsFile).Contains(turn), "the delayed prompt persists only as a digest");
            }
            long before = pet.statsMutationSeq;
            File.WriteAllText(eventsFile, submit);
            pet.DrainEvents();
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 3 && pet.stats.TodayPrompts == 3 &&
                pet.stats.Completes == 1 && pet.stats.Xp == 19, "redelivered B awards no prompt XP, restart=" + restart);
            File.WriteAllText(eventsFile, stop);
            pet.DrainEvents();
            AssertCase(pet.stats.Prompts == 3 && pet.stats.Completes == 2 && pet.stats.TodayCompletes == 2 &&
                pet.stats.ByAppCompletes["claude"] == 2 && pet.stats.TodayByAppCompletes["claude"] == 2 &&
                pet.stats.Failures == 0 && pet.stats.Xp == 29 && pet.stats.TurnStates[slot].Closed &&
                pet.stats.RecentTurns.Contains(TurnDigest("claude", sid, turn)) && !pet.stats.TurnStates[main].Closed &&
                pet.stats.TurnStates[main].TurnHash == TurnDigest("codex", sid, "X") && pet.stats.TurnStates[main].StateTs == t + 3,
                "turnless Claude stop completes B exactly once without closing Codex X");
            if (restart)
            {
                pet.SaveStats();
                pet.isClosed = true;
                pet = RestartPipeline(root);
            }
            before = pet.statsMutationSeq;
            File.WriteAllLines(eventsFile, new[] { stop, SourceEvent("UserPromptSubmit", sid, "claude", "A", t) });
            pet.DrainEvents();
            AssertCase(pet.statsMutationSeq == before && pet.stats.Prompts == 3 && pet.stats.Completes == 2 &&
                pet.stats.Xp == 29, "neither a repeated turnless stop nor the already settled A prompt can be billed again");
            for (int i = 0; i < 256; ++i) pet.RememberRecentTurn(TurnDigest("codex", "fill-" + i, turn));
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("UserPromptSubmit", sid, "claude", "A", t),
                SourceEvent("Stop", sid, "claude", "A", t + 1), submit, stop
            });
            pet.DrainEvents();
            AssertCase(pet.statsMutationSeq == before && pet.stats.Xp == 29 && pet.stats.RecentTurns.Count == 256,
                "closed A and B remain deduplicated when unrelated completions evict their recent digests");
        }

        void CheckOlderSourceStart(string root)
        {
            // C 的提交时间或关闭时间比 B 新。另两组从空检查点及仅 SessionStart 的检查点接收 B。
            long t = at - 30000;
            string[] ids = { "open-C", "closed-C", "absent", "start-only" };
            var starts = new List<string> {
                SourceEvent("UserPromptSubmit", "open-C", "codex", "C", t + 5),
                SourceEvent("UserPromptSubmit", "closed-C", "codex", "C", t + 1),
                SourceEvent("StopFailure", "closed-C", "codex", "C", t + 5)
            };
            var prompts = new List<string>();
            foreach (string sid in ids)
            {
                starts.Add(SourceEvent("UserPromptSubmit", sid, "claude", "X", t + 8));
                prompts.Add(SourceEvent("UserPromptSubmit", sid, "codex", "B", t + 2));
            }
            File.WriteAllLines(eventsFile, starts);
            DrainEvents();
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("SessionStart", "start-only", "codex", "B", t + 1),
                SourceEvent("SessionStart", "open-C", "codex", "B", t + 1)
            });
            DrainEvents();
            var session = stats.TurnStates[HashTurn("@codex", "start-only", "")];
            AssertCase(!session.Closed && session.ExplicitApp && session.PromptTs == 0 && session.StartTs == t + 1 &&
                session.TurnHash == TurnDigest("codex", "start-only", "B"), "a late SessionStart does not count as a submission");
            File.WriteAllLines(eventsFile, prompts);
            DrainEvents();
            foreach (string sid in ids)
            {
                var prior = stats.TurnStates[HashTurn("@codex", sid, "")];
                bool newer = sid == "open-C" || sid == "closed-C";
                AssertCase(prior.TurnHash == TurnDigest("codex", sid, newer ? "C" : "B") && prior.Closed == (sid == "closed-C") &&
                    prior.StateTs == t + (newer ? 5 : 2) && prior.PromptTs == t + (sid == "open-C" ? 5 : sid == "closed-C" ? 1 : 2) &&
                    !stats.RecentTurns.Contains(TurnDigest("codex", sid, "B")) && sessions[sid].CurrentTurn == "X",
                    sid + " retains the newest source state without prematurely settling B");
            }
            // B 先建立来源检查点，随后同样迟到的 C 接管；再投 B 也不能重复计分。
            string later = SourceEvent("UserPromptSubmit", "absent", "codex", "C", t + 5);
            File.WriteAllText(eventsFile, later);
            DrainEvents();
            prompts.Add(later);
            AssertCase(stats.TurnStates[HashTurn("@codex", "absent", "")].TurnHash == TurnDigest("codex", "absent", "C"),
                "the newer delayed C takes the source slot from B");
            SaveStats();
            isClosed = true;
            var next = RestartPipeline(root);
            long before = next.statsMutationSeq;
            File.WriteAllLines(eventsFile, prompts);
            next.DrainEvents();
            AssertCase(next.statsMutationSeq == before && next.stats.Prompts == 11 && next.stats.Xp == 33 &&
                next.sessions.Count == 0, "each late submission counts once across a restart even behind a newer C");
            var endings = new List<string> {
                SourceEvent("Stop", "open-C", "codex", "B", t + 9),
                SourceEvent("Stop", "closed-C", "codex", "B", t + 9),
                SourceEvent("Stop", "absent", "codex", "B", t + 9)
            };
            foreach (string sid in ids) endings.Add(SourceEvent("Stop", sid, "codex", "", t + 10));
            File.WriteAllLines(eventsFile, endings);
            next.DrainEvents();
            AssertCase(next.stats.Completes == 6 && next.stats.ByAppCompletes["codex"] == 6 && next.stats.Failures == 1 &&
                next.stats.Xp == 93 && ids.All(sid => next.stats.RecentTurns.Contains(TurnDigest("codex", sid, "B"))) &&
                next.stats.TurnStates[HashTurn("@codex", "closed-C", "")].StateTs == t + 5,
                "explicit B completions leave unkeyed stops for open turns only");
            before = next.statsMutationSeq;
            File.WriteAllLines(eventsFile, prompts.Concat(endings));
            next.DrainEvents();
            AssertCase(next.statsMutationSeq == before && next.stats.Xp == 93 && next.stats.TurnStates.Count <= MaxTurnStates,
                "the source and historical checkpoints both reject settled redeliveries");
        }

        void CheckDisplacedPrompt(string root, bool reverse)
        {
            const string sid = "repeated-prompt", turn = "private-prompt-T";
            string owner = reverse ? "codex" : "claude", current = reverse ? "claude" : "codex";
            long t = (long)(Program.Today.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            string first = SourceEvent("UserPromptSubmit", sid, owner, turn, t);
            string second = SourceEvent("UserPromptSubmit", sid, current, turn, t + 1);
            File.WriteAllLines(eventsFile, new[] { first, second });
            DrainEvents();
            Action<PetWindow, string> redeliver = (pet, label) =>
            {
                long before = pet.statsMutationSeq, xp = pet.stats.Xp;
                File.WriteAllLines(eventsFile, new[] { first, second,
                    SourceEvent("UserPromptSubmit", sid, " " + owner.ToUpperInvariant() + " ", turn, t + 9) });
                pet.DrainEvents();
                AssertCase(before == pet.statsMutationSeq && pet.stats.Prompts == 2 && pet.stats.TodayPrompts == 2 &&
                    pet.stats.Xp == xp && !File.Exists(eventsFile), label + " rejects both original and retimestamped prompts");
            };
            redeliver(this, "open");
            AssertCase(sessions[sid].App == current && sessions[sid].StateTs == t + 1 &&
                stats.Xp == 2 * Growth.XpPrompt, "duplicate " + owner + " prompt cannot displace " + current);
            SaveStats();
            isClosed = true;
            var next = RestartPipeline(root);
            redeliver(next, "restored open");
            AssertCase(!next.sessions.ContainsKey(sid), "duplicates do not recreate the session");
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("Stop", sid, owner, "", t + 2), SourceEvent("Stop", sid, current, "", t + 3)
            });
            next.DrainEvents();
            for (int i = 0; i < 256; ++i) next.RememberRecentTurn(TurnDigest("codex", "other-" + i, turn));
            next.MarkStatsDirty();
            redeliver(next, "closed after eviction");
            next.SaveStats();
            next.isClosed = true;
            var last = RestartPipeline(root);
            AssertCase(last.stats.Completes == 2 && !last.stats.RecentTurns.Contains(TurnDigest("claude", sid, turn)) &&
                !last.stats.RecentTurns.Contains(TurnDigest("codex", sid, turn)), "only the closed checkpoints identify the submissions");
            redeliver(last, "restored closed after eviction");
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("UserPromptSubmit", sid, owner, "new-turn", t + 10),
                SourceEvent("UserPromptSubmit", sid, owner, "", t + 11),
                SourceEvent("SessionStart", sid, current, "start-only", t + 12),
                SourceEvent("UserPromptSubmit", sid, owner, "", t + 13),
                SourceEvent("UserPromptSubmit", sid, current, "start-only", t + 14)
            });
            last.DrainEvents();
            AssertCase(last.stats.Prompts == 6 && last.stats.TodayPrompts == 6 && last.sessions[sid].PromptTs == t + 14 &&
                last.stats.Xp == 6 * Growth.XpPrompt + 2 * Growth.XpComplete, "new, unkeyed and first post-start prompts still score");
        }

        void CheckTerminalRedelivery(string root)
        {
            const string turn = "private-redelivery-turn";
            long t = (long)(Program.Today.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            var terminals = new[] { "Stop", "StopFailure", "TaskCanceled" };
            var first = new List<string>();
            var last = new List<string>();
            var replay = new List<string>();
            var displaced = new Dictionary<string, string>();
            int claudeDone = 0, codexDone = 0, failures = 0;
            // 同一 sid/turn 下，穷举两种完成顺序、两端的三种结束事件和四种 turn 有无组合。
            foreach (bool codexFirst in new[] { true, false })
            foreach (string codexEnd in terminals)
            foreach (string claudeEnd in terminals)
            foreach (string codexTurn in new[] { "", turn })
            foreach (string claudeTurn in new[] { turn, "" })
            {
                string sid = "delivery-" + last.Count;
                first.Add(SourceEvent("UserPromptSubmit", sid, "claude", turn, t));
                first.Add(SourceEvent("UserPromptSubmit", sid, "codex", turn, t + 1));
                string codexRow = SourceEvent(codexEnd, sid, "codex", codexTurn, t + (codexFirst ? 2 : 3));
                string claudeRow = SourceEvent(claudeEnd, sid, "claude", claudeTurn, t + (codexFirst ? 3 : 2));
                first.Add(codexFirst ? codexRow : claudeRow);
                last.Add(codexFirst ? claudeRow : codexRow);
                displaced.Add(sid, codexFirst && claudeTurn.Length > 0 ? "codex" : "claude");
                if (claudeEnd == "Stop") ++claudeDone;
                if (codexEnd == "Stop") ++codexDone;
                if (claudeEnd == "StopFailure") ++failures;
                if (codexEnd == "StopFailure") ++failures;
                replay.Add(codexRow);
                replay.Add(claudeRow);
                // 取消本身不加计数，再投成功/失败可检出未真正关闭的回合。
                foreach (string app in new[] { "codex", "claude" })
                {
                    replay.Add(SourceEvent("Stop", sid, app, "", t + 4));
                    replay.Add(SourceEvent("StopFailure", sid, app, turn, t + 5));
                }
            }
            int prompts = 2 * last.Count, done = claudeDone + codexDone;
            Action<Stats, string> checkTotals = (value, label) =>
            {
                AssertCase(value.Prompts == prompts && value.Completes == done && value.TodayCompletes == done &&
                    value.Failures == failures && value.Xp == prompts * Growth.XpPrompt + done * Growth.XpComplete &&
                    value.ByAppCompletes["codex"] == codexDone && value.TodayByAppCompletes["codex"] == codexDone &&
                    value.ByAppCompletes["claude"] == claudeDone && value.TodayByAppCompletes["claude"] == claudeDone,
                    label + " counts each source and awards completion XP exactly once");
            };
            File.WriteAllLines(eventsFile, first);
            DrainEvents();
            File.WriteAllLines(eventsFile, last);
            DrainEvents();
            checkTotals(stats, "both orders");
            foreach (var pair in displaced)
            {
                var state = stats.TurnStates[HashTurn("@" + pair.Value, pair.Key, "")];
                var active = sessions[pair.Key];
                AssertCase(state.ExplicitApp && state.Closed && state.TurnHash == TurnDigest(pair.Value, pair.Key, turn) &&
                    state.StartTs == (pair.Value == "codex" ? t + 1 : t) && active.TurnClosed &&
                    active.TurnApp != pair.Value && active.TurnStartTs == (pair.Value == "codex" ? t : t + 1),
                    pair.Key + " retains the closed " + pair.Value + " checkpoint and each source's start time");
            }
            long before = statsMutationSeq;
            File.WriteAllLines(eventsFile, replay);
            DrainEvents();
            checkTotals(stats, "later batch");
            AssertCase(before == statsMutationSeq, "even duplicate cancellations are rejected before updating state");
            SaveStats();
            isClosed = true;
            var next = RestartPipeline(root);
            checkTotals(next.stats, "saved after both terminals");
            AssertCase(next.stats.TurnStates.Count <= MaxTurnStates && next.stats.RecentTurns.Count == prompts &&
                next.stats.RecentTurns.Count <= 256 && !File.ReadAllText(statsFile).Contains(turn),
                "bounded checkpoints store only source-specific digests");
            File.WriteAllLines(eventsFile, replay);
            next.DrainEvents();
            checkTotals(next.stats, "redelivery after restart");
            AssertCase(next.sessions.Count == 0 && !File.Exists(eventsFile), "replay cannot recreate completed sessions");

            // 将两端的近期指纹全部挤出，单凭磁盘中恢复的来源检查点也必须拒绝重投。
            for (int i = 0; i < 256; ++i) next.RememberRecentTurn(TurnDigest("codex", "fill-" + i, turn));
            AssertCase(next.stats.RecentTurns.Count == 256 && !next.stats.RecentTurns.Contains(TurnDigest("codex", "delivery-0", turn)),
                "recent digest list is capped independently of the source checkpoints");
            File.WriteAllLines(eventsFile, replay);
            next.DrainEvents();
            checkTotals(next.stats, "redelivery after recent digests expire");
            AssertCase(next.sessions.Count == 0, "both closed checkpoints survive digest eviction");

            // 已关闭的来源切回后可以正常开始新轮。旧无 turn 回调早于新轮提交，不能抢先结算。
            const string resumed = "delivery-0";
            File.WriteAllText(eventsFile, SourceEvent("UserPromptSubmit", resumed, "codex", "private-next", t + 6));
            next.DrainEvents();
            File.WriteAllText(eventsFile, replay[0]);
            next.DrainEvents();
            AssertCase(!next.sessions[resumed].TurnClosed && next.stats.Completes == done, "old unkeyed stop leaves new work active");
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("Stop", resumed, "codex", "", t + 7),
                SourceEvent("SessionStart", resumed, "claude", "", t + 8),
                SourceEvent("Stop", resumed, "claude", "", t + 9),
                SourceEvent("Stop", resumed, "codex", "", t + 10)
            });
            next.DrainEvents();
            AssertCase(next.stats.Prompts == prompts + 1 && next.stats.Completes == done + 2 &&
                next.stats.ByAppCompletes["codex"] == codexDone + 1 && next.stats.ByAppCompletes["claude"] == claudeDone + 1 &&
                next.stats.Xp == (prompts + 1) * Growth.XpPrompt + (done + 2) * Growth.XpComplete,
                "a new prompt and a fresh session each reopen their own source once");
        }

        void CheckUnkeyedSources(string root)
        {
            long t = at - 30000;
            const string sid = "no-turn-on-submit", other = "unkeyed-closed";
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("UserPromptSubmit", sid, "claude", "", t),
                SourceEvent("SessionStart", sid, "codex", "", t + 1),
                SourceEvent("TaskCanceled", sid, "claude", "private-cancel", t + 2),
                SourceEvent("Stop", sid, "codex", "", t + 3),
                SourceEvent("UserPromptSubmit", other, "claude", "", t),
                SourceEvent("UserPromptSubmit", other, "codex", "", t + 1),
                SourceEvent("StopFailure", other, "codex", "", t + 2),
                SourceEvent("Stop", other, "claude", "private-success", t + 3)
            });
            DrainEvents();
            SaveStats();
            isClosed = true;
            var next = RestartPipeline(root);
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("Stop", sid, "claude", "", t + 4),
                SourceEvent("StopFailure", other, "codex", "", t + 4)
            });
            next.DrainEvents();
            AssertCase(next.stats.Prompts == 3 && next.stats.Completes == 2 && next.stats.Failures == 1 &&
                next.stats.ByAppCompletes["claude"] == 1 && next.stats.ByAppCompletes["codex"] == 1 &&
                next.stats.Xp == 3 * Growth.XpPrompt + 2 * Growth.XpComplete && next.sessions.Count == 0 &&
                !File.ReadAllText(statsFile).Contains("private-"), "unkeyed submissions stay closed in both orders");
        }

        void CheckSourceSessionEnd()
        {
            long t = at - 30000;
            const string turn = "private-active";
            foreach (string activeTurn in new[] { turn, "" })
            {
                string sid = activeTurn.Length > 0 ? "active-keyed" : "active-unkeyed";
                File.WriteAllLines(eventsFile, new[] {
                    SourceEvent("UserPromptSubmit", sid, "codex", turn, t),
                    SourceEvent("UserPromptSubmit", sid, "claude", activeTurn, t + 1)
                });
                DrainEvents();
                var active = sessions[sid];
                var last = active.Last;
                foreach (string endTurn in new[] { "", turn })
                {
                    File.WriteAllText(eventsFile, SourceEvent("SessionEnd", sid, " Codex ", endTurn, t + 2));
                    DrainEvents();
                    AssertCase(sessions.ContainsKey(sid) && sessions[sid] == active && active.State == "running" &&
                        active.App == "claude" && active.TurnApp == "claude" && !active.TurnClosed &&
                        active.Last == last && active.StateTs == t + 1 && active.PromptAt.HasValue &&
                        !endedSessions.ContainsKey(sid), "foreign SessionEnd preserves " + sid + " with turn " + endTurn);
                }
                File.WriteAllText(eventsFile, SourceEvent("SessionEnd", sid, "claude", "", t + 3));
                DrainEvents();
                AssertCase(!sessions.ContainsKey(sid) && endedSessions.ContainsKey(sid), "same-source SessionEnd closes " + sid);
                var endedAt = endedSessions[sid];
                File.WriteAllText(eventsFile, SourceEvent("SessionEnd", sid, "codex", "", t + 4));
                DrainEvents();
                AssertCase(!sessions.ContainsKey(sid) && endedSessions[sid] == endedAt, "late end leaves a closed session alone");
            }
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("UserPromptSubmit", "legacy-end", "codex", turn, t),
                SourceEvent("SessionEnd", "legacy-end", "", "", t + 1),
                SourceEvent("SessionEnd", "no-active-session", "codex", "", t + 2)
            });
            DrainEvents();
            AssertCase(sessions.Count == 0 && endedSessions.ContainsKey("legacy-end") && endedSessions.ContainsKey("no-active-session"),
                "legacy end and end without a current session still suppress late callbacks");
        }

        void CheckLegacyTurnSources(string root)
        {
            long t = at - 30000;
            // 旧档只存了显示用 App，没有 ExplicitApp 和 turn 指纹。
            var saved = new Dictionary<string, object>();
            foreach (string sid in new[] { "old-closed", "old-open", "old-end" })
                saved.Add(TurnDigest("", sid, ""), new { App = "claude", TurnHash = "", Closed = sid == "old-closed",
                    StateTs = t, StartTs = t, PromptTs = t });
            var recent = Enumerable.Range(0, 257).Select(i => TurnDigest("claude", "old-" + i, "T")).ToArray();
            File.WriteAllText(statsFile, Json.S.Serialize(new { TurnStates = saved, RecentTurns = recent }));
            var next = RestartPipeline(root);
            AssertCase(next.stats.RecentTurns.SequenceEqual(recent.Skip(1)), "keep the newest 256 legacy digests on load");
            File.WriteAllLines(eventsFile, new[] {
                SourceEvent("Stop", "old-closed", "codex", "", t + 1),
                SourceEvent("Stop", "old-open", "codex", "", t + 1),
                SourceEvent("Stop", "old-open", "codex", "", t + 2),
                SourceEvent("SessionEnd", "old-end", "codex", "", t + 1)
            });
            next.DrainEvents();
            AssertCase(next.stats.Completes == 1 && next.stats.ByAppCompletes["codex"] == 1 &&
                next.stats.Xp == Growth.XpComplete && !next.sessions.ContainsKey("old-closed") &&
                next.sessions["old-open"].TurnClosed && next.endedSessions.ContainsKey("old-end"),
                "a legacy display app alone never establishes an explicit source conflict");
        }

        void CheckLargeLegacyTurn(string root)
        {
            const string prefix = "{\"ev\":\"PostToolUse\",\"sid\":\"s\",\"turn\":\"A\",\"ts\":2,\"reason\":\"";
            string large = prefix + new string('x', 2097100 - prefix.Length - 2) + "\"}";
            string small = "{\"ev\":\"PostToolUse\",\"sid\":\"s\",\"ts\":1}";
            AssertCase(large.Length == 2097100, "exact legacy serializer boundary fixture");
            File.WriteAllText(processingFile, large + "\n" + small + "\n");
            asyncCtx = true;
            PollEvents();
            AssertCase(eventWorker.Wait(8000), "the real external sort completes before UI dispatch");
            string[] rows = File.ReadAllLines(processingFile);
            AssertCase(rows.Length == 2 && rows[0] == small && rows[1].Length > 2097152 &&
                !rows[1].Contains("\"turn\"") && Json.Str(Json.Parse(rows[1]), "turnV1") ==
                TurnFingerprints.Encode("s", "A", "") && Directory.GetFiles(root, "ev.*").Length == 0,
                "the installed sorted row exceeds the default serializer limit and contains only the wire turn");
            // Keep the verified file in place across shutdown, after both events have been committed.
            using (var held = File.OpenRead(processingFile))
            {
                DrainEvents();
                var disk = Json.Load<Stats>(statsFile);
                AssertCase(stats.Tools == 2 && disk.Tools == 2 && disk.Xp == 2 * Growth.XpTool &&
                    disk.EventCursor.FileId == EventFileId(held) && disk.EventCursor.Offset == held.Length &&
                    disk.EventCursor.Fingerprint == EventFingerprint(held, held.Length, null),
                    "polling commits both rows and the normalized prefix without stalling");
                isClosed = true;
                CloseEventPipeline();
            }
            var next = RestartPipeline(root);
            next.DrainEvents();
            AssertCase(next.stats.Tools == 2 && next.stats.Xp == 2 * Growth.XpTool &&
                !File.Exists(processingFile) && !next.EventRecoveryBusy(), "restart retires the prefix without charging it again");

            // Exercise a serialization failure independently of JSON length and a
            // following good row with the same guarded conversion used by tail recovery.
            var parser = new System.Web.Script.Serialization.JavaScriptSerializer { RecursionLimit = 1 };
            string bad = TestEvent(1, "PostToolUse");
            AssertCase(SortWireLine(parser, Json.Parse(bad), bad) == null, "failed conversion never returns plaintext");
            parser.RecursionLimit = 100;
            string good = SortWireLine(parser, Json.Parse(bad), bad);
            AssertCase(good == WireTestEvent(1, "PostToolUse"), "a row failure does not poison the next conversion");
        }

        void CheckLegacyLineBoundary(string mode)
        {
            const string app = "custom-domain-123456", turn = "private-boundary";
            const string prefix = "{\"ev\":\"PostToolUse\",\"sid\":\"s\",\"app\":\"" + app +
                "\",\"turn\":\"" + turn + "\",\"ts\":1,\"detail\":\"";
            const string suffix = "\"}";
            int budget = MaxEventLineBytes - 256 + (mode == "over" ? 1 : 0);
            int padding = budget - Encoding.UTF8.GetByteCount(prefix + suffix);
            string detail = mode == "html" ? new string('<', MaxEventLineBytes / 6 + 1) :
                new string('界', padding / 3) + new string('x', padding % 3);
            string legacy = prefix + detail + suffix;
            string next = WireTestEvent(2, "PostToolUse", "next");
            var parser = new System.Web.Script.Serialization.JavaScriptSerializer();
            if (mode == "html")
                AssertCase(Encoding.UTF8.GetByteCount(legacy) < MaxLegacyLineBytes &&
                    (parser.Serialize("<").Length - 2) * detail.Length > MaxEventLineBytes,
                    "compact legacy input fits but HTML escaping alone exceeds the serializer budget");
            else
                AssertCase(Encoding.UTF8.GetByteCount(legacy) == budget && legacy.Length < MaxLegacyLineBytes,
                    mode + " measures the UTF-8 byte boundary independently of character count");

            // Exercise the same scanner, parser and guarded wire conversion without
            // writing a plaintext turn or scheduling a worker for the large inputs.
            int seen = 0;
            using (var input = new MemoryStream(Encoding.UTF8.GetBytes(legacy + "\n" + next + "\n")))
            {
                foreach (string line in EventLines(input, input.Length))
                {
                    var row = ParseEventLine(parser, line);
                    if (++seen == 1 && mode == "over")
                    {
                        AssertCase(row == null, "one extra byte rejects just the oversized legacy row");
                        continue;
                    }
                    AssertCase(row != null, mode + " accepts the expected input row");
                    string wire = SortWireLine(parser, row, line);
                    if (seen == 2)
                    {
                        AssertCase(wire == next, mode + " leaves the following normalized row intact");
                        continue;
                    }
                    AssertCase(wire != null && Encoding.UTF8.GetByteCount(wire) <= MaxEventLineBytes &&
                        !wire.Contains("\"turn\"") && !wire.Contains(turn), mode + " returns only bounded, private wire data");
                    var restored = ParseEventLine(parser, wire);
                    AssertCase(restored != null && Json.Str(restored, "detail") == detail &&
                        Json.Str(restored, "turnV1") == TurnFingerprints.Encode("s", turn, app) &&
                        (mode == "html" ? wire.IndexOf('<') >= 0 : Encoding.UTF8.GetByteCount(wire) > MaxLegacyLineBytes),
                        mode + " fits the expanded fingerprint or recovers via compact JSON without losing detail");
                }
            }
            AssertCase(seen == 2, mode + " scans both complete physical lines");
        }

        void CheckGlobalEventOrder(string root)
        {
            AssertCase(root.Length >= 130, "cross-segment sort uses a long data directory");
            string oldId = Guid.NewGuid().ToString("N");
            string oldRun = processingFile + ".run." + oldId + ".0";
            string oldOutput = processingFile + "." + oldId + ".sorted";
            File.WriteAllText(oldRun, TestEvent(0, "PostToolUse"));
            File.WriteAllText(oldOutput, TestEvent(0, "PostToolUse"));
            foreach (string suffix in new[] { ".r0", ".ri", ".s", ".meta" })
                File.WriteAllText(System.IO.Path.Combine(root, "ev.1234abcd" + suffix), TestEvent(0, "PostToolUse"));
            long t = at - 30000;
            string pad = Json.S.Serialize(new { ev = "PermissionRequest", ts = t });
            string token = TurnFingerprints.Encode("order", "private-order", "codex");
            using (var output = File.CreateText(eventsFile))
            {
                output.WriteLine(Json.S.Serialize(new { ev = "Stop", sid = "order", ts = t }));
                for (int i = 1; i < MaxEventRows - 1; ++i) output.WriteLine(pad);
                output.WriteLine(Json.S.Serialize(new { ev = "Stop", sid = "order", app = "codex", turnV1 = token, ts = t + 2 }));
                output.Write(SourceEvent("UserPromptSubmit", "order", "codex", "private-order", t + 1));
            }
            var first = ReadEventBatch();
            AssertCase(first != null && first.More && first.Rows.Count == MaxEventRows &&
                first.Rows[0].Time == t && first.Rows[MaxEventRows - 1].Time == t + 1 &&
                Json.Str(first.Rows[MaxEventRows - 1].Data, "ev") == "UserPromptSubmit",
                "row 4097 precedes row 4096 after bounded stable sort");
            AssertCase(!File.Exists(oldRun) && !File.Exists(oldOutput) && Directory.GetFiles(root, "ev.*").Length == 0 &&
                Directory.GetFiles(root, "*.run.*").Length == 0 &&
                Directory.GetFiles(root, "*.sorted").Length == 0 && Directory.GetFiles(root, "*.swap.*").Length == 0,
                "abandoned and committed sort files are never replayed");
            ApplyEventSlice(first, false);
            AssertCase(FinishEventBatch(first) && stats.Completes == 1 && stats.Prompts == 1 &&
                stats.EventCursor.Offset == first.End, "commit first globally ordered segment");
            using (var installed = File.OpenRead(processingFile))
            {
                var disk = Json.Load<Stats>(statsFile).EventCursor;
                string text = File.ReadAllText(processingFile);
                AssertCase(!text.Contains("private-order") && !text.Contains("\"turn\"") &&
                    Json.Str(first.Rows[MaxEventRows - 1].Data, "turnV1") == token &&
                    disk.FileId == EventFileId(installed) && disk.Offset == first.End &&
                    disk.Fingerprint == EventFingerprint(installed, first.End, null),
                    "a committed receipt fingerprints exactly the normalized installed prefix");
            }
            isClosed = true;
            CloseEventPipeline();
            var next = RestartPipeline(root);
            next.DrainEvents();
            AssertCase(next.stats.Completes == 2 && next.stats.Prompts == 1 && next.stats.Tools == 0 &&
                next.stats.Xp == 2 * Growth.XpComplete + Growth.XpPrompt && !File.Exists(processingFile),
                "restart resumes sorted offset and settles both turns exactly once");
        }

        void CheckPrivateQueueTail()
        {
            string raw = TestEvent(1, "PostToolUse"), encoded = WireTestEvent(2, "PostToolUse");
            string token = TurnFingerprints.Encode("测试", "test-turn", "codex");
            string tokenAsRaw = Json.S.Serialize(new { sid = "测试", app = "codex", turn = token, ts = 3 });
            string input = new string('x', 1024 * 1024) + "\n" + raw + "\n" + encoded + "\r\n" +
                tokenAsRaw + "\n" + raw.Replace("\"turn\"", "\"tu\\u0072n\"") + "\n";
            foreach (string suffix in new[] { "", ".compacting" })
            {
                File.WriteAllText(eventsFile + suffix, input);
                typeof(Hook).GetMethod("TrimEvents", System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Static).Invoke(null, new object[] { eventsFile });
                string text = File.ReadAllText(eventsFile);
                var rows = File.ReadAllLines(eventsFile).Select(Json.Parse).ToArray();
                AssertCase(rows.Length == 4 && !text.Contains("test-turn") && !text.Contains("\"turn\"") &&
                    rows.All(x => !x.ContainsKey("turn")) && text.Contains(encoded + "\r\n") &&
                    Json.Str(rows[0], "turnV1") == token && Json.Str(rows[1], "turnV1") == token &&
                    Json.Str(rows[2], "turnV1") == TurnFingerprints.Encode("测试", token, "codex") &&
                    Json.Str(rows[3], "turnV1") == token && !File.Exists(eventsFile + ".compacting.tmp"),
                    "compaction normalizes raw and escaped keys and leaves existing fingerprints alone");
                File.Delete(eventsFile);
            }
            File.WriteAllText(eventsFile, new string('x', 1024 * 1024) + "\n" +
                string.Concat(Enumerable.Repeat(raw + "\n", 1000)) + encoded + "\n");
            typeof(Hook).GetMethod("TrimEvents", System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Static).Invoke(null, new object[] { eventsFile });
            string compacted = File.ReadAllText(eventsFile);
            AssertCase(new FileInfo(eventsFile).Length <= 128 * 1024 && compacted.EndsWith(encoded + "\n") &&
                !compacted.Contains("test-turn") && File.ReadAllLines(eventsFile).Length > 1 &&
                File.ReadAllLines(eventsFile).All(line => Json.Str(Json.Parse(line), "turnV1") == token),
                "growing tokens keep the newest complete records within the physical trim limit");
        }

        void CheckNormalizedSwap(string root, string mode)
        {
            string prefix = IOPath.Combine(root, "ev.aa55aa55"), backup = prefix + ".bak";
            string source = TestEvent(2, "PostToolUse") + "\n" + WireTestEvent(1, "PostToolUse") + "\n";
            string sorted = WireTestEvent(1, "PostToolUse") + "\n" + WireTestEvent(2, "PostToolUse") + "\n";
            File.WriteAllText(processingFile, source);
            using (var input = File.OpenRead(processingFile))
                ExternalEventSort(input, new System.Web.Script.Serialization.JavaScriptSerializer(), prefix + ".r", prefix + ".s");
            using (var output = CheckedFile.OpenForRemoval(prefix + ".s"))
            using (var meta = CheckedFile.OpenForUpdate(prefix + ".meta"))
                PrepareSortBackup(output, meta, ReadSortMeta(meta), backup);
            using (var meta = File.OpenRead(prefix + ".meta"))
            using (var raw = File.OpenRead(processingFile))
            using (var installed = File.OpenRead(prefix + ".s"))
            using (var copy = File.OpenRead(backup))
            {
                var fields = ReadSortMeta(meta);
                AssertCase(fields.Length == 4 && fields[1] == SortStamp(raw) && fields[2] == SortStamp(installed) &&
                    fields[3] == SortStamp(copy) && File.ReadAllText(backup) == sorted && File.ReadAllText(prefix + ".s") == sorted,
                    "pre-publication backup and output have distinct verified identities and no plaintext");
            }
            if (mode == "before") File.AppendAllText(processingFile, TestEvent(3, "PostToolUse"));
            else File.Delete(processingFile);
            if (mode == "installed" || mode == "corrupt") File.Move(prefix + ".s", processingFile);
            if (mode == "corrupt") File.WriteAllText(processingFile, sorted.Replace("PostToolUse", "PreToolUseX"));
            if (mode == "bad-backup") File.WriteAllText(backup, sorted.Replace("PostToolUse", "PreToolUseX"));
            var next = RestartPipeline(root);
            next.LoadReplayFiles();
            AssertCase(!File.Exists(backup) && !File.Exists(prefix + ".meta") &&
                File.ReadAllText(processingFile) == (mode == "before" ? source + TestEvent(3, "PostToolUse") : sorted),
                "recover before deletion, between publications, after install or after equal-length corruption");
            next.DrainEvents();
            next.SaveStats();
            AssertCase(next.stats.Tools == (mode == "before" ? 3 : 2) && !File.Exists(processingFile),
                "a recovered normalized transaction accounts for every event once");
        }

        void CheckSortInstall(string root)
        {
            string first = TestEvent(1, "PostToolUse", "first"), last = TestEvent(2, "PostToolUse", "last");
            string original = last + "\n" + first + "\n";
            string expected = WireTestEvent(1, "PostToolUse", "first") + "\n" + WireTestEvent(2, "PostToolUse", "last") + "\n";
            string wrong = expected.Replace("first", "wrong");
            for (int i = 0; i < 3; ++i)
            {
                string prefix = System.IO.Path.Combine(root, "ev.1234567" + i);
                string output = prefix + ".s", backup = prefix + ".bak";
                File.WriteAllText(processingFile, original);
                string stamp;
                using (var input = File.OpenRead(processingFile))
                {
                    stamp = SortStamp(input);
                    ExternalEventSort(input, new System.Web.Script.Serialization.JavaScriptSerializer(), prefix + ".r", output);
                }
                AssertCase(File.ReadAllText(output) == expected && File.Exists(prefix + ".meta"),
                    "short sidecar records sorted output before install");
                if (i == 0)
                {
                    File.Move(output, prefix + ".old");
                    File.WriteAllText(output, wrong); // 写入句柄关闭后被换件
                }
                File.Replace(output, processingFile, backup, true);
                if (i == 1) File.WriteAllText(processingFile, wrong); // 崩溃后同一文件等长改写
                if (i == 0) FinishEventSwap(backup);
                else RestartPipeline(root).LoadReplayFiles();
                if (i < 2)
                {
                    using (var restored = File.OpenRead(processingFile))
                        AssertCase(SortStamp(restored) == stamp && File.ReadAllText(prefix + ".bad") == wrong,
                            "wrong installation quarantined and exact original restored before consumption");
                }
                else AssertCase(File.ReadAllText(processingFile) == expected && !File.Exists(backup) &&
                    !File.Exists(prefix + ".meta"), "restart retires a verified backup after successful installation");
            }
            DrainEvents();
            AssertCase(stats.Tools == 2 && stats.Xp == 2 * Growth.XpTool && sessions["测试"].Project == "last",
                "only verified rows consumed from deep data directory");
        }

        // 在指定的一次真实读操作前注入故障，避免并发测试依赖调度或 Sleep。
        sealed class PipelineProbe : FileStream
        {
            public Action BeforeRead;
            public long Minimum, BytesRead;
            public PipelineProbe(string path) : base(path, FileMode.Open, FileAccess.Read, FileShare.Read) { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (Position < Minimum) throw new InvalidOperationException("previous hash blocks read again");
                if (BeforeRead != null) BeforeRead();
                int read = base.Read(buffer, offset, count);
                BytesRead += read;
                return read;
            }
        }

        void CheckSortWindow(string root, bool append)
        {
            string prefix = System.IO.Path.Combine(root, "ev.0123abcd");
            string first = TestEvent(1, "PostToolUse", "first"), last = TestEvent(2, "PostToolUse", "last");
            string extra = TestEvent(3, "PostToolUse", "extra") + "\n";
            File.WriteAllText(processingFile, last + "\n" + first + "\n");
            using (var file = File.OpenRead(processingFile))
                ExternalEventSort(file, new System.Web.Script.Serialization.JavaScriptSerializer(), prefix + ".r", prefix + ".s");
            if (append) File.AppendAllText(processingFile, extra);
            else
            {
                File.Move(processingFile, prefix + ".old");
                File.WriteAllText(processingFile, extra);
            }
            File.Replace(prefix + ".s", processingFile, prefix + ".bak", true);
            var next = RestartPipeline(root);
            next.LoadReplayFiles();
            AssertCase(next.replayFiles.Count == (append ? 1 : 2) && next.replayFiles.Peek().Path == processingFile &&
                !File.Exists(prefix + ".bak") &&
                File.ReadAllText(processingFile) == (append ? last + "\n" + first + "\n" + extra :
                    WireTestEvent(1, "PostToolUse", "first") + "\n" + WireTestEvent(2, "PostToolUse", "last") + "\n"),
                "append restores one complete original, unrelated replacement gets its own replay");
            next.DrainEvents();
            next.SaveStats();
            var saved = Json.Load<Stats>(statsFile);
            AssertCase(saved.Tools == 3 && saved.Xp == 3 * Growth.XpTool && next.sessions["测试"].Project == "extra" &&
                !File.Exists(processingFile) && Directory.GetFiles(root, "*.retire").Length == 0,
                "sorted prefix and concurrent event are each charged exactly once");
        }

        void CheckRecoveredSwap(string root, string mode)
        {
            string prefix = System.IO.Path.Combine(root, "ev.ace01234");
            string meta = prefix + ".meta", backup = prefix + ".bak";
            string first = TestEvent(1, mode == "causal" ? "UserPromptSubmit" : "PostToolUse", "first");
            string second = TestEvent(2, "PostToolUse", "second");
            string original = second + "\n" + first + "\n";
            File.WriteAllText(processingFile, original);
            using (var input = File.OpenRead(processingFile))
                ExternalEventSort(input, new System.Web.Script.Serialization.JavaScriptSerializer(), prefix + ".r", prefix + ".s");
            AssertCase(File.ReadAllLines(meta).Length == 4, "sort transaction includes the checksum of all three fields");
            if (mode == "dual") File.AppendAllText(processingFile, TestEvent(3, "PostToolUse", "original-tail") + "\n");
            if (mode == "causal")
            {
                File.Move(processingFile, prefix + ".old");
                File.WriteAllText(processingFile, TestEvent(3, "Stop"));
            }
            File.Replace(prefix + ".s", processingFile, backup, true);
            if (mode == "after" || mode == "dual")
                File.AppendAllText(processingFile, TestEvent(4, "PostToolUse", "installed-tail") + "\n");
            if (mode == "bad-stamp")
            {
                string text = File.ReadAllText(meta);
                int bit = text.IndexOf(':', text.IndexOf(':') + 1) + 1;
                File.WriteAllText(meta, text.Substring(0, bit) + (text[bit] == 'A' ? "B" : "A") + text.Substring(bit + 1));
            }
            if (mode == "conflict") File.WriteAllText(backup, original.Replace("first", "wrong"));
            var next = RestartPipeline(root);
            next.LoadReplayFiles();
            if (mode == "after" || mode == "dual")
                AssertCase(File.ReadAllText(processingFile).Contains("installed-tail") && !File.Exists(prefix + ".bad"),
                    "verified sorted prefix accepts a post-install append");
            if (mode == "bad-stamp")
                AssertCase(File.Exists(meta + ".bad") && File.ReadAllText(backup) == original &&
                    Directory.GetFiles(root, "*.retire").Length == 0, "one changed digest character quarantines the metadata only");
            if (mode == "conflict")
                AssertCase(File.ReadAllText(backup + ".bad").Contains("wrong") && Directory.GetFiles(root, "*.retire").Length == 0,
                    "same identity with conflicting payload is never replayed as a new file");
            if (mode == "causal")
            {
                AssertCase(next.replayFiles.Count == 2 && next.replayFiles.Peek().Path == processingFile,
                    "installed prompt is ordered before the independent terminal");
                next = RestartPipeline(root); // 接管后、读取第一行前再次崩溃。
            }
            next.DrainEvents();
            next.SaveStats();
            if (mode == "causal")
                AssertCase(next.stats.Prompts == 1 && next.stats.Completes == 1 && next.stats.Tools == 1 &&
                    next.stats.Xp == Growth.XpPrompt + Growth.XpTool + Growth.XpComplete && next.sessions["测试"].TurnClosed,
                    "replacement Stop follows the installed prompt even after two restarts");
            else
            {
                int count = mode == "dual" ? 4 : mode == "after" ? 3 : 2;
                AssertCase(next.stats.Tools == count && next.stats.Xp == count * Growth.XpTool &&
                    !File.Exists(processingFile) && Directory.GetFiles(root, "*.retire").Length == 0 && !next.queueHeld,
                    mode + " consumes the verified prefix and each valid appended row exactly once");
            }
        }

        void CheckDualAppendOrder(string root, string mode)
        {
            string prefix = System.IO.Path.Combine(root, "ev.abcdef12"), backup = prefix + ".bak";
            string first = TestEvent(1, "PostToolUse"), second = TestEvent(2, "PostToolUse");
            const string sid = "dual-causal", turn = "A", app = "codex";
            long t = at - 30000;
            string prompt = Json.S.Serialize(new { ev = "UserPromptSubmit", sid, turn, app, cwd = "双端", ts = t + 3000 });
            string installed = Json.S.Serialize(new { ev = "PostToolUse", sid, turn, app, tool = "Bash", ts = t + 4000 }) + "\n" +
                Json.S.Serialize(new { ev = "Stop", sid, turn, app, ts = t + 7000 }) + "\n";
            string prefixRows = WireTestEvent(1, "PostToolUse") + "\n" + WireTestEvent(2, "PostToolUse") + "\n";
            string tailRows = prompt + "\n" + installed;
            string expected = prefixRows + tailRows.Replace("\"turn\":\"A\"",
                "\"turnV1\":\"" + TurnFingerprints.Encode(sid, turn, app) + "\"");
            LoadReplayFiles();
            File.WriteAllText(processingFile, second + "\n" + first + "\n");
            using (var input = File.OpenRead(processingFile))
                ExternalEventSort(input, new System.Web.Script.Serialization.JavaScriptSerializer(), prefix + ".r", prefix + ".s");
            File.AppendAllText(processingFile, prompt + (mode == "dual-gap" ? "" : "\n"));
            File.Replace(prefix + ".s", processingFile, backup, true);
            File.AppendAllText(processingFile, installed);
            var next = this;
            if (mode == "dual-live")
            {
                processingSource = new EventSource { Path = processingFile };
                pendingSortBackup = backup;
                CompletePendingSort();
            }
            else
            {
                if (mode == "dual-gap" || mode == "dual-published") File.Move(processingFile, prefix + ".s");
                if (mode == "dual-sealed" || mode == "dual-finished")
                {
                    File.WriteAllText(prefix + ".s", expected);
                    using (var seal = CheckedFile.OpenChecked(prefix + ".join", true))
                    using (var original = File.OpenRead(backup))
                    using (var ready = File.OpenRead(prefix + ".s"))
                    {
                        WriteSortMeta(seal, IOPath.GetFileName(processingFile) + "\n" + SortStamp(original));
                        WriteSortMeta(seal, SortStamp(ready));
                    }
                    File.Delete(processingFile);
                    if (mode == "dual-finished")
                    {
                        File.Move(prefix + ".s", processingFile);
                        string extra = WireTestEvent(8000, "PostToolUse") + "\n";
                        File.AppendAllText(processingFile, extra);
                        expected += extra;
                    }
                }
                if (mode == "dual-published")
                {
                    // Simulate a commit by the old writer, including plaintext tails and a later append.
                    expected = prefixRows + tailRows + TestEvent(8000, "PostToolUse") + "\n";
                    File.WriteAllText(processingFile, expected);
                }
                next = RestartPipeline(root);
                next.LoadReplayFiles();
                next = RestartPipeline(root); // 接管后、首条消费前再次崩溃
            }
            AssertCase(File.ReadAllText(processingFile) == expected && Directory.GetFiles(root, "ev.*").Length == 0 &&
                Directory.GetFiles(root, "*.retire").Length == 0, mode + " preserves the sorted prefix and both tails in byte order");
            next.DrainEvents();
            next.SaveStats();
            var disk = Json.Load<Stats>(statsFile);
            int tools = mode == "dual-published" || mode == "dual-finished" ? 4 : 3;
            AssertCase(disk.Prompts == 1 && disk.Completes == 1 && disk.Tools == tools &&
                disk.Xp == Growth.XpPrompt + Growth.XpComplete + tools * Growth.XpTool &&
                next.activityTasks.Count == 1 && next.activityTasks[0].Elapsed == TimeSpan.FromSeconds(4) &&
                next.activityTasks[0].Commands == 1 && next.activityTasks[0].Project == "双端" &&
                next.sessions[sid].TurnClosed && !File.Exists(processingFile) && !next.queueHeld,
                mode + " applies prompt, work and stop exactly once with a complete task summary");
        }

        void CheckReadOnlyMeta(string root)
        {
            string prefix = System.IO.Path.Combine(root, "ev.afe01234"), meta = prefix + ".meta";
            File.WriteAllText(prefix + ".bak", "preserve");
            File.WriteAllText(meta, "truncated");
            File.SetAttributes(meta, FileAttributes.ReadOnly);
            try
            {
                File.WriteAllText(AckFile(2), TestEvent(1, "PostToolUse"));
                File.WriteAllText(eventsFile, TestEvent(2, "PostToolUse"));
                // 允许读取但禁止 DELETE，确定性模拟不可重命名的目录权限，不修改宿主 ACL。
                using (File.Open(meta, FileMode.Open, FileAccess.Read, FileShare.Read)) DrainEvents();
                AssertCase(skippedSortMeta.Contains(meta) && File.ReadAllText(meta) == "truncated" &&
                    File.ReadAllText(prefix + ".bak") == "preserve" && stats.Tools == 2 && !queueHeld,
                    "permanent damage recognized without delete access; independent sources still drain");
                using (File.Open(meta, FileMode.Open, FileAccess.Read, FileShare.None)) RecoverEventSort();
                File.WriteAllText(eventsFile, TestEvent(3, "PostToolUse"));
                DrainEvents();
                AssertCase(stats.Tools == 3 && !File.Exists(eventsFile + ".hold"), "skipped metadata cannot keep renewing the lease");
            }
            finally { if (File.Exists(meta)) File.SetAttributes(meta, FileAttributes.Normal); }
        }

        void WriteProbeRows(int count, bool descending)
        {
            string pad = new string('p', 65536);
            using (var writer = File.CreateText(processingFile))
                for (int i = 0; i < count; ++i)
                    writer.WriteLine(Json.S.Serialize(new { ev = "PostToolUse", sid = "probe", pad,
                        ts = at - 30000 + (descending ? count - i : i) }));
        }

        // 仅测试程序集实现这两个分部方法。缩小分片，仍走真实的 64 路文件归并。
        int testRunRows;
        long sortHashBytes;
        Action<string, bool> inspectRun;

        sealed class CountedSha : SHA256
        {
            readonly SHA256 inner = SHA256.Create();
            readonly Action<int> count;

            internal CountedSha(Action<int> record) { count = record; }
            public override void Initialize() { inner.Initialize(); }
            protected override void HashCore(byte[] data, int offset, int size)
            {
                count(size);
                inner.TransformBlock(data, offset, size, data, offset);
            }
            protected override byte[] HashFinal()
            {
                inner.TransformFinalBlock(new byte[0], 0, 0);
                return inner.Hash;
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
        }

        partial void ConfigureSort(ref int rowLimit, ref Func<SHA256> factory)
        {
            if (testRunRows == 0) return;
            rowLimit = testRunRows;
            factory = () => new CountedSha(n => sortHashBytes += n);
        }

        partial void OnSortRun(string path, bool intermediate)
        {
            if (inspectRun != null) inspectRun(path, intermediate);
        }

        const int ProbeRuns = 72;

        void WriteMergeInput()
        {
            using (var writer = File.CreateText(processingFile))
                for (int i = 0; i < ProbeRuns; ++i)
                {
                    // 两组完全相同的记录，既检验稳定性，也检验重复记录的保留。
                    string tag = (i % (ProbeRuns / 2)).ToString("D3");
                    writer.WriteLine(TestEvent(1, "PostToolUse", tag));
                    writer.WriteLine(WireTestEvent(0, "PostToolUse", tag));
                }
        }

        void CheckMergeHashBudget(string root)
        {
            WriteMergeInput();
            long single = 0;
            foreach (int limit in new[] { 16, 2 })
            {
                string prefix = System.IO.Path.Combine(root, limit == 16 ? "ev.11111111.r" : "ev.22222222.r");
                string output = System.IO.Path.ChangeExtension(prefix, ".s");
                int initial = 0, intermediate = 0;
                testRunRows = limit;
                sortHashBytes = 0;
                inspectRun = (path, middle) =>
                {
                    if (middle) ++intermediate; else ++initial;
                    string physical = Encoding.UTF8.GetString(File.ReadAllBytes(path));
                    AssertCase(!physical.Contains("test-turn") && !physical.Contains("\"turn\"") &&
                        physical.Contains(TurnFingerprints.Encode("测试", "test-turn", "codex")),
                        "even temporary and intermediate binary runs contain only normalized turns");
                };
                using (var file = new PipelineProbe(processingFile))
                {
                    ExternalEventSort(file, new System.Web.Script.Serialization.JavaScriptSerializer(), prefix, output);
                    AssertCase(file.BytesRead == file.Length && initial == 2 * ProbeRuns / limit &&
                        intermediate == (limit == 16 ? 0 : 2), "one source scan for nine or seventy-two real runs");
                }
                int row = 0;
                foreach (string line in File.ReadLines(output))
                {
                    if (line != WireTestEvent(row / ProbeRuns, "PostToolUse", (row % (ProbeRuns / 2)).ToString("D3")))
                        throw new InvalidOperationException("unstable multi-level merge at " + row);
                    ++row;
                }
                using (var source = File.OpenRead(processingFile))
                using (var sorted = File.OpenRead(output))
                using (var meta = File.OpenRead(System.IO.Path.ChangeExtension(output, ".meta")))
                {
                    var fields = ReadSortMeta(meta);
                    long recordBytes = sorted.Length - row + 2L * sizeof(long) * row;
                    AssertCase(row == ProbeRuns * 2 && fields[1] == SortStamp(source) && fields[2] == SortStamp(sorted) &&
                        sortHashBytes == source.Length + sorted.Length + 2 * recordBytes &&
                        (single == 0 || sortHashBytes == single), "exact data hash budget is independent of merge depth");
                    single = sortHashBytes;
                }
            }
            inspectRun = null;
            testRunRows = 0;
        }

        void CheckStreamingMerge(string root)
        {
            string prefix = System.IO.Path.Combine(root, "ev.1234cdef.r");
            string output = System.IO.Path.ChangeExtension(prefix, ".s");
            const int count = 9;
            // 各卷内部递增、卷间回退，同时间戳必须保留原分卷先后。预占第十个卷名，禁止多余中间归并。
            using (var writer = File.CreateText(processingFile))
                for (int i = 0; i < count; ++i)
                    for (int j = 0; j < MaxEventRows; ++j)
                        writer.WriteLine("{\"ts\":" + j + ",\"run\":" + i + "}");
            File.WriteAllText(RunPath(prefix, count), "reserved");
            using (var file = File.OpenRead(processingFile))
                ExternalEventSort(file, new System.Web.Script.Serialization.JavaScriptSerializer(), prefix, output);
            int row = 0;
            foreach (string line in File.ReadLines(output))
            {
                if (line != "{\"ts\":" + (row / count) + ",\"run\":" + (row % count) + "}")
                    throw new InvalidOperationException("unstable merge at row " + row);
                ++row;
            }
            using (var file = File.OpenRead(output))
            using (var meta = File.OpenRead(System.IO.Path.ChangeExtension(output, ".meta")))
                AssertCase(row == count * MaxEventRows && File.ReadAllText(RunPath(prefix, count)) == "reserved" &&
                    ReadSortMeta(meta)[2] == SortStamp(file), "nine runs merge once with stable ties and a correct streamed output digest");

            using (var index = CreateRunIndex(prefix))
            {
                string path = RunPath(prefix, 0), text = new string('萤', 8192);
                WriteSortFile(path, index, null, writer =>
                {
                    AssertCase(!writer.BaseStream.CanRead, "write-only run needs no readback");
                    var bytes = Encoding.UTF8.GetBytes(text);
                    writer.Write(7L);
                    writer.Write(0L);
                    writer.Write(bytes.Length);
                    writer.Write(bytes);
                });
                using (var probe = new PipelineProbe(path))
                using (var input = new RunReader(probe, index))
                {
                    AssertCase(probe.BytesRead == 0, "opening a run verifies only identity and length");
                    input.Advance();
                    AssertCase(input.Time == 7 && probe.BytesRead < probe.Length &&
                        Encoding.UTF8.GetString(input.Rows.ReadBytes(input.Size)) == text,
                        "merge starts before the entire run is read");
                    input.Advance();
                    AssertCase(input.Size == 0 && probe.BytesRead == probe.Length, "each run byte is read exactly once");
                }
            }
            CheckMergeHashBudget(root);
        }

        void CheckRunIntegrity(string root)
        {
            WriteMergeInput();
            testRunRows = 2;
            string original;
            using (var file = File.OpenRead(processingFile)) original = SortStamp(file);
            foreach (bool middle in new[] { false, true })
            foreach (string mode in new[] { "empty", "truncate", "edit", "size", "replace", "key", "ordinal", "duplicate" })
            {
                bool injected = false, refused = false, protectedMeta = false;
                inspectRun = (path, intermediate) =>
                {
                    if (injected || middle != intermediate) return;
                    string meta = System.IO.Path.ChangeExtension(path, ".meta");
                    try { File.Move(meta, meta + ".moved"); }
                    catch (IOException) { protectedMeta = true; }
                    catch (UnauthorizedAccessException) { protectedMeta = true; }
                    using (var run = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    using (var reader = new BinaryReader(run))
                    {
                        long time = reader.ReadInt64();
                        reader.ReadInt64();
                        int size = reader.ReadInt32();
                        byte[] line = reader.ReadBytes(size);
                        if (mode == "empty") run.SetLength(0);
                        if (mode == "truncate") run.SetLength(run.Position);
                        if (mode == "edit") { run.Position -= 3; run.WriteByte((byte)'9'); }
                        if (mode == "size") { run.Position = 2 * sizeof(long); run.Write(BitConverter.GetBytes(int.MaxValue), 0, 4); }
                        if (mode == "key") { run.Position = 0; run.Write(BitConverter.GetBytes(time - 1), 0, 8); }
                        if (mode == "ordinal") { run.Position = sizeof(long); run.Write(BitConverter.GetBytes(0L), 0, 8); }
                        if (mode == "duplicate")
                        {
                            run.Position += 2 * sizeof(long);
                            AssertCase(reader.ReadInt32() == size, "equal length duplicate fixture");
                            run.Write(line, 0, size);
                        }
                    }
                    if (mode == "replace")
                    {
                        string old = System.IO.Path.Combine(root, "original.run");
                        File.Move(path, old);
                        File.Copy(old, path);
                        File.Delete(old);
                    }
                    injected = true;
                };
                using (var input = File.OpenRead(processingFile))
                {
                    try
                    {
                        SortUnorderedSource(new EventSource { Path = processingFile, FileId = EventFileId(input) },
                            input, new System.Web.Script.Serialization.JavaScriptSerializer());
                    }
                    catch (IOException) { refused = true; }
                }
                AssertCase(injected && protectedMeta && refused, (middle ? "intermediate" : "initial") + " run rejected " + mode);
                using (var file = File.OpenRead(processingFile))
                    AssertCase(SortStamp(file) == original && Directory.GetFiles(root, "ev.*").Length == 0,
                        "aborted merge releases handles and retains the exact original");
            }
            inspectRun = null;
            testRunRows = 0;
            DrainEvents();
            SaveStats();
            AssertCase(stats.Tools == 2 * ProbeRuns && stats.Xp == 2 * ProbeRuns * Growth.XpTool && !File.Exists(processingFile),
                "clean retry consumes every original tool event once");
        }

        void CheckDamagedMeta(string root)
        {
            string prefix = System.IO.Path.Combine(root, "ev.cafefeed");
            string orphan = ProducePrivateTool();
            File.Move(eventsFile, processingFile);
            using (var input = File.OpenRead(processingFile))
                ExternalEventSort(input, new System.Web.Script.Serialization.JavaScriptSerializer(), prefix + ".r", prefix + ".s");
            File.Move(processingFile, prefix + ".bak");
            string sorted = File.ReadAllText(prefix + ".s");
            AssertCase(!sorted.Contains("private-turn-1") && Json.Str(Json.Parse(sorted), "turnV1") == Json.Str(Json.Parse(orphan), "turnV1") &&
                File.ReadAllText(prefix + ".bak") == orphan && !File.ReadAllText(prefix + ".bak").Contains("private-turn-1"),
                "sort output and retained pre-publication backup contain no raw hook turn");
            File.Delete(prefix + ".s");
            File.WriteAllText(prefix + ".meta", "events.processing.jsonl\ntruncated");
            File.WriteAllText(AckFile(5), TestEvent(2, "PostToolUse"));
            File.WriteAllText(eventsFile, TestEvent(3, "PostToolUse", "new"));
            using (File.Open(prefix + ".meta", FileMode.Open, FileAccess.Read, FileShare.None))
                AssertCase(ReadEventBatch() == null && queueHeld && File.Exists(eventsFile) && File.Exists(prefix + ".meta"),
                    "metadata sharing violation keeps the source and retries with a lease");
            DrainEvents();
            SaveStats();
            AssertCase(stats.Tools == 2 && stats.Xp == 2 * Growth.XpTool && sessions["测试"].Project == "new" &&
                !queueHeld && !File.Exists(eventsFile + ".hold") && !File.Exists(AckFile(5)) && !File.Exists(eventsFile),
                "invalid metadata does not starve older receipts or the fresh queue");
            AssertCase(File.ReadAllText(prefix + ".bak") == orphan && File.Exists(prefix + ".meta.bad") &&
                !File.Exists(prefix + ".meta"), "quarantine only the damaged meta and preserve the backup");
            var next = RestartPipeline(root);
            File.WriteAllText(eventsFile, TestEvent(4, "PostToolUse"));
            next.DrainEvents();
            AssertCase(next.stats.Tools == 3 && !next.queueHeld && File.ReadAllText(prefix + ".bak") == orphan,
                "quarantined pair remains inert on subsequent restarts");
        }

        void CheckLinearReads()
        {
            WriteProbeRows(54, false);
            using (var input = new PipelineProbe(processingFile))
            {
                processingSource = new EventSource { Path = processingFile, Reader = input };
                int parts = 0;
                for (;;)
                {
                    var batch = ReadEventBatch();
                    AssertCase(batch != null, "ordered read never seeks back into verified full blocks");
                    ++parts;
                    if (batch.More)
                    {
                        AssertCase(batch.Source.Reader == input && batch.Source.HashedBytes > input.Minimum,
                            "same protected reader advances its complete hash blocks");
                        input.Minimum = batch.Source.HashedBytes;
                    }
                    else AssertCase(!input.CanRead && batch.Source.Reader == null, "release before final range is applied");
                    ApplyEventSlice(batch, false);
                    AssertCase(FinishEventBatch(batch), "finish linear read segment");
                    if (!batch.More) break;
                }
                SaveStats();
                DrainEvents();
                AssertCase(parts >= 4 && stats.Tools == 54 && !queueHeld && !File.Exists(processingFile),
                    "all ranges processed once and retired without a lingering read lock");
            }
            WriteProbeRows(17, false);
            using (var interrupted = new PipelineProbe(processingFile))
            {
                processingSource = new EventSource { Path = processingFile, Reader = interrupted };
                var first = ReadEventBatch();
                ApplyEventSlice(first, false);
                AssertCase(first.More && FinishEventBatch(first), "first range committed before I/O fault");
                interrupted.BeforeRead = () => { throw new IOException("interrupted range"); };
                AssertCase(ReadEventBatch() == null && !interrupted.CanRead && first.Source.Reader == null &&
                    first.Source.HashState == null, "read failure drops the lock and invalidates the cache");
            }
            DrainEvents();
            SaveStats();
            AssertCase(stats.Tools == 71 && !queueHeld && !File.Exists(processingFile),
                "reopen verifies the saved prefix and consumes only the remaining range");
        }

        void CheckChangedShortPrefix()
        {
            const string initial = "{\"ev\":\"Stop\",\"sid\":\"a\",\"ts\":1}\n";
            const string updated = "{\"ev\":\"Stop\",\"sid\":\"b\",\"ts\":1}\n";
            using (var output = File.CreateText(eventsFile))
            {
                output.Write(initial);
                for (int i = 0; i < MaxEventRows; ++i) output.WriteLine("{\"ev\":\"PermissionRequest\",\"ts\":2}");
            }
            string id;
            using (var input = File.OpenRead(eventsFile)) id = EventFileId(input);
            var first = ReadEventBatch();
            AssertCase(first.More && first.End < 256 * 1024 && first.Rows.Count == MaxEventRows && first.Source.FileId == id,
                "ordered multi-part input retains file identity and a short first prefix");
            ApplyEventSlice(first, false);
            AssertCase(FinishEventBatch(first) && stats.Completes == 1, "short prefix consumed");
            long batch = stats.EventCursor.Batch;
            DateTime written = File.GetLastWriteTimeUtc(processingFile);
            bool denied = false;
            try { using (File.Open(processingFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { } }
            catch (IOException) { denied = true; }
            AssertCase(denied && first.Source.Reader != null, "in-flight read lock prevents same-file prefix edits");
            first.Source.CloseReader(); // 模拟句柄中断，重开时必须核对非整块前缀。
            using (var output = File.OpenWrite(processingFile))
            {
                var bytes = Encoding.UTF8.GetBytes(updated);
                output.Write(bytes, 0, bytes.Length);
            }
            File.SetLastWriteTimeUtc(processingFile, written);
            var changed = ReadEventBatch();
            AssertCase(changed.Start == 0 && changed.Source.Number > batch && changed.Source.FileId == id &&
                Json.Str(changed.Rows[0].Data, "sid") == "b", "unchanged timestamps cannot bypass full prefix verification");
            ApplyEventSlice(changed, false);
            AssertCase(FinishEventBatch(changed), "changed prefix committed");
            DrainEvents();
            AssertCase(stats.Completes == 2 && stats.Xp == 2 * Growth.XpComplete && sessions.ContainsKey("b") &&
                !File.Exists(processingFile), "replacement row consumed before retirement");
        }

        void CheckBlockedReceipt()
        {
            string ack = AckFile(3), hold = eventsFile + ".hold";
            File.WriteAllText(ack, TestEvent(0, "PostToolUse"));
            string queue = TestEvent(1, "PostToolUse") + "\n" + new string(' ', 1024 * 1024) + "\n";
            File.WriteAllText(eventsFile, queue);
            using (File.Open(ack, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                DrainEvents();
                AssertCase(stats.Tools == 0 && File.Exists(hold) && !File.Exists(processingFile),
                    "locked replay source protects live queue");
                using (Hook.AcquireEventLock(eventsFile + ".lock"))
                    File.WriteAllText(hold, "pid=" + queueOwnerPid + "\nexpires=1\n");
                DrainEvents();
                using (Hook.AcquireEventLock(eventsFile + ".lock"))
                {
                    AssertCase(Hook.QueueHoldOwner(eventsFile, true) == queueOwnerPid, "blocked replay renews expired lease");
                    typeof(Hook).GetMethod("TrimEvents", System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Static).Invoke(null, new object[] { eventsFile });
                }
                AssertCase(File.ReadAllText(eventsFile) == queue, "producer preserves more than 1 MiB during replay lock");
            }
            DrainEvents();
            SaveStats();
            AssertCase(stats.Tools == 2 && stats.Xp == 2 * Growth.XpTool && !File.Exists(hold) &&
                !File.Exists(ack) && !File.Exists(eventsFile), "unlock drains both sources and releases lease");
        }

        void CheckPartialReplay(string root)
        {
            asyncCtx = true;
            using (var output = File.CreateText(eventsFile))
                for (int i = 64; i > 0; --i) output.WriteLine(TestEvent(i, "PostToolUse"));
            PollEvents();
            AssertCase(eventWorker.Wait(5000), "read before partial snapshot");
            PumpPipeline();
            SaveStats();
            AssertCase(statsWriter.Wait(5000), "save first sorted slice");
            long saved = Json.Load<Stats>(statsFile).Tools;
            PumpPipeline();
            AssertCase(saved > 0 && stats.Tools > saved && stats.Tools < 64, "second slice not yet persisted");
            using (File.Open(statsFile + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                isClosed = true;
                SaveStats();
            }
            AssertCase(statsDirty && File.ReadAllLines(processingFile).Length == 64,
                "QR-006 failed closing write preserves original sorted input");
            File.AppendAllText(processingFile, TestEvent(0, "SessionStart"));
            var next = RestartPipeline(root);
            next.DrainEvents();
            AssertCase(next.stats.Tools == 64 && next.stats.Xp == 64 * Growth.XpTool && next.stats.Sessions == 1 &&
                !File.Exists(processingFile), "QR-006 skip saved sorted prefix, then consume older-timestamp tail");
        }

        internal static void CheckPipeline(string root)
        {
            foreach (string name in new[] { "acks", "order", "fallback", "locked", "locked-queued", "queued-retire",
                "identity", "dedup", "limit", "partial",
                "lease", "idle", "no-delete", "revived", "repaired", "stage", "rewards", "crash", "closing", "large", "rewrite", "retire", "handle",
                "repeat", "cross", "alias", "alias-restart", "sort", "install", "append", "replace", "runs", "streaming",
                "meta", "linear", "prefix", "blocked", "unsafe", "directory", "junction", "extreme", "post-alias", "failure-alias",
                "private-tail", "large-legacy", "normalized-before", "normalized-gap", "normalized-installed", "normalized-corrupt", "normalized-bad-backup",
                "legacy-line-exact", "legacy-line-over", "legacy-line-html",
                "receipts-fallback", "receipts-primary", "receipts-live",
                "competing-stale-cursor", "competing-stale-receipt", "competing-locked", "competing-spool",
                "competing-range", "competing-further-cursor", "competing-further-receipt",
                "competing-rows", "competing-partial", "competing-ambiguous",
                "competing-line-offset", "competing-line-limit", "competing-line-aligned", "competing-line-broken", "competing-line-gap",
                "competing-line-oversized", "competing-blank", "competing-whitespace",
                "competing-slice-exhausted", "competing-slice-remaining", "competing-slice-bad-tail", "competing-slice-past-limit",
                "conflict-missing", "conflict-missing-list", "conflict-locked", "conflict-linked",
                "conflict-junction", "conflict-replacement", "conflict-invalid",
                "conflict-canonical-replacement", "conflict-canonical-missing", "conflict-retire-replacement", "conflict-retire-missing",
                "independent-cursor", "independent-receipt", "independent-legacy", "independent-retire-cursor",
                "independent-retire-receipt", "independent-hash", "independent-offset", "independent-same-spool",
                "independent-linked", "independent-locked", "independent-reparse", "independent-unverified",
                "independent-overlap", "independent-wrong-id", "independent-retire-linked", "independent-retire-locked",
                "independent-retire-reparse", "independent-retire-unverified",
                "independent-partial", "independent-ambiguous", "independent-retire-hash", "independent-retire-same-spool",
                "compact-link", "compact-directory", "compact-junction", "compact-hardlink", "retire-slot", "retire-race",
                "late-sub", "new-post", "new-failure", "new-sub", "new-direct", "distinct-sources",
                "terminal-redelivery", "unkeyed-sources", "source-session-end", "legacy-sources",
                "displaced-late", "displaced-restart", "example-late", "example-restart", "both-closed", "displaced-prompt", "reverse-prompt",
                "late-prompt", "late-prompt-restart", "older-source-start",
                "consecutive-same", "consecutive-same-restart", "consecutive-switch", "consecutive-switch-restart", "unkeyed-overwrite",
                "history-Stop", "history-StopFailure", "history-TaskCanceled",
                "history-restart-Stop", "history-restart-StopFailure", "history-restart-TaskCanceled", "retained-replacement",
                "storage-links", "storage-recovery", "storage-reparse", "alias-limit", "alias-start",
                "pid-backup", "pid-reparse", "sync-data", "sync-app", "sync-assets", "sync-files", "sync-exe", "sync-reparse", "sync-normal",
                "sync-sprite", "sync-handoff", "sync-race", "sync-mapped", "oversize-backup", "oversize-temp", "oversize-changed",
                "slot-start-live", "slot-start-restart", "slot-start-closed", "slot-start-distinct",
                "ended-prompt", "ended-prompt-restart", "ended-unnumbered", "ended-unnumbered-restart", "wire-raw", "wire-encoded",
                "late-unnumbered", "late-unnumbered-restart",
                "on-time-restart", "on-time-live", "on-time-direct",
                "bound-prompt-live", "bound-prompt-restart", "bound-prompt-end-live", "bound-prompt-end-restart",
                "aux-writes", "legacy-pair", "legacy-triple", "duplicate-owners", "default-replay", "default-restart",
                "implicit-Stop", "implicit-StopFailure", "implicit-TaskCanceled",
                "implicit-restart-Stop", "implicit-restart-StopFailure", "implicit-restart-TaskCanceled",
                "bind-start-same", "bind-start-early", "bind-start-restart", "open-start-running", "open-start-waiting", "open-start-restart",
                "handoff-start", "handoff-start-restart", "handoff-prompt", "handoff-prompt-restart",
                "prior-Stop", "prior-StopFailure", "prior-TaskCanceled", "prior-restart-Stop", "prior-restart-StopFailure", "prior-restart-TaskCanceled",
                "callbacks-direct", "callbacks-alias", "callbacks-slot", "callbacks-restart-direct", "callbacks-restart-alias", "callbacks-restart-slot",
                "repeat-start", "repeat-start-restart",
                "linked-runtime", "linked-restart", "linked-canonical", "linked-retired", "processing-link", "retained-limit",
                "overlap-Stop", "overlap-StopFailure", "overlap-TaskCanceled", "overlap-full", "overlap-restart", "overlap-unkeyed",
                "extreme-order", "late-post", "late-failure", "after", "dual", "bad-stamp", "conflict", "causal", "readonly-meta",
                "dual-live", "dual-restart", "dual-gap", "dual-published", "dual-sealed", "dual-finished" })
            {
                string dir = System.IO.Path.Combine(root, name);
                if (name == "sort") dir = dir.PadRight(130, 'x');
                if (name == "install") dir = dir.PadRight(203, 'x');
                Directory.CreateDirectory(dir);
                try
                {
                    var test = new PetWindow(dir);
                    if (name == "acks") test.CheckStatsAcks();
                    else if (name == "private-tail") test.CheckPrivateQueueTail();
                    else if (name == "large-legacy") test.CheckLargeLegacyTurn(dir);
                    else if (name.StartsWith("legacy-line-", StringComparison.Ordinal))
                        test.CheckLegacyLineBoundary(name.Substring("legacy-line-".Length));
                    else if (name.StartsWith("normalized-", StringComparison.Ordinal)) test.CheckNormalizedSwap(dir, name.Substring("normalized-".Length));
                    else if (name == "order") test.CheckReplayOrder(dir);
                    else if (name == "fallback") test.CheckFallbackAck(dir);
                    else if (name == "receipts-fallback" || name == "receipts-primary")
                        test.CheckOversizedReceipts(dir, name == "receipts-fallback");
                    else if (name == "receipts-live") test.CheckLiveReceiptOverflow(dir);
                    else if (name == "competing-blank" || name == "competing-whitespace")
                        test.CheckCompetingBlankPrefix(dir, name == "competing-whitespace");
                    else if (name.StartsWith("competing-line-", StringComparison.Ordinal))
                        test.CheckCompetingLineBoundary(dir, name.Substring("competing-line-".Length));
                    else if (name.StartsWith("competing-slice-", StringComparison.Ordinal))
                        test.CheckCompetingSliceTail(dir, name.Substring("competing-slice-".Length));
                    else if (name.StartsWith("conflict-", StringComparison.Ordinal))
                        test.CheckRetiredConflict(dir, name.Substring("conflict-".Length));
                    else if (name.StartsWith("independent-", StringComparison.Ordinal))
                        test.CheckIndependentSnapshot(dir, name.Substring("independent-".Length));
                    else if (name.StartsWith("competing-", StringComparison.Ordinal))
                        test.CheckCompetingReceipts(dir, name.Substring("competing-".Length));
                    else if (name == "locked") test.CheckLockedPrimary(dir);
                else if (name == "locked-queued") test.CheckPrimaryRecovery(dir, true);
                else if (name == "queued-retire") test.CheckQueuedRetirement();
                    else if (name == "identity") test.CheckReplayIdentity(dir);
                    else if (name == "dedup") test.CheckDedupTail(dir);
                    else if (name == "limit") test.CheckAckLimit(dir);
                    else if (name == "lease") test.CheckQueueLease();
                    else if (name == "idle") test.CheckIdleQueue();
                    else if (name == "no-delete") test.CheckUndeletableLease();
                    else if (name == "unsafe") test.CheckUnsafeSources(dir);
                    else if (name == "processing-link") test.CheckLinkedProcessing(dir);
                    else if (name == "retained-limit") test.CheckRetainedLimit(dir);
                    else if (name == "retained-replacement") test.CheckRetainedReplacement(dir);
                    else if (name == "storage-links") test.CheckStorageLinks(dir);
                    else if (name == "storage-recovery") test.CheckLinkedRecovery(dir);
                    else if (name == "storage-reparse") test.CheckStorageReparse(dir);
                    else if (name == "pid-backup" || name == "pid-reparse") test.CheckPidProtection(dir, name == "pid-reparse");
                    else if (name.StartsWith("sync-", StringComparison.Ordinal)) test.CheckInstallProtection(dir, name.Substring("sync-".Length));
                    else if (name.StartsWith("oversize-", StringComparison.Ordinal)) test.CheckOversizedRecovery(dir, name.Substring("oversize-".Length));
                    else if (name.StartsWith("slot-start-", StringComparison.Ordinal)) test.CheckDisplacedStart(dir, name.Substring("slot-start-".Length));
                    else if (name == "ended-prompt" || name == "ended-prompt-restart") test.CheckEndedSubmission(dir, name == "ended-prompt-restart");
                    else if (name == "late-unnumbered" || name == "late-unnumbered-restart")
                        test.CheckLateUnnumbered(dir, name == "late-unnumbered-restart");
                    else if (name.StartsWith("on-time-", StringComparison.Ordinal))
                        test.CheckDisplacedUnnumbered(dir, name.Substring("on-time-".Length));
                    else if (name.StartsWith("bound-prompt-", StringComparison.Ordinal))
                        test.CheckBoundUnnumbered(dir, name.Substring("bound-prompt-".Length));
                    else if (name == "wire-raw" || name == "wire-encoded") test.CheckWireTurns(dir, name == "wire-raw");
                    else if (name == "aux-writes") test.CheckAuxiliaryWrites(dir);
                    else if (name.StartsWith("linked-", StringComparison.Ordinal))
                        test.CheckLinkedReceipt(dir, name.Substring("linked-".Length));
                    else if (name == "directory" || name == "junction") test.CheckOccupiedSlot(dir, name == "junction");
                    else if (name.StartsWith("compact-", StringComparison.Ordinal)) test.CheckUnsafeCompaction(dir, name);
                    else if (name == "retire-slot" || name == "retire-race") test.CheckRetireOccupied(dir, name == "retire-race");
                    else if (name == "extreme") test.CheckExtremeBatch(dir);
                    else if (name == "extreme-order") test.CheckExtremeReplayOrder(dir);
                    else if (name == "revived" || name == "repaired") test.CheckPrimaryChanged(dir, name == "repaired");
                    else if (name == "stage") test.CheckFailedPromotion(dir);
                    else if (name == "rewards") test.CheckPendingRewards(dir);
                    else if (name == "crash" || name == "closing") test.CheckFirstSliceRestart(dir, name == "closing");
                    else if (name == "large") test.CheckBoundedReplay(dir);
                    else if (name == "rewrite" || name == "retire") test.CheckFingerprint(dir, name == "rewrite");
                    else if (name == "handle") test.CheckRetirement(dir);
                    else if (name == "repeat") test.CheckRepeatedRestart(dir);
                    else if (name == "cross") test.CheckCrossSourceTurns(dir);
                    else if (name == "alias") test.CheckCompletedSourceAlias(dir);
                    else if (name == "alias-restart") test.CheckAliasBeforeStop(dir);
                    else if (name == "post-alias" || name == "failure-alias")
                        test.CheckCallbackAlias(dir, name == "post-alias" ? "PostToolUse" : "PostToolUseFailure");
                    else if (name == "late-post" || name == "late-failure" || name == "late-sub")
                        test.CheckLateCallbackAlias(dir, name == "late-sub" ? "SubagentStop" :
                            name == "late-post" ? "PostToolUse" : "PostToolUseFailure");
                    else if (name.StartsWith("new-", StringComparison.Ordinal))
                        test.CheckLateAfterNewTurn(dir, name == "new-sub" ? "SubagentStop" : name == "new-direct" ? "" :
                            name == "new-post" ? "PostToolUse" : "PostToolUseFailure");
                    else if (name == "distinct-sources") test.CheckDistinctSources(dir);
                    else if (name == "terminal-redelivery") test.CheckTerminalRedelivery(dir);
                    else if (name == "unkeyed-sources") test.CheckUnkeyedSources(dir);
                    else if (name == "source-session-end") test.CheckSourceSessionEnd();
                    else if (name == "ended-unnumbered" || name == "ended-unnumbered-restart")
                        test.CheckEndedUnnumbered(dir, name == "ended-unnumbered-restart");
                    else if (name == "legacy-sources") test.CheckLegacyTurnSources(dir);
                    else if (name == "displaced-late" || name == "displaced-restart" || name == "example-late" || name == "example-restart")
                        test.CheckLateDisplacedTurn(dir, name.EndsWith("-restart", StringComparison.Ordinal),
                            name.StartsWith("example-", StringComparison.Ordinal));
                    else if (name == "both-closed") test.CheckLateAfterBothClosed(dir);
                    else if (name == "late-prompt" || name == "late-prompt-restart")
                        test.CheckOutOfOrderPrompt(dir, name == "late-prompt-restart");
                    else if (name == "older-source-start") test.CheckOlderSourceStart(dir);
                    else if (name.StartsWith("consecutive-", StringComparison.Ordinal))
                        test.CheckConsecutivePrompts(dir, name.StartsWith("consecutive-switch", StringComparison.Ordinal),
                            name.EndsWith("-restart", StringComparison.Ordinal));
                    else if (name == "unkeyed-overwrite") test.CheckUnkeyedOverwrite(dir);
                    else if (name.StartsWith("history-", StringComparison.Ordinal))
                        test.CheckUnkeyedHistory(dir, name.Substring(name.LastIndexOf('-') + 1),
                            name.StartsWith("history-restart-", StringComparison.Ordinal));
                    else if (name == "alias-limit") test.CheckTurnAliasLimit(dir);
                    else if (name == "alias-start") test.CheckAliasedStart(dir);
                    else if (name == "legacy-pair" || name == "legacy-triple") test.CheckLegacySlotMerge(dir, name == "legacy-triple");
                    else if (name == "duplicate-owners") test.CheckDuplicateOwners(dir);
                    else if (name == "default-replay" || name == "default-restart") test.CheckDefaultReplay(dir, name == "default-restart");
                    else if (name.StartsWith("implicit-", StringComparison.Ordinal))
                        test.CheckImplicitHistory(dir, name.StartsWith("implicit-restart-", StringComparison.Ordinal),
                            name.Substring(name.LastIndexOf('-') + 1));
                    else if (name.StartsWith("bind-start-", StringComparison.Ordinal)) test.CheckBoundStart(dir, name.Substring("bind-start-".Length));
                    else if (name.StartsWith("open-start-", StringComparison.Ordinal)) test.CheckOpenStart(dir, name.Substring("open-start-".Length));
                    else if (name.StartsWith("handoff-", StringComparison.Ordinal))
                        test.CheckStartHandoff(dir, name.EndsWith("-restart", StringComparison.Ordinal),
                            name.StartsWith("handoff-prompt", StringComparison.Ordinal));
                    else if (name.StartsWith("prior-", StringComparison.Ordinal))
                        test.CheckHistoricalAlias(dir, name.StartsWith("prior-restart-", StringComparison.Ordinal),
                            name.Substring(name.LastIndexOf('-') + 1));
                    else if (name.StartsWith("callbacks-", StringComparison.Ordinal))
                        test.CheckHistoricalCallbacks(dir, name.StartsWith("callbacks-restart-", StringComparison.Ordinal),
                            name.Substring(name.LastIndexOf('-') + 1));
                    else if (name == "repeat-start" || name == "repeat-start-restart")
                        test.CheckRepeatedStart(dir, name == "repeat-start-restart");
                    else if (name == "displaced-prompt" || name == "reverse-prompt")
                        test.CheckDisplacedPrompt(dir, name == "reverse-prompt");
                    else if (name.StartsWith("overlap-", StringComparison.Ordinal))
                        test.CheckInterleavedSources(dir, name.Substring("overlap-".Length));
                    else if (name == "sort") test.CheckGlobalEventOrder(dir);
                    else if (name == "install") test.CheckSortInstall(dir);
                    else if (name == "append" || name == "replace") test.CheckSortWindow(dir, name == "append");
                    else if (name == "after" || name == "dual" || name == "bad-stamp" || name == "conflict" || name == "causal")
                        test.CheckRecoveredSwap(dir, name);
                    else if (name.StartsWith("dual-", StringComparison.Ordinal)) test.CheckDualAppendOrder(dir, name);
                    else if (name == "readonly-meta") test.CheckReadOnlyMeta(dir);
                    else if (name == "runs") test.CheckRunIntegrity(dir);
                    else if (name == "streaming") test.CheckStreamingMerge(dir);
                    else if (name == "meta") test.CheckDamagedMeta(dir);
                    else if (name == "linear") test.CheckLinearReads();
                    else if (name == "prefix") test.CheckChangedShortPrefix();
                    else if (name == "blocked") test.CheckBlockedReceipt();
                    else test.CheckPartialReplay(dir);
                }
                finally
                {
                    foreach (string file in Directory.GetFiles(dir)) File.Delete(file);
                    Directory.Delete(dir);
                }
            }
            var w = new PetWindow(root) { asyncCtx = true };
            w.CheckEventReader();
            w.CheckStatsWriter();
            using (var output = File.CreateText(w.eventsFile))
                for (int i = 0; i < 40; i++) output.WriteLine(w.TestEvent(100 + i));
            w.PollEvents();
            AssertCase(w.eventWorker.Wait(5000), "read before close");
            w.PumpPipeline();
            long applied = w.stats.Sessions - 74;
            AssertCase(applied > 0 && applied < 40, "close interrupts sliced apply");
            w.stats.Completes = 21;
            w.statsDirty = true;
            w.SaveStats();
            w.stats.Completes = 22;
            w.statsDirty = true;
            w.isClosed = true;
            w.SaveStats();
            w.PumpPipeline();
            var disk = Json.Load<Stats>(w.statsFile);
            AssertCase(disk.Completes == 22 && !w.statsDirty && w.statsWriter == null &&
                Json.Load<Stats>(w.statsFile + ".bak").Completes == 21, "close joins old writer and saves newest");
            int original = File.ReadAllLines(w.processingFile).Length;
            AssertCase(original == 40 && disk.EventCursor.Rows == applied && disk.EventCursor.Limit == new FileInfo(w.processingFile).Length &&
                original - disk.EventCursor.Rows == 40 - applied, "close preserves file identity and exactly the remaining range");
            var next = RestartPipeline(root);
            next.PollEvents();
            AssertCase(!next.asyncCtx && next.stats.Sessions == 114 && !File.Exists(next.processingFile), "synchronous restart exactly once");

            next.asyncCtx = true;
            next.stats.Completes = 23;
            next.statsDirty = next.isClosed = true;
            var held = File.Open(next.statsFile + ".tmp", FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            var release = new Thread(() => { Thread.Sleep(90); held.Dispose(); });
            release.Start();
            next.SaveStats();
            release.Join();
            AssertCase(!next.statsDirty && Json.Load<Stats>(next.statsFile).Completes == 23,
                "closing snapshot survives transient file lock without UI callbacks");
            Console.WriteLine("PASS pipeline " + checks + " checks");
        }
    }
}
