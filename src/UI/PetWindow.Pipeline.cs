using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Threading;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace FireflyPet
{
    public partial class PetWindow
    {
        long processingConsumedOffset;
        DateTime processingCreationUtc = DateTime.MinValue;

        void ResetProcessingOffset()
        {
            processingConsumedOffset = 0;
            processingCreationUtc = DateTime.MinValue;
        }

        // Node 打开文件时允许重命名，读方要等一批完整写完才能取走，界面线程不等待锁。
        bool TryClaimEventBatch()
        {
            if (!File.Exists(eventsFile) || new FileInfo(eventsFile).Length == 0) return false;
            string gate = eventsFile + ".lock";
            try
            {
                using (new FileStream(gate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                {
                    if (!File.Exists(eventsFile) || File.Exists(processingFile)) return false;
                    File.Move(eventsFile, processingFile);
                    return true;
                }
            }
            catch (IOException)
            {
                if (File.Exists(gate) && DateTime.UtcNow - File.GetLastWriteTimeUtc(gate) > TimeSpan.FromSeconds(30))
                {
                    // 仅回收崩溃遗留且无持有者的锁。正在使用的句柄会使独占打开失败。
                    try { using (new FileStream(gate, FileMode.Open, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { } }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                return false;
            }
            catch (UnauthorizedAccessException) { return false; }
        }

        sealed class EventRow
        {
            public string Line;
            public long Time;
            public Dictionary<string, object> Data;
        }

        sealed class EventBatch
        {
            public long End;
            public List<EventRow> Rows;
            public int Next;
        }

        // 8 MiB 是单行缓冲上限。只在换行或认领时的 EOF 解码，不拆 UTF-8 字符。
        // 损坏的超长行跳到下一个 LF，后续行仍可正常处理。
        static IEnumerable<string> EventLines(Stream input, long remaining, Func<bool> cancelled = null)
        {
            const int limit = 8 * 1024 * 1024;
            var buffer = new byte[32768];
            using (var line = new MemoryStream())
            {
                bool oversized = false;
                while (remaining > 0)
                {
                    if (cancelled != null && cancelled()) yield break;
                    int count = input.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                    if (count == 0) throw new EndOfStreamException();
                    remaining -= count;
                    for (int start = 0; start < count; )
                    {
                        int lf = Array.IndexOf(buffer, (byte)10, start, count - start);
                        int size = (lf < 0 ? count : lf) - start;
                        if (line.Length + size > limit) oversized = true;
                        if (!oversized) line.Write(buffer, start, size);
                        if (lf < 0) break;
                        if (!oversized && line.Length > 0)
                            yield return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
                        oversized = false;
                        line.SetLength(0);
                        start = lf + 1;
                    }
                }
                if (!oversized && line.Length > 0)
                    yield return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
            }
        }

        EventBatch ReadEventBatch()
        {
            try
            {
                if (!File.Exists(processingFile))
                {
                    ResetProcessingOffset();
                    if (!TryClaimEventBatch()) return null;
                }
                else if (new FileInfo(processingFile).Length == 0)
                {
                    ResetProcessingOffset();
                    File.Delete(processingFile);
                    if (!TryClaimEventBatch()) return null;
                }
                var created = File.GetCreationTimeUtc(processingFile);
                var rows = new List<EventRow>();
                // JavaScriptSerializer 实例不能与 UI 正在序列化的 Json.S 共用。
                var parser = new JavaScriptSerializer();
                long end;
                using (var fs = new FileStream(processingFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    end = fs.Length;
                    if (created != processingCreationUtc || end < processingConsumedOffset)
                    {
                        processingCreationUtc = created;
                        processingConsumedOffset = 0;
                    }
                    fs.Position = processingConsumedOffset;
                    foreach (var raw in EventLines(fs, end - processingConsumedOffset, () => isClosed))
                    {
                        if (isClosed) return null;
                        string line = raw.TrimStart('\uFEFF').TrimEnd('\r');
                        if (String.IsNullOrWhiteSpace(line) || line.Length > parser.MaxJsonLength) continue;
                        Dictionary<string, object> data;
                        try { data = parser.DeserializeObject(line) as Dictionary<string, object>; }
                        catch (ArgumentException) { continue; }
                        catch (InvalidOperationException) { continue; }
                        catch (FormatException) { continue; }
                        catch (OverflowException) { continue; }
                        if (data == null) continue;
                        rows.Add(new EventRow { Line = line, Data = data, Time = Json.Num(data, "ts") });
                    }
                }
                // 同一批跨读缓冲区稳定排序。先应用完这批，才允许认领下一批。
                if (isClosed) return null;
                return new EventBatch { End = end, Rows = rows.OrderBy(r => r.Time).ToList() };
            }
            catch (IOException) { }
            catch (Exception e) { Program.Log("读取事件失败: " + e.Message); }
            return null;
        }

        bool FinishEventBatch(EventBatch batch)
        {
            try
            {
                // 只有 UI 已确认的行才能推进游标。删除和截断均失败时，下次从游标续读。
                processingConsumedOffset = batch.End;
                if (File.GetCreationTimeUtc(processingFile) != processingCreationUtc ||
                    new FileInfo(processingFile).Length != batch.End) return true;
                ClearProcessingFile();
                return processingConsumedOffset == 0;
            }
            catch (Exception e) { Program.Log("确认事件失败: " + e.Message); return false; }
        }

        // 以下调度字段只由 UI 访问。后台任务只负责文件，永不等待 Dispatcher。
        Task eventWorker;
        bool eventBusy, pollAgain;
        EventBatch applyingBatch;

        void PollEvents()
        {
            if (isClosed) return;
            if (eventBusy) { pollAgain = true; return; }
            if (!asyncCtx)
            {
                var batch = ReadEventBatch();
                if (batch == null) return;
                ApplyEventSlice(batch, false);
                FinishEventBatch(batch);
                return;
            }
            eventBusy = true;
            QueueEventRead(null);
        }

        void PostPipeline(Action action)
        {
            if (isClosed || Dispatcher.HasShutdownStarted) return;
            try { Dispatcher.BeginInvoke(DispatcherPriority.Background, action); }
            catch (InvalidOperationException) { /* Dispatcher 正在关闭 */ }
        }

        void QueueEventRead(EventBatch completed)
        {
            pollAgain = false;
            eventWorker = Task.Run(() =>
            {
                bool canRead = completed == null || FinishEventBatch(completed);
                var batch = canRead && !isClosed ? ReadEventBatch() : null;
                PostPipeline(() =>
                {
                    if (isClosed) return;
                    if (batch == null)
                    {
                        eventBusy = false;
                        if (pollAgain) PollEvents();
                        return;
                    }
                    applyingBatch = batch;
                    ApplyEventSlice(batch, true);
                });
            });
        }

        void ApplyEventSlice(EventBatch batch, bool sliced)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            int stop = sliced ? Math.Min(batch.Next + 16, batch.Rows.Count) : batch.Rows.Count;
            while (batch.Next < stop)
            {
                if (isClosed) return;
                var row = batch.Rows[batch.Next++];
                try { Apply(row.Data, row.Time, now - row.Time < 10000); }
                catch (Exception ex) { Program.Log("应用事件失败: " + ex.Message); }
                if (sliced && clock.ElapsedMilliseconds >= 4) break;
            }
            if (batch.Next < batch.Rows.Count)
            {
                PostPipeline(() => ApplyEventSlice(batch, true));
                return;
            }
            FlushDirtyStats(false);
            if (sliced)
            {
                applyingBatch = null;
                QueueEventRead(batch);
            }
        }

        void ClearProcessingFile()
        {
            try
            {
                File.Delete(processingFile);
                ResetProcessingOffset();
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException)
                {
                    try
                    {
                        using (var file = new FileStream(processingFile, FileMode.Open, FileAccess.Write, FileShare.Read))
                        {
                            if (processingConsumedOffset > 0 && (file.Length != processingConsumedOffset ||
                                File.GetCreationTimeUtc(processingFile) != processingCreationUtc)) return;
                            file.SetLength(0);
                        }
                        ResetProcessingOffset();
                        Program.Log("删除事件临时文件被占用，已截断为 0 字节防重复入账: " + ex.Message);
                    }
                    catch (Exception te)
                    {
                        Program.Log("截断事件临时文件失败: " + te.Message);
                    }
                }
                else
                {
                    Program.Log("删除事件临时文件失败: " + ex.Message);
                }
            }
        }

        // 关闭打断了 UI 分片时，只留下未应用的行。原文件保留到原子替换成功。
        void PreservePendingEvents(EventBatch batch)
        {
            if (batch.Next == batch.Rows.Count) { FinishEventBatch(batch); return; }
            if (batch.Next == 0) return;
            string temp = processingFile + ".pending";
            try
            {
                using (var source = new FileStream(processingFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    if (File.GetCreationTimeUtc(processingFile) != processingCreationUtc || source.Length < batch.End) return;
                    using (var dest = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        using (var writer = new StreamWriter(dest, new UTF8Encoding(false), 4096, true))
                            for (int i = batch.Next; i < batch.Rows.Count; ++i) writer.WriteLine(batch.Rows[i].Line);
                        source.Position = batch.End;
                        source.CopyTo(dest);
                        dest.Flush(true);
                    }
                }
                // Windows 替换前必须先释放自身的源文件句柄。
                File.Replace(temp, processingFile, null, true);
            }
            catch (Exception ex)
            {
                Program.Log("保留待处理事件失败: " + ex.Message);
                try { File.Delete(temp); } catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        void CloseEventPipeline()
        {
            // 仅等待文件任务，它们从不需要 UI 回调才能结束。
            try
            {
                if (eventWorker != null) eventWorker.Wait();
                if (applyingBatch != null)
                {
                    var batch = applyingBatch;
                    Task.Run(() => PreservePendingEvents(batch)).Wait();
                    applyingBatch = null;
                }
            }
            catch (AggregateException ex) { Program.Log("关闭事件处理失败: " + ex.GetBaseException().Message); }
            eventBusy = pollAgain = false;
        }

        // 写盘时 statsDirty 只表示拍快照之后的新修改。旧写成功不能清掉这些修改。
        Task<bool> statsWriter;
        bool statsSavePending;

        void RecordStatsResult(bool saved)
        {
            if (!saved)
            {
                statsDirty = statsUrgent = true;
                retryStatsAt = DateTime.UtcNow.AddSeconds(statsBackoff);
                statsBackoff = Math.Min(60, statsBackoff * 2);
                return;
            }
            statsBackoff = 1;
            retryStatsAt = DateTime.MinValue;
            lastStatsSave = DateTime.UtcNow;
        }

        void AcceptStatsWrite(Task<bool> write)
        {
            if (write != statsWriter) return; // Closed 可能已同步收取此结果
            bool pending = statsSavePending;
            statsSavePending = false;
            statsWriter = null;
            bool saved = false;
            try { saved = write.Result; }
            catch (AggregateException ex) { Program.Log("写入统计失败: " + ex.GetBaseException().Message); }
            RecordStatsResult(saved);
            if (saved && !isClosed) FlushDirtyStats(pending);
        }

        // 关闭后不再有定时器重试，给暂时占用的 .tmp 留出短暂、有限的恢复时间。
        static bool WriteStatsSnapshot(string path, string snapshot, bool closing)
        {
            for (int delay = 40; ; delay *= 2)
            {
                if (Json.SaveText(path, snapshot)) return true;
                if (!closing || delay > 320) return false;
                System.Threading.Thread.Sleep(delay);
            }
        }

        void SaveStats()
        {
            if (isClosed && asyncCtx)
            {
                if (statsWriter != null) AcceptStatsWrite(statsWriter);
                CloseEventPipeline();
            }
            if (!statsDirty) return;
            if (statsWriter != null)
            {
                statsSavePending = true;
                return;
            }
            try
            {
                string snapshot = Json.S.Serialize(stats);
                statsDirty = statsUrgent = false;
                if (!asyncCtx)
                {
                    RecordStatsResult(Json.SaveText(statsFile, snapshot));
                    return;
                }
                bool closing = isClosed;
                var write = statsWriter = Task.Run(() => WriteStatsSnapshot(statsFile, snapshot, closing));
                if (closing) AcceptStatsWrite(write);
                else write.ContinueWith(t => PostPipeline(() => AcceptStatsWrite(t)), TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                Program.Log("保存统计失败: " + ex.Message);
                RecordStatsResult(false);
            }
        }

        void FlushDirtyStats(bool force)
        {
            if (!statsDirty) return;
            if (!force && DateTime.UtcNow < retryStatsAt) return;
            if (force || statsUrgent || (DateTime.UtcNow - lastStatsSave).TotalSeconds >= StatsFlushSeconds)
                SaveStats();
        }

    }
}
