using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using DownloadTool.Services;

namespace DownloadTool.ViewModels;

internal sealed class MainWindowViewModel : ObservableObject
{
    public MainWindowViewModel(HttpDownloadService downloader, DownloadSettingsStore settingsStore, DownloadTaskStore taskStore)
    {
        _downloader = downloader;
        _settingsStore = settingsStore;
        _taskStore = taskStore;
        try
        {
            _destination = settingsStore.Load();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            _destination = new DownloadDestination(DownloadDestination.DefaultRoot);
            _inputMessage = "无法读取下载分类设置，已使用默认目录。";
        }
        AddDownloadCommand = new RelayCommand(ExecuteAddDownload, CanAddDownload);
        ChooseFolderCommand = new RelayCommand(ExecuteChooseFolder);
        OpenFolderCommand = new RelayCommand(ExecuteOpenFolder);
        DownloadSettingsCommand = new RelayCommand(ExecuteDownloadSettings);
        PauseDownloadCommand = new RelayCommand(ExecutePauseDownload, CanPauseDownload);
        PauseAllDownloadsCommand = new RelayCommand(ExecutePauseAllDownloads, CanPauseAllDownloads);
        ContinueDownloadCommand = new RelayCommand(ExecuteContinueDownload, CanContinueDownload);
        ContinueAllDownloadsCommand = new RelayCommand(ExecuteContinueAllDownloads, CanContinueAllDownloads);
        CancelDownloadCommand = new RelayCommand(ExecuteCancelDownload, CanCancelDownload);
        CopyRpcSecretCommand = new RelayCommand(ExecuteCopyRpcSecret, CanCopyRpcSecret);
        RestoreTasks();
    }

    private readonly HttpDownloadService _downloader;
    private readonly DownloadSettingsStore _settingsStore;
    private readonly DownloadTaskStore _taskStore;
    private string _link = "";
    private string _inputMessage = "";
    private string _taskStorageWarning = "";
    private bool _taskStoreUnreadable;
    private DownloadDestination _destination;
    private string _rpcStatus = "正在启动本机服务";
    private string? _rpcSecret;
    private DownloadTaskViewModel? _selectedTask;
    private DownloadTaskViewModel? _activeTask;
    private CancellationTokenSource? _activeCancellation;
    private Task _downloadLoop = Task.CompletedTask;
    private Task? _stopTask;
    private bool _stopping;

    #region 属性

    public ObservableCollection<DownloadTaskViewModel> Tasks { get; } = new();

    public IReadOnlyList<DownloadThreadOption> ThreadOptions { get; } = DownloadDestination.SupportedThreadCounts
        .Select(count => new DownloadThreadOption(count))
        .ToArray();

    public int ThreadCount
    {
        get => _destination.ThreadCount;
        set => SaveThreadCount(value);
    }

    public string Link
    {
        get => _link;
        set
        {
            if (SetProperty(ref _link, value))
            {
                InputMessage = "";
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string InputMessage
    {
        get => string.IsNullOrEmpty(_taskStorageWarning) ? _inputMessage :
            string.IsNullOrEmpty(_inputMessage) ? _taskStorageWarning : $"{_inputMessage} {_taskStorageWarning}";
        private set => SetProperty(ref _inputMessage, value);
    }

    public string SaveFolder => _destination.RootFolder;

    public DownloadTaskViewModel? SelectedTask
    {
        get => _selectedTask;
        set
        {
            if (SetProperty(ref _selectedTask, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string RpcStatus
    {
        get => _rpcStatus;
        private set => SetProperty(ref _rpcStatus, value);
    }

    public string RpcEndpoint => $"http://127.0.0.1:{AriaRpcServer.DefaultPort}/jsonrpc";

    #endregion

    #region 命令

    public ICommand AddDownloadCommand { get; }
    public ICommand ChooseFolderCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand DownloadSettingsCommand { get; }
    public ICommand PauseDownloadCommand { get; }
    public ICommand PauseAllDownloadsCommand { get; }
    public ICommand ContinueDownloadCommand { get; }
    public ICommand ContinueAllDownloadsCommand { get; }
    public ICommand CancelDownloadCommand { get; }
    public ICommand CopyRpcSecretCommand { get; }

    #endregion

    #region 方法

    public string Enqueue(DownloadRequest request)
    {
        if (_stopping)
        {
            throw new OperationCanceledException();
        }

        string id = AddTask(request);
        StartUpdatedQueue();
        return id;
    }

    private string AddTask(DownloadRequest request)
    {
        // 同一目录下的未结束任务共用断点，避免重复添加时多个任务争用同一组分段。
        if (Tasks.FirstOrDefault(task => task.Matches(request, SaveFolder)) is { } existing)
        {
            if (existing.State is DownloadState.Paused or DownloadState.Failed)
            {
                existing.Requeue(request);
            }
            return existing.Id;
        }

        // 下载任务保留添加时的目录和分类设置，前台调整只应用于后续任务。
        var task = new DownloadTaskViewModel(request, _destination);
        Tasks.Add(task);
        return task.Id;
    }

    public Task StopAsync() => _stopTask ??= StopQueueAsync();

    private async Task StopQueueAsync()
    {
        _stopping = true;
        PausePendingDownloads();
        await _downloadLoop;
        PersistTasks();
    }

    public void SetRpcReady(string secret)
    {
        _rpcSecret = secret;
        RpcStatus = "本机服务已就绪";
        CommandManager.InvalidateRequerySuggested();
    }

    public void SetRpcUnavailable(string message) => RpcStatus = message;

    private bool CanAddDownload() => !_stopping && !string.IsNullOrWhiteSpace(Link);

    private void ExecuteAddDownload()
    {
        using var reader = new StringReader(Link);
        var seen = new HashSet<Uri>();
        var invalidLines = new List<string>();
        int lineNumber = 0;
        int firstInvalidLine = 0;
        string? firstError = null;

        // 逐行处理，保留签名链接中的查询参数，并让用户只需修正失败的输入。
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            DownloadRequest request;
            try
            {
                request = DownloadRequest.CreateManual(line);
            }
            catch (ArgumentException error)
            {
                if (firstError is null)
                {
                    firstInvalidLine = lineNumber;
                    firstError = error.Message;
                }
                invalidLines.Add(line);
                continue;
            }

            if (seen.Add(request.Address))
            {
                AddTask(request);
            }
        }

        Link = string.Join(Environment.NewLine, invalidLines);
        if (firstError is not null)
        {
            InputMessage = lineNumber == 1
                ? firstError
                : $"已保留 {invalidLines.Count} 条无效链接，首条原在第 {firstInvalidLine} 行。{firstError}";
        }
        if (seen.Count > 0)
        {
            StartUpdatedQueue();
        }
    }

    private void ExecuteChooseFolder()
    {
        if (DownloadFolderPicker.Choose(SaveFolder, "选择默认下载目录") is not { } selected)
        {
            return;
        }
        try
        {
            SaveDestination(_destination with { RootFolder = selected });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            InputMessage = "无法保存默认下载目录，请检查应用设置目录的写入权限。";
        }
    }

    private void ExecuteDownloadSettings()
    {
        var dialog = new DownloadSettingsWindow(_destination, SaveDestination)
        {
            Owner = Application.Current.MainWindow
        };
        dialog.ShowDialog();
    }

    private void SaveDestination(DownloadDestination destination)
    {
        _settingsStore.Save(destination);
        _destination = destination;
        NotifyPropertyChanged(nameof(SaveFolder));
        NotifyPropertyChanged(nameof(ThreadCount));
        InputMessage = "";
    }

    private void SaveThreadCount(int count)
    {
        if (count == _destination.ThreadCount || !DownloadDestination.SupportedThreadCounts.Contains(count))
        {
            return;
        }

        try
        {
            SaveDestination(_destination with { ThreadCount = count });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 保存失败时回显仍生效的档位，避免界面和实际下载线程数不一致。
            NotifyPropertyChanged(nameof(ThreadCount));
            InputMessage = "无法保存下载线程数，请检查应用设置目录的写入权限。";
        }
    }

    private void ExecuteOpenFolder()
    {
        try
        {
            string folder = SelectedTask?.SavedPath is { } path ? Path.GetDirectoryName(path)! : SaveFolder;
            Directory.CreateDirectory(folder);
            using var explorer = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            InputMessage = "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            InputMessage = "无法打开保存目录，请检查路径和访问权限。";
        }
    }

    private bool CanPauseDownload() => !_stopping && SelectedTask?.State == DownloadState.Downloading;

    private void ExecutePauseDownload()
    {
        if (SelectedTask is { State: DownloadState.Downloading } task && task == _activeTask)
        {
            PauseActiveDownload();
        }
    }

    private bool CanPauseAllDownloads() => !_stopping &&
        (_activeTask?.State == DownloadState.Downloading || Tasks.Any(task => task.State == DownloadState.Queued));

    private void ExecutePauseAllDownloads()
    {
        if (CanPauseAllDownloads())
        {
            PausePendingDownloads();
            PersistTasks();
        }
    }

    private void PausePendingDownloads()
    {
        // 先暂停队列中的任务，避免当前传输退出后立即启动下一项。
        foreach (var task in Tasks.Where(task => task.State == DownloadState.Queued))
        {
            task.Pause();
        }

        PauseActiveDownload();
    }

    private void PauseActiveDownload()
    {
        if (_activeTask?.State == DownloadState.Downloading)
        {
            _activeTask.RequestPause();
        }
        _activeCancellation?.Cancel();
    }

    private bool CanContinueDownload() => !_stopping &&
        SelectedTask?.State is DownloadState.Paused or DownloadState.Failed;

    private void ExecuteContinueDownload()
    {
        if (SelectedTask is { } task && CanContinueDownload())
        {
            task.Requeue(task.Request);
            StartUpdatedQueue();
        }
    }

    private bool CanContinueAllDownloads() => !_stopping && _activeTask?.State != DownloadState.Pausing &&
        Tasks.Any(task => task.State == DownloadState.Paused);

    private void ExecuteContinueAllDownloads()
    {
        if (!CanContinueAllDownloads())
        {
            return;
        }

        // 全部恢复到排队状态后再启动，复用原列表顺序和各任务现有的断点。
        foreach (var task in Tasks.Where(task => task.State == DownloadState.Paused))
        {
            task.Requeue(task.Request);
        }

        StartUpdatedQueue();
    }

    private bool CanCancelDownload() => !_stopping &&
        SelectedTask?.State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Paused or DownloadState.Failed;

    private void ExecuteCancelDownload()
    {
        if (SelectedTask is { State: DownloadState.Downloading } task && task == _activeTask)
        {
            task.RequestCancellation();
            _activeCancellation?.Cancel();
        }
        else if (SelectedTask is { } selected && CanCancelDownload())
        {
            CancelAndDiscard(selected);
            PersistTasks();
        }
    }

    private void CancelAndDiscard(DownloadTaskViewModel task)
    {
        try
        {
            _downloader.DiscardPartial(task.Request, task.Folder);
            task.Cancel();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            task.Fail("无法清理断点文件，请检查保存目录权限");
        }
    }

    private bool CanCopyRpcSecret() => !_stopping && _rpcSecret is not null;

    private void ExecuteCopyRpcSecret()
    {
        try
        {
            Clipboard.SetText(_rpcSecret!);
            RpcStatus = "密钥已复制";
        }
        catch (ExternalException)
        {
            RpcStatus = "剪贴板被占用，请重试";
        }
    }

    private void RestoreTasks()
    {
        try
        {
            var restored = _taskStore.Load().Select(snapshot => new DownloadTaskViewModel(snapshot)).ToArray();
            foreach (var task in restored)
            {
                Tasks.Add(task);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or CryptographicException)
        {
            // 读取失败时保留原任务文件，避免本次添加的任务覆盖仍可能找回的历史任务。
            _taskStoreUnreadable = true;
            SetTaskStorageWarning("无法恢复下载任务。旧记录已保留，本次任务将不会保存到下次启动。");
        }
    }

    private void PersistTasks()
    {
        if (_taskStoreUnreadable)
        {
            return;
        }

        try
        {
            _taskStore.Save(Tasks.Where(task => task.State != DownloadState.Cancelled).Select(task => task.Capture()));
            SetTaskStorageWarning("");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            SetTaskStorageWarning("无法保存下载任务，请检查应用数据目录的访问权限。");
        }
    }

    private void SetTaskStorageWarning(string warning) => SetProperty(ref _taskStorageWarning, warning, nameof(InputMessage));

    private void StartUpdatedQueue()
    {
        PersistTasks();
        if (_downloadLoop.IsCompleted)
        {
            _downloadLoop = ProcessQueueAsync();
        }
    }

    private async Task ProcessQueueAsync()
    {
        // 任务仍依次运行，单个文件内部才并行请求字节范围。
        while (!_stopping && Tasks.FirstOrDefault(task => task.State == DownloadState.Queued) is { } task)
        {
            using var cancellation = new CancellationTokenSource();
            _activeTask = task;
            _activeCancellation = cancellation;
            try
            {
                task.Begin();
                var progress = new Progress<DownloadProgress>(task.ReportProgress);
                var result = await _downloader.DownloadAsync(task.Request, task.Destination, progress, cancellation.Token);
                task.Complete(result);
            }
            catch (Exception error) when (cancellation.IsCancellationRequested &&
                error is OperationCanceledException or IOException or HttpRequestException)
            {
                if (task.State == DownloadState.Cancelling)
                {
                    CancelAndDiscard(task);
                }
                else
                {
                    task.Pause();
                }
            }
            catch (OperationCanceledException)
            {
                task.Fail("等待服务器响应超时");
            }
            catch (TimeoutException)
            {
                task.Fail("服务器长时间未发送下载数据");
            }
            catch (HttpRequestException error)
            {
                task.Fail(error.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone
                        or HttpStatusCode.PreconditionFailed =>
                        $"服务器拒绝下载（HTTP {(int)error.StatusCode.Value}），请重新获取链接",
                    { } status => $"服务器返回 HTTP {(int)status}",
                    _ => "无法从服务器下载，请检查链接和网络"
                });
            }
            catch (UnauthorizedAccessException)
            {
                task.Fail("没有权限写入保存目录");
            }
            catch (IOException)
            {
                task.Fail("下载中断或写入失败，请检查网络和磁盘");
            }
            finally
            {
                _activeTask = null;
                _activeCancellation = null;
                if (!_stopping)
                {
                    PersistTasks();
                }
            }
        }
    }

    #endregion
}

internal readonly record struct DownloadThreadOption(int Count)
{
    public string Label => Count == 1 ? "单线程" : $"{Count} 线程";

    public override string ToString() => Label;
}
