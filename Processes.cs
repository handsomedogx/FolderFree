using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FolderFree
{
    // Only request actions on an observed, same-user process. Never manipulate file handles.
    internal sealed class ProcessInfo
    {
        internal string Image = "";
        internal string Caption = "";
        internal string Advice = "先在程序中保存工作，关闭相关文件或退出程序，再重新检查。";
        internal bool CanClose, CanEnd;

        static readonly int AppPid = Process.GetCurrentProcess().Id;
        static readonly int Session = Process.GetCurrentProcess().SessionId;
        static readonly string SystemDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
        static readonly string[] Protected = {
            "explorer", "dwm", "sihost", "taskhostw", "fontdrvhost", "csrss", "wininit", "winlogon",
            "svchost", "services", "lsass", "securityhealthservice", "searchhost", "runtimebroker",
            "shellexperiencehost", "startmenuexperiencehost", "applicationframehost", "ctfmon",
            "smss", "msmpeng", "registry", "system", "conhost", "audiodg", "dllhost"
        };

        internal static string Guidance(string name)
        {
            switch ((name ?? "").ToLowerInvariant())
            {
                case "explorer":
                    return "请关闭显示该文件夹的资源管理器窗口，并关闭预览窗格（Alt + P），再重新检查。";
                case "cmd": case "powershell": case "pwsh": case "windowsterminal": case "bash": case "wsl":
                    return "终端可能正停留在该目录。请先保存工作，切换到其他目录（例如输入 cd ..），或关闭相应终端标签页。";
                case "code": case "devenv":
                    return "保存项目，关闭集成终端和当前工作区，再重新检查。";
                case "onedrive":
                    return "请等同步完成，或在 OneDrive 中暂停同步，再重新检查。";
                case "system": case "svchost": case "msmpeng":
                    return "这是系统进程。请等待系统操作完成，必要时保存工作并重启电脑后再试。";
                default:
                    return "先在程序中保存工作，关闭相关文件或退出程序，再重新检查。";
            }
        }

        internal static ProcessInfo Inspect(Holder h)
        {
            var info = new ProcessInfo { Advice = Guidance(h.Name) };
            try
            {
                using (var handle = OpenProcess(Query, false, h.Pid))
                {
                    if (!Matches(handle, h)) return info;
                    var buf = new StringBuilder(32768);
                    int chars = buf.Capacity;
                    if (!QueryFullProcessImageName(handle, 0, buf, ref chars)) return info;
                    info.Image = buf.ToString();
                    using (var p = Process.GetProcessById(h.Pid))
                    {
                        info.Caption = p.MainWindowTitle;
                        if (!Eligible(handle, h, info.Image, p)) return info;
                        info.CanClose = p.MainWindowHandle != IntPtr.Zero;
                        info.CanEnd = h.BlocksDelete;
                    }
                }
            }
            catch (Exception) { info.CanClose = info.CanEnd = false; }
            return info;
        }

        static bool Matches(SafeProcessHandle handle, Holder h)
        {
            long started, unused;
            return !handle.IsInvalid && h.StartTimeUtc != DateTime.MinValue &&
                GetProcessTimes(handle, out started, out unused, out unused, out unused) &&
                started == h.StartTimeUtc.ToFileTimeUtc();
        }

        static bool Eligible(SafeProcessHandle handle, Holder h, string image, Process p)
        {
            bool critical;
            if (h.Pid <= 4 || h.Pid == AppPid || p.SessionId != Session || p.SessionId == 0 ||
                string.IsNullOrWhiteSpace(image) || image.StartsWith(SystemDir, StringComparison.OrdinalIgnoreCase) ||
                !IsProcessCritical(handle, out critical) || critical) return false;
            string name = Path.GetFileNameWithoutExtension(image);
            if (!name.Equals(h.Name, StringComparison.OrdinalIgnoreCase) ||
                Array.Exists(Protected, n => n.Equals(name, StringComparison.OrdinalIgnoreCase))) return false;
            IntPtr token;
            if (!OpenProcessToken(handle, 8, out token)) return false;
            try
            {
                int elevated, bytes;
                if (!GetTokenInformation(token, 20, out elevated, 4, out bytes) || elevated != 0) return false;
                using (var owner = new WindowsIdentity(token))
                using (var self = WindowsIdentity.GetCurrent())
                    return owner.User != null && owner.User.Equals(self.User);
            }
            finally { CloseHandle(token); }
        }

        // After confirmation and a fresh scan, repeat the identity and eligibility checks.
        // Hold a process handle across validation and action, so a recycled PID cannot be targeted.
        internal static void Request(Holder h, bool force)
        {
            using (var handle = OpenProcess(Query | (force ? 1u : 0u), false, h.Pid))
            {
                if (!Matches(handle, h)) throw new InvalidOperationException("程序已退出或身份发生变化，请重新检查。");
                var info = Inspect(h);
                if (force)
                {
                    if (!info.CanEnd) throw new InvalidOperationException("无法安全确认该进程，请手动处理。");
                    if (!TerminateProcess(handle, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                else
                {
                    if (!info.CanClose) throw new InvalidOperationException("没有可关闭的主窗口，请手动退出该程序。");
                    using (var p = Process.GetProcessById(h.Pid))
                        if (!p.CloseMainWindow()) throw new InvalidOperationException("程序未接受关闭请求，请检查是否有待处理的弹窗。");
                }
            }
        }

        const uint Query = 0x1000;
        [DllImport("kernel32.dll", SetLastError=true)] static extern SafeProcessHandle OpenProcess(uint flags, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern bool QueryFullProcessImageName(SafeProcessHandle handle, uint flags, StringBuilder name, ref int length);
        [DllImport("kernel32.dll")] static extern bool IsProcessCritical(SafeProcessHandle handle, out bool critical);
        [DllImport("kernel32.dll", SetLastError=true)] static extern bool TerminateProcess(SafeProcessHandle handle, uint exitCode);
        [DllImport("advapi32.dll")] static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out IntPtr token);
        [DllImport("advapi32.dll")] static extern bool GetTokenInformation(IntPtr token, int type, out int result, int length, out int returned);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    }
}
