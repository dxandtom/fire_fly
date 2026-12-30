// 流萤 · Claude Code 桌宠 — 入口、守护进程与开机自启
// 用 Windows 自带的 .NET Framework csc.exe 编译（C# 5 语法），见 build.js。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace FireflyPet
{
    static class Program
    {
        public static string DataDir;
        public static string AppDir;
        public static string SnapDir;   // 调试用：定时把窗口内容渲染成 PNG
        public static bool HandbookOnStart; // 调试用：启动即打开成长手册（配合 --snap 截图）
        public static int TestHour = -1;    // 调试用：每日总结按这个钟点判断，不用改系统时间
        public static string RestartExe;    // 发现新版后，退出时用它重新启动自己
        public static DateTime? TestDate;   // 调试用：节日按这个日期判断（--test-date 2026-12-25）
        public static DateTime Today { get { return TestDate ?? DateTime.Today; } }
        // 进程一启动就取时间：几个异步 hook 同时启动时，按它排序更接近事件发生的顺序
        public static readonly long StartMs = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;

        public const string PetMutex = "Local\\FireflyClaudePet";
        // 退出信号：桌宠是工具窗口，收不到系统的"关闭"消息；--quit 发这两个信号，她们存好数据后自己退出
        public const string PetQuit = "Local\\FireflyClaudePetQuit", WatchQuit = "Local\\FireflyClaudePetWatchQuit";
        public const string WatchMutex = "Local\\FireflyClaudePetWatch";

        [STAThread]
        static int Main(string[] args)
        {
            AppDir = AppDomain.CurrentDomain.BaseDirectory;
            DataDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "firefly-pet");
            bool demo = false, watch = false, hook = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--data" && i + 1 < args.Length) DataDir = args[++i];
                else if (args[i] == "--snap" && i + 1 < args.Length) SnapDir = args[++i];
                else if (args[i] == "--demo") demo = true;
                else if (args[i] == "--watch") watch = true;
                else if (args[i] == "--hook") hook = true;
                else if (args[i] == "--handbook") HandbookOnStart = true;
                else if (args[i] == "--test-hour" && i + 1 < args.Length) int.TryParse(args[++i], out TestHour);
                else if (args[i] == "--test-date" && i + 1 < args.Length)
                {
                    DateTime td;
                    if (DateTime.TryParse(args[++i], CultureInfo.InvariantCulture, DateTimeStyles.None, out td)) TestDate = td.Date;
                }
                else if (args[i] == "--focus-claude") return Desk.FocusClaude();
                else if (args[i] == "--focus-app" && i + 1 < args.Length)
                {
                    string focusApp = args[++i];
                    string focusProj = (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) ? args[++i] : "";
                    return Desk.FocusApp(focusApp, focusProj);
                }
                else if (args[i] == "--quit") return Quit();
            }
            try { CheckedFile.EnsureDirectory(DataDir); }
            catch (IOException) { return hook ? 0 : 1; }
            catch (UnauthorizedAccessException) { return hook ? 0 : 1; }
            if (hook) return Hook.Run();
            if (watch) return Watcher.Run();
            return RunPet(demo);
        }

        // 让正在运行的桌宠和守护进程退出，最多等 10 秒；返回 0 = 都已退出
        static int Quit()
        {
            foreach (string name in new[] { PetQuit, WatchQuit })
            {
                EventWaitHandle ev;
                if (EventWaitHandle.TryOpenExisting(name, out ev)) using (ev) ev.Set();
            }
            for (int i = 0; i < 100; i++)
            {
                if (!Watcher.PetRunning() && !Watcher.WatchRunning()) return 0;
                Thread.Sleep(100);
            }
            return 1;
        }

        // 桌宠和守护进程固定从这里运行（插件目录会随版本变化，开机自启需要一个稳定路径）
        public static string InstalledExe { get { return System.IO.Path.Combine(DataDir, "app", "FireflyPet.exe"); } }

        const string SyncMutexName = @"Local\FireflyClaudePetSync";
        internal const string DefaultSprite = "firefly-classic.png";
        internal const string CasualSprite = "firefly-casual.png", MilitarySprite = "firefly-military.png";
        internal static readonly string[] BuiltInSprites = { DefaultSprite, CasualSprite, MilitarySprite };
        // 键是退役清理的完整白名单，值是必须已成功安装的替代文件。
        static readonly Dictionary<string, string> RetiredSprites = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "firefly-spritesheet.png", DefaultSprite },
            { "firefly-motion-v3.png", DefaultSprite },
            { "firefly-motion-v3-rig.png", "firefly-classic-rig.png" },
            { "firefly-motion-v3-transitions.png", "firefly-classic-transitions.png" },
            { "firefly-motion-v3-moments.png", "firefly-classic-moments.png" },
            { "firefly-v3-casual.png", CasualSprite },
            { "firefly-v3-casual-rig.png", "firefly-casual-rig.png" },
            { "firefly-v3-military.png", MilitarySprite },
            { "firefly-v3-military-rig.png", "firefly-military-rig.png" }
        };
        internal const int SpriteCellWidth = 192, SpriteCellHeight = 208;
        internal const int SpriteByteLimit = 32 * 1024 * 1024;

        // Check the same bounded PNG stream before installation, launch and WPF decoding.
        static class SpritePng
        {
            static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
            static readonly uint[] Crc = new uint[256];

            static SpritePng()
            {
                for (uint i = 0; i < Crc.Length; ++i)
                {
                    uint value = i;
                    for (int bit = 0; bit < 8; ++bit)
                        value = (value >> 1) ^ ((value & 1) != 0 ? 0xedb88320u : 0u);
                    Crc[i] = value;
                }
            }

            static uint Word(byte[] data, int i)
            {
                return ((uint)data[i] << 24) | ((uint)data[i + 1] << 16) | ((uint)data[i + 2] << 8) | data[i + 3];
            }

            static bool DepthAllowed(int color, int depth)
            {
                if (color == 0 || color == 3)
                    return depth == 1 || depth == 2 || depth == 4 || depth == 8 || (color == 0 && depth == 16);
                return (color == 2 || color == 4 || color == 6) && (depth == 8 || depth == 16);
            }

            const int MaxFilteredBytes = 64 * 1024 * 1024;
            // Start column, start row, column step, row step. The first entry
            // is the single non-interlaced pass, the remaining seven are Adam7.
            static readonly int[,] Passes = {
                { 0, 0, 1, 1 }, { 0, 0, 8, 8 }, { 4, 0, 8, 8 }, { 0, 4, 4, 8 },
                { 2, 0, 4, 4 }, { 0, 2, 2, 4 }, { 1, 0, 2, 2 }, { 0, 1, 1, 2 }
            };

            // DeflateStream can read ahead and treats physical EOF as success.
            // Supply the last raw byte separately so even one surplus byte is
            // detectable, and require the end marker before another read.
            sealed class DeflateInput : MemoryStream
            {
                internal DeflateInput(byte[] data, int size) : base(data, 2, size - 6, false) { }

                public override int Read(byte[] buffer, int offset, int count)
                {
                    if (count == 0) return 0;
                    int left = (int)(Length - Position);
                    if (left == 0) throw new InvalidDataException("Incomplete PNG deflate stream");
                    return base.Read(buffer, offset, Math.Min(count, left == 1 ? 1 : left - 1));
                }
            }

            static bool ValidImage(byte[] data, int size, int width, int height, int bits, int interlace)
            {
                if (size < 8) return false;
                int header = (data[0] << 8) | data[1];
                if ((header & 0x0f20) != 0x0800 || header >= 0x8000 || header % 31 != 0) return false;
                int last = interlace == 0 ? 0 : 7, total = 0;
                var strides = new int[last + 1];
                var lengths = new int[last + 1];
                for (int p = interlace; p <= last; ++p)
                {
                    // Minimum sheet dimensions ensure every pass has at least one pixel.
                    int columns = 1 + (width - 1 - Passes[p, 0]) / Passes[p, 2];
                    int rows = 1 + (height - 1 - Passes[p, 1]) / Passes[p, 3];
                    long stride = 1 + ((long)columns * bits + 7) / 8;
                    if (stride > (MaxFilteredBytes - total) / rows) return false;
                    strides[p] = (int)stride;
                    lengths[p] = rows * strides[p];
                    total += lengths[p];
                }

                try
                {
                    using (var input = new DeflateInput(data, size))
                    using (var inflate = new DeflateStream(input, CompressionMode.Decompress))
                    {
                        var buffer = new byte[16384];
                        uint a = 1, b = 0;
                        for (int p = interlace; p <= last; ++p)
                        {
                            int filter = 0;
                            for (int left = lengths[p]; left > 0; )
                            {
                                int n = inflate.Read(buffer, 0, Math.Min(left, buffer.Length));
                                if (n == 0) return false;
                                for (; filter < n; filter += strides[p])
                                    if (buffer[filter] > 4) return false;
                                filter -= n;
                                left -= n;
                                // Reduce Adler-32 often enough to keep both sums within UInt32.
                                for (int i = 0; i < n; )
                                {
                                    int end = Math.Min(n, i + 4096);
                                    while (i < end) { a += buffer[i++]; b += a; }
                                    a %= 65521;
                                    b %= 65521;
                                }
                            }
                        }
                        return inflate.ReadByte() == -1 && input.Position == input.Length &&
                            ((b << 16) | a) == Word(data, size - 4);
                    }
                }
                catch (InvalidDataException) { return false; }
                catch (IOException) { return false; }
            }

            internal static bool Valid(byte[] data, int companionRows = 0)
            {
                if (data == null || data.Length < 33 || !data.Take(8).SequenceEqual(Signature)) return false;
                uint width = Word(data, 16), height = Word(data, 20);
                int depth = data[24], color = data[25], interlace = data[28], compressed = 0;
                bool palette = false, image = false, ended = false;
                for (int pos = 8; pos <= data.Length - 12; )
                {
                    uint length = Word(data, pos);
                    if (length > data.Length - pos - 12) return false;
                    int end = pos + 8 + (int)length;
                    for (int i = pos + 4; i < pos + 8; ++i)
                        if ((data[i] | 32) < 'a' || (data[i] | 32) > 'z') return false;
                    if ((data[pos + 6] & 32) != 0) return false;
                    uint crc = uint.MaxValue;
                    for (int i = pos + 4; i < end; ++i) crc = Crc[(crc ^ data[i]) & 255] ^ (crc >> 8);
                    if (~crc != Word(data, end)) return false;
                    uint type = Word(data, pos + 4);
                    if (pos == 8)
                    {
                        if (type != 0x49484452 || length != 13 || width < SpriteCellWidth * 8 ||
                            (companionRows == 0 ? height < SpriteCellHeight * 11 : (height != SpriteCellHeight * companionRows || width != SpriteCellWidth * 8)) || width > int.MaxValue || height > int.MaxValue ||
                            !DepthAllowed(color, depth) || data[26] != 0 || data[27] != 0 || data[28] > 1) return false;
                    }
                    else if (type == 0x504c5445) // PLTE
                    {
                        if (palette || image || color == 0 || color == 4 || length == 0 || length > 768 ||
                            length % 3 != 0 || (color == 3 && length / 3 > (1 << depth))) return false;
                        palette = true;
                    }
                    else if (type == 0x49444154) // IDAT
                    {
                        if (ended || (color == 3 && !palette)) return false;
                        image = true;
                        // Compact verified IDATs in the private file buffer, behind the read position.
                        Buffer.BlockCopy(data, pos + 8, data, compressed, (int)length);
                        compressed += (int)length;
                    }
                    else if (type == 0x49454e44) // IEND
                    {
                        int channels = color == 6 ? 4 : color == 2 ? 3 : color == 4 ? 2 : 1;
                        return length == 0 && end + 4 == data.Length &&
                            ValidImage(data, compressed, (int)width, (int)height, channels * depth, interlace);
                    }
                    else
                    {
                        if ((data[pos + 4] & 32) == 0) return false; // unknown critical chunk, including a second IHDR
                        if (image) ended = true;
                    }
                    pos = end + 4;
                }
                return false;
            }
        }

        internal static bool ValidSprite(FileStream file)
        {
            if (file.Length <= 0 || file.Length > SpriteByteLimit) return false;
            file.Position = 0;
            byte[] data = CheckedFile.ReadBounded(file, SpriteByteLimit);
            file.Position = 0;
            return SpritePng.Valid(data);
        }

        // 空字符串表示默认皮肤。非法文件名返回 null，菜单可以拒绝请求而不改变当前皮肤。
        internal static string ResolveSkinName(string name)
        {
            if (!Config.IsValidSpritesheetName(name)) return null;
            if (name.Length == 0) return DefaultSprite;
            string replacement;
            if (RetiredSprites.TryGetValue(name, out replacement)) name = replacement;
            return MotionCompanionRows(name) == 0 ? name : null;
        }

        internal static int MotionCompanionRows(string name)
        {
            // Classic-only authored prop handoffs. It is a companion, never a selectable skin.
            if (string.Equals(name, "firefly-classic-work-transitions.png", StringComparison.OrdinalIgnoreCase)) return 2;
            foreach (string skin in BuiltInSprites)
            {
                string stem = System.IO.Path.GetFileNameWithoutExtension(skin);
                if (string.Equals(name, stem + "-rig.png", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, stem + "-moments.png", StringComparison.OrdinalIgnoreCase)) return 2;
                if (string.Equals(name, stem + "-transitions.png", StringComparison.OrdinalIgnoreCase)) return 3;
                if (string.Equals(name, stem + "-motion48-extra.png", StringComparison.OrdinalIgnoreCase)) return 18;
                if (string.Equals(name, stem + "-life48-0.png", StringComparison.OrdinalIgnoreCase)) return 6;
                if (string.Equals(name, stem + "-life48-1.png", StringComparison.OrdinalIgnoreCase)) return 12;
                for (int i = 0; i < 5; i++)
                    if (string.Equals(name, stem + "-motion48-" + i + ".png", StringComparison.OrdinalIgnoreCase)) return 18;
            }
            return 0;
        }

        internal static bool ValidMotionCompanion(FileStream file, int rows)
        {
            if ((rows != 2 && rows != 3 && rows != 18 && rows != 6 && rows != 12) || file.Length <= 0 || file.Length > SpriteByteLimit) return false;
            file.Position = 0;
            byte[] data = CheckedFile.ReadBounded(file, SpriteByteLimit);
            file.Position = 0;
            return SpritePng.Valid(data, rows);
        }

        // 把插件里的 exe 和素材同步到 ~/.claude/firefly-pet/app。
        public static void SyncInstall()
        {
            string self = System.Reflection.Assembly.GetExecutingAssembly().Location;
            SyncInstallFrom(self, System.IO.Path.Combine(System.IO.Path.GetDirectoryName(self), "assets"));
        }

        internal static void SyncInstallFrom(string self, string srcAssets, string petMutex = PetMutex, string watchMutex = WatchMutex)
        {
            if (string.IsNullOrEmpty(DataDir)) return;
            string dst = InstalledExe, dstDir = System.IO.Path.GetDirectoryName(dst);
            string assets = System.IO.Path.Combine(dstDir, "assets");
            using (var m = new Mutex(false, SyncMutexName))
            {
                bool locked = false;
                try
                {
                    try { locked = m.WaitOne(2000); }
                    catch (AbandonedMutexException) { locked = true; }
                    if (!locked) return;
                    // 逐级核验 DataDir、app、assets，已有文件或目录联接均不能当作安装目录。
                    using (CheckedFile.GuardDirectory(assets, true))
                    using (CheckedFile.GuardDirectory(srcAssets, false))
                    using (var source = CheckedFile.OpenForRead(self))
                    {
                        if (source.Length == 0) return;
                        string previous = null;
                        bool same = false;
                        if (CheckedFile.ExistingRegular(dst))
                        using (var installed = CheckedFile.OpenForInstallation(dst, false))
                        {
                            if (CheckedFile.Identity(installed) == CheckedFile.Identity(source)) return;
                            DateTime a = CheckedFile.LastWriteUtc(installed), b = CheckedFile.LastWriteUtc(source);
                            same = installed.Length == source.Length && a == b;
                            if (!same && installed.Length == source.Length)
                            {
                                using (var sha = System.Security.Cryptography.SHA256.Create())
                                    same = sha.ComputeHash(installed).SequenceEqual(sha.ComputeHash(source));
                                source.Position = 0;
                            }
                            if (!same && (a - b).TotalSeconds > 2)
                            {
                                Log("安装目录里的版本更新，不用旧版覆盖（来自 " + self + "）");
                                return;
                            }
                            previous = InstallationVersion(installed);
                        }
                        // 每次都检查必需的精灵表，失败则保留旧程序，下次同版本仍能修复。
                        string records = System.IO.Path.Combine(dstDir, SpriteRecords);
                        var prior = ReadSpriteRecords(records);
                        var cache = new SpriteSyncCache(records + ".cache", source, same ? previous : null);
                        var synced = new HashSet<string>();
                        string sheet = System.IO.Path.Combine(assets, DefaultSprite);
                        synced.Add(SyncAsset(System.IO.Path.Combine(srcAssets, DefaultSprite), sheet, true, same, prior, cache));
                        using (var required = CheckedFile.OpenForRead(sheet))
                        {
                            if (!cache.VerifiedDefault(required) && !ValidSprite(required)) return;
                            if (!same)
                            {
                                CleanOldBinaries();
                                CheckedFile.WritePrivate(dst, stage => CheckedFile.CopyWithTime(source, stage), true,
                                    stage =>
                                    {
                                        string version = InstallationVersion(stage);
                                        PublishInstalled(stage, dst, previous);
                                        previous = version;
                                    });
                            }
                            // 保持目录和已校验的默认图句柄，直到其余素材同步和旧图清理都完成。
                            SyncOtherAssets(srcAssets, assets, same, prior, synced, cache);
                            if (!synced.SetEquals(prior)) WriteSpriteRecords(records, synced);
                            cache.Save(previous);
                            if (!NeedsRetiredSprites(petMutex) && !NeedsRetiredSprites(watchMutex))
                                CleanRetiredSprites(assets, synced);
                        }
                        if (!same) Log("已同步安装到 " + dstDir);
                    }
                }
                catch (IOException e) { Log("同步安装失败: " + e.Message); }
                catch (UnauthorizedAccessException e) { Log("同步安装失败: " + e.Message); }
                finally
                {
                    if (locked) { try { m.ReleaseMutex(); } catch { } }
                }
            }
        }

        static void SyncOtherAssets(string srcAssets, string assets, bool same, HashSet<string> prior,
            HashSet<string> synced, SpriteSyncCache cache)
        {
            foreach (string path in Directory.EnumerateFiles(srcAssets))
            {
                string name = System.IO.Path.GetFileName(path);
                if (string.Equals(name, DefaultSprite, StringComparison.OrdinalIgnoreCase) || RetiredSprites.ContainsKey(name)) continue;
                string target = System.IO.Path.Combine(assets, name);
                try
                {
                    string record = SyncAsset(path, target, false, same, prior, cache);
                    if (record != null) synced.Add(record);
                }
                catch (CheckedFile.UnsafeFileException) { } // 跳过危险素材，不影响其余文件
                catch (IOException e) { Log("跳过无法同步的素材 " + target + ": " + e.Message); }
                catch (UnauthorizedAccessException e) { Log("跳过无权限的素材 " + target + ": " + e.Message); }
            }
        }

        // 只记录本次同步成功的内置文件及内容摘要。跨进程接管时不从记录中取路径。
        const string SpriteRecords = "FireflyPet.sprites";
        // V7's 33 built-in sprites already require about 2.4 KiB; keep bounded headroom.
        const int SpriteRecordsByteLimit = 16 * 1024;

        static HashSet<string> ReadSpriteRecords(string path, bool disposable = false)
        {
            if (!CheckedFile.ExistingRegular(path)) return new HashSet<string>();
            using (var file = CheckedFile.OpenForRead(path))
            {
                byte[] data = CheckedFile.ReadBounded(file, SpriteRecordsByteLimit);
                // Only a safely opened cache may be discarded. Keep the inventory strict.
                if (data == null && disposable) return new HashSet<string>();
                if (data == null) throw new IOException("内置素材清单过大");
                return new HashSet<string>(Encoding.ASCII.GetString(data).Split('\n'));
            }
        }

        static void WriteSpriteRecords(string path, HashSet<string> records)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(string.Join("\n", records));
            if (bytes.Length > SpriteRecordsByteLimit) throw new IOException("内置素材清单过大");
            CheckedFile.WritePrivate(path, f => f.Write(bytes, 0, bytes.Length), true);
        }

        // The digest inventory remains the sole record of official content. This
        // separate, disposable index never supplies a path or authorizes a backup deletion.
        internal sealed class SpriteSyncCache
        {
            readonly string path, header;
            readonly Func<FileStream, string> volumeFileSystem;
            readonly HashSet<string> saved, current = new HashSet<string>();
            string verifiedDefault;

            [StructLayout(LayoutKind.Explicit, Size = 40)]
            struct FileBasicInfo
            {
                [FieldOffset(24)] public long Changed;
            }

            [DllImport("kernel32.dll", ExactSpelling = true)]
            static extern bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
                int infoClass, out FileBasicInfo info, int size);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
            static extern bool GetVolumeInformationByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
                IntPtr volumeName, uint volumeNameSize, IntPtr serial, IntPtr maxComponentLength, IntPtr flags,
                StringBuilder fileSystemName, uint fileSystemNameSize);

            internal static bool HasIndependentChangeTime(string fileSystem)
            {
                return string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fileSystem, "ReFS", StringComparison.OrdinalIgnoreCase);
            }

            static string VolumeFileSystem(FileStream file)
            {
                // FAT-family volumes can report LastWriteTime as ChangeTime. Check
                // the actual handle on each side before relying on a restored mtime.
                var fs = new StringBuilder(32);
                try
                {
                    if (!GetVolumeInformationByHandleW(file.SafeFileHandle, IntPtr.Zero, 0, IntPtr.Zero,
                        IntPtr.Zero, IntPtr.Zero, fs, (uint)fs.Capacity)) return null;
                    return fs.ToString();
                }
                catch (EntryPointNotFoundException) { return null; }
            }

            string Stamp(FileStream file)
            {
                if (!HasIndependentChangeTime(volumeFileSystem(file))) return null;
                FileBasicInfo info;
                if (!GetFileInformationByHandleEx(file.SafeFileHandle, 0, out info, Marshal.SizeOf(typeof(FileBasicInfo))) ||
                    info.Changed <= 0) return null;
                return InstallationVersion(file) + ":" + info.Changed.ToString(CultureInfo.InvariantCulture);
            }

            internal SpriteSyncCache(string file, FileStream source, string installed,
                Func<FileStream, string> fileSystem = null)
            {
                volumeFileSystem = fileSystem ?? VolumeFileSystem;
                path = file;
                header = "v1|" + InstallationVersion(source) + "|";
                try { saved = ReadSpriteRecords(path, disposable: true); }
                catch (IOException) { return; }
                catch (UnauthorizedAccessException) { return; }
                if (installed == null || !saved.Contains(header + installed)) saved.Clear();
            }

            internal bool CanRepairTimestamp(FileStream source, FileStream target)
            {
                // Coarse timestamps may never converge. Only recopy if both sides can be stamped.
                return saved != null && Stamp(source) != null && Stamp(target) != null;
            }

            internal bool VerifiedDefault(FileStream file)
            {
                return verifiedDefault != null && verifiedDefault == Stamp(file);
            }

            internal bool Remember(string record, FileStream source, FileStream target, bool requireHit)
            {
                if (saved == null || record == null || source.Length != target.Length ||
                    CheckedFile.LastWriteUtc(source) != CheckedFile.LastWriteUtc(target)) return false;
                string a = Stamp(source), b = Stamp(target);
                if (a == null || b == null) return false;
                string entry = record + "|" + a + "|" + b;
                if (requireHit && !saved.Contains(entry)) return false;
                current.Add(entry);
                if (record.StartsWith(DefaultSprite + "=", StringComparison.Ordinal)) verifiedDefault = b;
                return true;
            }

            internal void Save(string installed)
            {
                if (saved == null) return;
                current.Add(header + installed);
                if (current.SetEquals(saved)) return;
                try { WriteSpriteRecords(path, current); }
                catch (IOException) { } // A cache failure must never block installation or handoff.
                catch (UnauthorizedAccessException) { }
            }
        }

        static string SpriteRecord(string name, FileStream file)
        {
            if (file.Length <= 0 || file.Length > SpriteByteLimit) return null;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                file.Position = 0;
                string digest = Convert.ToBase64String(sha.ComputeHash(file));
                file.Position = 0;
                return name.ToLowerInvariant() + "=" + digest;
            }
        }

        static void CleanRetiredSprites(string assets, HashSet<string> synced)
        {
            // 两张旧主图共用经典动作。只在旧文件存在时校验一次替代图，持有新图句柄直到删除完成。
            foreach (var group in RetiredSprites.GroupBy(pair => pair.Value))
            {
                if (!synced.Any(entry => entry.StartsWith(group.Key + "=", StringComparison.Ordinal)) ||
                    !group.Any(pair => File.Exists(System.IO.Path.Combine(assets, pair.Key)))) continue;
                try
                {
                    using (var replacement = CheckedFile.OpenForRead(System.IO.Path.Combine(assets, group.Key)))
                    {
                        int rows = MotionCompanionRows(group.Key);
                        if (!synced.Contains(SpriteRecord(group.Key, replacement)) ||
                            !(rows == 0 ? ValidSprite(replacement) : ValidMotionCompanion(replacement, rows))) continue;
                        foreach (var pair in group)
                        {
                            string path = System.IO.Path.Combine(assets, pair.Key);
                            try { using (var old = CheckedFile.OpenForRemoval(path)) CheckedFile.Remove(old); }
                            catch (IOException) { } // 跳过链接，正在使用的旧图留待下次同步。
                            catch (UnauthorizedAccessException) { }
                        }
                    }
                }
                catch (IOException) { } // 替代图缺失、被锁定或不安全时保留旧图。
                catch (UnauthorizedAccessException) { }
            }
        }

        internal static string SyncAsset(string source, string target, bool required, bool sameVersion,
            HashSet<string> prior = null, SpriteSyncCache cache = null)
        {
            using (var file = CheckedFile.OpenForRead(source))
            {
                bool optionalPng = !required && source.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
                if ((required || optionalPng) && (file.Length <= 0 || file.Length > SpriteByteLimit))
                    throw new IOException("精灵表无效");
                string name = System.IO.Path.GetFileName(source);
                // 新增伴生图也可能与用户文件同名，即使没有对应的退役旧名。
                bool builtIn = BuiltInSprites.Contains(name, StringComparer.OrdinalIgnoreCase) || MotionCompanionRows(name) > 0;
                bool compare = (sameVersion || builtIn) && CheckedFile.ExistingRegular(target);
                if (compare && builtIn && sameVersion && cache != null && prior != null)
                {
                    string prefix = name.ToLowerInvariant() + "=";
                    string known = prior.FirstOrDefault(r => r.StartsWith(prefix, StringComparison.Ordinal));
                    using (var existing = CheckedFile.OpenForRead(target))
                        if (cache.Remember(known, file, existing, true)) return known;
                }
                if (required && !ValidSprite(file)) throw new IOException("精灵表无效");
                string record = builtIn ? SpriteRecord(name, file) : null;
                if (optionalPng && !sameVersion) ValidateOptionalSprite(file, name);
                bool timestampOnly = false;
                if (compare)
                {
                    using (var existing = CheckedFile.OpenForRead(target))
                    {
                        if (builtIn)
                        {
                            if (SpriteRecord(name, existing) == record)
                            {
                                if (cache == null) return record;
                                if (CheckedFile.LastWriteUtc(existing) == CheckedFile.LastWriteUtc(file))
                                {
                                    cache.Remember(record, file, existing, false);
                                    return record;
                                }
                                if (!cache.CanRepairTimestamp(file, existing)) return record;
                                timestampOnly = true;
                            }
                        }
                        else if (existing.Length == file.Length &&
                            (optionalPng || CheckedFile.LastWriteUtc(existing) == CheckedFile.LastWriteUtc(file)))
                        {
                            using (var sha = System.Security.Cryptography.SHA256.Create())
                                if (sha.ComputeHash(existing).SequenceEqual(sha.ComputeHash(file))) return null;
                            file.Position = 0;
                        }
                    }
                }
                if (optionalPng && sameVersion) ValidateOptionalSprite(file, name);
                Action<FileStream> publish = null;
                if (builtIn) publish = stage => PublishSprite(stage, target, prior, record);
                // A reader may prevent a timestamp repair. Reopen and verify the
                // surviving bytes below before accepting the record in that case.
                try { CheckedFile.WritePrivate(target, stage => CheckedFile.CopyWithTime(file, stage), true, publish); }
                catch (IOException) { if (!timestampOnly) throw; }
                catch (UnauthorizedAccessException) { if (!timestampOnly) throw; }
                if (builtIn && cache != null)
                {
                    // Bind the stamp to the final, closed-and-reopened file. A
                    // competing replacement cannot inherit the stage's digest.
                    using (var installed = CheckedFile.OpenForRead(target))
                    {
                        if (SpriteRecord(name, installed) != record) throw new IOException("安装的精灵表已更换");
                        cache.Remember(record, file, installed, false);
                    }
                }
                return record;
            }
        }

        static void ValidateOptionalSprite(FileStream file, string name)
        {
            int rows = MotionCompanionRows(name);
            if (!(rows > 0 ? ValidMotionCompanion(file, rows) : ValidSprite(file)))
                throw new IOException("精灵表无效");
        }

        static void PublishSprite(FileStream stage, string target, HashSet<string> prior, string incoming)
        {
            if (!CheckedFile.ExistingRegular(target)) { CheckedFile.Publish(stage, target); return; }
            // 首次引入的内置名可能已有用户皮肤。按句柄保留原件，发布失败也只向空槽回滚。
            using (var current = CheckedFile.OpenForRemoval(target))
            {
                string dir = System.IO.Path.GetDirectoryName(target);
                string name = System.IO.Path.GetFileName(target);
                // A timestamp-only repair may follow a partial inventory. Recheck
                // the displaced handle against both official digests before moving it.
                string old = SpriteRecord(name, current);
                bool known = old == incoming || (prior != null && prior.Contains(old));
                string stem = System.IO.Path.GetFileNameWithoutExtension(name) + "-custom-backup";
                string backup = System.IO.Path.Combine(dir, stem + ".png");
                if (known) backup = System.IO.Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp");
                else if (File.Exists(backup) || Directory.Exists(backup))
                    backup = System.IO.Path.Combine(dir, stem + "-" + Guid.NewGuid().ToString("N") + ".png");
                CheckedFile.Publish(current, backup);
                CompleteInstallation(stage, target, current, !known);
            }
        }

        // 桌宠和守护进程各自接管。只有新版持有对应标记，先接管的一方仍须等旧同伴退出。
        const string ClassicOwnerSuffix = ".ClassicSprites";

        internal static Mutex MarkClassicOwner(string role)
        {
            return new Mutex(false, role + ClassicOwnerSuffix);
        }

        static bool NeedsRetiredSprites(string role)
        {
            return Watcher.MutexExists(role) && !Watcher.MutexExists(role + ClassicOwnerSuffix);
        }

        internal static void FinishSpriteHandoff(string petMutex = PetMutex, string watchMutex = WatchMutex)
        {
            if (string.IsNullOrEmpty(DataDir)) return;
            string dir = System.IO.Path.GetDirectoryName(InstalledExe);
            string assets = System.IO.Path.Combine(dir, "assets");
            try
            {
                using (var gate = new Mutex(false, SyncMutexName))
                {
                    try { if (!gate.WaitOne(2000)) return; }
                    catch (AbandonedMutexException) { }
                    try
                    {
                        if (NeedsRetiredSprites(petMutex) || NeedsRetiredSprites(watchMutex)) return;
                        using (CheckedFile.GuardDirectory(assets, false))
                        {
                            if (!RetiredSprites.Keys.Any(name => File.Exists(System.IO.Path.Combine(assets, name)))) return;
                            var synced = ReadSpriteRecords(System.IO.Path.Combine(dir, SpriteRecords));
                            if (synced.Count > 0 && SafeInstallation()) CleanRetiredSprites(assets, synced);
                        }
                    }
                    finally { gate.ReleaseMutex(); }
                }
            }
            catch (IOException) { } // 未安装或交接期间被占用，下次同步重试。
            catch (UnauthorizedAccessException) { }
        }

        internal static string InstallationVersion(FileStream file)
        {
            return CheckedFile.Identity(file) + ":" + CheckedFile.LastWriteUtc(file).Ticks.ToString(CultureInfo.InvariantCulture)
                + ":" + file.Length.ToString(CultureInfo.InvariantCulture);
        }

        internal static void PublishInstalled(FileStream stage, string dst, string previous)
        {
            if (previous == null) { CheckedFile.Publish(stage, dst); return; }
            // 不以路径替换已验证的目标。只有通过版本复核的同一句柄才可移开。
            using (var current = CheckedFile.OpenForInstallation(dst, true))
            {
                if (InstallationVersion(current) != previous ||
                    (CheckedFile.LastWriteUtc(current) - CheckedFile.LastWriteUtc(stage)).TotalSeconds > 2)
                    throw new IOException("安装文件已更换或更新");
                string old = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(dst),
                    "FireflyPet-" + Guid.NewGuid().ToString("N") + ".old");
                CheckedFile.Publish(current, old);
                CompleteInstallation(stage, dst, current);
            }
        }

        internal static void CompleteInstallation(FileStream stage, string dst, FileStream displaced, bool keepDisplaced = false)
        {
            // Both publication and rollback refuse to replace a competing install.
            try { CheckedFile.Publish(stage, dst); }
            catch
            {
                try { CheckedFile.Publish(displaced, dst); }
                catch (IOException) { } // A winner owns dst. Leave the old image for normal cleanup.
                catch (UnauthorizedAccessException) { }
                throw;
            }
            if (keepDisplaced) return;
            try { CheckedFile.Remove(displaced); }
            catch (IOException) { } // Mapped images can remain until the next launch.
            catch (UnauthorizedAccessException) { }
        }

        // 启动时记下自己 exe 的修改时间。插件升级后 SyncInstall 会把更新的 exe 放进安装目录（复制保留修改时间），
        // 正在运行的旧桌宠和守护进程靠比较这个时间发现新版，空闲时自己换成新版。
        static readonly DateTime SelfTime = ExeTime(System.Reflection.Assembly.GetExecutingAssembly().Location);

        static DateTime ExeTime(string f)
        {
            try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MaxValue; }
        }

        public static bool NewerInstalled()
        {
            try { return ExeTime(InstalledExe) > SelfTime.AddSeconds(2) && SafeInstallation(); } catch { return false; }
        }

        internal static bool SafeInstallation()
        {
            try
            {
                using (var exe = CheckedFile.OpenForRead(InstalledExe))
                using (var sprite = CheckedFile.OpenForRead(System.IO.Path.Combine(DataDir, "app", "assets", DefaultSprite)))
                    return exe.Length > 0 && ValidSprite(sprite);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static void LaunchPet()
        {
            if (Watcher.PetRunning()) return;
            string exe = SafeInstallation() ? InstalledExe : System.Reflection.Assembly.GetExecutingAssembly().Location;
            StartChecked(exe, "--data \"" + DataDir + "\"");
        }

        internal static void StartChecked(string exe, string arguments)
        {
            using (CheckedFile.GuardDirectory(System.IO.Path.GetDirectoryName(exe), false))
            using (CheckedFile.OpenForRead(exe))
            using (Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false })) { }
        }

        static void CleanOldBinaries()
        {
            if (string.IsNullOrEmpty(DataDir)) return;
            try
            {
                // 只清理当前数据目录下的安装副本，不扫描插件或宿主进程目录。
                string dir = System.IO.Path.GetDirectoryName(InstalledExe);
                using (CheckedFile.GuardDirectory(dir, false))
                foreach (string pattern in new[] { "FireflyPet.exe*.old", "FireflyPet-*.old" })
                {
                    foreach (string f in Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                    {
                        // .NET Framework 的三字符扩展名通配还可能匹配 .older。
                        string name = System.IO.Path.GetFileName(f);
                        if (!Regex.IsMatch(name, @"\AFireflyPet(?:\.exe\.(?:[0-9]+|v[0-9]+(?:\.[0-9]+){1,3})|-[0-9a-f]{32})\.old\z",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) continue;
                        try { using (var old = CheckedFile.OpenForRemoval(f)) CheckedFile.Remove(old); }
                        catch (IOException) { } // 旧进程未退出，留给下次启动
                        catch (UnauthorizedAccessException) { }
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static CheckedFile.Stamp WritePid(string path)
        {
            try
            {
                byte[] bytes;
                using (var process = Process.GetCurrentProcess())
                    bytes = Encoding.ASCII.GetBytes(process.Id.ToString(CultureInfo.InvariantCulture));
                CheckedFile.Stamp stamp = null;
                CheckedFile.WritePrivate(path, stage =>
                {
                    stage.Write(bytes, 0, bytes.Length);
                    stamp = new CheckedFile.Stamp(stage, bytes);
                }, true);
                return stamp;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        internal static void RemovePid(string path, CheckedFile.Stamp stamp)
        {
            if (stamp == null) return;
            try
            {
                using (var file = CheckedFile.OpenForRemoval(path)) CheckedFile.RemoveIfMatches(file, stamp);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // 单独成方法：守护模式不会因 JIT 编译 Main 而加载 WPF
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static int RunPet(bool demo)
        {
            bool created;
            using (var mutex = new Mutex(true, PetMutex, out created))
            using (var owner = created ? MarkClassicOwner(PetMutex) : null)
            {
                if (!created) return 0;
                FinishSpriteHandoff();
                CleanOldBinaries();
                string pidFile = System.IO.Path.Combine(DataDir, "pet.pid");
                var pid = WritePid(pidFile);
                try
                {
                    // 透明窗口用显卡渲染时，每帧要从显存读回再贴到桌面，这条路径在画萤火、气泡渐变、夜光时会漏非托管内存
                    // （实测每分钟 5～27MB）。窗口很小，软件渲染反而更省：不再泄漏，启动内存从约 160MB 降到约 80MB，CPU 也更低
                    RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                    var app = new Application();
                    app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                    app.DispatcherUnhandledException += (s, e) => { Log("未处理异常: " + e.Exception); e.Handled = true; };
                    var win = new PetWindow(demo);
                    using (var quit = new EventWaitHandle(false, EventResetMode.AutoReset, PetQuit))
                    {
                        var wait = ThreadPool.RegisterWaitForSingleObject(quit, (state, timeout) =>
                        {
                            Log("收到退出信号");
                            win.Dispatcher.BeginInvoke(new Action(() => win.Close()));
                        }, null, Timeout.Infinite, true);
                        try { app.Run(win); }
                        finally { wait.Unregister(null); }
                    }
                }
                finally { RemovePid(pidFile, pid); }
            }
            // 互斥量释放之后再启动新版，否则新进程会以为已经有一只在运行
            if (RestartExe != null)
            {
                try { StartChecked(RestartExe, "--data \"" + DataDir + "\""); }
                catch (Exception e) { Log("换新版重启失败: " + e.Message); }
            }
            return 0;
        }

        public static void Log(string msg)
        {
            try
            {
                string f = System.IO.Path.Combine(DataDir, "pet.log");
                if (File.Exists(f) && new FileInfo(f).Length > 256 * 1024)
                {
                    using (var old = CheckedFile.OpenForRemoval(f))
                        if (old.Length > 256 * 1024) CheckedFile.ReplaceRegular(old, f + ".1");
                }
                // 损坏档恢复也会写日志，不能通过日志链接改写备份。
                using (var log = CheckedFile.OpenForAppend(f))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine);
                    log.Seek(0, SeekOrigin.End);
                    log.Write(bytes, 0, bytes.Length);
                }
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- 跟随 Claude 桌面端

    // 开机自启的守护进程（--watch）：不加载 WPF，每 3 秒看一眼 Claude 桌面端是否在运行，
    // 桌面端从无到有时拉起桌宠；桌宠自己负责在桌面端退出后跟着退出。
    static class Watcher
    {
        public static int Run()
        {
            bool created;
            using (var mutex = new Mutex(true, Program.WatchMutex, out created))
            using (var owner = created ? Program.MarkClassicOwner(Program.WatchMutex) : null)
            {
                if (!created) return 0;
                Program.FinishSpriteHandoff();
                string cfgFile = System.IO.Path.Combine(Program.DataDir, "config.json");
                bool was = false;
                using (var quit = new EventWaitHandle(false, EventResetMode.AutoReset, Program.WatchQuit))
                while (!Program.NewerInstalled())
                {
                    bool up = AnyHostDesktopRunning();
                    // 只在"桌面端刚启动"时拉起：用户手动退出桌宠后，不会被立刻拉回来
                    if (up && !was && Json.Load<Config>(cfgFile).FollowClaude)
                    {
                        try { Program.LaunchPet(); }
                        catch (Exception e) { Program.Log("守护进程启动桌宠失败: " + e.Message); }
                    }
                    was = up;
                    if (quit.WaitOne(3000)) { Program.Log("守护进程收到退出信号"); return 0; }
                }
            }
            // 插件升级带来了新版：自己退出，让新版接着守护
            Program.Log("守护进程发现新版，切换到 " + Program.InstalledExe);
            try { Program.StartChecked(Program.InstalledExe, "--watch --data \"" + Program.DataDir + "\""); }
            catch (Exception e) { Program.Log("守护进程换新版失败: " + e.Message); }
            return 0;
        }

        public static bool PetRunning() { return MutexExists(Program.PetMutex); }
        public static bool WatchRunning() { return MutexExists(Program.WatchMutex); }

        internal static bool MutexExists(string name)
        {
            Mutex m;
            if (!Mutex.TryOpenExisting(name, out m)) return false;
            m.Dispose();
            return true;
        }

        // Claude 桌面端的主程序也叫 claude.exe；Claude Code CLI（含桌面端内置的那份）同名，按路径排除
        // 每 3 秒问一次：先看上次找到的那个桌面端进程还在不在（很便宜），不在了才把所有进程扫一遍
        static int knownDesktop;
        public static bool ClaudeDesktopRunning()
        {
            if (knownDesktop != 0 && IsDesktopPath(ImagePath(knownDesktop, true))) return true;
            knownDesktop = DesktopPids().FirstOrDefault();
            return knownDesktop != 0;
        }

        public static bool IsDesktopPath(string path)
        {
            path = (path ?? "").ToLowerInvariant();
            return path.EndsWith("\\claude.exe") && !path.Contains("\\claude-code\\") && !path.Contains("\\.local\\") && !path.Contains("\\npm\\");
        }

        public static bool IsAntigravityDesktopPath(string path)
        {
            path = (path ?? "").ToLowerInvariant();
            return path.EndsWith("\\antigravity.exe") && !path.Contains("\\node_modules\\") && !path.Contains("\\npm\\");
        }

        public static bool IsCodexDesktopPath(string path)
        {
            path = (path ?? "").ToLowerInvariant();
            if (!path.EndsWith("\\codex.exe")) return false;
            if (path.Contains("\\npm\\") || path.Contains("\\node_modules\\") || path.Contains("\\.local\\")
                || path.Contains("\\.cargo\\") || path.Contains("\\scoop\\") || path.Contains("\\winget\\links\\")
                || path.Contains("\\resources\\") || path.Contains("\\vendor\\"))
                return false;
            return true;
        }

        public static bool IsHostDesktopPath(string path)
        {
            return IsDesktopPath(path) || IsAntigravityDesktopPath(path) || IsCodexDesktopPath(path);
        }

        static volatile int knownHostDesktop;
        static readonly Dictionary<int, bool> hostCache = new Dictionary<int, bool>();
        static readonly string[] HostExes = { "claude.exe", "antigravity.exe", "codex.exe" };

        // 检测 Claude / Antigravity / Codex 任意桌面端是否在运行：优先复查已缓存 PID，失效时单次快照扫描
        public static bool AnyHostDesktopRunning()
        {
            int pid = knownHostDesktop;
            if (pid != 0 && IsHostDesktopPath(ImagePath(pid, true))) return true;
            pid = HostDesktopPids().FirstOrDefault();
            knownHostDesktop = pid;
            return pid != 0;
        }

        public static HashSet<int> HostDesktopPids()
        {
            var pids = new HashSet<int>();
            lock (hostCache)
            {
                var alive = PidsNamedAny(HostExes);
                foreach (int pid in hostCache.Keys.Where(k => !alive.Contains(k)).ToList()) hostCache.Remove(pid);
                foreach (int pid in alive)
                {
                    bool desk;
                    if (!hostCache.TryGetValue(pid, out desk))
                    {
                        string path = ImagePath(pid);
                        desk = IsHostDesktopPath(path);
                        if (path.Length > 0) hostCache[pid] = desk;
                    }
                    if (desk) pids.Add(pid);
                }
            }
            return pids;
        }

        // 每个 claude.exe 是不是桌面端只查一次路径；进程列表用轻量快照（Process.GetProcessesByName 每次约 10ms）
        static readonly Dictionary<int, bool> desktopCache = new Dictionary<int, bool>();

        public static HashSet<int> DesktopPids()
        {
            var pids = new HashSet<int>();
            lock (desktopCache)
            {
                var alive = PidsNamed("claude.exe");
                foreach (int pid in desktopCache.Keys.Where(k => !alive.Contains(k)).ToList()) desktopCache.Remove(pid);
                foreach (int pid in alive)
                {
                    bool desk;
                    if (!desktopCache.TryGetValue(pid, out desk))
                    {
                        string path = ImagePath(pid);
                        desk = IsDesktopPath(path);
                        if (path.Length > 0) desktopCache[pid] = desk; // 查不到路径的（刚启动或没权限）下次再查
                    }
                    if (desk) pids.Add(pid);
                }
            }
            return pids;
        }

        static HashSet<int> PidsNamed(string exe)
        {
            return PidsNamedAny(new[] { exe });
        }

        static HashSet<int> PidsNamedAny(string[] exes)
        {
            var pids = new HashSet<int>();
            IntPtr snap = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return pids;
            try
            {
                var e = new PROCESSENTRY32 { dwSize = Marshal.SizeOf(typeof(PROCESSENTRY32)) };
                for (bool ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
                {
                    for (int i = 0; i < exes.Length; i++)
                    {
                        if (string.Equals(e.szExeFile, exes[i], StringComparison.OrdinalIgnoreCase))
                        {
                            pids.Add(e.th32ProcessID);
                            break;
                        }
                    }
                }
            }
            finally { CloseHandle(snap); }
            return pids;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32
        {
            public int dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public int th32ModuleID, cntThreads, th32ParentProcessID, pcPriClassBase, dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(int flags, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] static extern bool Process32First(IntPtr snap, ref PROCESSENTRY32 e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] static extern bool Process32Next(IntPtr snap, ref PROCESSENTRY32 e);

        // aliveOnly：进程已经退出（还有别人拿着句柄）时当作不存在
        public static string ImagePath(int pid, bool aliveOnly = false)
        {
            IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (h == IntPtr.Zero) return "";
            try
            {
                int code;
                if (aliveOnly && GetExitCodeProcess(h, out code) && code != 259 /* STILL_ACTIVE */) return "";
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : "";
            }
            finally { CloseHandle(h); }
        }

        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr h, out int code);
    }

    // ---------------------------------------------------------------- 开机自启

    static class Autorun
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "FireflyClaudePet";

        public static bool Enabled
        {
            get
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key))
                    return k != null && k.GetValue(Name) != null;
            }
        }

        // 由用户在右键菜单里手动开关
        public static void Set(bool on)
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key))
            {
                if (on)
                {
                    string exe = Program.SafeInstallation() ? Program.InstalledExe : System.Reflection.Assembly.GetExecutingAssembly().Location;
                    k.SetValue(Name, "\"" + exe + "\" --watch");
                    Program.StartChecked(exe, "--watch"); // 已在运行的话会自己退出
                }
                else k.DeleteValue(Name, false);
            }
        }
    }
}
