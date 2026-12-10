using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;
using DownloadTool.Services;
using DownloadTool.ViewModels;

namespace DownloadTool;

public partial class App : Application
{
    public App() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DownloadTool"))
    {
    }

    internal App(string appDataFolder)
    {
        _appDataFolder = appDataFolder;
    }

    private readonly string _appDataFolder;

    private readonly HttpDownloadService _downloader = new();
    private MainWindowViewModel? _viewModel;
    private AriaRpcServer? _rpcServer;
    private StartupTrayIcon? _trayIcon;
    private Mutex? _instanceMutex;
    private bool _ownsInstance;
    private Task _rpcStart = Task.CompletedTask;
    private bool _closing;
    private bool _readyToClose;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 同一 Windows 用户的任务队列只能有一个写入者，避免多个窗口各自覆盖任务列表。
        using var identity = WindowsIdentity.GetCurrent();
        _instanceMutex = new Mutex(false, $@"Global\DownloadTool.{identity.User?.Value ?? identity.Name}");
        try
        {
            _ownsInstance = _instanceMutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            _ownsInstance = true;
        }
        if (!_ownsInstance)
        {
            MessageBox.Show("下载工具已经运行，可从任务栏或系统托盘打开。", "下载工具");
            Shutdown();
            return;
        }

        var settings = new DownloadSettingsStore(Path.Combine(_appDataFolder, "download-settings.json"));
        var tasks = new DownloadTaskStore(Path.Combine(_appDataFolder, "download-tasks.dat"));
        var model = new MainWindowViewModel(_downloader, settings, tasks);
        _viewModel = model;
        var window = new MainWindow { DataContext = model };
        MainWindow = window;
        window.Closing += OnMainWindowClosing;
        if (model.SilentStartup)
        {
            _trayIcon = CreateStartupTrayIcon(window);
        }

        if (_trayIcon is null)
        {
            window.Show();
        }
        else
        {
            model.PropertyChanged += OnShutdownStatusChanged;
        }

        _rpcStart = StartRpcAsync(model);
    }

    private StartupTrayIcon? CreateStartupTrayIcon(Window window)
    {
        try
        {
            using Stream resource = GetResourceStream(new Uri("/DownloadTool;component/Assets/DownloadTool.ico", UriKind.Relative)).Stream;
            return new StartupTrayIcon(resource, ShowMainWindow, window.Close);
        }
        catch (Exception error) when (error is IOException or ArgumentException or Win32Exception)
        {
            // 托盘无法创建时直接显示主窗口，避免程序在后台没有可用入口。
            System.Diagnostics.Trace.TraceWarning("无法创建静默启动托盘图标。");
            return null;
        }
    }

    private void ShowMainWindow()
    {
        if (_closing)
        {
            return;
        }

        MainWindow.Show();
        if (MainWindow.WindowState == WindowState.Minimized)
        {
            MainWindow.WindowState = WindowState.Normal;
        }
        MainWindow.Activate();
    }

    private void OnShutdownStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 静默启动后也要让用户看到关机倒计时并能取消。
        if (e.PropertyName == nameof(MainWindowViewModel.IsShutdownPending) &&
            _viewModel?.IsShutdownPending == true && !MainWindow.IsVisible)
        {
            ShowMainWindow();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_trayIcon is not null)
        {
            _viewModel!.PropertyChanged -= OnShutdownStatusChanged;
            _trayIcon.Dispose();
        }

        if (_ownsInstance)
        {
            _instanceMutex!.ReleaseMutex();
        }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private async Task StartRpcAsync(MainWindowViewModel viewModel)
    {
        string secret;
        try
        {
            secret = ReadOrCreateRpcSecret();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            viewModel.SetRpcUnavailable("RPC 密钥读写失败");
            return;
        }

        var server = new AriaRpcServer(secret,
            (request, cancellationToken) =>
                Dispatcher.InvokeAsync(() => viewModel.Enqueue(request), DispatcherPriority.Normal, cancellationToken).Task,
            _downloader.CanTakeOverBrowserDownloadAsync);
        try
        {
            await server.StartAsync(AriaRpcServer.DefaultPort);
            _rpcServer = server;
            viewModel.SetRpcReady(secret);
        }
        catch (Exception error) when (error is IOException or SocketException)
        {
            viewModel.SetRpcUnavailable($"RPC 无法监听端口 {AriaRpcServer.DefaultPort}");
        }
    }

    private string ReadOrCreateRpcSecret()
    {
        Directory.CreateDirectory(_appDataFolder);
        string path = Path.Combine(_appDataFolder, "rpc-secret.txt");
        if (File.Exists(path))
        {
            string secret = File.ReadAllText(path).Trim();
            if (secret.Length != 64 || !secret.All(Uri.IsHexDigit))
            {
                throw new IOException("RPC 密钥文件内容无效。");
            }
            return secret;
        }

        // 复用每个 Windows 用户的随机密钥，避免每次启动都重新配置 FerryLink。
        string newSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream);
        writer.Write(newSecret);
        return newSecret;
    }

    private async void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_readyToClose)
        {
            return;
        }

        e.Cancel = true;
        if (_closing)
        {
            return;
        }
        _closing = true;

        // 等待下载流释放和临时文件清理，避免同步阻塞 WPF 调度线程。
        await Dispatcher.Yield();
        try
        {
            await _viewModel!.StopAsync();
            await _rpcStart;
            if (_rpcServer is not null)
            {
                await _rpcServer.DisposeAsync();
            }
        }
        finally
        {
            _downloader.Dispose();
            _readyToClose = true;
            MainWindow.Close();
        }
    }
}
