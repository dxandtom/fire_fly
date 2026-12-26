using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Threading;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace FireflyPet
{
    public partial class PetWindow
    {
        long processingConsumedOffset;
        DateTime processingCreationUtc = DateTime.MinValue;

        // 读任务依次处理启动时的遗留快照、原 processing 文件、生产者队列。
        // 已应用但未落盘的文件只进待清理列表，存活期间绝不重新入队。
        sealed class EventSource
        {
            public string Path, FileId, Fingerprint;
            public string Epoch = "", BatchEpoch = "";
            public long Number, Spool, StatsSeq, End;
            public bool Recovered, HasCheckpoint;
            public FileStream Reader;
            public long ReaderLength, HashedBytes;
            public byte[] HashState;

            public void CloseReader()
            {
                var file = Reader;
                Reader = null;
                ReaderLength = HashedBytes = 0;
                HashState = null;
                if (file != null) file.Dispose();
            }
        }
        EventSource processingSource;
        Queue<EventSource> replayFiles;
        const int MaxPendingAcks = 64;
        readonly Queue<EventSource> pendingAcks = new Queue<EventSource>();
        readonly Queue<EventSource> retryDeletes = new Queue<EventSource>();
        DateTime retryDeletesAt;
        int deleteBackoff = 1;
        // UI 发布游标并在同一线程序列化，读任务只在原件清理后移除。
        readonly ConcurrentDictionary<string, EventCheckpoint> eventReceipts =
            new ConcurrentDictionary<string, EventCheckpoint>(StringComparer.Ordinal);
        long lastEventNumber, lastSpool, restoreStatsSeq;
        string spoolEpoch = "", batchEpoch = "";
        EventCheckpoint restartCursor;

        void ResetProcessingOffset()
        {
            if (processingSource != null) processingSource.CloseReader();
            processingConsumedOffset = 0;
            processingCreationUtc = DateTime.MinValue;
            processingSource = null;
        }

        // 同名文件的创建时间可能被 Windows 复用。卷号和文件索引在同卷改名后不变，
        // 可以识别 stats 已替换、processing 还来不及改名/删除时的同一份文件。
        static string EventFileId(FileStream file)
        {
            return CheckedFile.Identity(file);
        }

        string AckFile(long number)
        {
            return SpoolPath("", number);
        }

        string SpoolPath(string epoch, long number)
        {
            return processingFile + ".ack." + (string.IsNullOrEmpty(epoch) ? "" : "e" + epoch + ".") +
                number.ToString(CultureInfo.InvariantCulture);
        }

        static bool PathOccupied(string path)
        {
            // 读取目录项本身，包含目录、联接和目标已不存在的符号链接。
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (UnauthorizedAccessException) { return true; }
        }

        static string FreeRetirePath(string prefix, string candidate)
        {
            while (PathOccupied(candidate))
                candidate = prefix + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".retire";
            return candidate;
        }

        static bool RegularQueueFile(string path)
        {
            var info = new FileInfo(path);
            return info.Exists && !Hook.UnsafeQueueEntry(info);
        }

        bool HasProcessingFile() { return RegularQueueFile(processingFile); }

        // 空串代表旧格式第 0 纪元。十进制纪元按位数、字典序比较，进位不受 Int64 限制。
        const long MaxRecoveredBatch = long.MaxValue / 2;
        const string AckPattern = @"\.ack\.(?:e([1-9][0-9]*)\.)?([1-9][0-9]{0,18})";

        static string NextEpoch(string epoch)
        {
            char[] digits = epoch.ToCharArray();
            for (int i = digits.Length - 1; i >= 0; --i)
            {
                if (digits[i] != '9') { ++digits[i]; return new string(digits); }
                digits[i] = '0';
            }
            return "1" + new string(digits);
        }

        static void ObservePosition(ref string epoch, ref long number, string seenEpoch, long seen)
        {
            if (seen <= 0) return;
            int compare = seenEpoch.Length.CompareTo(epoch.Length);
            if (compare == 0) compare = string.CompareOrdinal(seenEpoch, epoch);
            if (compare < 0 || (compare == 0 && seen <= number)) return;
            epoch = seenEpoch;
            number = seen;
        }

        void PrepareBatchNumber()
        {
            // 已有快照重读只推进逻辑水位，不消耗新纪元的首个物理文件名。
            if (lastSpool >= MaxRecoveredBatch || (lastEventNumber >= MaxRecoveredBatch && lastSpool != 0))
            {
                spoolEpoch = NextEpoch(spoolEpoch);
                lastSpool = 0;
            }
            if (lastEventNumber >= MaxRecoveredBatch)
            {
                batchEpoch = NextEpoch(batchEpoch);
                lastEventNumber = 0;
            }
        }

        string ReserveSpool(EventSource source)
        {
            string path;
            do
            {
                PrepareBatchNumber();
                source.Epoch = spoolEpoch;
                source.Spool = ++lastSpool;
                path = SpoolPath(source.Epoch, source.Spool);
            } while (PathOccupied(path));
            return path;
        }

        static bool PrepareReceipt(EventCheckpoint cursor)
        {
            if (cursor == null || string.IsNullOrEmpty(cursor.FileId)) return false;
            if (cursor.FileId.Length == 24) cursor.FileId = cursor.FileId.ToUpperInvariant();
            if (cursor.Batch <= 0) return false;
            if (cursor.Epoch == null || !Regex.IsMatch(cursor.Epoch, @"\A[1-9][0-9]*\z")) cursor.Epoch = "";
            if (cursor.BatchEpoch == null || !Regex.IsMatch(cursor.BatchEpoch, @"\A[1-9][0-9]*\z")) cursor.BatchEpoch = "";
            return true;
        }

        static bool SameReceiptPosition(EventCheckpoint a, EventCheckpoint b)
        {
            return a.Batch > 0 && b.Batch > 0 && a.Spool >= 0 && b.Spool >= 0 &&
                a.Epoch == b.Epoch && ReceiptSpool(a) == ReceiptSpool(b) &&
                a.Offset == b.Offset && a.Limit == b.Limit && a.Rows == b.Rows && a.Fingerprint == b.Fingerprint;
        }

        static bool AfterLineFeed(FileStream file, long position)
        {
            file.Position = position - 1;
            return file.ReadByte() == 10; // LF also terminates CRLF.
        }

        static bool ReceiptRange(FileStream file, EventCheckpoint receipt)
        {
            long length = file.Length;
            if (receipt.Offset < 0 || receipt.Offset > length) return false;
            if (receipt.Limit == 0)
            {
                // A full receipt records the consumed end. An unterminated EOF
                // can subsequently acquire its separator when a tail is appended.
                if (receipt.Offset == 0 || receipt.Offset == length || AfterLineFeed(file, receipt.Offset)) return true;
                // AfterLineFeed has just read the preceding byte.
                int next = file.ReadByte();
                return next == 10 || (next == 13 && file.ReadByte() == 10);
            }
            // The partial hash covers [0, Limit), so it cannot authenticate
            // Offset as the start of the sorted slice. Check both byte positions.
            return receipt.Limit > receipt.Offset && receipt.Limit <= length &&
                receipt.Rows > 0 && receipt.Rows < MaxEventRows &&
                (receipt.Offset == 0 || AfterLineFeed(file, receipt.Offset)) &&
                (receipt.Limit == length || AfterLineFeed(file, receipt.Limit));
        }

        // The caller obtained source.FileId from this write/delete-protected handle.
        // Only numbered paths (including numbered .retire files) constrain the spool.
        bool VerifiedReceipt(FileStream file, EventSource source, EventCheckpoint receipt)
        {
            return receipt.Batch > 0 && receipt.Spool >= 0 && receipt.FileId == source.FileId &&
                (!source.Path.StartsWith(processingFile + ".ack.", StringComparison.OrdinalIgnoreCase) ||
                 (receipt.Epoch == source.Epoch && ReceiptSpool(receipt) == source.Spool)) &&
                !string.IsNullOrEmpty(receipt.Fingerprint) && ReceiptRange(file, receipt) &&
                EventFingerprint(file, Math.Max(receipt.Offset, receipt.Limit), source) == receipt.Fingerprint;
        }

        // The prefix hash covers bytes, not the number of valid events in a
        // partially applied slice. ApplyEventSlice writes a partial receipt
        // only if the same bounded slice still contains a replayable event.
        static bool HasReceiptRows(FileStream file, EventCheckpoint receipt)
        {
            if (receipt.Limit == 0) return true;
            file.Position = receipt.Offset;
            var parser = new JavaScriptSerializer();
            // Rows counts parsed events. Only blank lines may be skipped in
            // the claimed prefix, never a malformed or oversized record.
            int count = 0, chars = 0;
            foreach (string raw in ScanEventRecords(file, receipt.Limit - receipt.Offset, null, null, null))
            {
                string line = raw == null ? null : raw.TrimStart('\uFEFF').TrimEnd('\r');
                if (line != null && string.IsNullOrWhiteSpace(line)) continue;
                if (ParseEventLine(parser, line) == null)
                {
                    if (count < receipt.Rows) return false;
                    continue; // ordinary replay skips corrupt tail records
                }
                if (count == receipt.Rows) return true;
                ++count;
                chars += line.Length;
                if (count >= MaxEventRows || chars >= MaxEventChars) break;
            }
            return false;
        }

        // A partial checkpoint skips rows in a particular sorted range, not
        // bytes through Limit. Overlapping, differently sorted slices cannot
        // safely be ordered by their end offsets or logical batch numbers.
        static EventCheckpoint FurtherReceipt(EventCheckpoint a, EventCheckpoint b)
        {
            if (a == null) return b;
            if (a.Offset == b.Offset && a.Limit == b.Limit) return b.Rows > a.Rows ? b : a;
            if (a.Offset >= Math.Max(b.Offset, b.Limit)) return a;
            if (b.Offset >= Math.Max(a.Offset, a.Limit)) return b;
            throw new IOException("无法比较事件收据的分片范围");
        }

        // An unnumbered name is ambiguous until another checkpoint proves
        // ownership. Consult the whole input, independent of group iteration order.
        bool IndependentSnapshot(EventSource source, string id, List<EventCheckpoint> candidates,
            Dictionary<string, List<EventCheckpoint>> groups)
        {
            var other = stats.EventCursor;
            if (other == null || other.FileId != id)
            {
                if (groups == null)
                {
                    if (!eventReceipts.TryGetValue(id, out other)) return false;
                }
                else
                {
                    List<EventCheckpoint> group;
                    if (!groups.TryGetValue(id, out group)) return false;
                    other = group[0];
                    if (group.Any(x => !SameReceiptPosition(other, x))) return false;
                }
            }
            if (candidates.Any(x => x.Epoch == other.Epoch && ReceiptSpool(x) == ReceiptSpool(other))) return false;

            // ProbeEntryIdentity also reports hard links. Recheck identity,
            // single-link status and the prefix on one read-protected handle.
            try
            {
                using (var file = CheckedFile.OpenForRead(source.Path))
                {
                    source.FileId = EventFileId(file);
                    return source.FileId == id && VerifiedReceipt(file, source, other) && HasReceiptRows(file, other);
                }
            }
            // A blocked B prevents inferring absence. A later path may still
            // contain A itself, in which case its own evidence decides.
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        EventCheckpoint ResolveReceipts(List<EventCheckpoint> candidates,
            Dictionary<string, List<EventCheckpoint>> groups = null)
        {
            var first = candidates[0];
            int i = 1;
            while (i < candidates.Count && SameReceiptPosition(first, candidates[i])) ++i;
            // Identical copies have no competing progress. The original may
            // already be retired or temporarily linked when such a save loads.
            if (i == candidates.Count) return first;

            // Only a confirmed retirement may discard both candidates. Keep
            // the parent chain stable through enumeration and the final probes.
            using (CheckedFile.GuardDirectory(System.IO.Path.GetDirectoryName(processingFile), false))
            {
                bool occupied = false;
                foreach (var source in SnapshotPaths())
                {
                    string id;
                    var kind = CheckedFile.ProbeEntryIdentity(source.Path, out id);
                    if (kind == CheckedFile.EntryIdentityKind.RegularFile && id == first.FileId)
                    {
                        using (var file = CheckedFile.OpenForRead(source.Path))
                        {
                            source.FileId = EventFileId(file);
                            if (source.FileId != id) throw new IOException("事件快照身份已变化");
                            EventCheckpoint best = null;
                            foreach (var item in candidates)
                                if (VerifiedReceipt(file, source, item) && HasReceiptRows(file, item))
                                    best = FurtherReceipt(best, item);
                            if (best == null) throw new IOException("冲突的事件收据均无法通过快照校验");
                            return best;
                        }
                    }
                    // Numbered slots are restricted to the candidate spools.
                    if (source.Spool > 0)
                    {
                        if (candidates.Any(x => x.Epoch == source.Epoch && ReceiptSpool(x) == source.Spool))
                            occupied = true;
                    }
                    else if (kind == CheckedFile.EntryIdentityKind.RegularFile)
                    {
                        if (!IndependentSnapshot(source, id, candidates, groups)) occupied = true;
                    }
                    // Only processingFile is yielded without a directory entry.
                    // NoFile can also mean a junction or a symlink.
                    else if (source.Path != processingFile || kind != CheckedFile.EntryIdentityKind.NoFile ||
                        CheckedFile.ExistingRegular(source.Path)) occupied = true;
                }
                // ExistingRegular opens the entry itself and returns false only
                // for FILE/PATH_NOT_FOUND. Access, sharing and link errors defer.
                if (!occupied && candidates.All(x => x.Spool >= 0 &&
                    !CheckedFile.ExistingRegular(SpoolPath(x.Epoch, ReceiptSpool(x))))) return null;
            }
            throw new IOException("无法核验冲突的事件游标和收据");
        }

        void ForgetRetiredConflict(string fileId)
        {
            ForgetReceipt(fileId);
            if (stats.EventCursor != null && stats.EventCursor.FileId == fileId) stats.EventCursor = null;
            if (restartCursor != null && restartCursor.FileId == fileId) restartCursor = null;
            MarkStatsDirty();
            statsUrgent = true;
        }

        // A full list can coexist with one independent EventCursor. Reconcile
        // older, oversized saves before inserting any entries into the live index.
        List<EventCheckpoint> BoundedReceipts(List<EventCheckpoint> receipts)
        {
            if (receipts == null) return null;
            var current = stats.EventCursor;
            PrepareReceipt(current);
            var groups = new Dictionary<string, List<EventCheckpoint>>(StringComparer.Ordinal);
            foreach (var item in receipts)
            {
                if (!PrepareReceipt(item)) continue;
                List<EventCheckpoint> group;
                if (!groups.TryGetValue(item.FileId, out group))
                    groups.Add(item.FileId, group = new List<EventCheckpoint>());
                group.Add(item);
            }
            var retained = new Dictionary<string, EventCheckpoint>(StringComparer.Ordinal);
            List<string> retired = null;
            foreach (var pair in groups)
            {
                var group = pair.Value;
                bool separate = current != null && current.FileId == pair.Key;
                if (separate)
                {
                    // Preserve the existing live writer format while there is room.
                    // A restored cursor is stored just once, including at promotion.
                    bool live = group.Count == 1 && group[0] == current && current != restartCursor;
                    separate = !live || receipts.Count > MaxPendingAcks;
                    if (separate) group.Insert(0, current);
                }
                var resolved = ResolveReceipts(group, groups);
                if (separate) current = resolved;
                if (resolved == null)
                {
                    if (retired == null) retired = new List<string>();
                    retired.Add(pair.Key);
                }
                else if (!separate) retained.Add(pair.Key, resolved);
            }
            if (retained.Count > MaxPendingAcks)
            {
                // Use the same identity/slot rules as replay, including .retire,
                // temporarily linked files and unnumbered processing snapshots.
                ScanSnapshots(retained.Values, id => retained.Remove(id));
                if (retained.Count > MaxPendingAcks)
                    throw new IOException("尚有过多未退役的事件收据，保留原存档等待重试");
            }
            stats.EventCursor = current;
            // Commit only after every group and the capacity check succeeded.
            if (retired != null)
                foreach (string id in retired) ForgetRetiredConflict(id);
            return retained.Values.ToList();
        }

        void RememberReceipt(EventCheckpoint cursor)
        {
            if (!PrepareReceipt(cursor)) return;
            EventCheckpoint prior;
            // Fresh UI slices already verified the source and advance the live
            // cursor. Imported entries must not overwrite a competing prefix.
            if (cursor.StatsSeq == 0 && eventReceipts.TryGetValue(cursor.FileId, out prior) &&
                !SameReceiptPosition(prior, cursor))
            {
                var resolved = ResolveReceipts(new List<EventCheckpoint> { prior, cursor });
                if (resolved == null)
                {
                    ForgetRetiredConflict(cursor.FileId);
                    return;
                }
                if (stats.EventCursor == cursor || stats.EventCursor == prior) stats.EventCursor = resolved;
                cursor = resolved;
            }
            int count = eventReceipts.Count;
            if (count >= MaxPendingAcks && !eventReceipts.ContainsKey(cursor.FileId))
            {
                var current = stats.EventCursor;
                bool separate = PrepareReceipt(current) &&
                    (current.FileId == cursor.FileId || eventReceipts.ContainsKey(current.FileId));
                if (!separate || count > MaxPendingAcks)
                {
                    var candidates = eventReceipts.Values.ToList();
                    candidates.Add(cursor);
                    var keep = new HashSet<string>(BoundedReceipts(candidates).Select(x => x.FileId), StringComparer.Ordinal);
                    if (separate && stats.EventCursor != null) keep.Add(stats.EventCursor.FileId);
                    foreach (var item in candidates)
                        if (!keep.Contains(item.FileId)) ForgetReceipt(item.FileId);
                    if (!keep.Contains(cursor.FileId)) return;
                }
            }
            // 旧收据的 Batch 可能同时是物理编号。保留原值，在分配下一批之前统一进位。
            eventReceipts[cursor.FileId] = cursor;
        }

        static long ReceiptSpool(EventCheckpoint cursor)
        {
            return cursor.Spool > 0 ? cursor.Spool : cursor.Batch;
        }

        // 固定块链式 SHA-256。完整块缓存只在同一次打开、禁止写入的句柄内复用。
        static string EventFingerprint(FileStream file, long length, EventSource cache)
        {
            const int block = 256 * 1024;
            if (length < 0 || length > file.Length) throw new EndOfStreamException();
            long offset = cache == null ? 0 : cache.HashedBytes;
            byte[] state = cache == null ? null : cache.HashState;
            if (offset > length) { offset = 0; state = null; }
            file.Position = offset;
            var bytes = new byte[32 + (int)Math.Min(block, length - offset)];
            using (var sha = SHA256.Create())
            {
                while (offset < length)
                {
                    int prefix = state == null ? 0 : state.Length;
                    if (prefix != 0) Buffer.BlockCopy(state, 0, bytes, 0, prefix);
                    int size = (int)Math.Min(block, length - offset);
                    for (int n = 0; n < size;)
                    {
                        int read = file.Read(bytes, prefix + n, size - n);
                        if (read == 0) throw new EndOfStreamException();
                        n += read;
                    }
                    state = sha.ComputeHash(bytes, 0, prefix + size);
                    offset += size;
                    if (size == block && cache != null) { cache.HashedBytes = offset; cache.HashState = state; }
                }
                return Convert.ToBase64String(state ?? sha.ComputeHash(new byte[0]));
            }
        }

        static bool MatchesEventFile(FileStream file, EventSource source)
        {
            return file.Length == source.End && EventFileId(file) == source.FileId &&
                EventFingerprint(file, source.End, null) == source.Fingerprint;
        }

        List<EventSource> FindSnapshots()
        {
            return ScanSnapshots(eventReceipts.Values, ForgetReceipt);
        }

        List<EventSource> ScanSnapshots(ICollection<EventCheckpoint> receipts, Action<string> forget)
        {
            var sources = new List<EventSource>();
            var known = new HashSet<string>(pendingAcks.Concat(retryDeletes).Select(x => x.Path), StringComparer.OrdinalIgnoreCase);
            if (processingSource != null) known.Add(processingSource.Path);
            // 普通文件一律按 FileId 保留收据。只有无法确认身份的编号占位才保护整个槽位。
            var missing = new HashSet<string>(StringComparer.Ordinal);
            ILookup<string, string> bySlot = null;
            if (known.Count == 0 && receipts.Count != 0)
            {
                bySlot = receipts.ToLookup(x => SpoolPath(x.Epoch, ReceiptSpool(x)), x => x.FileId, StringComparer.OrdinalIgnoreCase);
                foreach (var receipt in receipts) missing.Add(receipt.FileId);
            }
            foreach (var source in SnapshotPaths())
            {
                string path = source.Path;
                if (known.Contains(path)) continue;
                if (source.Spool == 0) PreserveUnnumberedReceipt(path, missing);
                else if (missing.Count != 0)
                {
                    string fileId;
                    var kind = CheckedFile.ProbeEntryIdentity(path, out fileId);
                    // 多硬链接也有确切身份，但仍须通过下方的单链接检查才能回放。
                    if (kind == CheckedFile.EntryIdentityKind.RegularFile) missing.Remove(fileId);
                    else if (kind == CheckedFile.EntryIdentityKind.Unknown || PathOccupied(path))
                        missing.ExceptWith(bySlot[SpoolPath(source.Epoch, source.Spool)]);
                }
                // Canonical processing is claimed separately, after the numbered snapshots.
                if (path == processingFile || !RegularQueueFile(path)) continue;
                if (source.Spool != 0)
                {
                    ObservePosition(ref spoolEpoch, ref lastSpool, source.Epoch, source.Spool);
                    ObservePosition(ref batchEpoch, ref lastEventNumber, source.Epoch, source.Spool);
                }
                sources.Add(source);
            }
            foreach (string fileId in missing) forget(fileId);
            return sources;
        }

        IEnumerable<EventSource> SnapshotPaths()
        {
            string prefix = System.IO.Path.GetFileName(processingFile);
            foreach (string path in Directory.EnumerateFileSystemEntries(System.IO.Path.GetDirectoryName(processingFile), prefix + ".*"))
            {
                string name = System.IO.Path.GetFileName(path);
                if (!name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)) continue;
                // 兼容意外留下的 .<guid>.retire 和 .ack.<n>.<guid>.retire。
                string suffix = name.Substring(prefix.Length);
                if (suffix.EndsWith(".retire", StringComparison.OrdinalIgnoreCase))
                {
                    suffix = suffix.Substring(0, suffix.Length - 7);
                    int dot = suffix.LastIndexOf('.');
                    Guid id;
                    if (dot < 0 || (!Guid.TryParse(suffix.Substring(dot + 1), out id) &&
                        !Regex.IsMatch(suffix.Substring(dot + 1), @"\A[a-f0-9]{8}\z"))) continue;
                    suffix = suffix.Substring(0, dot);
                }
                var source = new EventSource { Path = path, Recovered = true };
                if (suffix.Length != 0)
                {
                    var match = Regex.Match(suffix, @"\A" + AckPattern + @"\z", RegexOptions.IgnoreCase);
                    if (!match.Success || !long.TryParse(match.Groups[2].Value, NumberStyles.None,
                        CultureInfo.InvariantCulture, out source.Spool)) continue;
                    source.Epoch = match.Groups[1].Value;
                }
                yield return source;
            }
            // 刷盘时原件可能还未从 processing 改名。
            yield return new EventSource { Path = processingFile, Recovered = true };
        }

        void PreserveUnnumberedReceipt(string path, HashSet<string> missing)
        {
            if (missing.Count == 0) return;
            string id;
            var kind = CheckedFile.ProbeEntryIdentity(path, out id);
            if (kind == CheckedFile.EntryIdentityKind.RegularFile) missing.Remove(id);
            else if (kind == CheckedFile.EntryIdentityKind.Unknown) missing.Clear(); // 仅在探测失败时延后裁剪
        }

        void ForgetReceipt(string fileId)
        {
            EventCheckpoint unused;
            if (fileId != null) eventReceipts.TryRemove(fileId, out unused);
        }

        // 物理顺序仅由文件名决定，任何阈值都不参与排序。无编号原件和换件仍排在最后。
        static Queue<EventSource> ReplayOrder(List<EventSource> sources)
        {
            return new Queue<EventSource>(sources.OrderBy(x => x.Spool == 0)
                .ThenBy(x => x.Epoch.Length).ThenBy(x => x.Epoch, StringComparer.Ordinal).ThenBy(x => x.Spool)
                .ThenBy(x => x.Path.EndsWith(".retire", StringComparison.OrdinalIgnoreCase)));
        }

        // 64 份收据之外，当前批次仍有单独的 EventCursor。连这个位置也占满时，
        // 先从磁盘复核可恢复的原件，不能靠丢弃尚未退役的收据来接收新批次。
        bool ResumeRetainedSnapshot()
        {
            var sources = FindSnapshots();
            if (HasProcessingFile()) sources.Add(new EventSource { Path = processingFile, Recovered = true });
            replayFiles = ReplayOrder(sources);
            if (eventReceipts.Count <= MaxPendingAcks) return true;
            foreach (var source in replayFiles)
            {
                string id;
                if (!CheckedFile.TryEntryIdentity(source.Path, out id) || id == null || !eventReceipts.ContainsKey(id)) continue;
                processingSource = source;
                replayFiles = new Queue<EventSource>(replayFiles.Where(x => x != source));
                return true;
            }
            return false;
        }

        void LoadReplayFiles()
        {
            spoolEpoch = batchEpoch = "";
            lastSpool = lastEventNumber = 0;
            RecoverEventSort();
            // 已删除快照的逻辑水位也不能回退。
            foreach (var receipt in eventReceipts.Values)
                ObservePosition(ref batchEpoch, ref lastEventNumber, receipt.BatchEpoch, receipt.Batch);
            var sources = FindSnapshots();
            foreach (var receipt in eventReceipts.Values)
                ObservePosition(ref spoolEpoch, ref lastSpool, receipt.Epoch, ReceiptSpool(receipt));
            if (lastSpool == 0 && lastEventNumber < MaxRecoveredBatch) lastSpool = lastEventNumber;
            if (processingSource == null && HasProcessingFile() && new FileInfo(processingFile).Length > 0)
                sources.Add(new EventSource { Path = processingFile, Recovered = true });
            replayFiles = ReplayOrder(sources);
        }

        bool RetireEventFile(EventSource source)
        {
            try
            {
                using (var file = CheckedFile.OpenForRemoval(source.Path))
                {
                    if (!MatchesEventFile(file, source))
                    {
                        // 保留原件；真正的追加可以恢复前缀，其余内容以新逻辑批号重放。
                        replayFiles.Enqueue(new EventSource { Path = source.Path, Epoch = source.Epoch, Spool = source.Spool, Recovered = true });
                        return true;
                    }
                    CheckedFile.Remove(file);
                }
            }
            catch (FileNotFoundException) { }
            // 退出活跃待删队列，但保留收据。恢复成单链接后由 FindSnapshots 重新核对身份和已消费前缀。
            catch (CheckedFile.UnsafeFileException) { return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            ForgetReceipt(source.FileId);
            return true;
        }

        // 仅消费已落盘的前缀。删除受阻的文件独立退避，不在每次读新批时遍历。
        void CleanupEventAcks()
        {
            long saved = Interlocked.Read(ref statsPersistedSeq);
            DateTime now = DateTime.UtcNow;
            if (retryDeletes.Count != 0 && (isClosed || now >= retryDeletesAt))
            {
                for (int i = retryDeletes.Count; i > 0; --i)
                {
                    var item = retryDeletes.Dequeue();
                    if (!RetireEventFile(item)) retryDeletes.Enqueue(item);
                }
                deleteBackoff = retryDeletes.Count == 0 ? 1 : Math.Min(60, deleteBackoff * 2);
                retryDeletesAt = now.AddSeconds(deleteBackoff);
            }
            while (pendingAcks.Count != 0 && pendingAcks.Peek().StatsSeq <= saved)
            {
                var source = pendingAcks.Dequeue();
                if (RetireEventFile(source)) continue;
                if (retryDeletes.Count == 0) retryDeletesAt = now.AddSeconds(deleteBackoff);
                retryDeletes.Enqueue(source);
            }
        }

        // .hold 的读写、续租、释放与生产者裁剪、追加共用一把锁。
        static readonly int queueOwnerPid = CurrentQueuePid();
        volatile bool queueHeld;
        string idleHoldId;
        Task leaseWorker;

        static int CurrentQueuePid()
        {
            using (var process = System.Diagnostics.Process.GetCurrentProcess()) return process.Id;
        }

        static void WriteOwnLease(FileStream lease)
        {
            long expires = (DateTime.UtcNow.AddSeconds(30).Ticks - 621355968000000000L) / TimeSpan.TicksPerMillisecond;
            byte[] bytes = Encoding.ASCII.GetBytes("pid=" + queueOwnerPid.ToString(CultureInfo.InvariantCulture) +
                "\nexpires=" + expires.ToString(CultureInfo.InvariantCulture) + "\n");
            lease.Position = 0;
            lease.Write(bytes, 0, bytes.Length);
            lease.SetLength(bytes.Length);
            lease.Flush();
        }

        void SetQueueHoldLocked(bool hold)
        {
            string path = eventsFile + ".hold";
            if (!hold)
            {
                queueHeld = false;
                try
                {
                    using (var lease = CheckedFile.OpenForRemoval(path))
                        if (Hook.ReadHoldOwner(lease, false) == queueOwnerPid) CheckedFile.Remove(lease);
                }
                catch (FileNotFoundException) { }
                catch (CheckedFile.UnsafeFileException) { }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    // 文件允许写但不允许删除。必须在实际执行截断的句柄上重新核实归属。
                    using (var lease = CheckedFile.OpenForUpdate(path))
                    {
                        if (Hook.ReadHoldOwner(lease, false) != queueOwnerPid) return;
                        lease.SetLength(0);
                        lease.Flush(true);
                        idleHoldId = EventFileId(lease);
                    }
                }
                return;
            }
            try
            {
                using (var lease = CheckedFile.OpenForUpdate(path))
                {
                    // 已失效但不可删的租约也能在同一受保护句柄上重新认领。
                    int owner = Hook.ReadHoldOwner(lease, true);
                    if (owner != 0 && owner != queueOwnerPid) return;
                    WriteOwnLease(lease);
                    queueHeld = true;
                    return;
                }
            }
            catch (FileNotFoundException) { }
            using (var lease = CheckedFile.OpenChecked(path, true)) WriteOwnLease(lease);
            queueHeld = true;
        }

        void UpdateQueueHold(bool hold, bool renewOnly)
        {
            try
            {
                using (Hook.AcquireEventLock(eventsFile + ".lock"))
                {
                    if ((hold && isClosed) || (renewOnly && !queueHeld)) return;
                    SetQueueHoldLocked(hold);
                }
            }
            catch (CheckedFile.UnsafeFileException) { queueHeld = false; }
            catch (IOException) { } // 下次轮询续租，异常退出则由生产者按 PID 和租期回收
            catch (UnauthorizedAccessException) { }
        }

        void HoldQueuedEvents() { UpdateQueueHold(true, false); }
        void ReleaseQueueHold() { UpdateQueueHold(false, false); }

        // 调用方已持有队列锁。仅隔离链接本身，普通目录或无法隔离的链接均直接跳过。
        bool ClaimQueueFile(string input, bool compacting)
        {
            if (!PathOccupied(input)) return false;
            if (RegularQueueFile(input))
            {
                try
                {
                    using (var file = CheckedFile.OpenForRemoval(input))
                    {
                        if (!compacting && file.Length == 0) return false;
                        var source = new EventSource { Path = processingFile };
                        if (PathOccupied(processingFile)) source.Path = ReserveSpool(source);
                        CheckedFile.Publish(file, source.Path);
                        processingSource = source;
                    }
                    return true;
                }
                catch (FileNotFoundException) { return false; }
                catch (CheckedFile.UnsafeFileException) { } // 检查后被换入目录或链接
            }
            try { CheckedFile.QuarantineLink(input, SortQuarantineName(input)); }
            catch (CheckedFile.UnsafeFileException) { return false; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }

        bool TryClaimEventBatch()
        {
            if (stats.LoadPending || stats.FromFallback || pendingAcks.Count + retryDeletes.Count >= MaxPendingAcks) return false;
            string work = eventsFile + ".compacting";
            var queue = new FileInfo(eventsFile);
            bool hasInput = RegularQueueFile(work) || (queue.Exists && queue.Length > 0 && !Hook.UnsafeQueueEntry(queue));
            bool idle = !queueHeld && !hasInput;
            string stale = null;
            try
            {
                // 空队列不创建锁。不可删的失效项只清理一次，每次仍复核身份和有效期，续租立即可见。
                if (idle)
                {
                    string path = eventsFile + ".hold";
                    if (!File.Exists(path)) { idleHoldId = null; return false; }
                    using (var lease = CheckedFile.OpenForRead(path))
                    {
                        int owner = Hook.ReadHoldOwner(lease, true);
                        if (owner == 0)
                        {
                            stale = EventFileId(lease);
                            if (stale == idleHoldId) return false;
                        }
                        else
                        {
                            idleHoldId = null;
                            if (owner != queueOwnerPid) return false;
                        }
                    }
                }
                // 仅在有新输入时复核启动后出现的快照。目录枚举不占用生产者锁，未落盘的本进程批次不会重入。
                if (hasInput && replayFiles != null && replayFiles.Count == 0)
                {
                    var earlier = FindSnapshots();
                    if (earlier.Count != 0)
                    {
                        replayFiles = ReplayOrder(earlier);
                        processingSource = replayFiles.Dequeue();
                        return true;
                    }
                    // 在途文件全部退役后恢复传统文件名，逻辑统计水位独立保留。
                    if (pendingAcks.Count == 0 && retryDeletes.Count == 0 &&
                        (spoolEpoch.Length != 0 || lastSpool >= MaxRecoveredBatch || lastEventNumber >= MaxRecoveredBatch))
                    {
                        spoolEpoch = "";
                        lastSpool = lastEventNumber >= MaxRecoveredBatch ? 0 : lastEventNumber;
                    }
                }
                using (Hook.AcquireEventLock(eventsFile + ".lock"))
                {
                    if (HasProcessingFile() || isClosed) return false;
                    // 写者在裁剪中退出时，先接管其原件。即使另有新队列也不覆盖它。
                    bool compacting = ClaimQueueFile(work, true);
                    bool claim = compacting || ClaimQueueFile(eventsFile, false);
                    if (compacting)
                    {
                        try { Hook.RemoveQueueStage(work + ".tmp"); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    if (!claim && stale != null && !queueHeld)
                    {
                        if (Hook.QueueHoldOwner(eventsFile, true) == 0) idleHoldId = stale;
                        return false;
                    }
                    // 移动一旦成功，租约清理失败也不能撤销本次认领。
                    try { SetQueueHoldLocked(compacting && RegularQueueFile(eventsFile)); }
                    catch (CheckedFile.UnsafeFileException) { queueHeld = false; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    return claim;
                }
            }
            catch (CheckedFile.UnsafeFileException) { return false; }
            catch (IOException) { if (!idle) HoldQueuedEvents(); return false; }
            catch (UnauthorizedAccessException) { if (!idle) HoldQueuedEvents(); return false; }
        }

        sealed class EventRow
        {
            public long Time;
            public Dictionary<string, object> Data;
        }

        sealed class EventBatch
        {
            public EventSource Source;
            public long Start, End;
            public bool More;
            public List<EventRow> Rows;
            public int Next;
        }

        const int MaxEventRows = 4096, MaxEventChars = 1024 * 1024, MaxEventLineBytes = 8 * 1024 * 1024;
        // A turnV1 value including a custom domain is at most 186 ASCII bytes.
        // Reserve room for the replacement field only on plaintext input.
        const int MaxLegacyLineBytes = MaxEventLineBytes - 256;

        // 8 MiB 是单行缓冲上限。只在换行或认领时的 EOF 解码，不拆 UTF-8 字符。
        // 损坏的超长行跳到下一个 LF，后续行仍可正常处理。
        static IEnumerable<string> EventLines(Stream input, long remaining, Func<bool> cancelled = null)
        {
            return ScanEventLines(input, remaining, cancelled, null);
        }

        static IEnumerable<string> ScanEventLines(Stream input, long remaining, Func<bool> cancelled, Action<long> boundary)
        {
            return ScanEventBytes(input, remaining, cancelled, boundary, null);
        }

        static IEnumerable<string> ScanEventBytes(Stream input, long remaining, Func<bool> cancelled,
            Action<long> boundary, SHA256 digest)
        {
            return ScanEventRecords(input, remaining, cancelled, boundary, digest).Where(raw => raw != null);
        }

        // Empty lines have no record. Report an oversized line as null so
        // receipt verification can distinguish it without buffering its tail.
        static IEnumerable<string> ScanEventRecords(Stream input, long remaining, Func<bool> cancelled,
            Action<long> boundary, SHA256 digest)
        {
            var buffer = new byte[32768];
            using (var line = new MemoryStream())
            {
                long consumed = 0;
                bool oversized = false;
                while (remaining > 0)
                {
                    if (cancelled != null && cancelled()) yield break;
                    int count = input.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                    if (count == 0) throw new EndOfStreamException();
                    if (digest != null) digest.TransformBlock(buffer, 0, count, buffer, 0);
                    remaining -= count;
                    for (int start = 0; start < count; )
                    {
                        int lf = Array.IndexOf(buffer, (byte)10, start, count - start);
                        int size = (lf < 0 ? count : lf) - start;
                        if (line.Length + size > MaxEventLineBytes) oversized = true;
                        if (!oversized) line.Write(buffer, start, size);
                        if (lf < 0) break;
                        if (boundary != null) boundary(consumed + lf + 1);
                        if (oversized) yield return null;
                        else if (line.Length > 0)
                            yield return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
                        oversized = false;
                        line.SetLength(0);
                        start = lf + 1;
                    }
                    consumed += count;
                }
                if (boundary != null) boundary(consumed);
                if (oversized) yield return null;
                else if (line.Length > 0)
                    yield return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
            }
        }

        EventBatch ReadEventBatch()
        {
            try
            {
                if (stats.LoadPending || stats.FromFallback) return null;
                if (replayFiles == null) LoadReplayFiles();
                if (pendingSortBackup != null) CompletePendingSort(); // 输出被占用时，先重试核验再消费
                CleanupEventAcks();
                // 磁盘长期不可写时，后续事件留在生产者队列，恢复写入/删除后再认领。
                if (processingSource == null && (pendingAcks.Count + retryDeletes.Count >= MaxPendingAcks ||
                    (eventReceipts.Count > MaxPendingAcks && !ResumeRetainedSnapshot())))
                {
                    HoldQueuedEvents();
                    return null;
                }
                while (!isClosed)
                {
                    if (processingSource == null && replayFiles.Count != 0)
                        processingSource = replayFiles.Dequeue();
                    try
                    {
                        if (processingSource == null)
                        {
                            if (HasProcessingFile() && new FileInfo(processingFile).Length == 0)
                            {
                                using (var empty = CheckedFile.OpenForRemoval(processingFile))
                                    if (empty.Length == 0) CheckedFile.Remove(empty);
                            }
                            if (HasProcessingFile()) processingSource = new EventSource { Path = processingFile, Recovered = true };
                            else if (!TryClaimEventBatch()) return null;
                        }
                        if (processingSource.Recovered && !queueHeld) HoldQueuedEvents();
                        return ReadSourceBatch(processingSource);
                    }
                    catch (CheckedFile.UnsafeFileException)
                    {
                        ResetProcessingOffset();
                    }
                }
                return null;
            }
            catch (CheckedFile.UnsafeFileException) { ResetProcessingOffset(); ReleaseQueueHold(); return null; }
            catch (FileNotFoundException) { ResetProcessingOffset(); }
            catch (IOException) { }
            catch (Exception e) { Program.Log("读取事件失败: " + e.Message); }
            if (processingSource != null) processingSource.CloseReader();
            if (!isClosed) HoldQueuedEvents();
            return null;
        }

        static Dictionary<string, object> ParseEventLine(JavaScriptSerializer parser, string line)
        {
            // The same parser writes sort runs and reads installed rows. Its
            // default 2 MiB character limit is smaller than the wire byte limit.
            if (parser.MaxJsonLength != MaxEventLineBytes) parser.MaxJsonLength = MaxEventLineBytes;
            if (string.IsNullOrWhiteSpace(line) || line.Length > parser.MaxJsonLength) return null;
            try
            {
                var row = parser.DeserializeObject(line) as Dictionary<string, object>;
                // Replacement characters from malformed UTF-8 can also grow on re-encoding.
                if (row != null && line.Length > MaxLegacyLineBytes / 3 &&
                    Encoding.UTF8.GetByteCount(line) > (row.ContainsKey("turn") ? MaxLegacyLineBytes : MaxEventLineBytes))
                    return null;
                return row;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (FormatException) { }
            catch (OverflowException) { }
            return null;
        }

        EventBatch ReadSourceBatch(EventSource source)
        {
            while (!isClosed)
            {
                var rows = new List<EventRow>();
                // JavaScriptSerializer 实例不能与 UI 正在序列化的 Json.S 共用。
                var parser = new JavaScriptSerializer();
                long end, start, total;
                int skip = 0;
                bool keepReader = false;
                try
                {
                    // 只在同一禁止写入、改名的读句柄上跨段复用整块哈希。末段交给 UI 前就释放。
                    bool reuse = source.Reader != null;
                    if (!reuse) source.Reader = CheckedFile.OpenForRead(source.Path);
                    var fs = source.Reader;
                    total = end = fs.Length;
                    string id = EventFileId(fs);
                    DateTime created = File.GetCreationTimeUtc(source.Path);
                    bool changed = source.FileId != id || end < processingConsumedOffset;
                    if (!reuse || source.ReaderLength != total || changed)
                    {
                        source.HashedBytes = 0;
                        source.HashState = null;
                        // 重开时必须核对整个已消费前缀，包括不足一块的尾部，不信任文件时间。
                        if (!changed && processingConsumedOffset > 0)
                            changed = EventFingerprint(fs, processingConsumedOffset, source) != source.Fingerprint;
                    }
                    source.ReaderLength = total;
                    processingCreationUtc = created;
                    if (changed)
                    {
                        // 从枚举到实际打开之间仍可能换件。只允许已有收据的原件复用满额槽位。
                        if (eventReceipts.Count > MaxPendingAcks && !eventReceipts.ContainsKey(id))
                        {
                            ResetProcessingOffset();
                            if (!isClosed) HoldQueuedEvents();
                            return null;
                        }
                        processingConsumedOffset = 0;
                        // 逻辑批号只前进。保留原文件名以免崩溃重启打乱旧快照的回放顺序。
                        if (source.Spool == 0 || (source.Path == processingFile && source.FileId != null)) ReserveSpool(source);
                        else PrepareBatchNumber();
                        source.BatchEpoch = batchEpoch;
                        source.Number = ++lastEventNumber;
                        source.FileId = id;
                        source.StatsSeq = 0;
                        source.HasCheckpoint = false;
                        source.HashedBytes = 0;
                        source.HashState = null;
                    }
                    // 读取中断后必须仍能从相同的排序范围重试。只有 FinishEventBatch 才推进内存游标。
                    start = processingConsumedOffset;
                    EventCheckpoint cursor;
                    if (source.Recovered && processingConsumedOffset == 0 && eventReceipts.TryGetValue(id, out cursor) &&
                        VerifiedReceipt(fs, source, cursor))
                    {
                        source.HasCheckpoint = true;
                        source.StatsSeq = Math.Max(restoreStatsSeq, cursor.StatsSeq);
                        // 分片、整段和完整文件都沿用已落盘的物理编号，补存失败也能再找到同一收据。
                        source.Epoch = cursor.Epoch;
                        source.Spool = ReceiptSpool(cursor);
                        start = cursor.Offset;
                        if (cursor.Limit > cursor.Offset)
                        {
                            // 只重排原片的范围；崩溃前追加的尾行留给下一轮，不能挤进已应用前缀。
                            end = cursor.Limit;
                            skip = cursor.Rows;
                        }
                    }
                    fs.Position = start;
                    int chars = 0;
                    long consumed = 0;
                    foreach (var raw in ScanEventLines(fs, end - start, () => isClosed, n => consumed = n))
                    {
                        if (isClosed) return null;
                        string line = raw.TrimStart('\uFEFF').TrimEnd('\r');
                        var data = ParseEventLine(parser, line);
                        if (data == null) continue;
                        rows.Add(new EventRow { Data = data, Time = Json.Num(data, "ts") });
                        // 截在完整行末，不能把预读缓冲区末尾当作下一段的起点。
                        chars += line.Length;
                        if (rows.Count >= MaxEventRows || chars >= MaxEventChars)
                        {
                            end = start + consumed;
                            break;
                        }
                    }
                    if (isClosed) return null;
                    if (end < total && !queueHeld) HoldQueuedEvents();
                    // 只在尚未应用第一行时重排。已提交的排序范围和物理偏移不可改变。
                    if (start == 0 && !source.HasCheckpoint && end < total &&
                        SortUnorderedSource(source, fs, parser))
                    {
                        source.FileId = null;
                        continue;
                    }
                    source.Fingerprint = EventFingerprint(fs, end, source);
                    var result = new EventBatch { Source = source, Start = start, End = end, More = end < total,
                        Next = skip >= 0 && skip < rows.Count ? skip : 0, Rows = rows.OrderBy(r => r.Time).ToList() };
                    if (isClosed) return null;
                    keepReader = result.More;
                    return result;
                }
                finally { if (!keepReader) source.CloseReader(); }
            }
            return null;
        }

        bool FinishEventBatch(EventBatch batch)
        {
            try
            {
                var source = batch.Source;
                // 内存游标只表示 UI 已应用。追加的行先从当前文件续读，失败也不重算前缀。
                processingConsumedOffset = batch.End;
                source.End = batch.End;
                if (batch.More) return true;
                bool defer = source.StatsSeq > Interlocked.Read(ref statsPersistedSeq) || source.Path != processingFile;
                // 无编号换件进入待确认队列时获得自己的编号，重启后仍排在之后认领的原件之前。
                bool move = defer && !source.Path.StartsWith(processingFile + ".ack.", StringComparison.OrdinalIgnoreCase);
                using (var check = move ? CheckedFile.OpenForRemoval(source.Path) : CheckedFile.OpenForRead(source.Path))
                {
                    if (check.Length != batch.End || EventFileId(check) != source.FileId) return true;
                    if (move)
                    {
                        string path = SpoolPath(source.Epoch, source.Spool);
                        // 同号异件可能仍在等待删除，沿用可恢复的私有名，不覆盖也不更改收据编号。
                        path = FreeRetirePath(path, path);
                        CheckedFile.Publish(check, path);
                        source.Path = path;
                    }
                }
                if (defer)
                {
                    pendingAcks.Enqueue(source);
                    ResetProcessingOffset();
                    CleanupEventAcks();
                    return true;
                }
                ClearProcessingFile();
                if (processingConsumedOffset != 0 && !isClosed) HoldQueuedEvents();
                return processingConsumedOffset == 0;
            }
            catch (CheckedFile.UnsafeFileException) { ResetProcessingOffset(); return true; }
            catch (Exception e)
            {
                if (processingSource != null) processingSource.CloseReader();
                if (!isClosed) HoldQueuedEvents();
                Program.Log("确认事件失败: " + e.Message);
                return false;
            }
        }

        // 以下调度字段只由 UI 访问。后台任务只负责文件，永不等待 Dispatcher。
        Task eventWorker;
        bool eventBusy, pollAgain;
        EventBatch applyingBatch;

        void PollEvents()
        {
            if (isClosed) return;
            // Timer polls renew even during a long read. Reload already takes
            // the lease, and internal completions must not race the next claim
            // by starting another renewal on the same producer lock.
            if (asyncCtx && queueHeld && (eventBusy || !stats.LoadPending) &&
                (leaseWorker == null || leaseWorker.IsCompleted))
                leaseWorker = Task.Run(() => UpdateQueueHold(true, true));
            RunEventPoll();
        }

        void RunEventPoll()
        {
            if (isClosed) return;
            if (eventBusy) { pollAgain = true; return; }
            // Consume the request only when starting a poll. A continuation of
            // the same batch chain must not erase a poll received while busy.
            pollAgain = false;
            if (stats.LoadPending)
            {
                if (asyncCtx)
                {
                    eventBusy = true;
                    eventWorker = Task.Run(() =>
                    {
                        HoldQueuedEvents();
                        var disk = Json.Load<Stats>(statsFile);
                        if (disk.LoadPending)
                        {
                            Thread.Sleep(50);
                            disk = Json.Load<Stats>(statsFile);
                        }
                        PostPipeline(() =>
                        {
                            eventBusy = false;
                            if (isClosed) return;
                            if (!disk.LoadPending) ResumeStats(disk);
                            // The primary may have unlocked after the last read
                            // but before this callback. Honor one queued request.
                            if (!stats.LoadPending || pollAgain) RunEventPoll();
                        });
                    });
                    return;
                }
                HoldQueuedEvents();
                var loaded = Json.Load<Stats>(statsFile);
                if (loaded.LoadPending) return;
                ResumeStats(loaded);
                if (stats.LoadPending) return;
            }
            // 回退数据正式提升前，既不应用事件也不发放互动奖励。遇到并发恢复可直接换回主档。
            if (stats.FromFallback)
            {
                if (!asyncCtx) HoldQueuedEvents();
                FlushDirtyStats(false);
                return;
            }
            if (!asyncCtx)
            {
                while (!isClosed)
                {
                    var batch = ReadEventBatch();
                    if (batch == null) return;
                    ApplyEventSlice(batch, false);
                    if (!FinishEventBatch(batch)) return;
                }
                return;
            }
            eventBusy = true;
            QueueEventRead(null);
        }

        void ResumeStats(Stats disk)
        {
            eventReceipts.Clear();
            restoreStatsSeq = 0;
            stats.RestoreFrom(disk);
            statsDirty = statsUrgent = false;
            PrepareJournal();
            UpdateBadge();
            if (!stats.LoadPending)
            {
                if (handbook != null) handbook.Refresh();
                if (report != null) report.Refresh();
            }
        }

        bool EventRecoveryBusy()
        {
            if (eventBusy || stats.LoadPending || stats.FromFallback || queueHeld ||
                applyingBatch != null || processingSource != null || replayFiles == null || replayFiles.Count != 0 ||
                pendingAcks.Count != 0 || retryDeletes.Count != 0 || statsWriter != null ||
                HasProcessingFile() || RegularQueueFile(eventsFile + ".compacting")) return true;
            try { return RegularQueueFile(eventsFile) && new FileInfo(eventsFile).Length > 0; }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }

        void PostPipeline(Action action)
        {
            if (isClosed || Dispatcher.HasShutdownStarted) return;
            try { Dispatcher.BeginInvoke(DispatcherPriority.Background, action); }
            catch (InvalidOperationException) { /* Dispatcher 正在关闭 */ }
        }

        void QueueEventRead(EventBatch completed)
        {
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
                        if (pollAgain) RunEventPoll();
                        return;
                    }
                    applyingBatch = batch;
                    ApplyEventSlice(batch, true);
                });
            });
        }

        void ApplyPipelineRow(EventSource source, EventRow row, bool live)
        {
            Apply(row.Data, row.Time, live);
        }

        // Keep the checkpoint with the rows actually applied, independent of
        // whether the row budget or the Dispatcher time budget ended the slice.
        void ApplyEventRows(EventBatch batch, int stop, bool sliced)
        {
            long before = statsMutationSeq;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            while (batch.Next < stop)
            {
                if (isClosed) return;
                var row = batch.Rows[batch.Next++];
                try { ApplyPipelineRow(batch.Source, row, now - row.Time < 10000); }
                catch (Exception ex) { Program.Log("应用事件失败: " + ex.Message); }
                if (sliced && clock.ElapsedMilliseconds >= 4) break;
            }
            bool partial = batch.Next < batch.Rows.Count;
            // 前片已结算时，尾片即使全部被 TurnClosed 拒绝，也必须持久化批末位置。
            // 仅对本文件已有游标的非空范围推进，不让独立坏行批次触发写盘。
            if (!partial && batch.Source.HasCheckpoint && batch.End > batch.Start && statsMutationSeq == before)
            {
                MarkStatsDirty();
                statsUrgent = true;
            }
            if (statsMutationSeq != before)
            {
                batch.Source.HasCheckpoint = true;
                batch.Source.StatsSeq = statsMutationSeq;
                stats.EventCursor = new EventCheckpoint {
                    StatsSeq = batch.Source.StatsSeq,
                    BatchEpoch = batch.Source.BatchEpoch, Batch = batch.Source.Number, Epoch = batch.Source.Epoch,
                    Spool = batch.Source.Spool, FileId = batch.Source.FileId,
                    Fingerprint = batch.Source.Fingerprint,
                    Offset = partial ? batch.Start : batch.End,
                    Limit = partial ? batch.End : 0, Rows = partial ? batch.Next : 0
                };
                RememberReceipt(stats.EventCursor);
                // 接近上限时提前发起异步刷盘，仍遵守已有失败退避。
                if (batch.More || batch.Source.Recovered || eventReceipts.Count >= MaxPendingAcks ||
                    pendingAcks.Count + retryDeletes.Count >= MaxPendingAcks - 1)
                    statsUrgent = true;
            }
        }

        void ApplyEventSlice(EventBatch batch, bool sliced)
        {
            int stop = sliced ? Math.Min(batch.Next + 16, batch.Rows.Count) : batch.Rows.Count;
            ApplyEventRows(batch, stop, sliced);
            if (isClosed) return;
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
            var source = processingSource;
            if (source == null || source.Path != processingFile || source.StatsSeq > Interlocked.Read(ref statsPersistedSeq)) return;
            try
            {
                using (var file = CheckedFile.OpenForRemoval(processingFile))
                {
                    if (!MatchesEventFile(file, source)) return;
                    CheckedFile.Remove(file);
                }
            }
            catch (FileNotFoundException) { }
            catch (CheckedFile.UnsafeFileException) { ResetProcessingOffset(); return; }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException)) return;
                // 某些只读者允许写而禁止删除。只在同一个读写句柄上复核并截断已确认原件。
                try
                {
                    using (var file = CheckedFile.OpenForUpdate(processingFile))
                    {
                        if (!MatchesEventFile(file, source)) return;
                        file.SetLength(0);
                    }
                }
                catch (FileNotFoundException) { }
                catch (CheckedFile.UnsafeFileException) { ResetProcessingOffset(); return; }
                catch (IOException) { return; } // 保留内存偏移，解锁后继续
                catch (UnauthorizedAccessException) { return; }
            }
            ForgetReceipt(source.FileId);
            ResetProcessingOffset();
        }

        void PreservePendingEvents(EventBatch batch)
        {
            // 未完成的分片始终保留原文件。改写尾行会破坏文件身份、排序范围和无 turn 去重关联。
            if (batch.Next == batch.Rows.Count && batch.Source.StatsSeq <= Interlocked.Read(ref statsPersistedSeq))
                FinishEventBatch(batch);
        }

        void CloseEventPipeline()
        {
            // 仅等待文件任务，它们从不需要 UI 回调才能结束。
            try
            {
                try { if (eventWorker != null) eventWorker.Wait(); }
                finally { if (processingSource != null) processingSource.CloseReader(); }
                CleanupEventAcks();
                if (applyingBatch != null) PreservePendingEvents(applyingBatch);
                else if (processingSource != null && processingSource.Path == processingFile &&
                    processingConsumedOffset > 0 && processingSource.StatsSeq <= Interlocked.Read(ref statsPersistedSeq))
                    FinishEventBatch(new EventBatch { Source = processingSource, End = processingConsumedOffset });
                applyingBatch = null;
            }
            catch (AggregateException ex) { Program.Log("关闭事件处理失败: " + ex.GetBaseException().Message); }
            finally
            {
                try { if (leaseWorker != null) leaseWorker.Wait(); }
                catch (AggregateException ex) { Program.Log("续租失败: " + ex.GetBaseException().Message); }
                ReleaseQueueHold();
            }
            eventBusy = pollAgain = false;
        }

        // 写盘时 statsDirty 只表示拍快照之后的新修改。旧写成功不能清掉这些修改。
        Task<bool> statsWriter;
        bool statsSavePending;
        long statsMutationSeq, statsWritingSeq, statsPersistedSeq;

        void MarkStatsDirty()
        {
            ++statsMutationSeq;
            statsDirty = true;
        }

        void RecordStatsResult(bool saved)
        {
            bool promoted = stats.FromFallback;
            if (!saved)
            {
                if (promoted && stats.ObservedPrimary != null && stats.ObservedPrimary.Reload)
                {
                    stats.LoadPending = true;
                    stats.FromFallback = statsDirty = statsUrgent = false;
                    retryStatsAt = DateTime.MinValue;
                    if (!isClosed) RunEventPoll();
                    return;
                }
                statsDirty = statsUrgent = true;
                retryStatsAt = DateTime.UtcNow.AddSeconds(statsBackoff);
                statsBackoff = Math.Min(60, statsBackoff * 2);
                return;
            }
            statsBackoff = 1;
            retryStatsAt = DateTime.MinValue;
            stats.FromTemp = stats.FromFallback = false;
            stats.ObservedPrimary = null;
            lastStatsSave = DateTime.UtcNow;
            // 确认的是拍快照时的代号。写入期间 UI 可能已经处理了后续批次。
            long previous = Interlocked.Exchange(ref statsPersistedSeq, statsWritingSeq);
            if (promoted && !isClosed) { RunEventPoll(); return; }
            if (isClosed || previous == statsWritingSeq || stats.EventCursor == null) return;
            if (asyncCtx) RunEventPoll(); // 读任务忙时由 pollAgain 合并，避免两个线程同时移动或删除文件
            else CleanupEventAcks();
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
            return WriteStatsFile(path, snapshot, closing, false);
        }

        static bool WriteStatsFile(string path, string snapshot, bool closing, bool protectTemp)
        {
            for (int delay = 40; ; delay *= 2)
            {
                if (Json.WriteAtomic(path, snapshot, protectTemp)) return true;
                if (!closing || delay > 320) return false;
                System.Threading.Thread.Sleep(delay);
            }
        }

        void SaveStats()
        {
            try
            {
                if (isClosed && statsWriter != null) AcceptStatsWrite(statsWriter);
                if (stats.LoadPending || !statsDirty) return;
                if (statsWriter != null)
                {
                    statsSavePending = true;
                    return;
                }
                bool protectTemp = stats.FromTemp;
                var observed = stats.FromFallback ? stats.ObservedPrimary : null;
                stats.EventReceipts = BoundedReceipts(eventReceipts.Values.ToList());
                statsWritingSeq = statsMutationSeq;
                string snapshot = Json.S.Serialize(stats);
                statsDirty = statsUrgent = false;
                if (!asyncCtx)
                {
                    RecordStatsResult(Json.WriteChecked(statsFile, snapshot, protectTemp, observed));
                    return;
                }
                bool closing = isClosed;
                var write = statsWriter = Task.Run(() =>
                {
                    if (observed != null)
                    {
                        if (!closing) HoldQueuedEvents();
                        return Json.WriteChecked(statsFile, snapshot, protectTemp, observed);
                    }
                    return protectTemp ? WriteStatsFile(statsFile, snapshot, closing, true)
                        : WriteStatsSnapshot(statsFile, snapshot, closing);
                });
                if (closing) AcceptStatsWrite(write);
                else write.ContinueWith(t => PostPipeline(() => AcceptStatsWrite(t)), TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                Program.Log("保存统计失败: " + ex.Message);
                RecordStatsResult(false);
            }
            finally
            {
                // 先收取最后一次写入结果，再按实际确认进度清理或保留原文件。
                if (isClosed) CloseEventPipeline();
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
