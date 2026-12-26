using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FolderFree
{
    // Capture an explicit list from a single scan. Rescans never extend that list.
    internal sealed class ReleaseBatch
    {
        internal sealed class Item
        {
            internal Holder Holder;
            internal ProcessInfo Info;
            internal string Display
            {
                get
                {
                    string title = Info.Caption.Replace('\r', ' ').Replace('\n', ' ').Trim();
                    if (title.Length > 60) title = title.Substring(0, 57) + "…";
                    return Holder.Name + "   ·   PID " + Holder.Pid + (title.Length > 0 ? "   ·   " + title : "");
                }
            }
        }

        internal enum Mode { CloseWindows, IncludeBackground, Force }

        internal sealed class Outcome
        {
            internal int Requested, Forced, Skipped, Failed;
            internal bool Stopped;
            internal string Summary()
            {
                var parts = new List<string>();
                if (Stopped) parts.Add("已停止");
                if (Requested > 0) parts.Add("已请求关闭 " + Requested + " 个");
                if (Forced > 0) parts.Add("已发送结束指令 " + Forced + " 个");
                if (Skipped > 0) parts.Add("跳过 " + Skipped + " 个");
                if (Failed > 0) parts.Add("未能处理 " + Failed + " 个");
                return string.Join("  ·  ", parts);
            }
        }

        internal readonly List<Item> Items = new List<Item>();
        internal int WindowCount { get { return Items.Count(t => t.Info.CanClose); } }
        internal int BackgroundCount { get { return Items.Count - WindowCount; } }
        internal List<Item> ForcedItems { get { return Items.Where(t => t.Info.CanEnd).ToList(); } }

        internal static ReleaseBatch Prepare(ScanResult scan, CancellationToken token)
        {
            var batch = new ReleaseBatch();
            var included = new HashSet<int>();
            foreach (var h in scan.Holders)
            {
                token.ThrowIfCancellationRequested();
                if (h.StartTimeUtc == DateTime.MinValue || !included.Add(h.Pid)) continue;
                // Do not close programs just because they have a shared document or DLL open.
                if (!h.BlocksDelete && !h.Paths.Any(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))) continue;
                var info = ProcessInfo.Inspect(h);
                if (!info.CanClose && !info.CanEnd) continue;
                if (!h.BlocksDelete && !h.Paths.Contains(info.Image, StringComparer.OrdinalIgnoreCase)) continue;
                batch.Items.Add(new Item { Holder = h, Info = info });
            }
            return batch;
        }

        internal Outcome Run(Mode mode, string target, string identity,
                             CancellationToken token, Action<int, int, string> progress)
        {
            var outcome = new Outcome();
            var selected = mode == Mode.Force ? ForcedItems :
                Items.Where(t => t.Info.CanClose || mode == Mode.IncludeBackground).ToList();
            for (int index = 0; index < selected.Count; index++)
            {
                var item = selected[index];
                var h = item.Holder;
                bool force = mode == Mode.Force || !item.Info.CanClose;
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (progress != null) progress(index + 1, selected.Count, h.Name);
                    if (identity != null && Recycle.Identity(target) != identity)
                    {
                        outcome.Skipped += selected.Count - index;
                        break;
                    }
                    if (!Scanner.StillHolding(h, token))
                    {
                        outcome.Skipped++;
                        continue;
                    }
                    // If the process now has a window, its old "background" approval no longer applies.
                    if (force && (!item.Info.CanEnd ||
                        (mode == Mode.IncludeBackground && ProcessInfo.Inspect(h).CanClose)))
                    {
                        outcome.Skipped++;
                        continue;
                    }
                    token.ThrowIfCancellationRequested();
                    ProcessInfo.Request(h, force);
                    if (force) outcome.Forced++;
                    else outcome.Requested++;
                }
                catch (OperationCanceledException)
                {
                    outcome.Stopped = true;
                    break;
                }
                catch (Exception)
                {
                    // One busy or disappearing application must not abort the whole group.
                    outcome.Failed++;
                }
            }
            return outcome;
        }
    }
}
