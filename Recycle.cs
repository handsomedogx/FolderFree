using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Folder = System.Environment.SpecialFolder;

namespace FolderFree
{
    internal static class Recycle
    {
        const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
        const string Protected = "为保护系统和个人资料，不能在这里移除此位置。";
        const string Changed = "目标已改变或无法核对，请重新扫描后再试。";
        const string Unavailable = "无法确认此位置可使用回收站，已停止操作。";

        static bool Within(string path, string root)
        {
            return !string.IsNullOrEmpty(root) && !string.IsNullOrEmpty(path) &&
                   (path.Equals(root, IgnoreCase) || path.StartsWith(root.TrimEnd('\\') + "\\", IgnoreCase));
        }

        static string Known(Folder folder)
        {
            return Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
        }

        public static string Check(string fullPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(fullPath) || fullPath.Length < 3 ||
                    fullPath[1] != ':' || fullPath[2] != '\\' || fullPath.IndexOf(':', 2) >= 0 ||
                    fullPath.IndexOfAny(new[] { '?', '*', '/', '\0' }) >= 0)
                    return "仅可将本地磁盘上的文件和文件夹移入回收站。";
                string path = fullPath.TrimEnd('\\');
                if (path.Length <= 2) return "不能移除磁盘根目录。";
                if (path.Length >= 260) return "路径过长，无法安全移入回收站。";
                if (!path.Equals(Path.GetFullPath(path), IgnoreCase)) return "请选择完整、明确的文件或文件夹路径。";
                string root = Path.GetPathRoot(path);
                if (new DriveInfo(root).DriveType != DriveType.Fixed) return "仅支持本地固定磁盘的回收站。";

                foreach (string folder in new[] { Known(Folder.Windows), Known(Folder.ProgramFiles),
                    Known(Folder.ProgramFilesX86), Known(Folder.CommonApplicationData), root + "$Recycle.Bin",
                    root + "System Volume Information", root + "Recovery", root + "Boot", root + "EFI" })
                    if (Within(path, folder) || Within(folder, path)) return Protected;

                string home = Known(Folder.UserProfile);
                string parent = Path.GetDirectoryName(path);
                if (parent.Equals(Path.GetDirectoryName(home), IgnoreCase) || parent.Equals(root + "Users", IgnoreCase))
                    return Protected;
                foreach (string folder in new[] { home, Known(Folder.DesktopDirectory), Known(Folder.MyDocuments),
                    Known(Folder.MyPictures), Known(Folder.MyVideos), Known(Folder.MyMusic), Known(Folder.ApplicationData),
                    Known(Folder.LocalApplicationData), Known(Folder.CommonDesktopDirectory), Known(Folder.CommonDocuments),
                    Path.Combine(home, "Downloads"), Environment.GetEnvironmentVariable("OneDrive") })
                    if (Within(folder, path)) return Protected;
                if (Within(Assembly.GetExecutingAssembly().Location, path))
                    return "此位置包含正在运行的本工具，请先将工具移到其他位置再运行。";

                for (string p = path; p.Length > root.Length; p = Path.GetDirectoryName(p))
                {
                    var attributes = File.GetAttributes(p);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        return "路径包含链接、挂载点或云端占位符，请在资源管理器中核对后处理。";
                    if (p == path && (attributes & FileAttributes.System) != 0) return Protected;
                }
                return Identity(path) == null ? "无法核对目标的实际路径，请选择原始位置。" : null;
            }
            catch (FileNotFoundException) { return "文件不存在，请重新选择。"; }
            catch (DirectoryNotFoundException) { return "文件夹不存在，请重新选择。"; }
            catch (UnauthorizedAccessException) { return "无权读取此路径，无法安全移入回收站。"; }
            catch (Exception) { return "无法核对路径或访问权限，已停止操作。"; }
        }

        // A name can be reused between scanning, confirming, and the shell operation.
        // Require the original disk object, including its normalized path and creation time.
        public static string Identity(string fullPath)
        {
            try
            {
                string path = fullPath.TrimEnd('\\');
                if (path.Length < 4 || path.Length >= 260 || path[1] != ':' || path[2] != '\\') return null;
                const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
                using (var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
                    FileMode.Open, BackupSemantics | OpenReparsePoint, IntPtr.Zero))
                {
                    if (handle.IsInvalid) return null;
                    var name = new StringBuilder(512);
                    uint length = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, 0);
                    if (length == 0 || length >= name.Capacity || !name.ToString().Equals(@"\\?\" + path, IgnoreCase))
                        return null;
                    HandleInfo info;
                    if (!GetFileInformationByHandle(handle, out info) ||
                        (info.Attrs & FileAttributes.ReparsePoint) != 0 ||
                        (info.IndexLow | info.IndexHigh) == 0) return null;
                    return string.Format("{0:X8}{1:X8}{2:X8}{3:X8}{4:X8}",
                        info.Volume, info.IndexHigh, info.IndexLow, info.CreationHigh, info.CreationLow);
                }
            }
            catch (Exception) { return null; }
        }

        public static void Move(string fullPath, IntPtr owner)
        {
            string reason = Check(fullPath);
            if (reason != null) throw new IOException(reason);
            Move(fullPath, owner, Identity(fullPath));
        }

        public static void Move(string fullPath, IntPtr owner, string expectedIdentity)
        {
            string reason = Check(fullPath);
            if (reason != null) throw new IOException(reason);
            string path = fullPath.TrimEnd('\\');
            if (expectedIdentity == null || expectedIdentity != Identity(path)) throw new IOException(Changed);

            IFileOperation op = null;
            IntPtr item = IntPtr.Zero;
            try
            {
                var iid = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"); // IShellItem
                SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item);
                op = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(
                    new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true));
                if (owner != IntPtr.Zero) op.SetOwnerWindow(owner);

                // Never auto-answer a permanent deletion prompt. Do not include
                // connected HTML assets or walk shell namespace junctions.
                const uint RecycleOnDelete = 0x80000, AddUndoRecord = 0x20000000,
                    WantNukeWarning = 0x4000, NoConnectedElements = 0x2000,
                    NoErrorUI = 0x400, EarlyFailure = 0x100000, Silent = 0x4;
                op.SetOperationFlags(RecycleOnDelete | AddUndoRecord | WantNukeWarning |
                    NoConnectedElements | NoErrorUI | EarlyFailure | Silent);
                var guard = new RecycleGuard(path, expectedIdentity);
                op.DeleteItem(item, guard);
                int hr = op.PerformOperations();
                bool aborted;
                op.GetAnyOperationsAborted(out aborted);
                if (guard.Rejected != null) throw new IOException(guard.Rejected);
                if (guard.Result < 0) hr = guard.Result;
                if (hr == unchecked((int)0x800704C7) || hr == unchecked((int)0x80004004))
                    throw new IOException("已取消移入回收站。");
                if (hr == unchecked((int)0x80270027) || hr == unchecked((int)0x80070020))
                    throw new IOException("目标仍被占用，请关闭相关程序后重新扫描。");
                if (hr < 0) throw new IOException("移入回收站失败，请检查占用和权限。错误码 0x" + hr.ToString("X8"));
                if (aborted) throw new IOException("操作已取消或被 Windows 中止。");
                if (!guard.Recycled || File.Exists(path) || Directory.Exists(path))
                    throw new IOException("未能确认移入成功，请核对原位置和回收站。");
            }
            catch (COMException ex)
            {
                throw new IOException("无法操作回收站，请检查路径和权限。错误码 0x" + ex.ErrorCode.ToString("X8"), ex);
            }
            finally
            {
                if (op != null) Marshal.ReleaseComObject(op);
                if (item != IntPtr.Zero) Marshal.Release(item);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct HandleInfo
        {
            public FileAttributes Attrs;
            public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
            IntPtr security, FileMode mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder name, uint capacity, uint flags);
        [DllImport("kernel32.dll")]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr bind, ref Guid iid, out IntPtr item);

        [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileOperation
        {
            // Unused slots retain native vtable order.
            void Advise();
            void Unadvise();
            void SetOperationFlags(uint flags);
            void SetProgressMessage();
            void SetProgressDialog();
            void SetProperties();
            void SetOwnerWindow(IntPtr hwnd);
            void ApplyPropertiesToItem();
            void ApplyPropertiesToItems();
            void RenameItem();
            void RenameItems();
            void MoveItem();
            void MoveItems();
            void CopyItem();
            void CopyItems();
            void DeleteItem(IntPtr item, [MarshalAs(UnmanagedType.Interface)] IRecycleProgress sink);
            void DeleteItems();
            void NewItem();
            [PreserveSig] int PerformOperations();
            void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        sealed class RecycleGuard : IRecycleProgress
        {
            readonly string path, id;
            internal string Rejected;
            internal int Result;
            internal bool Recycled;

            internal RecycleGuard(string path, string id) { this.path = path; this.id = id; }

            public int PreDeleteItem(uint flags, IntPtr item)
            {
                const uint RecycleIfPossible = 0x80;
                if ((flags & RecycleIfPossible) == 0) Rejected = Unavailable;
                else if (Check(path) != null || id != Identity(path)) Rejected = Changed;
                return Rejected == null ? 0 : unchecked((int)0x80004004); // E_ABORT
            }

            public int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr recycledItem)
            {
                Result = result;
                // Windows can report COPYENGINE_S_DONT_PROCESS_CHILDREN (0x00270008)
                // on a successful recycle. A non-null destination is required.
                Recycled = result >= 0 && recycledItem != IntPtr.Zero;
                return 0;
            }

            public int StartOperations() { return 0; }
            public int FinishOperations(int hr) { return 0; }
            public int PreRenameItem(uint f, IntPtr i, IntPtr n) { return 0; }
            public int PostRenameItem(uint f, IntPtr i, IntPtr n, int hr, IntPtr r) { return 0; }
            public int PreMoveItem(uint f, IntPtr i, IntPtr d, IntPtr n) { return 0; }
            public int PostMoveItem(uint f, IntPtr i, IntPtr d, IntPtr n, int hr, IntPtr r) { return 0; }
            public int PreCopyItem(uint f, IntPtr i, IntPtr d, IntPtr n) { return 0; }
            public int PostCopyItem(uint f, IntPtr i, IntPtr d, IntPtr n, int hr, IntPtr r) { return 0; }
            public int PreNewItem(uint f, IntPtr d, IntPtr n) { return 0; }
            public int PostNewItem(uint f, IntPtr d, IntPtr n, IntPtr t, uint a, int hr, IntPtr r) { return 0; }
            public int UpdateProgress(uint total, uint done) { return 0; }
            public int ResetTimer() { return 0; }
            public int PauseTimer() { return 0; }
            public int ResumeTimer() { return 0; }
        }
    }

    [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IRecycleProgress
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hr);
        [PreserveSig] int PreRenameItem(uint f, IntPtr i, IntPtr n);
        [PreserveSig] int PostRenameItem(uint f, IntPtr i, IntPtr n, int hr, IntPtr r);
        [PreserveSig] int PreMoveItem(uint f, IntPtr i, IntPtr d, IntPtr n);
        [PreserveSig] int PostMoveItem(uint f, IntPtr i, IntPtr d, IntPtr n, int hr, IntPtr r);
        [PreserveSig] int PreCopyItem(uint f, IntPtr i, IntPtr d, IntPtr n);
        [PreserveSig] int PostCopyItem(uint f, IntPtr i, IntPtr d, IntPtr n, int hr, IntPtr r);
        [PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
        [PreserveSig] int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr recycledItem);
        [PreserveSig] int PreNewItem(uint f, IntPtr d, IntPtr n);
        [PreserveSig] int PostNewItem(uint f, IntPtr d, IntPtr n, IntPtr t, uint a, int hr, IntPtr r);
        [PreserveSig] int UpdateProgress(uint total, uint done);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }
}
