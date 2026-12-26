using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using FolderFree;
using Mode = FolderFree.ReleaseBatch.Mode;

// Run in a fresh test directory and act only on the child fixtures started here.
internal static class BatchCheck
{
    static readonly string Root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "batch-" + Guid.NewGuid().ToString("N"));
    static readonly string Exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BatchFixture.exe");
    static readonly List<Process> Children = new List<Process>();
    static readonly CancellationToken NoCancel = CancellationToken.None;

    static void Require(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("FAIL " + label);
        Console.WriteLine("OK " + label);
    }

    static Process Start(string mode, params string[] files)
    {
        var args = string.Join(" ", files.Select(name => "\"" + Path.Combine(Root, name) + "\""));
        var p = Process.Start(new ProcessStartInfo(Exe, mode + " " + args) {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true
        });
        Children.Add(p);
        var ready = p.StandardOutput.ReadLineAsync();
        if (!ready.Wait(5000) || ready.Result != "READY") throw new Exception("Fixture failed to start");
        return p;
    }

    static bool Ours(Holder h)
    {
        return Children.Any(p => !p.HasExited && p.Id == h.Pid &&
            p.StartTime.ToUniversalTime() == h.StartTimeUtc &&
            string.Equals(p.MainModule.FileName, Exe, StringComparison.OrdinalIgnoreCase));
    }

    static ScanResult Scan(string name = null)
    {
        var scan = Scanner.Scan(name == null ? Root : Path.Combine(Root, name), NoCancel, null);
        scan.Holders.RemoveAll(h => !Ours(h));
        return scan;
    }

    static bool Exited(Process child, int code)
    {
        return child.WaitForExit(4000) && child.ExitCode == code;
    }

    static void Test()
    {
        Directory.CreateDirectory(Root);
        var id = Recycle.Identity(Root);
        Require(id != null, "test folder identity available");
        var normal = Start("window", "one.txt", "two.txt");
        var second = Start("window", "three.txt");
        var background = Start("background", "four.txt");
        var refuses = Start("refuse", "five.txt");
        var stale = Start("window", "six.txt");
        var shared = Start("shared", "seven.txt");
        var scan = Scan();
        var multi = scan.Holders.Single(h => h.Pid == normal.Id);
        Require(multi.Paths.Count == 2 && multi.BlocksDelete, "two locks owned by one process");
        var sharedOnly = Scan("seven.txt").Holders.Single(h => h.Pid == shared.Id);
        Require(!sharedOnly.BlocksDelete, "shared-only file observed");
        scan.Holders.Add(multi);
        scan.Holders.Add(sharedOnly);
        var batch = ReleaseBatch.Prepare(scan, NoCancel);
        Require(batch.Items.Count == 5 && batch.WindowCount == 4 && batch.BackgroundCount == 1 &&
                batch.Items.Count(i => i.Holder.Pid == normal.Id) == 1 &&
                !batch.Items.Any(i => i.Holder.Pid == shared.Id), "deduplication, background detection and shared-only exclusion");

        var late = Start("window", "late.txt");
        var changed = batch.Run(Mode.Force, Root, id + "changed", NoCancel, null);
        Require(changed.Skipped == 5 && !Children.Any(p => p.HasExited), "changed target identity blocks batch");
        using (var cts = new CancellationTokenSource())
        {
            var cancelled = batch.Run(Mode.Force, Root, id, cts.Token, (index, count, name) => cts.Cancel());
            Require(cancelled.Stopped && cancelled.Forced == 0 && !Children.Any(p => p.HasExited), "cancel before dispatch");
        }
        stale.StandardInput.WriteLine("release");
        Require(stale.StandardOutput.ReadLine() == "RELEASED", "fixture released its file but stayed alive");
        int progress = 0;
        var result = batch.Run(Mode.CloseWindows, Root, id, NoCancel, (index, total, name) => progress++);
        Require(result.Requested == 3 && result.Forced == 0 && result.Skipped == 1 && result.Failed == 0 && progress == 4,
            "normal close, stale lock skipped, one update per selected process");
        Require(Exited(normal, 0) && Exited(second, 0), "both normal windows closed cleanly");
        Require(!late.HasExited && !stale.HasExited && !shared.HasExited && !background.HasExited && !refuses.HasExited,
            "late, released, shared, background and refusing fixtures not ended");

        var active = Scan();
        Require(active.Holders.Count == 3 && active.Holders.Any(h => h.Pid == refuses.Id),
            "rescan distinguishes a refused close from a released lock");
        var mixed = ReleaseBatch.Prepare(active, NoCancel);
        Require(mixed.Items.All(i => Ours(i.Holder)) && mixed.BackgroundCount == 1 && mixed.WindowCount == 2,
            "only owned fixtures eligible for background test");
        var included = mixed.Run(Mode.IncludeBackground, Root, id, NoCancel, null);
        Require(included.Requested == 2 && included.Forced == 1 && Exited(background, 1) && Exited(late, 0) && !refuses.HasExited,
            "background ended only when included; windows received normal close");
        var remaining = ReleaseBatch.Prepare(Scan(), NoCancel);
        Require(remaining.ForcedItems.Count == 1 && remaining.ForcedItems.Single().Holder.Pid == refuses.Id &&
                Ours(remaining.ForcedItems.Single().Holder), "only refusing fixture eligible for force");
        var ended = remaining.Run(Mode.Force, Root, id, NoCancel, null);
        Require(ended.Forced == 1 && ended.Requested == 0 && Exited(refuses, 1),
            "explicit force on refusing disposable fixture");
        Require(Scan().Holders.Count == 0 && !stale.HasExited && !shared.HasExited && Directory.GetFiles(Root).Length == 8,
            "no remaining fixture conflicts, no file deletions");
    }

    public static int Main()
    {
        try { Test(); return 0; }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            foreach (var p in Children)
            {
                if (!p.HasExited)
                {
                    p.StandardInput.Close();
                    p.WaitForExit(3000);
                }
                p.Dispose();
            }
        }
    }
}
