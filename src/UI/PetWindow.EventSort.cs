using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace FireflyPet
{
    public partial class PetWindow
    {
        const int MergeFanIn = 64;
        string pendingSortBackup;
        readonly HashSet<string> skippedSortMeta = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 与正常消费共用行边界、坏行过滤及时间戳转换。排序过程中不保留反序列化后的字典。
        IEnumerable<KeyValuePair<long, string>> SortLines(FileStream file, JavaScriptSerializer parser)
        {
            return ReadSortLines(file, parser, null);
        }

        IEnumerable<KeyValuePair<long, string>> ReadSortLines(FileStream file, JavaScriptSerializer parser, SHA256 digest)
        {
            file.Position = 0;
            foreach (var raw in ScanEventBytes(file, file.Length, () => isClosed, null, digest))
            {
                if (isClosed) throw new OperationCanceledException();
                string line = raw.TrimStart('\uFEFF').TrimEnd('\r');
                var data = ParseEventLine(parser, line);
                if (data == null) continue;
                // ScanEventBytes hashes the exact source. The run totals and installed
                // stamp must both cover the normalized wire bytes, including their new length.
                if (digest != null)
                {
                    line = SortWireLine(parser, data, line);
                    if (line == null) continue;
                }
                yield return new KeyValuePair<long, string>(Json.Num(data, "ts"), line);
            }
            if (isClosed) throw new OperationCanceledException();
        }

        // Both initial runs and recovered appends must fit the replay scanner.
        // A failed conversion is a bad row, never permission to copy plaintext.
        static string SortWireLine(JavaScriptSerializer parser, Dictionary<string, object> row, string line)
        {
            try
            {
                if (!TurnFingerprints.Normalize(row)) return line;
                string wire;
                try { wire = parser.Serialize(row); }
                catch (InvalidOperationException)
                {
                    if (line.Length <= MaxLegacyLineBytes / 6) return null;
                    wire = null;
                }
                if (wire != null && Encoding.UTF8.GetByteCount(wire) <= MaxEventLineBytes) return wire;
                // HTML escaping can expand a string of '<' to six times its
                // original size. Use the hook's compact JSON writer on the
                // already normalized dictionary, then verify the result.
                wire = MiniJson.Write(row);
                if (Encoding.UTF8.GetByteCount(wire) <= MaxEventLineBytes && ParseEventLine(parser, wire) != null)
                    return wire;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (FormatException) { }
            catch (OverflowException) { }
            return null;
        }

        static string RunPath(string prefix, int index)
        {
            return prefix + index.ToString(CultureInfo.InvariantCulture);
        }

        // 分卷的生成顺序就是消费顺序。独占清单只顺序读写，不随积压增长内存或句柄数。
        static FileStream CreateRunIndex(string prefix)
        {
            return CheckedFile.CreateScratch(prefix + "i", FileAccess.ReadWrite, true);
        }

        // 将原始序号和排序键绑定到行内容。逐行摘要按 256 位模加，允许置换且保留重复次数。
        sealed class SortTotals
        {
            readonly byte[] sum = new byte[32];
            internal long Lines, Bytes;

            internal void Add(SHA256 sha, long time, long ordinal, byte[] line)
            {
                byte[] key = BitConverter.GetBytes(time), order = BitConverter.GetBytes(ordinal);
                sha.TransformBlock(key, 0, key.Length, key, 0);
                sha.TransformBlock(order, 0, order.Length, order, 0);
                byte[] digest = sha.ComputeHash(line);
                int carry = 0;
                for (int i = sum.Length - 1; i >= 0; --i)
                {
                    carry += sum[i] + digest[i];
                    sum[i] = (byte)(carry & 255);
                    carry >>= 8;
                }
                ++Lines;
                Bytes += line.Length + 1; // 输出统一使用 LF
            }

            internal bool Matches(SortTotals other)
            {
                return Lines == other.Lines && Bytes == other.Bytes && sum.SequenceEqual(other.sum);
            }
        }

        // 数据摘要只在两端计算。各层清单只存文件身份与精确长度。
        static void WriteSortFile(string path, FileStream index, FileStream meta, Action<BinaryWriter> emit,
            SHA256 outputHash = null)
        {
            using (var file = CheckedFile.CreateScratch(path, FileAccess.Write, false))
            {
                if (meta != null)
                {
                    using (var stream = new CryptoStream(file, outputHash, CryptoStreamMode.Write))
                    using (var writer = new BinaryWriter(new BufferedStream(stream)))
                    {
                        emit(writer);
                        writer.Flush();
                        stream.FlushFinalBlock();
                        file.Flush(true);
                        WriteSortMeta(meta, EventFileId(file) + ":" + file.Length.ToString(CultureInfo.InvariantCulture) +
                            ":" + Convert.ToBase64String(outputHash.Hash));
                    }
                    return;
                }
                using (var writer = new BinaryWriter(file, Encoding.UTF8, true)) emit(writer);
                long next = index.Position;
                index.Position = index.Length;
                using (var record = new BinaryWriter(index, Encoding.ASCII, true))
                {
                    record.Write(EventFileId(file));
                    record.Write(file.Length);
                }
                index.Position = next;
            }
        }

        sealed class RunReader : IDisposable
        {
            readonly FileStream file;
            readonly long length;
            internal readonly BinaryReader Rows;
            internal long Time, Ordinal;
            internal int Size;

            internal RunReader(FileStream run, FileStream index)
            {
                file = run;
                try
                {
                    using (var record = new BinaryReader(index, Encoding.ASCII, true))
                    {
                        length = file.Length;
                        if (record.ReadString() != EventFileId(file) || record.ReadInt64() != length)
                            throw new IOException("排序分卷身份或长度已变化");
                    }
                    Rows = new BinaryReader(file);
                }
                catch { Dispose(); throw; }
            }

            internal void Advance()
            {
                if (file.Position == length)
                {
                    if (file.Length != length) throw new IOException("排序分卷长度已变化");
                    Size = 0;
                    return;
                }
                long time = Rows.ReadInt64(), ordinal = Rows.ReadInt64();
                if (Size != 0 && (time < Time || (time == Time && ordinal <= Ordinal)))
                    throw new IOException("排序分卷顺序异常");
                Time = time;
                Ordinal = ordinal;
                Size = Rows.ReadInt32();
                if (Size <= 0 || Size > MaxEventLineBytes || Size > length - file.Position)
                    throw new IOException("排序分卷行长异常");
            }

            public void Dispose()
            {
                if (Rows != null) Rows.Dispose();
                else file.Dispose();
            }
        }

        partial void ConfigureSort(ref int rowLimit, ref Func<SHA256> factory);
        partial void OnSortRun(string path, bool intermediate);

        void WriteRun(string path, List<KeyValuePair<long, string>> rows, FileStream index, SortTotals expected, SHA256 sha)
        {
            long first = expected.Lines;
            WriteSortFile(path, index, null, writer =>
            {
                foreach (int i in Enumerable.Range(0, rows.Count).OrderBy(n => rows[n].Key))
                {
                    var row = rows[i];
                    byte[] line = Encoding.UTF8.GetBytes(row.Value);
                    expected.Add(sha, row.Key, first + i, line);
                    writer.Write(row.Key);
                    writer.Write(first + i);
                    writer.Write(line.Length);
                    writer.Write(line);
                }
            });
            rows.Clear();
            OnSortRun(path, false);
        }

        static void CopySortBytes(Stream input, Stream output, long remaining, byte[] buffer)
        {
            while (remaining > 0)
            {
                int n = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (n == 0) throw new EndOfStreamException();
                output.Write(buffer, 0, n);
                remaining -= n;
            }
        }

        // 每路只保留下一条行头和小缓冲。核验与读取共用禁止写入和改名的同一分卷句柄。
        void MergeRuns(string prefix, int first, int count, string path, FileStream index,
            FileStream meta = null, SortTotals expected = null, SHA256 rows = null, SHA256 outputHash = null)
        {
            var readers = new RunReader[count];
            try
            {
                for (int i = 0; i < count; ++i)
                {
                    readers[i] = new RunReader(CheckedFile.OpenForRead(RunPath(prefix, first + i)), index);
                    readers[i].Advance();
                }
                WriteSortFile(path, index, meta, writer =>
                {
                    var output = writer.BaseStream;
                    var buffer = meta == null ? new byte[65536] : null;
                    var actual = new SortTotals();
                    long time = 0, ordinal = 0;
                    for (;;)
                    {
                        if (isClosed) throw new OperationCanceledException();
                        int next = -1;
                        for (int i = 0; i < count; ++i)
                            if (readers[i].Size != 0 && (next < 0 || readers[i].Time < readers[next].Time)) next = i;
                        if (next < 0) break;
                        var input = readers[next];
                        if (meta == null)
                        {
                            writer.Write(input.Time);
                            writer.Write(input.Ordinal);
                            writer.Write(input.Size);
                            CopySortBytes(input.Rows.BaseStream, output, input.Size, buffer);
                        }
                        else
                        {
                            if (actual.Lines != 0 && (input.Time < time || (input.Time == time && input.Ordinal <= ordinal)))
                                throw new IOException("排序输出顺序异常");
                            time = input.Time;
                            ordinal = input.Ordinal;
                            byte[] line = input.Rows.ReadBytes(input.Size);
                            if (line.Length != input.Size) throw new EndOfStreamException();
                            actual.Add(rows, time, ordinal, line);
                            writer.Write(line);
                            writer.Write((byte)10);
                        }
                        input.Advance();
                    }
                    if (meta != null && (!expected.Matches(actual) || index.Position != index.Length))
                        throw new IOException("排序输出记录或分卷数不符");
                }, outputHash);
                if (meta == null) OnSortRun(path, true);
            }
            finally
            {
                foreach (var reader in readers) if (reader != null) reader.Dispose();
            }
            for (int i = 0; i < count; ++i) DeleteSortTemp(RunPath(prefix, first + i));
        }

        void ExternalEventSort(FileStream file, JavaScriptSerializer parser, string prefix, string output)
        {
            int rowLimit = MaxEventRows;
            Func<SHA256> factory = SHA256.Create;
            ConfigureSort(ref rowLimit, ref factory);
            // 从原件指纹到最终输出指纹，元数据只创建一次，始终独占同一文件。
            using (var meta = CheckedFile.CreateScratch(System.IO.Path.ChangeExtension(output, ".meta"), FileAccess.ReadWrite, false))
            using (var index = CreateRunIndex(prefix))
            using (var digest = factory())
            using (var records = factory())
            {
                // 由 SafeFileHandle 创建的 FileStream 不提供原路径。
                string name = processingSource != null && processingSource.Reader == file ? processingSource.Path : file.Name;
                int first = 0, end = 0, chars = 0;
                var expected = new SortTotals();
                var rows = new List<KeyValuePair<long, string>>();
                foreach (var row in ReadSortLines(file, parser, digest))
                {
                    rows.Add(row);
                    chars += row.Value.Length;
                    if (rows.Count < rowLimit && chars < MaxEventChars) continue;
                    WriteRun(RunPath(prefix, end++), rows, index, expected, records);
                    chars = 0;
                }
                digest.TransformFinalBlock(new byte[0], 0, 0);
                WriteSortMeta(meta, System.IO.Path.GetFileName(name) + "\n" + EventFileId(file) + ":" +
                    file.Length.ToString(CultureInfo.InvariantCulture) + ":" + Convert.ToBase64String(digest.Hash));
                digest.Initialize();
                if (rows.Count != 0) WriteRun(RunPath(prefix, end++), rows, index, expected, records);
                while (end - first > MergeFanIn)
                {
                    int limit = end;
                    while (first < limit)
                    {
                        int n = Math.Min(MergeFanIn, limit - first);
                        MergeRuns(prefix, first, n, RunPath(prefix, end++), index);
                        first += n;
                    }
                }
                MergeRuns(prefix, first, end - first, output, index, meta, expected, records, digest);
            }
        }

        static string SortHash(FileStream input)
        {
            input.Position = 0;
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(input));
        }

        static string SortStamp(FileStream file)
        {
            return EventFileId(file) + ":" + file.Length.ToString(CultureInfo.InvariantCulture) + ":" + SortHash(file);
        }

        const int SortFooter = 45; // Base64 SHA-256 + LF

        static void WriteSortMeta(FileStream file, string text)
        {
            bool seal = file.Position != 0;
            byte[] bytes = Encoding.UTF8.GetBytes(text + "\n");
            file.Write(bytes, 0, bytes.Length);
            if (seal)
            {
                // 对原始三个 UTF-8 行（含换行）整体校验。只改动一位指纹也不能改变回放决策。
                byte[] checksum = Encoding.ASCII.GetBytes(SortHash(file) + "\n");
                file.Write(checksum, 0, checksum.Length);
            }
            file.Flush(true);
        }

        static bool ValidSortStamp(string text)
        {
            long size;
            return Regex.IsMatch(text, @"\A[0-9A-F]{24}:[0-9]{1,19}:[A-Za-z0-9+/]{42}[AEIMQUYcgkosw048]=\z") &&
                long.TryParse(text.Split(':')[1], NumberStyles.None, CultureInfo.InvariantCulture, out size);
        }

        string[] ReadSortMeta(FileStream file)
        {
            if (file.Length <= SortFooter || file.Length > 512) return null;
            byte[] bytes = new byte[(int)file.Length];
            file.Position = 0;
            for (int n = 0; n < bytes.Length;)
            {
                int read = file.Read(bytes, n, bytes.Length - n);
                if (read == 0) return null;
                n += read;
            }
            int payload = bytes.Length - SortFooter;
            if (bytes[payload - 1] != 10 || bytes[bytes.Length - 1] != 10) return null;
            using (var sha = SHA256.Create())
                if (Convert.ToBase64String(sha.ComputeHash(bytes, 0, payload)) != Encoding.ASCII.GetString(bytes, payload, 44))
                    return null;
            using (var reader = new StringReader(Encoding.UTF8.GetString(bytes, 0, payload)))
            {
                string name = reader.ReadLine(), original = reader.ReadLine(), installed = reader.ReadLine();
                string backup = reader.ReadLine();
                if (installed == null || reader.ReadLine() != null || !ValidSortStamp(original) || !ValidSortStamp(installed) ||
                    (backup != null && (!ValidSortStamp(backup) || backup.Substring(24) != installed.Substring(24))) ||
                    !Regex.IsMatch(name, @"\A" + Regex.Escape(System.IO.Path.GetFileName(processingFile)) +
                    "(?:" + AckPattern + @")?(?:\.[a-f0-9-]{8,36}\.retire)?\z", RegexOptions.IgnoreCase)) return null;
                return backup == null ? new[] { name, original, installed } : new[] { name, original, installed, backup };
            }
        }

        // 换出的是原文件且原前缀完全吻合时，才能把多出的字节视为并发追加。
        static bool HasSortPrefix(FileStream file, string stamp, out bool appended)
        {
            string[] fields = stamp.Split(':');
            long length = long.Parse(fields[1], CultureInfo.InvariantCulture);
            appended = file.Length > length;
            if (EventFileId(file) != fields[0] || file.Length < length) return false;
            return SortPrefixHash(file, length) == fields[2];
        }

        // 成功后句柄恰好停在追加部分的起点。
        static string SortPrefixHash(FileStream file, long length)
        {
            if (file.Length == length) return SortHash(file);
            file.Position = 0;
            using (var sha = SHA256.Create())
            {
                var buffer = new byte[65536];
                while (length > 0)
                {
                    int n = file.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
                    if (n == 0) throw new EndOfStreamException();
                    sha.TransformBlock(buffer, 0, n, buffer, 0);
                    length -= n;
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                return Convert.ToBase64String(sha.Hash);
            }
        }

        enum SortMatch { Missing, DifferentFile, Conflict, Exact, Appended }

        static SortMatch MatchSortFile(FileStream file, string stamp)
        {
            if (file == null) return SortMatch.Missing;
            if (EventFileId(file) != stamp.Substring(0, 24)) return SortMatch.DifferentFile;
            bool appended;
            if (!HasSortPrefix(file, stamp, out appended)) return SortMatch.Conflict;
            return appended ? SortMatch.Appended : SortMatch.Exact;
        }

        static string SortQuarantineName(string path)
        {
            string bad = path + ".bad";
            while (PathOccupied(bad)) bad = path + ".bad." + Guid.NewGuid().ToString("N").Substring(0, 8);
            return bad;
        }

        // 正常接管只需读权限。处置记录时再次确认同一身份和内容，不能删掉后来换入的记录。
        void RetireSortRecord(string meta, string id, string[] fields)
        {
            try
            {
                using (var record = CheckedFile.OpenForRemoval(meta))
                {
                    if (EventFileId(record) != id) return;
                    var current = ReadSortMeta(record);
                    if (fields == null)
                    {
                        if (current == null) CheckedFile.Publish(record, SortQuarantineName(meta));
                    }
                    else if (current != null && fields.SequenceEqual(current)) CheckedFile.Remove(record);
                }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                if (fields == null) skippedSortMeta.Add(meta);
                Program.Log("保留无法处置的排序记录: " + ex.Message);
            }
        }

        static void WriteSortRange(FileStream file, long length, Stream output, JavaScriptSerializer parser)
        {
            foreach (string raw in EventLines(file, length))
            {
                string line = raw.TrimStart('\uFEFF').TrimEnd('\r');
                var row = ParseEventLine(parser, line);
                if (row == null) continue;
                line = SortWireLine(parser, row, line);
                if (line == null) continue;
                byte[] bytes = Encoding.UTF8.GetBytes(line);
                output.Write(bytes, 0, bytes.Length);
                output.WriteByte(10);
            }
        }

        // An older build may already have published both tails, then crashed
        // before retiring .bak. Verify that exact byte sequence without rewriting it.
        static bool MatchesLegacyTails(FileStream current, FileStream installed, long split, FileStream original, long start)
        {
            long length = installed.Length + original.Length - start;
            if (current.Length < length) return false;
            using (var sha = SHA256.Create())
            using (var hash = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
            {
                installed.Position = 0;
                CopySortBytes(installed, hash, split, new byte[65536]);
                original.Position = start;
                original.CopyTo(hash);
                original.Position = original.Length - 1;
                if (original.ReadByte() != 10) { hash.WriteByte(10); ++length; }
                installed.CopyTo(hash);
                hash.FlushFinalBlock();
                return current.Length >= length && SortPrefixHash(current, length) == Convert.ToBase64String(sha.Hash);
            }
        }

        // 两个受保护句柄均已核对到各自前缀末端。先将三段拼成一份完整快照，再按句柄发布。
        static void PublishSortTails(FileStream original, FileStream installed, FileStream current, string target, string backup)
        {
            string stage;
            do { stage = System.IO.Path.ChangeExtension(backup, Guid.NewGuid().ToString("N").Substring(0, 8) + ".tail"); }
            while (PathOccupied(stage));
            using (var output = CheckedFile.OpenChecked(stage, true))
            {
                bool prepared = false;
                try
                {
                    var parser = new JavaScriptSerializer();
                    long remaining = installed.Position, start = original.Position;
                    installed.Position = 0;
                    WriteSortRange(installed, remaining, output, parser);
                    WriteSortRange(original, original.Length - original.Position, output, parser);
                    WriteSortRange(installed, installed.Length - installed.Position, output, parser);
                    output.Flush(true);

                    // Either append may contain legacy turns. Only the normalized
                    // joint snapshot may acquire the .s name, even during recovery.
                    if (current == installed)
                    {
                        using (var seal = CheckedFile.OpenChecked(System.IO.Path.ChangeExtension(backup, ".join"), true))
                        {
                            WriteSortMeta(seal, System.IO.Path.GetFileName(target) + "\n" + SortStamp(original));
                            WriteSortMeta(seal, SortStamp(output));
                            CheckedFile.Publish(output, System.IO.Path.ChangeExtension(backup, ".s"));
                            prepared = true;
                            CheckedFile.Remove(installed);
                            installed.Dispose();
                        }
                    }
                    else if (current != null)
                    {
                        // 已经发布过时保留其后续追加，绝不重复插入原件尾部。
                        if ((current.Length >= output.Length && SortPrefixHash(current, output.Length) == SortHash(output)) ||
                            MatchesLegacyTails(current, installed, remaining, original, start))
                        {
                            CheckedFile.Remove(output);
                            CheckedFile.Remove(original);
                            return;
                        }
                        CheckedFile.Publish(current, SortQuarantineName(System.IO.Path.ChangeExtension(backup, null)));
                    }
                    CheckedFile.Publish(output, target);
                }
                catch { if (!prepared) CheckedFile.Remove(output); throw; }
                CheckedFile.Remove(original);
            }
        }

        // .join is sealed before retiring the installed file. If both old
        // inputs still exist, the caller can discard the stage and recompute.
        void ResumeSortTails(string seal, FileStream original, FileStream installed, string target)
        {
            using (var record = CheckedFile.OpenForRead(seal))
            {
                var fields = ReadSortMeta(record);
                if (fields == null || fields.Length != 3 || fields[0] != System.IO.Path.GetFileName(target) ||
                    MatchSortFile(original, fields[1]) != SortMatch.Exact)
                    throw new IOException("合并尾部的排序记录已变化");
                var match = MatchSortFile(installed, fields[2]);
                if (match != SortMatch.Exact && match != SortMatch.Appended)
                {
                    using (var ready = CheckedFile.OpenForRemoval(System.IO.Path.ChangeExtension(seal, ".s")))
                    {
                        if (MatchSortFile(ready, fields[2]) != SortMatch.Exact)
                            throw new IOException("合并尾部的快照已变化");
                        if (installed != null) CheckedFile.Publish(installed, SortQuarantineName(target));
                        CheckedFile.Publish(ready, target);
                    }
                }
                CheckedFile.Remove(original);
            }
        }

        string ResolveEventSwap(string path, string[] fields)
        {
            string target = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path), fields[0]);
            string replay = processingFile + "." + System.IO.Path.GetFileName(path).Substring(3, 8) + ".retire";
            using (var file = CheckedFile.OpenForRemoval(path))
            {
                FileStream installed = null;
                try { installed = CheckedFile.OpenForRemoval(target); }
                catch (FileNotFoundException) { } // 两次改名之间崩溃，继续恢复完整原件
                catch (CheckedFile.UnsafeFileException)
                {
                    if (!CheckedFile.QuarantineLink(target, SortQuarantineName(System.IO.Path.ChangeExtension(path, null)))) throw;
                }
                using (installed)
                {
                    var output = MatchSortFile(installed, fields[2]);
                    // Old swaps moved the raw source. New swaps keep a separately
                    // stamped, normalized backup, made durable before unlinking it.
                    var original = MatchSortFile(file, fields.Length == 4 ? fields[3] : fields[1]);
                    string seal = System.IO.Path.ChangeExtension(path, ".join");
                    if (original == SortMatch.Appended && File.Exists(seal))
                    {
                        if (output != SortMatch.Appended)
                        {
                            ResumeSortTails(seal, file, installed, target);
                            return null;
                        }
                        DeleteSortTemp(System.IO.Path.ChangeExtension(path, ".s"));
                        DeleteSortTemp(seal);
                    }
                    if (fields.Length == 4 && output == SortMatch.DifferentFile)
                    {
                        var input = MatchSortFile(installed, fields[1]);
                        if (input == SortMatch.Exact || input == SortMatch.Appended)
                        {
                            // Interrupted before removing the source. Its bytes (including
                            // any later append) are still authoritative, with the old file ID.
                            if (original == SortMatch.Exact) CheckedFile.Remove(file);
                            else CheckedFile.Publish(file, SortQuarantineName(path));
                            return null;
                        }
                        // A different file won the vacant slot before the verified
                        // output could be published. Retain it for independent replay.
                        if (input == SortMatch.DifferentFile && original == SortMatch.Exact &&
                            File.Exists(System.IO.Path.ChangeExtension(path, ".s")))
                        {
                            replay = FreeRetirePath(processingFile, replay);
                            CheckedFile.Publish(installed, replay);
                            CheckedFile.Publish(file, target);
                            return replay;
                        }
                    }
                    if (output != SortMatch.Exact && output != SortMatch.Appended)
                    {
                        string saved = System.IO.Path.ChangeExtension(path, ".s");
                        if (fields.Length == 4 && installed == null && original != SortMatch.Exact &&
                            original != SortMatch.Appended && File.Exists(saved))
                            using (var ready = CheckedFile.OpenForRemoval(saved))
                                if (MatchSortFile(ready, fields[2]) == SortMatch.Exact)
                                {
                                    CheckedFile.Publish(ready, target);
                                    CheckedFile.Publish(file, SortQuarantineName(path));
                                    return null;
                                }
                        if (original == SortMatch.Appended && File.Exists(saved))
                            using (var prior = CheckedFile.OpenForRemoval(saved))
                                if (MatchSortFile(prior, fields[2]) == SortMatch.Appended)
                                {
                                    PublishSortTails(file, prior, installed, target, path);
                                    return null;
                                }
                        if (installed != null) CheckedFile.Publish(installed, SortQuarantineName(System.IO.Path.ChangeExtension(path, null)));
                        if (original == SortMatch.Conflict)
                        {
                            CheckedFile.Publish(file, SortQuarantineName(path));
                            return null;
                        }
                    }
                    else if (original == SortMatch.DifferentFile)
                    {
                        replay = FreeRetirePath(processingFile, replay);
                        CheckedFile.Publish(file, replay);
                        return replay;
                    }
                    else if (original == SortMatch.Conflict)
                    {
                        // 同一文件的摘要或长度矛盾，隔离而不重复回放原前缀。
                        CheckedFile.Publish(file, SortQuarantineName(path));
                        return null;
                    }
                    else if (original == SortMatch.Exact)
                    {
                        CheckedFile.Remove(file);
                        return null;
                    }
                    else if (output == SortMatch.Appended)
                    {
                        PublishSortTails(file, installed, installed, target, path);
                        return null;
                    }
                    else CheckedFile.Remove(installed); // 只有原件追加：恢复完整原件重新排序。
                }
                CheckedFile.Publish(file, target);
            }
            return null;
        }

        // 先用不跟随链接的只读句柄核验。共享/范围锁冲突仍抛出重试，永久损坏不阻塞其他来源。
        string FinishEventSwap(string path)
        {
            string meta = System.IO.Path.ChangeExtension(path, ".meta");
            if (skippedSortMeta.Contains(meta)) return null;
            FileStream record;
            try { record = CheckedFile.OpenForRead(meta); }
            catch (FileNotFoundException) { return null; }
            catch (CheckedFile.UnsafeFileException)
            {
                skippedSortMeta.Add(meta);
                try { CheckedFile.QuarantineLink(meta, SortQuarantineName(meta)); }
                catch (IOException) { }
                return null;
            }
            string id, replay = null;
            string[] fields;
            using (record)
            {
                id = EventFileId(record);
                fields = ReadSortMeta(record);
                if (fields != null)
                {
                    try { replay = ResolveEventSwap(path, fields); }
                    catch (CheckedFile.UnsafeFileException)
                    {
                        // 核验中途换入的链接也不能成为回放来源。留存这组文件，放行无关队列。
                        skippedSortMeta.Add(meta);
                        return null;
                    }
                }
            }
            RetireSortRecord(meta, id, fields);
            if (fields != null)
            {
                DeleteSortTemp(System.IO.Path.ChangeExtension(path, ".s"));
                DeleteSortTemp(System.IO.Path.ChangeExtension(path, ".join"));
            }
            return replay;
        }

        void CompletePendingSort()
        {
            if (!File.Exists(pendingSortBackup)) { pendingSortBackup = null; return; }
            string replay = FinishEventSwap(pendingSortBackup);
            pendingSortBackup = null;
            if (replay != null) replayFiles.Enqueue(new EventSource { Path = replay, Recovered = true });
        }

        void RecoverEventSort()
        {
            string dir = System.IO.Path.GetDirectoryName(processingFile);
            string name = System.IO.Path.GetFileName(processingFile);
            foreach (string path in Directory.EnumerateFiles(dir, "ev.*.bak"))
                if (Regex.IsMatch(System.IO.Path.GetFileName(path), @"\Aev\.[a-f0-9]{8}\.bak\z") &&
                    File.Exists(System.IO.Path.ChangeExtension(path, ".meta")) &&
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) FinishEventSwap(path);
            foreach (string path in Directory.EnumerateFiles(dir, "ev.*"))
                if (Regex.IsMatch(System.IO.Path.GetFileName(path), @"\Aev\.[a-f0-9]{8}\.(?:r[0-9]+|ri|s|b|meta|join|[a-f0-9]{8}\.tail)\z") &&
                    !File.Exists(System.IO.Path.ChangeExtension(path, ".bak"))) DeleteSortTemp(path);
            // 旧版没有输出指纹。未安装的原件继续回放，已安装但不可核验的备份留存。
            foreach (string path in Directory.EnumerateFiles(dir, name + ".swap.*"))
            {
                var old = Regex.Match(path.Substring(processingFile.Length),
                    @"\A\.swap\.[0-9A-F]{24}\.[0-9]+\.[a-zA-Z0-9_-]{43}\.([a-f0-9]{32})\z");
                if (!old.Success || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                string prefix = processingFile + "." + old.Groups[1].Value;
                if (File.Exists(prefix + ".sorted"))
                    using (var file = CheckedFile.OpenForRemoval(path))
                        CheckedFile.Publish(file, FreeRetirePath(processingFile, prefix + ".retire"));
            }
            foreach (string path in Directory.EnumerateFiles(dir, name + ".*"))
            {
                if (!Regex.IsMatch(path.Substring(processingFile.Length),
                    @"\A(?:\.run\.[a-f0-9]{32}\.[0-9]+|\.[a-f0-9]{32}\.sorted)\z")) continue;
                DeleteSortTemp(path);
            }
        }

        static void DeleteSortTemp(string path)
        {
            try { using (var file = CheckedFile.OpenForRemoval(path)) CheckedFile.Remove(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // A rename of the old input would expose plaintext under a new .bak name.
        // Seal a checked copy of the sorted bytes first. Until .bak exists, a
        // crash can only leave disposable scratch files alongside the intact input.
        static void PrepareSortBackup(FileStream output, FileStream record, string[] fields, string backup)
        {
            using (var copy = CheckedFile.OpenChecked(System.IO.Path.ChangeExtension(backup, ".b"), true))
            {
                try
                {
                    output.Position = 0;
                    output.CopyTo(copy);
                    copy.Flush(true);
                    string stamp = SortStamp(copy);
                    if (stamp.Substring(24) != fields[2].Substring(24)) throw new IOException("排序输出已变化");
                    record.Position = record.Length - SortFooter;
                    WriteSortMeta(record, stamp);
                    CheckedFile.Publish(copy, backup);
                }
                catch { CheckedFile.Remove(copy); throw; }
            }
        }

        bool SortUnorderedSource(EventSource source, FileStream input, JavaScriptSerializer parser)
        {
            // 仅多段文件走这次流式检查。有序积压不生成临时文件，也不改变原件身份。
            long previous = long.MinValue;
            bool ordered = true;
            foreach (var row in SortLines(input, parser))
            {
                if (row.Key < previous) { ordered = false; break; }
                previous = row.Key;
            }
            if (ordered) return false;

            string dir = System.IO.Path.GetDirectoryName(processingFile);
            string prefix;
            do { prefix = System.IO.Path.Combine(dir, "ev." + Guid.NewGuid().ToString("N").Substring(0, 8)); }
            while (Directory.EnumerateFileSystemEntries(dir, System.IO.Path.GetFileName(prefix) + ".*").Any());
            string runs = prefix + ".r", sorted = prefix + ".s", backup = prefix + ".bak";
            try
            {
                ExternalEventSort(input, parser, runs, sorted);
                if (isClosed) throw new OperationCanceledException();
                // 已提交的前缀绝不重写。核对原始摘要后才允许退役原件，换件或追加则从头重读。
                if (EventFileId(input) != source.FileId) throw new IOException("排序原件已变化");
                using (CheckedFile.GuardDirectory(dir, false))
                using (var record = CheckedFile.OpenForUpdate(prefix + ".meta"))
                using (var output = CheckedFile.OpenForRemoval(sorted))
                {
                    string[] fields = ReadSortMeta(record);
                    if (fields == null || fields.Length != 3 || fields[0] != System.IO.Path.GetFileName(source.Path) ||
                        !fields[1].StartsWith(source.FileId + ":", StringComparison.Ordinal) ||
                        MatchSortFile(output, fields[2]) != SortMatch.Exact)
                        throw new IOException("排序记录或分卷已更换");
                    input.Dispose();
                    using (var original = CheckedFile.OpenForRemoval(source.Path))
                    {
                        if (MatchSortFile(original, fields[1]) != SortMatch.Exact) throw new IOException("排序原件已变化");
                        PrepareSortBackup(output, record, fields, backup);
                        pendingSortBackup = backup;
                        CheckedFile.Remove(original);
                    }
                    CheckedFile.Publish(output, source.Path);
                }
                CompletePendingSort();
                return true;
            }
            catch (CheckedFile.UnsafeFileException ex)
            {
                // 被换成链接的是分卷，不能把仍安全的原件当作危险快照跳过。
                throw new IOException("排序分卷不是普通文件", ex);
            }
            finally
            {
                if (pendingSortBackup != backup && !File.Exists(backup))
                {
                    DeleteSortTemp(sorted);
                    DeleteSortTemp(prefix + ".meta");
                }
                foreach (string run in Directory.EnumerateFiles(dir, System.IO.Path.GetFileName(runs) + "*"))
                    if (Regex.IsMatch(run.Substring(runs.Length), @"\A[0-9]+\z")) DeleteSortTemp(run);
            }
        }
    }
}
