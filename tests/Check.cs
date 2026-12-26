using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using FolderFree;
public class ScannerCheck {
    static string[] BatchFiles(string root) {
        return Enumerable.Range(0,1536)
            .Select(i=>Path.Combine(root,"d"+(i/256),i+(i%5==0 ? ".dll" : ".txt"))).ToArray();
    }
    static string[] BatchLocks(string root) {
        return BatchFiles(root).Where((path,i)=>i%17==0).ToArray();
    }
    static void CheckBatches(string root) {
        string[] files=BatchFiles(root);
        var dirs=files.Select(Path.GetDirectoryName).Distinct().ToArray();
        foreach(string dir in dirs) Directory.CreateDirectory(dir);
        foreach(string file in files) File.Create(file).Dispose();
        string offline=Path.Combine(root,"offline.txt");
        File.Create(offline).Dispose();
        File.SetAttributes(offline,FileAttributes.Offline);
        var start=new ProcessStartInfo(typeof(ScannerCheck).Assembly.Location,"batch \""+root+"\""){
            RedirectStandardInput=true, RedirectStandardOutput=true, UseShellExecute=false, CreateNoWindow=true
        };
        using(var child=Process.Start(start)) {
            try {
                Assert(child.StandardOutput.ReadLine()=="locked","multi-file fixture ready");
                int active=0, last=0, updates=0;
                bool valid=true;
                var state=Scanner.Scan(root,CancellationToken.None,n=>{
                    if(Interlocked.Increment(ref active)!=1 || n<last) valid=false;
                    last=n;
                    updates++;
                    Interlocked.Decrement(ref active);
                });
                Assert(valid && updates>=2 && last==state.Inspected,"serial monotonic progress and final count");
                Assert(!state.Truncated && state.Skipped==1 && state.Inspected==1+dirs.Length+files.Length,
                       "count every directory and file once, skip offline file");
                var holder=state.Holders.Single(h=>h.Pid==child.Id);
                Assert(holder.BlocksDelete && holder.Paths.OrderBy(s=>s).SequenceEqual(BatchLocks(root).OrderBy(s=>s)),
                       "all sharing conflicts and shared images across batches, no duplicate paths");
                Assert(holder.Paths[0].EndsWith(".txt"),"shared images never displace the first conflict");
                using(var cancel=new CancellationTokenSource()) {
                    int stoppedAt=0;
                    try {
                        Scanner.Scan(root,cancel.Token,n=>{
                            // Cross the progress interval even on a fast disk.
                            if(n==1) {Thread.Sleep(120); return;}
                            stoppedAt=n;
                            cancel.Cancel();
                        });
                        Assert(false,"mid-scan cancellation");
                    } catch(OperationCanceledException) {
                        Assert(stoppedAt>1 && stoppedAt<state.Inspected,"cancel after work starts and before completion");
                    }
                }
            } finally {child.StandardInput.Close(); child.WaitForExit();}
        }
    }
    static void Assert(bool check,string msg) {
        Console.WriteLine("{0}: {1}", check ? "OK":"FAIL", msg);
        if(!check) throw new Exception("Test failed: " + msg);
    }
    static ScanResult Run(string target){
       var watch = Stopwatch.StartNew();
       var output=Scanner.Scan(target,CancellationToken.None, null);
       Console.WriteLine("{0}  {1}ms  inspected {2} skipped {3} conflicts {4} truncated {5}",target,watch.ElapsedMilliseconds,output.Inspected,output.Skipped,output.Conflicts.Count,output.Truncated);
       foreach(var holder in output.Holders) Console.WriteLine("    holder {0} {1} {2:T} {3} ({4})",holder.Pid,holder.Name,holder.StartTimeUtc,holder.BlocksDelete,string.Join(" | ",holder.Paths.Select(s=>Path.GetFileName(s))));
       return output;
    }
    public static void Main(string[] args) {
       if(args.Length==2 && args[0]=="batch"){
          var streams=BatchLocks(args[1]).Select(path=>File.Open(path,FileMode.Open,FileAccess.Read,
              path.EndsWith(".dll") ? FileShare.ReadWrite|FileShare.Delete : FileShare.ReadWrite)).ToArray();
          Console.WriteLine("locked");
          Console.ReadLine();
          foreach(var stream in streams) stream.Dispose();
          return;
       }
       if(args.Length>0){
          using(var test=File.Open("独占.txt",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
          using(var test2=File.Open("shared.txt",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete))
          using(var test3=File.Open("编辑中.txt",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.ReadWrite)){
            Console.WriteLine("ready");
            if(Console.ReadLine()=="reopen") {
                test.Dispose();
                test3.Dispose();
                Directory.SetCurrentDirectory(Directory.GetParent(Environment.CurrentDirectory).FullName);
                using(var openLater=File.Open(@"子目录\独占.txt",FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete)){
                    Console.WriteLine("reopened");
                    Console.ReadLine();
                }
            }
          }
          return;
       }
       string top=Path.GetFullPath("测试 folder "+Guid.NewGuid().ToString("N"));
       string dir=Path.Combine(top,"子目录");
       Directory.CreateDirectory(dir);
       string exe=Path.Combine(top,"在用程序.exe");
       string exclusive=Path.Combine(dir,"独占.txt");
       string shared=Path.Combine(dir,"shared.txt");
       string open=Path.Combine(dir,"编辑中.txt");
       File.Copy(typeof(ScannerCheck).Assembly.Location,exe,false);
       string free=Path.Combine(top,"free.txt");
       File.WriteAllText(free,"sample");
       using(var p=Process.Start(new ProcessStartInfo(exe,"run"){ WorkingDirectory=dir, RedirectStandardInput=true, RedirectStandardOutput=true, UseShellExecute=false, CreateNoWindow=true})){
         Console.WriteLine("me {0} child {1} {2}",Process.GetCurrentProcess().Id,p.Id,p.StandardOutput.ReadLine());
         Holder first=null;
         try {
            var state=Run(top);
            first=state.Holders.Single(h=>h.Pid==p.Id);
            Assert(first.BlocksDelete, "conflict confirmed");
            Assert(first.StartTimeUtc==p.StartTime.ToUniversalTime(),"PID identity");
            Assert(first.Paths.Contains(exclusive),"exclusive FileShare.None");
            Assert(first.Paths.Contains(open),"FileShare.ReadWrite");
            Assert(first.Paths.Contains(dir),"working directory");
            Assert(first.Paths.Contains(exe),"running image");
            Assert(!first.Paths.Contains(shared),"fully shared handle not marked as conflict");
            Assert(!first.Paths.Contains(free),"free file");
            Assert(Scanner.StillHolding(first,CancellationToken.None),"still holding");
            first.StartTimeUtc=first.StartTimeUtc.AddSeconds(-1);
            Assert(!Scanner.StillHolding(first,CancellationToken.None),"stale PID guard");
            first.StartTimeUtc=p.StartTime.ToUniversalTime();
            var single=Run(exclusive);
            Assert(single.Holders.Any(h=>h.Pid==p.Id && h.BlocksDelete),"single exclusive");
            var img=Run(exe);
            Assert(img.Holders.Any(h=>h.Pid==p.Id && !h.BlocksDelete),"single mapped image");
            var share=Run(shared);
            Assert(share.Holders.Any(h=>h.Pid==p.Id && !h.BlocksDelete),"single shared (possible only)");
            var dirOnly=Run(dir);
            Assert(dirOnly.Holders.Any(h=>h.Pid==p.Id && h.Paths.Contains(dir)),"directory");
            var cancel=new CancellationTokenSource();
            try { Scanner.Scan(top,cancel.Token,i=>cancel.Cancel()); Assert(false,"cancel"); }
            catch(OperationCanceledException){Console.WriteLine("OK: cancellation");}
            var nested=typeof(Scanner).GetNestedType("Session",BindingFlags.NonPublic);
            object session=Activator.CreateInstance(nested,new object[]{CancellationToken.None});
            var fallback=nested.GetMethod("QueryRestartManager",BindingFlags.NonPublic|BindingFlags.Instance);
            object[] parameters=new object[]{exclusive,true,DateTime.UtcNow,false};
            bool fallbackQuery=(bool)fallback.Invoke(session,parameters);
            Assert(fallbackQuery && (bool)parameters[3],"Restart Manager fallback");
            first.Paths.Reverse();
            Assert(first.Paths[0]==exe,"observation-only image is first");
            Assert(Scanner.StillHolding(first,CancellationToken.None),"fresh conflict despite nonblocking image first");
            p.StandardInput.WriteLine("reopen");
            Assert(p.StandardOutput.ReadLine()=="reopened","reopened");
            var noLongerBlocked=Run(exclusive);
            Assert(noLongerBlocked.Holders.Any(h=>h.Pid==p.Id && !h.BlocksDelete),"same PID, handle now shareable");
            Assert(!Scanner.StillHolding(single.Holders.First(h=>h.Pid==p.Id),CancellationToken.None),"old single conflict no longer applies");
            Assert(!Scanner.StillHolding(first,CancellationToken.None),"mapped image and shared handle no longer count as a conflict");
            Assert(Scanner.StillHolding(img.Holders.First(h=>h.Pid==p.Id),CancellationToken.None),"observation-only holder remains valid");
         } finally {p.StandardInput.WriteLine("exit");p.WaitForExit();}
         Assert(!Scanner.StillHolding(first,CancellationToken.None),"released");
         var after=Run(top);
         Assert(!after.Holders.Any(h=>h.Pid==p.Id),"nothing after exit");
         Assert(File.ReadAllText(free)=="sample","contents remained unchanged");
       }
       foreach(string path in new[]{@"\\example.invalid\public\folder",@"\\?\UNC\example.invalid\folder",@"\\.\Pipe\pipe","../","C:file","C:\\a\\b:c"}) {
          try {Run(path);Assert(false,"invalid path");}
          catch(IOException) {Console.WriteLine("OK: path blocked " + path);}
       }
       string batchRoot=Directory.CreateDirectory("batches-"+Guid.NewGuid().ToString("N")).FullName;
       try {CheckBatches(batchRoot);}
       finally {Directory.Delete(batchRoot,true);}
    }
}
