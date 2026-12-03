using System.Text;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DownloadTool;
using DownloadTool.Services;
using DownloadTool.ViewModels;

internal static class BatchDownloadTests
{
    public static Task RunAsync(string origin, byte[] content) => RunOnDispatcherAsync(() => CheckBatchAsync(origin, content));

    public static Task RunRestartAsync(DownloadRequest request, DownloadRequest queued, byte[] content, byte[] queuedContent,
        Action allowResume, Func<long> resumedBytes) =>
        RunOnDispatcherAsync(() => CheckRestartAsync(request, queued, content, queuedContent, allowResume, resumedBytes));

    private static Task RunOnDispatcherAsync(Func<Task> check)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            // 使用 WPF 调度器执行实际命令，保持队列和进度更新的线程约束。
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync<Task>(async () =>
            {
                try
                {
                    await check();
                    completion.SetResult();
                }
                catch (Exception error)
                {
                    completion.SetException(error);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static async Task CheckBatchAsync(string origin, byte[] content)
    {
        string folder = Directory.CreateTempSubdirectory("DownloadTool-batch-tests-").FullName;
        using var downloader = new HttpDownloadService();
        var settings = new DownloadSettingsStore(Path.Combine(folder, "settings.json"));
        settings.Save(new DownloadDestination(folder));
        var store = new DownloadTaskStore(Path.Combine(folder, "tasks.dat"));
        var model = new MainWindowViewModel(downloader, settings, store);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string invalidLink = "file:///invalid.txt";
        const string invalidThunderLink = "thunder://not-base64!";
        string unsupportedThunderLink = ThunderLink(invalidLink);
        string unwrappedThunderLink = "thunder://" + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{origin}/manual"));
        string invalidLinks = string.Join(Environment.NewLine,
            invalidLink, invalidThunderLink, unsupportedThunderLink, unwrappedThunderLink);
        string manualLink = $"{origin}/manual?first=1&second=2";
        string encodedLink = "THUNDER://" + Uri.EscapeDataString(ThunderLink($"{origin}/encoded")["thunder://".Length..]);
        MainWindow? window = null;
        try
        {
            const string httpsLink = "https://example.com/测试.zip?signature=a%2Bb%26c";
            Require(DownloadRequest.CreateManual(ThunderLink(httpsLink)).Address == new Uri(httpsLink),
                "解析 HTTPS 迅雷链接时应保留中文路径与转义的查询参数");

            window = new MainWindow { DataContext = model };
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var input = (TextBox)window.FindName("LinkInput");
            var submit = input.InputBindings.OfType<KeyBinding>().Single(binding =>
                binding.Key == Key.Enter && binding.Modifiers == ModifierKeys.Control);
            var command = submit.Command ?? throw new InvalidOperationException("提交快捷键应绑定下载命令");
            Require(input.AcceptsReturn, "链接输入框应允许换行");
            input.SetCurrentValue(TextBox.TextProperty, $"  {origin}/blocked  \r\n\r\n{invalidLinks}\r\n" +
                $"{ThunderLink(manualLink)}\n{manualLink}\n  {encodedLink}  ");
            Require(command.CanExecute(null), "输入多行链接后应可通过 Ctrl+Enter 提交");
            command.Execute(null);

            Require(model.Tasks.Count == 3, "批量提交应立即添加全部有效且不同的链接");
            Require(model.Tasks.Select(task => task.Request.Address.PathAndQuery).SequenceEqual(
                ["/blocked", "/manual?first=1&second=2", "/encoded"]), "队列应保留输入顺序和链接参数");
            Require(input.Text == invalidLinks && model.InputMessage.Contains("第 3 行"), "无效链接应保留并提示原行号");

            foreach (var task in model.Tasks)
            {
                task.PropertyChanged += (_, _) =>
                {
                    if (model.Tasks.All(item => item.State is DownloadState.Completed or DownloadState.Failed))
                    {
                        completed.TrySetResult();
                    }
                };
            }

            await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(model.Tasks[0].State == DownloadState.Failed && model.Tasks.Skip(1).All(task =>
                task.State == DownloadState.Completed && File.ReadAllBytes(task.SavedPath!).SequenceEqual(content)),
                "某个任务失败后，后续任务仍应自动下载并完整落盘");
            model.AddDownloadCommand.Execute(null);
            Require(model.Tasks.Count == 3 && model.Link == invalidLinks, "只提交无效链接时不应新增任务");
            Console.WriteLine("PASS 普通链接和迅雷链接混合批量下载、顺序、去重、无效链接提示和失败后继续");

            model.Enqueue(DownloadRequest.Create(origin + "/stream", "单连接.txt"));
            var streaming = model.Tasks[^1];
            await WaitForTaskAsync(streaming, task =>
                task.ProgressText != "0 B 已接收" && task.ProgressText.EndsWith("已接收", StringComparison.Ordinal));
            await model.StopAsync();
            var restored = new MainWindowViewModel(downloader, settings, store);
            var restoredStream = restored.Tasks[^1];
            Require(restoredStream.Id == streaming.Id && restoredStream.State == DownloadState.Paused &&
                restoredStream.Percentage == 0 && restoredStream.StatusText.Contains("从头下载"),
                "不支持断点续传时应保留任务并明确提示从头下载");
            await restored.StopAsync();
            Console.WriteLine("PASS 不可续传的任务重启后仍可见，并提示从头下载");
        }
        finally
        {
            window?.Close();
            await model.StopAsync();
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task CheckRestartAsync(DownloadRequest request, DownloadRequest queued, byte[] content, byte[] queuedContent,
        Action allowResume, Func<long> resumedBytes)
    {
        string folder = Directory.CreateTempSubdirectory("DownloadTool-restart-tests-").FullName;
        var settings = new DownloadSettingsStore(Path.Combine(folder, "settings.json"));
        settings.Save(new DownloadDestination(folder));
        string taskPath = Path.Combine(folder, "tasks.dat");
        var store = new DownloadTaskStore(taskPath);
        using var downloader = new HttpDownloadService();
        var original = new MainWindowViewModel(downloader, settings, store);
        MainWindowViewModel? reopened = null;
        MainWindow? window = null;
        try
        {
            window = new MainWindow { DataContext = original };
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var pauseAll = (window.FindName("PauseAllDownloadsButton") as Button)?.Command
                ?? throw new InvalidOperationException("任务列表应提供绑定到命令的暂停全部按钮");
            var continueAllButton = window.FindName("ContinueAllDownloadsButton") as Button
                ?? throw new InvalidOperationException("任务列表应提供继续全部按钮");
            var continueAll = continueAllButton.Command
                ?? throw new InvalidOperationException("继续全部按钮应绑定到命令");
            Require(!pauseAll.CanExecute(null), "空任务列表时应禁用暂停全部");
            Require(!continueAll.CanExecute(null), "没有暂停任务时应禁用继续全部");

            string activeId = original.Enqueue(request);
            string queuedId = original.Enqueue(queued);
            string cancelledId = original.Enqueue(queued with { RequestedFileName = "取消测试.bin" });
            await WaitForTaskAsync(original.Tasks[0], task => task.Percentage > 0);
            Require(original.SelectedTask is null && pauseAll.CanExecute(null), "暂停全部应可在未选中任务时执行");
            bool? allowedDuringPause = null;
            original.Tasks[0].PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(DownloadTaskViewModel.State) && original.Tasks[0].State == DownloadState.Pausing)
                {
                    allowedDuringPause = continueAll.CanExecute(null);
                }
            };
            pauseAll.Execute(null);
            await WaitForTaskAsync(original.Tasks[0], task => task.State == DownloadState.Paused);
            Require(original.Tasks.All(task => task.State == DownloadState.Paused) && !pauseAll.CanExecute(null),
                "应暂停当前传输和排队中的任务，并在没有可暂停任务时禁用按钮");
            Require(allowedDuringPause == false, "应等当前任务暂停完成后再继续全部，避免队列越过该任务");
            Console.WriteLine("PASS 暂停全部同时暂停当前传输和排队任务");

            await original.StopAsync();
            long written = Directory.EnumerateFiles(folder, ".download-*.part").Sum(path => new FileInfo(path).Length);
            Require(written > 0 && written < content.Length, "关闭时应留下实际写入的分段");

            settings.Save(new DownloadDestination(Path.Combine(folder, "new-default"), ThreadCount: 8));
            string encrypted = Encoding.UTF8.GetString(File.ReadAllBytes(taskPath));
            Require(!encrypted.Contains("signature=local-only") && !encrypted.Contains("session=range-test"),
                "任务文件不应包含明文的临时链接参数或网盘会话头");
            reopened = new MainWindowViewModel(downloader, settings, new DownloadTaskStore(taskPath));
            Require(reopened.Tasks.Select(task => task.Id).SequenceEqual([activeId, queuedId, cancelledId]), "重启后应恢复原队列和任务 ID");
            var active = reopened.Tasks[0];
            Require(reopened.Tasks.All(task => task.State == DownloadState.Paused && task.Folder == folder),
                "重启后应保留任务原目录，并等待用户继续");
            Require(active.Segments.Count == 4 && Math.Abs(active.Percentage - written * 100.0 / content.Length) < 0.00001,
                "重启后应从磁盘恢复实际下载进度和分段");
            reopened.SelectedTask = reopened.Tasks[2];
            reopened.CancelDownloadCommand.Execute(null);
            reopened.SelectedTask = null;
            window.DataContext = reopened;
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var resumedOrder = new List<string>();
            foreach (var task in reopened.Tasks)
            {
                task.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(DownloadTaskViewModel.State) && task.State == DownloadState.Downloading)
                    {
                        resumedOrder.Add(task.Id);
                    }
                };
            }

            allowResume();
            var reopenedContinueAll = continueAllButton.Command!;
            Require(reopenedContinueAll.CanExecute(null), "继续全部应可在未选中任务时执行");
            reopenedContinueAll.Execute(null);
            await WaitForTaskAsync(reopened.Tasks[1], task => task.State is DownloadState.Failed or DownloadState.Completed);
            Require(resumedOrder.SequenceEqual([activeId, queuedId]) && !reopenedContinueAll.CanExecute(null),
                "应按原顺序恢复暂停任务，跳过已取消的任务");
            Require(active.State == DownloadState.Completed && File.ReadAllBytes(active.SavedPath!).SequenceEqual(content) &&
                resumedBytes() + written == content.Length, "继续后应只下载缺失字节并完整保存文件");
            Require(reopened.Tasks[1].State == DownloadState.Completed &&
                File.ReadAllBytes(reopened.Tasks[1].SavedPath!).SequenceEqual(queuedContent), "未开始的任务应接在续传任务之后完整下载");
            await reopened.StopAsync();
            var history = new MainWindowViewModel(downloader, settings, new DownloadTaskStore(taskPath));
            Require(history.Tasks is [{ State: DownloadState.Completed }, { State: DownloadState.Completed }] &&
                history.Tasks[0].SavedPath == active.SavedPath,
                "完成的任务应保留保存路径，取消的任务应从下次启动的列表移除");
            await history.StopAsync();
            Console.WriteLine("PASS 重启后继续全部按原顺序下载，保留断点并跳过已取消任务");
        }
        finally
        {
            window?.Close();
            await original.StopAsync();
            if (reopened is not null)
            {
                await reopened.StopAsync();
            }
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task WaitForTaskAsync(DownloadTaskViewModel task, Func<DownloadTaskViewModel, bool> ready)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (ready(task))
            {
                completion.TrySetResult();
            }
        }

        task.PropertyChanged += Check;
        try
        {
            Check(null, new System.ComponentModel.PropertyChangedEventArgs(null));
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(8));
        }
        finally
        {
            task.PropertyChanged -= Check;
        }
    }

    private static string ThunderLink(string address)
    {
        return "thunder://" + Convert.ToBase64String(Encoding.UTF8.GetBytes($"AA{address}ZZ"));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
