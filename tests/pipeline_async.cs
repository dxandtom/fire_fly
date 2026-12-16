// 与 t_release.cs 共用无图构造器。只启动本测试的 STA 入口，不创建 Application 或显示窗口。
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Threading;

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

        void CheckDeferredUsage(string root)
        {
            cfg.Bubbles = "off";
            var file = Path.Combine(root, "synthetic-token-tail.jsonl");
            string earlier = DateTime.UtcNow.AddMinutes(-1).ToString("o"), later = DateTime.UtcNow.AddSeconds(1).ToString("o");
            File.WriteAllText(file, "{\"timestamp\":\"" + earlier + "\"," + CodexReading(98000, 5000, 77000, 420, 10, 30).Substring(1)
                + "{\"timestamp\":\"" + later + "\"," + CodexReading(103000, 5300, 81000, 80, 7, 50).Substring(1));
            CompleteSample("codex", "before-midnight", file);
            AssertCase(stats.TodayTokens == null, "background scan does not mutate stats off-dispatcher");
            try
            {
                Program.TestDate = DateTime.Today.AddDays(1);
                RollDay();
                WaitPipeline(() => stats.History.Exists(x => x.Tokens != null));
                var use = stats.History.Find(x => x.Tokens != null).Tokens;
                AssertCase(use.Input == 5000 && use.Output == 300 && use.Cached == 4000 && use.Partial == 0 &&
                    stats.TodayTokens == null, "same-tail baseline and asynchronous midnight attribution");
                AssertCase(sessions["codex"].CtxTokens == 87 && statsDirty && statsUrgent, "async context and token save coexist");
            }
            finally { Program.TestDate = null; }
        }

        internal static void CheckPipeline(string root)
        {
            new PetWindow(root) { asyncCtx = true }.CheckDeferredUsage(root);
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
            int remaining = File.ReadAllLines(w.processingFile).Length;
            if (remaining != 40 - applied)
            {
                string log = System.IO.Path.Combine(root, "pet.log");
                if (File.Exists(log))
                    foreach (string line in File.ReadAllLines(log))
                        if (line.Contains("保留待处理事件失败")) Console.Error.WriteLine(line);
            }
            AssertCase(remaining == 40 - applied, "only unapplied rows survive close, applied=" + applied + ", remaining=" + remaining);
            var next = new PetWindow(root);
            next.stats.Sessions = disk.Sessions;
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
