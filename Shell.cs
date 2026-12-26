using Microsoft.Win32;
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FolderFree
{
    internal static class Shell
    {
        internal static string Normalize(string input)
        {
            string path = (input ?? "").Trim().Trim('"').Replace('/', '\\');
            if (path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                path.IndexOf(':', 2) >= 0 || path.IndexOfAny(new [] { '*','?','\r','\n','"','\0' }) >= 0)
                throw new ArgumentException(@"请选择一个本地文件或文件夹，或粘贴完整路径，例如 D:\项目。");
            foreach (string part in path.Substring(3).Split('\\'))
                if (part.EndsWith(".") || part.EndsWith(" "))
                    throw new ArgumentException("请使用完整的原始路径，避免包含相对目录、末尾空格或句点。");
            path = Path.GetFullPath(path).TrimEnd('\\');
            if (path.Length <= 2) throw new ArgumentException("请在磁盘中选择具体的文件夹或文件。");
            return path;
        }

        internal static string BrowseFolder(Window owner)
        {
            var dialog = (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(
                new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7"), true));
            IShellItem item = null;
            IntPtr path = IntPtr.Zero;
            try
            {
                // PICKFOLDERS, FORCEFILESYSTEM, PATHMUSTEXIST, NOCHANGEDIR, DONTADDTORECENT.
                dialog.SetOptions(0x20 | 0x40 | 0x800 | 0x8 | 0x2000000);
                dialog.SetTitle("选择要检查的文件夹");
                dialog.SetOkButtonLabel("选择文件夹");
                int hr = dialog.Show(new WindowInteropHelper(owner).Handle);
                if (hr == unchecked((int)0x800704C7)) return null;
                Marshal.ThrowExceptionForHR(hr);
                dialog.GetResult(out item);
                item.GetDisplayName(0x80058000, out path);
                return Marshal.PtrToStringUni(path);
            }
            finally
            {
                if (path != IntPtr.Zero) Marshal.FreeCoTaskMem(path);
                if (item != null) Marshal.ReleaseComObject(item);
                Marshal.ReleaseComObject(dialog);
            }
        }

        // No global extension or service. Use one private static verb per object type.
        private static readonly string[] Types = { "Directory", "*" };
        private static readonly string Executable = Assembly.GetExecutingAssembly().Location;
        private const string Verb = @"\shell\FolderFree.Check.9798FDF3";
        private const string Classes = @"Software\Classes\";
        private static string Command { get { return "\"" + Executable + "\" \"%1\""; } }

        internal static bool HasMenu
        {
            get
            {
                foreach (var t in Types)
                    using (var key = Registry.CurrentUser.OpenSubKey(Classes + t + Verb + @"\command"))
                        if (key != null && key.GetValue("") != null) return true;
                return false;
            }
        }

        internal static void SetMenu(bool enabled)
        {
            try
            {
                foreach (var t in Types)
                {
                    var path = Classes + t + Verb;
                    if (enabled)
                    {
                        using (var key = Registry.CurrentUser.CreateSubKey(path))
                        {
                            key.SetValue("", "用松锁检查占用");
                            key.SetValue("Icon", "\"" + Executable + "\",0");
                            key.SetValue("MultiSelectModel", "Single");
                            using (var command = key.CreateSubKey("command")) command.SetValue("", Command);
                        }
                    }
                    else
                    {
                        Registry.CurrentUser.DeleteSubKeyTree(path, false);
                    }
                }
            }
            finally { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); }
        }

        [DllImport("shell32.dll")]
        static extern void SHChangeNotify(uint evt, uint flags, IntPtr item1, IntPtr item2);

        [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(); void SetFileTypeIndex(); void GetFileTypeIndex();
            void Advise(); void Unadvise(); void SetOptions(uint flags); void GetOptions();
            void SetDefaultFolder(); void SetFolder(); void GetFolder(); void GetCurrentSelection();
            void SetFileName(); void GetFileName();
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel();
            void GetResult([MarshalAs(UnmanagedType.Interface)] out IShellItem item);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(); void GetParent();
            void GetDisplayName(uint sigdn, out IntPtr name);
        }
    }
}
