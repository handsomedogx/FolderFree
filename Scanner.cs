using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FolderFree
{
    internal sealed class Holder
    {
        public int Pid;
        public string Name;
        public DateTime StartTimeUtc;
        public List<string> Paths = new List<string>();

        // A sharing violation applies to a path, not necessarily every process
        // that has the path open. The scanner never closes a foreign handle.
        public bool BlocksDelete;
    }

    internal sealed class ScanResult
    {
        public List<Holder> Holders = new List<Holder>();
        public List<string> Conflicts = new List<string>();
        public int Inspected;
        public int Skipped;
        public bool Truncated;
    }

    internal static class Scanner
    {
        private const int MaxItems = 100000;
        private const int MaxMilliseconds = 45000;
        private const int MaxFallbackQueries = 16;
        private const int MaxWorkers = 8;
        private const int DirectoryBatch = 128;
        private const int InlineEntries = 48;
        private const int ProbeBatch = 512;
        private const int ImageBatch = 32;
        private const int SharingViolation = 32;
        private const int LockViolation = 33;
        private const uint ReadAttributes = 0x80;
        private const uint DeleteAccess = 0x10000;
        private const int FileProcessIdsUsingFileInformation = 47;

        private static readonly HashSet<string> ImageExtensions = new HashSet<string>(
            new[] { ".exe", ".dll", ".sys", ".ocx", ".pyd", ".node", ".cpl", ".scr", ".com", ".ax", ".acm", ".mui" },
            StringComparer.OrdinalIgnoreCase);

        public static ScanResult Scan(string fullPath, CancellationToken token, Action<int> progress,
                                      Action<string> onValidated = null)
        {
            token.ThrowIfCancellationRequested();
            string path = ValidateTarget(fullPath);
            if (onValidated != null) onValidated(path);
            return new Session(token).Run(path, progress);
        }

        public static bool StillHolding(Holder original, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (original == null || original.Pid <= 0 || original.StartTimeUtc == DateTime.MinValue)
                return false;

            var session = new Session(token);
            foreach (string path in original.Paths)
            {
                token.ThrowIfCancellationRequested();
                if (session.Elapsed >= 5000) break;
                try
                {
                    FileAttributes attributes;
                    string currentPath = ValidateTarget(path, out attributes);
                    // Revisit exactly this item. Do not scan the whole subtree.
                    session.Inspect(currentPath, attributes);
                }
                catch (Exception ex) when (IsPathError(ex)) { continue; }
                token.ThrowIfCancellationRequested();
                Holder current;
                if (session.ByPid.TryGetValue(original.Pid, out current))
                {
                    if (current.StartTimeUtc != original.StartTimeUtc) return false;
                    // An image or a shared file may remain open even when the
                    // actual sharing conflict has disappeared since the scan.
                    if (!original.BlocksDelete || current.BlocksDelete) return true;
                }
            }
            return false;
        }

        private static bool IsPathError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                   ex is NotSupportedException || ex is System.Security.SecurityException;
        }

        private static bool SkipAttributes(FileAttributes attributes)
        {
            return (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline |
                                  FileAttributes.Device | (FileAttributes)0x40000 | (FileAttributes)0x400000)) != 0;
        }

        private static string ValidateTarget(string input)
        {
            FileAttributes attributes;
            return ValidateTarget(input, out attributes);
        }

        private static string ValidateTarget(string input, out FileAttributes attributes)
        {
            if (string.IsNullOrWhiteSpace(input) || input.Length < 3 || input[1] != ':' ||
                !((input[0] >= 'A' && input[0] <= 'Z') || (input[0] >= 'a' && input[0] <= 'z')) ||
                (input[2] != '\\' && input[2] != '/') || input.IndexOf(':', 2) >= 0)
                throw new IOException("请选择本地磁盘上的文件或文件夹。");

            string path = Path.GetFullPath(input);
            string root = Path.GetPathRoot(path);
            uint type = GetDriveTypeW(root);
            if (type != 2 && type != 3 && type != 6)
                throw new IOException("只扫描本地磁盘，不支持网络驱动器或未就绪的磁盘。");
            if (path.Length > root.Length) path = path.TrimEnd('\\');

            // Reject linked ancestors before looking up any of their children.
            int offset = root.Length;
            while (true)
            {
                int end = path.IndexOf('\\', offset);
                string part = end < 0 ? path : path.Substring(0, end);
                attributes = File.GetAttributes(part);
                if (SkipAttributes(attributes))
                    throw new IOException("路径包含链接、挂载点或离线项目，请选择实际的本地路径。");
                if (end < 0) break;
                offset = end + 1;
            }
            return path;
        }

        private sealed class Session
        {
            private readonly CancellationToken token;
            private readonly Stopwatch timer = Stopwatch.StartNew();
            private readonly ScanResult result = new ScanResult();
            private readonly int self;
            // Native PID queries must never write into another worker's buffer.
            [ThreadStatic] private static byte[] buffer;
            private int reserved = 1; // Include the selected target.
            private long nextUpdate = 100;
            private int fallbacks;
            public readonly Dictionary<int, Holder> ByPid = new Dictionary<int, Holder>();
            public long Elapsed { get { return timer.ElapsedMilliseconds; } }

            public Session(CancellationToken token)
            {
                this.token = token;
                using (var process = Process.GetCurrentProcess()) self = process.Id;
            }

            public ScanResult Run(string target, Action<int> progress)
            {
                FileAttributes first = File.GetAttributes(target);
                Inspect(target, first);
                if (progress != null) progress(result.Inspected);
                token.ThrowIfCancellationRequested();

                if ((first & FileAttributes.Directory) != 0 && !SkipAttributes(first))
                    Walk(target, progress);
                token.ThrowIfCancellationRequested();
                result.Holders.AddRange(ByPid.Values);
                result.Holders.Sort((left, right) => {
                    int rank = right.BlocksDelete.CompareTo(left.BlocksDelete);
                    return rank != 0 ? rank : left.Pid.CompareTo(right.Pid);
                });
                if (progress != null) progress(result.Inspected);
                return result;
            }

            private sealed class Item
            {
                public string Path;
                public Lazy<bool> ParentValid;
                public bool Directory, Detailed, Conflict, Skipped, Completed;
                public DateTime Observed;
                public int[] Pids = Array.Empty<int>();
            }

            private void Walk(string target, Action<int> progress)
            {
                var options = new ParallelOptions {
                    CancellationToken = token,
                    MaxDegreeOfParallelism = Math.Min(MaxWorkers, Environment.ProcessorCount)
                };
                var directories = new Queue<string>();
                var images = new List<Item>();
                var batch = new List<Item>();
                directories.Enqueue(target);

                // Breadth first. Keep directory reads and file probes parallel,
                // but merge in enumeration order. Defer expensive image queries.
                while (directories.Count != 0 && !result.Truncated)
                {
                    token.ThrowIfCancellationRequested();
                    if (Elapsed >= MaxMilliseconds) { result.Truncated = true; break; }
                    int count = Math.Min(DirectoryBatch, directories.Count);
                    var paths = new string[count];
                    var listings = new List<Item>[count];
                    for (int i = 0; i < count; i++) paths[i] = directories.Dequeue();
                    Parallel.For(0, count, options, i => listings[i] = ReadDirectory(paths[i]));

                    batch.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        string parent = paths[i];
                        Lazy<bool> valid = null;
                        foreach (var item in listings[i])
                        {
                            if (item.Skipped) { result.Skipped++; continue; }
                            if (item.Directory) directories.Enqueue(item.Path);
                            if (item.Detailed) { images.Add(item); continue; }
                            if (batch.Count % ProbeBatch == 0) valid = null;
                            if (!item.Completed)
                            {
                                // A large directory may span multiple batches.
                                // Revalidate its ancestors once per batch at probe time.
                                if (valid == null) valid = new Lazy<bool>(() => IsLocalDirectory(parent));
                                item.ParentValid = valid;
                            }
                            batch.Add(item);
                        }
                    }
                    InspectAll(batch, ProbeBatch, options, progress);
                    if (reserved > MaxItems || Elapsed >= MaxMilliseconds) result.Truncated = true;
                }
                // An item limit still allows queries for images already counted.
                InspectAll(images, ImageBatch, options, progress);
            }

            private static bool IsLocalDirectory(string path)
            {
                try
                {
                    FileAttributes attributes;
                    ValidateTarget(path, out attributes);
                    return (attributes & FileAttributes.Directory) != 0;
                }
                catch (Exception ex) when (IsPathError(ex)) { return false; }
            }

            private List<Item> ReadDirectory(string directory)
            {
                var items = new List<Item>();
                try
                {
                    ValidateTarget(directory); // An ancestor may have changed in the queue.
                    foreach (var info in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                    {
                        token.ThrowIfCancellationRequested();
                        // Include all in-flight entries, skipped items and deferred images.
                        if (Elapsed >= MaxMilliseconds || Interlocked.Increment(ref reserved) > MaxItems) break;
                        // FileSystemInfo carries the attributes from directory enumeration.
                        try
                        {
                            FileAttributes attributes = info.Attributes;
                            if (SkipAttributes(attributes)) { items.Add(new Item { Skipped = true }); continue; }
                            bool folder = (attributes & FileAttributes.Directory) != 0;
                            var item = new Item {
                                Path = info.FullName, Directory = folder,
                                Detailed = !folder && ImageExtensions.Contains(info.Extension)
                            };
                            // Finish small directories on their current worker. Spread
                            // the rest of a large directory across the worker pool.
                            if (!item.Detailed && items.Count < InlineEntries)
                            {
                                Check(item);
                                item.Completed = true;
                            }
                            items.Add(item);
                        }
                        catch (Exception ex) when (IsPathError(ex)) { items.Add(new Item { Skipped = true }); }
                    }
                }
                catch (Exception ex) when (IsPathError(ex))
                {
                    if (Interlocked.Increment(ref reserved) <= MaxItems) items.Add(new Item { Skipped = true });
                }
                return items;
            }

            private void InspectAll(List<Item> items, int size, ParallelOptions options, Action<int> progress)
            {
                // Only the caller merges PIDs, runs fallbacks and reports progress.
                for (int start = 0; start < items.Count; start += size)
                {
                    int end = Math.Min(items.Count, start + size);
                    Parallel.For(start, end, options, i => {
                        if (!items[i].Completed) Probe(items[i]);
                    });
                    // Keep completed observations even if the deadline expired
                    // during this batch. Never count an unstarted check as clear.
                    for (int i = start; i < end; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (items[i].Completed) Record(items[i]);
                        else result.Truncated = true;
                        if (progress != null && Elapsed >= nextUpdate)
                        {
                            nextUpdate = Elapsed + 100;
                            progress(result.Inspected);
                        }
                    }
                }
                token.ThrowIfCancellationRequested();
            }

            public void Inspect(string path, FileAttributes attributes)
            {
                if (SkipAttributes(attributes)) { result.Skipped++; return; }
                var item = new Item { Path = path, Directory = (attributes & FileAttributes.Directory) != 0,
                                      Detailed = true };
                Check(item);
                Record(item);
            }

            private void Probe(Item item)
            {
                token.ThrowIfCancellationRequested();
                if (Elapsed >= MaxMilliseconds) return;
                try
                {
                    if (item.Detailed)
                    {
                        // Deferred images may have been replaced since enumeration.
                        FileAttributes attributes;
                        item.Path = ValidateTarget(item.Path, out attributes);
                        item.Directory = (attributes & FileAttributes.Directory) != 0;
                    }
                    else if (!item.ParentValid.Value) item.Skipped = true;
                    if (!item.Skipped) Check(item);
                }
                catch (Exception ex) when (IsPathError(ex)) { item.Skipped = true; }
                item.Completed = true;
            }

            private void Check(Item item)
            {
                token.ThrowIfCancellationRequested();
                // Probe the existing sharing mode only. No disposition change,
                // FILE_FLAG_DELETE_ON_CLOSE, data reads, writes or renames.
                int error;
                using (SafeFileHandle probe = Open(item.Path, DeleteAccess))
                    error = probe.IsInvalid ? Marshal.GetLastWin32Error() : 0;

                if (error == 2 || error == 3) { item.Skipped = true; return; }
                if (error != 0 || (item.Detailed && !item.Directory))
                {
                    item.Conflict = error == SharingViolation || error == LockViolation;
                    item.Observed = DateTime.UtcNow;
                    item.Pids = QueryUsers(item.Path);
                }
            }

            private void Record(Item item)
            {
                if (item.Skipped) { result.Skipped++; return; }
                bool found = false;
                bool queried = item.Pids != null;
                if (queried)
                {
                    foreach (int pid in item.Pids)
                    {
                        token.ThrowIfCancellationRequested();
                        found |= AddUser(pid, item.Path, item.Conflict, item.Observed, DateTime.MinValue);
                    }
                }
                if (!item.Directory && (!queried || (item.Conflict && !found)) &&
                    fallbacks < MaxFallbackQueries && Elapsed < MaxMilliseconds)
                {
                    token.ThrowIfCancellationRequested();
                    fallbacks++;
                    queried |= QueryRestartManager(item.Path, item.Conflict, item.Observed, ref found);
                }
                if (item.Conflict && !found) result.Conflicts.Add(item.Path);
                if (!queried && !item.Conflict) result.Skipped++;
                else result.Inspected++;
            }

            private bool AddUser(int pid, string path, bool conflict, DateTime observed, DateTime expected)
            {
                if (pid <= 0 || pid == self) return false;
                Holder holder;
                bool isNew = !ByPid.TryGetValue(pid, out holder);
                if (isNew)
                {
                    holder = new Holder { Pid = pid, Name = "未知进程", StartTimeUtc = DateTime.MinValue };
                    try
                    {
                        using (var process = Process.GetProcessById(pid))
                        {
                            holder.Name = process.ProcessName;
                            holder.StartTimeUtc = process.StartTime.ToUniversalTime();
                        }
                    }
                    catch (ArgumentException) { return false; }
                    catch (InvalidOperationException) { return false; }
                    catch (Win32Exception) { /* Protected process, display only. */ }
                }
                // Workers may observe processes in a different order from merging.
                if (holder.StartTimeUtc > observed) return false;
                if (expected != DateTime.MinValue && holder.StartTimeUtc != DateTime.MinValue &&
                    expected != holder.StartTimeUtc) return false;
                if (isNew) ByPid.Add(pid, holder);
                if (conflict && !holder.BlocksDelete) holder.Paths.Insert(0, path);
                else holder.Paths.Add(path);
                holder.BlocksDelete |= conflict;
                return true;
            }

            private static int[] QueryUsers(string path)
            {
                using (SafeFileHandle handle = Open(path, ReadAttributes))
                {
                    if (handle.IsInvalid) return null;
                    if (buffer == null) buffer = new byte[32768];
                    IoStatus io;
                    int status = NtQueryInformationFile(handle, out io, buffer, buffer.Length,
                                                        FileProcessIdsUsingFileInformation);
                    if (status != 0) return null;
                    int count = BitConverter.ToInt32(buffer, 0);
                    int width = IntPtr.Size; // ULONG followed by aligned ULONG_PTR[]
                    long bytes = io.Information.ToInt64();
                    if (count < 0 || bytes > buffer.Length || bytes < ((long)count + 1) * width)
                        return null;
                    var pids = new int[count];
                    for (int i = 0; i < count; i++)
                        pids[i] = BitConverter.ToInt32(buffer, (i + 1) * width);
                    return pids;
                }
            }

            // Windows Restart Manager is a fallback for individual files when
            // the underlying file system doesn't support the native query.
            // Directories are not supported by RmGetList. Never call RmShutdown.
            private bool QueryRestartManager(string path, bool conflict, DateTime observed, ref bool found)
            {
                uint session;
                if (RmStartSession(out session, 0, new StringBuilder(33)) != 0) return false;
                try
                {
                    if (RmRegisterResources(session, 1, new[] { path }, 0, IntPtr.Zero, 0, IntPtr.Zero) != 0)
                        return false;
                    uint capacity = 8;
                    for (int retry = 0; retry < 3 && capacity <= 4096; retry++)
                    {
                        token.ThrowIfCancellationRequested();
                        var list = new RmProcess[capacity];
                        uint needed, reasons;
                        int code = RmGetList(session, out needed, ref capacity, list, out reasons);
                        if (code == 234) { capacity = needed; continue; }
                        if (code != 0 || capacity > list.Length) return false;
                        for (int i = 0; i < capacity; i++)
                        {
                            long stamp = ((long)list[i].StartHigh << 32) | list[i].StartLow;
                            if (stamp <= 0 || stamp > DateTime.MaxValue.ToFileTimeUtc()) continue;
                            found |= AddUser(list[i].Pid, path, conflict, observed, DateTime.FromFileTimeUtc(stamp));
                        }
                        return true;
                    }
                    return false;
                }
                finally { RmEndSession(session); }
            }
        }

        private static SafeFileHandle Open(string path, uint access)
        {
            const uint shareAll = 7, openExisting = 3;
            const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000, noRecall = 0x00100000;
            return CreateFileW(@"\\?\" + path, access, shareAll, IntPtr.Zero, openExisting,
                               backupSemantics | openReparsePoint | noRecall, IntPtr.Zero);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatus { public IntPtr Status, Information; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RmProcess
        {
            public int Pid;
            public uint StartLow, StartHigh;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string App;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
            public uint Type, Status, Session, Restartable;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint GetDriveTypeW(string root);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
                                                         uint disposition, uint flags, IntPtr template);
        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationFile(SafeFileHandle handle, out IoStatus status,
                                                          [Out] byte[] buffer, int size, int kind);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int RmStartSession(out uint id, uint flags, [Out] StringBuilder key);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int RmRegisterResources(uint id, uint files, [In] string[] names,
                                                       uint apps, IntPtr processes, uint services, IntPtr serviceNames);
        [DllImport("rstrtmgr.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int RmGetList(uint id, out uint needed, ref uint count, [Out] RmProcess[] list,
                                             out uint reasons);
        [DllImport("rstrtmgr.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int RmEndSession(uint id);
    }
}
