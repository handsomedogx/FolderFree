using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

internal class BatchFixture
{
    private sealed class TestForm : Form
    {
        internal bool RejectClose;
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle &= ~0x40000;
                p.ExStyle |= 0x08000000 | 0x80;
                return p;
            }
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x10 && RejectClose) return;
            base.WndProc(ref m);
        }
    }
    static readonly List<FileStream> files = new List<FileStream>();

    static void Release()
    {
        lock (files)
        {
            foreach (var f in files) f.Dispose();
            files.Clear();
        }
    }

    static void Commands(TestForm form)
    {
        string cmd;
        while ((cmd = Console.ReadLine()) != null && cmd != "exit")
        {
            if (cmd == "release")
            {
                Release();
                Console.WriteLine("RELEASED");
            }
        }
        if (form == null) return;
        try
        {
            form.BeginInvoke(new Action(() => { form.RejectClose = false; form.Close(); }));
        }
        catch (InvalidOperationException) { }
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length < 2 || Array.IndexOf(new[] { "window", "background", "refuse", "shared" }, args[0]) < 0)
            return 2;
        var mode = args[0];
        using (var watchdog = new System.Threading.Timer(_ => Environment.Exit(0), null, 60000, Timeout.Infinite))
        try
        {
            for (int i = 1; i < args.Length; i++)
                files.Add(File.Open(args[i], FileMode.CreateNew, FileAccess.ReadWrite,
                           mode == "shared" ? FileShare.ReadWrite | FileShare.Delete : FileShare.None));
            if (mode == "background")
            {
                Console.WriteLine("READY");
                Commands(null);
            }
            else
            {
                using (var form = new TestForm {
                    Text = "BatchFixture " + mode, Opacity = 0d, StartPosition = FormStartPosition.Manual,
                    FormBorderStyle = FormBorderStyle.None, Bounds = new Rectangle(-22000,-22000,10,10),
                    RejectClose = mode == "refuse" })
                {
                    form.Shown += (s,e) => {
                        Console.WriteLine("READY");
                        new Thread(() => Commands(form)) { IsBackground = true }.Start();
                    };
                    Application.Run(form);
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        finally { Release(); }
    }
}
