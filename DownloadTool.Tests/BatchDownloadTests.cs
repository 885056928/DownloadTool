using System.Text;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DownloadTool;
using DownloadTool.Services;
using DownloadTool.ViewModels;

internal static class BatchDownloadTests
{
    public static Task RunAsync(string origin, byte[] content)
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
                    await CheckBatchAsync(origin, content);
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
        var model = new MainWindowViewModel(downloader, settings);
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
        }
        finally
        {
            window?.Close();
            await model.StopAsync();
            Directory.Delete(folder, recursive: true);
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
