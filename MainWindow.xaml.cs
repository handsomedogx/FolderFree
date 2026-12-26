using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;

namespace FolderFree
{
    public partial class MainWindow : Window
    {
        const Visibility Off = Visibility.Collapsed, On = Visibility.Visible;
        const string DefaultFooter = "仅在本机检查，不会自动关闭程序或删除文件";
        string path, identity;
        ScanResult report;
        ReleaseBatch batch;
        CancellationTokenSource pending;
        bool busy, moving, closed, folder;
        readonly DispatcherTimer notice = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        string baseNote = DefaultFooter;

        public MainWindow()
        {
            InitializeComponent();
            notice.Tick += (s, e) => FooterText(baseNote);
            Closing += (s, e) => {
                if (moving) { e.Cancel = true; return; }
                closed = true;
                notice.Stop();
                if (pending != null) pending.Cancel();
            };
        }

        Brush Paint(string key) { return (Brush)FindResource(key); }

        void FooterText(string text, bool flash = false)
        {
            notice.Stop();
            if (flash) notice.Start();
            else baseNote = text;
            Footer.Text = text;
            Footer.ToolTip = text;
            FooterIcon.Text = flash ? "\uE73E" : (text == DefaultFooter ? "\uEA18" : "\uE946");
        }

        void StateChange(object sender, EventArgs e)
        {
            if (MaxButton == null || WindowState == WindowState.Minimized) return;
            bool max = WindowState == WindowState.Maximized;
            Frame.Margin = max ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
            MaxButton.Content = max ? "\uE923" : "\uE922";
            MaxButton.ToolTip = max ? "还原" : "最大化";
        }

        void Minimize(object s, RoutedEventArgs e) { WindowState = WindowState.Minimized; }
        void Maximize(object s, RoutedEventArgs e) { WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; }
        void ExitClick(object s, RoutedEventArgs e) { Close(); }

        void HotKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && pending != null) { pending.Cancel(); e.Handled = true; return; }
            if (busy) return;
            if (e.Key == Key.Escape && Report.Visibility == On) GoHome(null, null);
            else if (e.Key == Key.F1) ShowHelp(null, null);
            else if (e.Key == Key.F5 && path != null) RefreshClick(null, null);
            else if (e.Key == Key.U && Keyboard.Modifiers == ModifierKeys.Control && ReleaseButton.IsVisible) ReleaseAll(null, null);
            else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control) PasteClick(null, null);
            else if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control) ChooseFolder(null, null);
            else if (e.Key == Key.O && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) ChooseFile(null, null);
            else return;
            e.Handled = true;
        }

        void ChooseFolder(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            try
            {
                var item = Shell.BrowseFolder(this);
                if (item != null) OpenPath(item);
            }
            catch (Exception ex) { Alert(ex.Message); }
        }

        void ChooseFile(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            try
            {
                var picker = new OpenFileDialog { CheckFileExists = true, Multiselect = false,
                    RestoreDirectory = true, DereferenceLinks = false, Title = "选择要检查的文件" };
                if (picker.ShowDialog(this) == true) OpenPath(picker.FileName);
            }
            catch (Exception ex) { Alert(ex.Message); }
        }

        void DragOverWindow(object sender, DragEventArgs e)
        {
            bool ok = !busy && e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
            Hover.Visibility = ok ? On : Off;
            e.Handled = true;
        }
        void DragLeaveWindow(object sender, DragEventArgs e) { Hover.Visibility = Off; }
        void DropWindow(object sender, DragEventArgs e)
        {
            Hover.Visibility = Off;
            e.Handled = true;
            if (busy) return;
            try
            {
                var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths != null && paths.Length == 1) OpenPath(paths[0]);
                else Alert("请一次拖入一个文件夹或文件。");
            }
            catch (Exception ex) { Alert(ex.Message); }
        }

        void PasteClick(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    var paths = Clipboard.GetFileDropList();
                    if (paths.Count == 1) OpenPath(paths[0]);
                    else Alert("请一次复制一个文件夹或文件。");
                }
                else if (Clipboard.ContainsText()) OpenPath(Clipboard.GetText());
                else Alert("请先复制文件、文件夹，或复制一个完整路径。");
            }
            catch (Exception ex) { Alert("无法读取剪贴板。\n" + ex.Message); }
        }

        void CopyPath(object sender, RoutedEventArgs e)
        {
            try { Clipboard.SetText(PathLabel.Text); FooterText("已复制完整路径", true); }
            catch (Exception) { Alert("剪贴板正忙，请稍后再试。"); }
        }

        void GoHome(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            path = identity = null;
            report = null;
            batch = null;
            Rows.Children.Clear();
            Home.Visibility = On;
            Report.Visibility = Off;
            FooterText(DefaultFooter);
        }

        void CancelClick(object sender, RoutedEventArgs e)
        {
            if (pending != null) { pending.Cancel(); CancelButton.IsEnabled = false; }
        }

        void RefreshClick(object sender, RoutedEventArgs e) { if (!busy && path != null) OpenPath(path); }

        void SetBusy(bool now, string title = "", bool cancellable = false)
        {
            busy = now;
            ChangeButton.IsEnabled = PasteButton.IsEnabled = !now;
            CancelButton.Visibility = now && cancellable ? On : Off;
            CancelButton.IsEnabled = true;
            CancelButton.Content = "停止检查";
            ReleaseButton.Visibility = Off;
            BinOpenButton.Visibility = Off;
            RefreshButton.Visibility = BinButton.Visibility = now ? Off : On;
            Checking.Visibility = now ? On : Off;
            if (now)
            {
                BusyText.Text = title;
                ProgressText.Text = "";
                Totals.Text = "";
                Message.Visibility = Found.Visibility = Off;
                Rows.Children.Clear();
                FooterText(DefaultFooter);
            }
        }

        public async void OpenPath(string raw)
        {
            if (busy || closed) return;
            try { path = Shell.Normalize(raw); }
            catch (Exception ex) { Alert(ex.Message); return; }
            await CheckAsync();
        }

        async Task CheckAsync()
        {
            string target = path;
            Home.Visibility = Off;
            Report.Visibility = On;
            FolderSymbol.Visibility = On;
            FileSymbol.Visibility = Off;
            NameLabel.Text = Path.GetFileName(target);
            NameLabel.ToolTip = PathLabel.ToolTip = PathLabel.Text = target;
            SetBusy(true, "正在检查占用", true);
            report = null;
            batch = null;
            identity = null;
            var source = new CancellationTokenSource();
            pending = source;
            try
            {
                var token = source.Token;
                string savedId = null, reason = null;
                ReleaseBatch prepared = null;
                bool isFolder = false;
                var result = await Task.Run(() => {
                    // Validate drive & ancestors before taking an identity or walking an untrusted path.
                    var scan = Scanner.Scan(target, token, n => {
                        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => {
                            if (pending == source) ProgressText.Text = "已检查 " + n.ToString("N0") + " 项";
                        }));
                    }, validated => {
                        savedId = Recycle.Identity(validated);
                        isFolder = Directory.Exists(validated);
                    });
                    reason = Recycle.Check(target);
                    if (reason == null && (savedId == null || savedId != Recycle.Identity(target)))
                        reason = "目标已变化或无法核对，请重新检查。";
                    prepared = ReleaseBatch.Prepare(scan, token);
                    return scan;
                }, token);
                token.ThrowIfCancellationRequested();
                if (closed) return;
                folder = isFolder;
                FolderSymbol.Visibility = folder ? On : Off;
                FileSymbol.Visibility = folder ? Off : On;
                report = result;
                batch = prepared;
                identity = savedId;
                DisplayResult(result, reason);
            }
            catch (OperationCanceledException) { if (!closed) ShowFailure("已停止检查", "可以重新检查，或选择范围更小的文件夹。"); }
            catch (Exception ex) { if (!closed) ShowFailure("无法完成检查", ex.Message); }
            finally { pending = null; source.Dispose(); }
        }

        void ShowFailure(string title, string text)
        {
            SetBusy(false);
            BinButton.Visibility = Off;
            State(title, text, true);
        }

        void State(string title, string body, bool warning, string symbol = null)
        {
            Found.Visibility = Off;
            Message.Visibility = On;
            StateTitle.Text = title;
            StateBody.Text = body.Length > 175 ? body.Substring(0, 172) + "…" : body;
            StateBody.ToolTip = body;
            StateCircle.Background = warning ? Brushes.OldLace : Paint("Mint");
            StateSymbol.Foreground = warning ? Paint("Rust") : Paint("Teal");
            StateSymbol.Text = symbol ?? (warning ? "\uE946" : "\uE73E");
        }

        void DisplayResult(ScanResult result, string reason)
        {
            SetBusy(false);
            var total = "已检查 " + result.Inspected.ToString("N0") + " 项";
            if (result.Skipped != 0) total += "  ·  已跳过 " + result.Skipped.ToString("N0") + " 项";
            if (result.Truncated) total += "  ·  达到检查上限";
            Totals.ToolTip = Totals.Text = total;
            bool partial = result.Skipped != 0 || result.Truncated;
            bool conflicts = result.Conflicts.Count > 0 || result.Holders.Any(h => h.BlocksDelete);
            bool canBatch = batch != null && batch.Items.Count > 0;
            if (reason == null && conflicts) reason = canBatch ?
                "可一次处理 " + batch.Items.Count + " 个进程，完成后自动复查。" :
                "其余占用需要手动处理，完成后按 F5 复查。";
            ReleaseButton.Visibility = canBatch ? On : Off;
            BinButton.Visibility = canBatch && conflicts ? Off : On;
            BinButton.Style = canBatch ? (Style)FindResource(typeof(Button)) : (Style)FindResource("Primary");
            BinButton.IsEnabled = reason == null;
            BinButton.ToolTip = reason ?? "确认后将整个目标移入回收站";
            if (result.Holders.Count == 0 && result.Conflicts.Count == 0)
            {
                State(partial ? "已检查的项目中未发现占用" : "未发现占用",
                    partial ? "部分项目未能检查。可选取更小的文件夹，或检查文件权限与链接。" :
                    (reason ?? "如果仍然无法删除，请检查文件权限、同步状态或路径长度。"), partial);
            }
            else
            {
                Found.Visibility = On;
                FoundTitle.Text = result.Holders.Count > 0 ? "相关程序  ·  " + result.Holders.Count : "发现文件占用";
                FoundHint.Text = canBatch ? "请先保存工作，再解除占用" :
                    (conflicts ? "请手动关闭相关文件或程序" : "程序正在使用这些项目，可能仍允许删除");
                foreach (Holder holder in result.Holders)
                    AddRow(holder, holder.Paths);
                if (result.Conflicts.Count > 0) AddRow(null, result.Conflicts);
                RowScroll.ScrollToTop();
            }
            if (reason != null) FooterText(reason);
            else if (partial) FooterText("部分项目未能检查，请核对整个目标后再操作。");
            else FooterText(DefaultFooter);
        }

        TextBlock Label(string text, double size, string color = "Ink", bool bold = false)
        {
            return new TextBlock { Text = text, FontSize = size, Foreground = Paint(color),
                FontWeight = bold ? FontWeights.DemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        }

        void AddRow(Holder h, List<string> files)
        {
            var row = new Grid { Height = 77, Margin = new Thickness(18, 0, 16, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bool conflict = h == null || h.BlocksDelete;
            var logo = new Border { Width = 38, Height = 38, CornerRadius = new CornerRadius(10),
                HorizontalAlignment = HorizontalAlignment.Left, Background = conflict ? Brushes.OldLace : Paint("Mint") };
            var icon = Label(h == null ? "\uE9CE" : "\uECAA", 18, conflict ? "Rust" : "Teal");
            icon.Style = (Style)FindResource("Glyph");
            logo.Child = icon;
            row.Children.Add(logo);
            var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,12,0) };
            Grid.SetColumn(middle, 1);
            var heading = new DockPanel();
            if (h != null)
            {
                var pid = Label("PID " + h.Pid, 12, "Muted");
                pid.Margin = new Thickness(12,0,0,0);
                DockPanel.SetDock(pid, Dock.Right);
                heading.Children.Add(pid);
            }
            string name = h == null ? "未能识别占用程序" : h.Name;
            heading.Children.Add(Label(name, 15, "Ink", true));
            middle.Children.Add(heading);
            string display = files[0];
            if (display.Equals(path, StringComparison.OrdinalIgnoreCase)) display = folder ? "文件夹本身" : NameLabel.Text;
            else if (display.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)) display = display.Substring(path.Length + 1);
            var detail = Label((files.Count > 1 ? files.Count + " 项  ·  " : "") + display, 13, "Muted");
            detail.ToolTip = files[0];
            detail.Margin = new Thickness(0,4,0,0);
            middle.Children.Add(detail);
            row.Children.Add(middle);
            var button = new Button { Content = h == null ? "查看路径" : "处理占用", Height = 33, FontSize = 13,
                Padding = new Thickness(12,0,12,0), Margin = new Thickness(6,0,0,0) };
            button.Click += (s,e) => Details(h, files);
            Grid.SetColumn(button, 2);
            row.Children.Add(button);
            Rows.Children.Add(new Border { Child = row, BorderThickness = new Thickness(0,1,0,0), BorderBrush = Paint("Line") });
        }

        async void ReleaseAll(object sender, RoutedEventArgs e)
        {
            var plan = batch;
            if (busy || path == null || report == null || plan == null || plan.Items.Count == 0) return;
            var windows = plan.Items.Where(item => item.Info.CanClose).ToList();
            var background = plan.Items.Where(item => !item.Info.CanClose).ToList();
            int excluded = report.Holders.Count - plan.Items.Count;
            string extra = excluded > 0 ? "\n另有 " + excluded + " 个进程不在批量处理范围内。" : "";
            ReleaseBatch.Mode mode;
            int choice = 2;
            if (windows.Count > 0)
            {
                string details = string.Join("\n", windows.Select(t => t.Display));
                string option = null;
                if (background.Count > 0)
                {
                    details += "\n\n无主窗口（默认跳过）\n" + string.Join("\n", background.Select(t => t.Display));
                    option = "同时强制结束 " + background.Count + " 个后台进程，未保存的内容会丢失";
                }
                choice = Prompt("一键解除占用", "将向 " + windows.Count +
                    " 个程序发送关闭请求。请先保存工作，并留意程序的保存提示。完成后会自动复查。" + extra,
                    details, "批量请求关闭", windows.Any(t => t.Info.CanEnd) ? "强制结束…" : null, false, option);
                if (choice == 0) return;
            }
            if (choice == 2)
            {
                var forceList = plan.ForcedItems;
                if (forceList.Count == 0) return;
                string details = string.Join("\n\n", forceList.Select(t => t.Display + "\n" + t.Info.Image));
                string warning = windows.Count == 0 ? "以下进程没有可关闭的主窗口。建议先从程序或系统托盘退出。\n" : "";
                warning += "强制结束会丢失未保存的内容，正在写入的文件可能损坏。请逐项核对清单。";
                if (Prompt("强制结束 " + forceList.Count + " 个进程？", warning, details, "强制结束", null, true,
                           "我已核对清单，确认可以丢弃未保存的内容", true) != 3) return;
                mode = ReleaseBatch.Mode.Force;
            }
            else mode = choice == 3 ? ReleaseBatch.Mode.IncludeBackground : ReleaseBatch.Mode.CloseWindows;

            SetBusy(true, "正在核对并解除占用", true);
            CancelButton.Content = "停止处理";
            var source = new CancellationTokenSource();
            pending = source;
            var token = source.Token;
            string target = path, expected = identity;
            ReleaseBatch.Outcome outcome = null;
            try
            {
                outcome = await Task.Run(() => plan.Run(mode, target, expected, token, (n, total, name) =>
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => {
                        if (pending == source) ProgressText.Text = n + " / " + total + "    " + name;
                    }))));
                if (!closed && !token.IsCancellationRequested && outcome.Requested + outcome.Forced > 0)
                {
                    BusyText.Text = "等待程序释放占用";
                    ProgressText.Text = "如有保存提示，请在相应程序中处理";
                    await Task.Delay(1200, token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!closed) Alert(ex.Message, "未能完成批量处理"); }
            finally { pending = null; source.Dispose(); }
            if (closed) return;
            await CheckAsync();
            if (closed || outcome == null || report == null) return;
            int left = report.Holders.Count(h => h.BlocksDelete);
            bool clear = report.Holders.Count == 0 && report.Conflicts.Count == 0 &&
                         !report.Truncated && report.Skipped == 0;
            string summary = outcome.Summary();
            if (clear)
            {
                State("复查未发现占用", summary + (BinButton.IsEnabled ?
                    "。请核对路径后再决定是否移入回收站。" : "。"), false);
            }
            else
            {
                if (left > 0) summary += "  ·  仍有 " + left + " 个进程涉及占用";
                if (report.Conflicts.Count > 0) summary += "  ·  " + report.Conflicts.Count + " 项未能定位进程";
                if (outcome.Requested > 0 && left > 0) FoundHint.Text = "请处理保存提示，再按 F5 复查";
                FooterText(summary);
            }
        }

        async void Details(Holder h, List<string> files)
        {
            if (busy) return;
            string list = string.Join("\n", files.Take(150));
            if (files.Count > 150) list += "\n另有 " + (files.Count - 150) + " 项未列出。";
            if (h == null)
            {
                Prompt("未能识别占用程序", "Windows 报告以下项目存在共享冲突。请关闭相关窗口、编辑器和终端，再重新检查。", list);
                return;
            }
            var info = ProcessInfo.Inspect(h);
            string name = h.Name + "  ·  PID " + h.Pid;
            string description = info.Advice + "\n\n" +
                (h.BlocksDelete ? "该程序使用的部分项目存在共享冲突。若有多个程序，请分别核对。" : "程序正在使用以下项目，但未发现明确的删除冲突。");
            if (!info.CanClose && !info.CanEnd) description += "\n此进程仅可查看，请手动处理。";
            else if (!info.CanClose) description += "\n未找到可关闭的主窗口。请优先从程序或系统托盘退出。";
            string contents = (info.Caption.Length > 0 ? "窗口　" + info.Caption + "\n" : "") +
                (info.Image.Length > 0 ? "程序　" + info.Image + "\n\n" : "") +
                "关联路径（" + files.Count + "）\n" + list;
            int choice = Prompt(name, description, contents, info.CanClose ? "请求关闭…" : null,
                                info.CanEnd ? "结束进程…" : null);
            if (choice == 0) return;
            bool force = choice == 2;
            int confirm = Prompt(force ? "确认强制结束这个进程？" : "向程序发送关闭请求？",
                force ? "进程会立即结束，所有未保存的内容都会丢失，写入中的文件也可能损坏。请先尝试正常退出。" :
                        "将请求关闭程序主窗口，可能影响其他打开的文档。请先保存工作，并留意程序的保存提示。",
                name + "\n" + info.Image, force ? "强制结束进程" : "请求关闭", null, force);
            if (confirm != 1) return;
            SetBusy(true, "正在核对占用程序");
            string note;
            try
            {
                bool valid = await Task.Run(() => Scanner.StillHolding(h, CancellationToken.None));
                if (closed) return;
                if (!valid) note = "占用状态已变化，未对程序执行操作。";
                else
                {
                    ProcessInfo.Request(h, force);
                    note = force ? "已向该进程发送结束指令。" : "已请求关闭，请处理程序中的保存提示。";
                    await Task.Delay(900);
                }
            }
            catch (Exception ex)
            {
                note = "未能关闭程序，请手动处理。";
                if (!closed) Alert(note + "\n" + ex.Message);
            }
            if (!closed)
            {
                await CheckAsync();
                if (!closed) FooterText(note, true);
            }
        }

        async void ToBin(object sender, RoutedEventArgs e)
        {
            if (busy || path == null || report == null || !BinButton.IsEnabled || identity == null) return;
            string target = path, id = identity;
            string body = folder ? "将把下列文件夹及其全部内容移入回收站。" : "将把下列文件移入回收站。";
            if (report.Skipped > 0 || report.Truncated) body += "\n注意，部分内容未能检查。";
            if (report.Holders.Count > 0) body += "\n仍有程序在使用相关项目，请先确认已保存工作。";
            body += "\n请核对路径。如果 Windows 另行提示永久删除，请取消。";
            if (Prompt("移入回收站？", body, target, "移入回收站", null, true) != 1) return;
            moving = true;
            SetBusy(true, "正在移入回收站");
            var hwnd = new WindowInteropHelper(this).Handle;
            try
            {
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var operation = new Thread(() => {
                    try { Recycle.Move(target, hwnd, id); completion.TrySetResult(true); }
                    catch (Exception ex) { completion.TrySetException(ex); }
                }) { IsBackground = true };
                operation.SetApartmentState(ApartmentState.STA);
                operation.Start();
                await completion.Task;
                path = identity = null;
                report = null;
                batch = null;
                SetBusy(false);
                State("已移入回收站", "如需还原，请打开回收站并找到刚才的项目。", false, "\uE74D");
                RefreshButton.Visibility = BinButton.Visibility = Off;
                BinOpenButton.Visibility = On;
            }
            catch (Exception ex)
            {
                moving = false;
                Alert(ex.Message, "回收操作未完成");
                if (!closed) await CheckAsync();
            }
            finally { moving = false; }
        }

        void OpenBin(object sender, RoutedEventArgs e)
        {
            try { Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "shell:RecycleBinFolder"); }
            catch (Exception ex) { Alert(ex.Message); }
        }

        void MenuToggle(object sender, RoutedEventArgs e)
        {
            if (moving) return;
            try
            {
                bool active = Shell.HasMenu;
                string explanation = active ?
                    "移除当前用户的「用松锁检查占用」菜单项。你仍可以拖入文件夹或粘贴路径。" :
                    "在当前用户的文件和文件夹右键菜单中添加「用松锁检查占用」。Windows 11 下可在「显示更多选项」中找到它。\n\n请先把程序放在固定位置。移动或删除程序之前，请从这里移除菜单项。";
                if (Prompt(active ? "移除右键菜单？" : "添加到右键菜单？", explanation, null,
                           active ? "移除菜单项" : "添加菜单项") != 1) return;
                Shell.SetMenu(!active);
                FooterText(active ? "已移除右键菜单项" : "已添加「用松锁检查占用」", true);
            }
            catch (Exception ex) { Alert("设置右键菜单失败。\n" + ex.Message); }
        }

        void ShowHelp(object sender, RoutedEventArgs e)
        {
            Prompt("松锁  ·  使用说明", "1　拖入本地文件夹或文件，也可以直接复制后按 Ctrl + V。\n\n" +
                "2　保存工作后，点「一键解除占用」或按 Ctrl + U。核对清单并确认，程序会批量请求关闭并自动复查。强制结束会丢失未保存的内容。\n\n" +
                "3　仍有占用时，请处理保存提示或查看「处理占用」，按 F5 复查。核对路径后可移入回收站。按 Esc 停止处理或返回首页。",
                "仅检查本机，跳过链接和离线项目。单次检查上限为 10 万项或约 45 秒。结果只反映检查时的状态，权限、路径过长或同步也可能导致删除失败。\n\n松锁 1.1    ·    Windows x64");
        }

        public void Alert(string text, string title = "松锁提醒")
        {
            Prompt(title, text);
        }

        // A modal owner disables the underlying commands until the user makes an explicit choice.
        int Prompt(string title, string text, string details = null, string main = null, string extra = null,
                   bool danger = false, string option = null, bool required = false)
        {
            int result = 0;
            var win = new Window {
                Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
                Title = title, FontFamily = FontFamily, FontSize = 14, Background = Brushes.White,
                Foreground = Paint("Ink"), UseLayoutRounding = true, Width = 490,
                SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.None
            };
            WindowChrome.SetWindowChrome(win, new WindowChrome { CaptionHeight = 50, GlassFrameThickness = new Thickness(1),
                ResizeBorderThickness = new Thickness(0), UseAeroCaptionButtons = false });
            var box = new StackPanel { Margin = new Thickness(26, 23, 26, 23) };
            win.Content = new Border { Background = Brushes.White, BorderThickness = new Thickness(1), BorderBrush = Paint("Line"), Child = box };
            var heading = Label(title, 18, "Ink", true);
            heading.ToolTip = title;
            box.Children.Add(heading);
            var body = Label(text, 14);
            body.TextWrapping = TextWrapping.Wrap;
            body.LineHeight = 24;
            body.TextTrimming = TextTrimming.None;
            box.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 258, Margin = new Thickness(0,13,0,0) });
            if (!string.IsNullOrEmpty(details))
            {
                var field = new TextBox { Text = details, TextWrapping = TextWrapping.Wrap,
                    IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                    Foreground = Paint("Muted"), FontSize = 13, MaxHeight = 134,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0) };
                box.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(244,248,248)),
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Child = field, Margin = new Thickness(0,16,0,0) });
            }
            CheckBox optIn = null;
            if (option != null)
            {
                optIn = new CheckBox { Content = option, FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center,
                    Foreground = Paint("Danger"), Margin = new Thickness(0,16,0,0), Cursor = Cursors.Hand };
                box.Children.Add(optIn);
            }
            var commands = new DockPanel { LastChildFill = false, Margin = new Thickness(0,23,0,0) };
            var cancel = new Button { Content = main == null && extra == null ? "知道了" : "取消", IsCancel = true, MinWidth = 80 };
            cancel.Click += (s,e) => win.Close();
            if (extra != null)
            {
                var more = new Button { Content = extra, Style = (Style)FindResource("Plain"), Foreground = Paint("Danger") };
                more.Click += (s,e) => { result = 2; win.Close(); };
                DockPanel.SetDock(more, Dock.Left);
                commands.Children.Add(more);
            }
            if (main != null)
            {
                var go = new Button { Content = main, Style = (Style)FindResource(danger ? "Red" : "Primary"),
                    Margin = new Thickness(10,0,0,0) };
                if (optIn != null)
                {
                    go.IsEnabled = !required;
                    optIn.Checked += (s,e) => {
                        go.IsEnabled = true;
                        go.Content = required ? main : "关闭并结束后台进程";
                        go.Style = (Style)FindResource("Red");
                    };
                    optIn.Unchecked += (s,e) => {
                        go.IsEnabled = !required;
                        go.Content = main;
                        go.Style = (Style)FindResource(danger ? "Red" : "Primary");
                    };
                }
                go.Click += (s,e) => { result = optIn != null && optIn.IsChecked == true ? 3 : 1; win.Close(); };
                DockPanel.SetDock(go, Dock.Right);
                commands.Children.Add(go);
            }
            DockPanel.SetDock(cancel, Dock.Right);
            commands.Children.Add(cancel);
            box.Children.Add(commands);
            win.Loaded += (s,e) => cancel.Focus();
            win.ShowDialog();
            return result;
        }
    }
}
