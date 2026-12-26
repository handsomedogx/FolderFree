using System;
using System.IO;
using System.Reflection;
using System.Windows;

[assembly: AssemblyTitle("松锁")]
[assembly: AssemblyProduct("松锁 · 文件占用助手")]
[assembly: AssemblyDescription("检查本地文件和文件夹的占用情况")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

namespace FolderFree
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // Explorer may launch the app with the target directory as its own working directory.
            Environment.CurrentDirectory = Environment.SystemDirectory;
            var main = new MainWindow();
            MainWindow = main;
            main.Show();
            if (e.Args.Length == 1) main.OpenPath(e.Args[0]);
            else if (e.Args.Length > 1) main.Alert("请一次选择一个文件夹或文件。");
        }
    }
}
