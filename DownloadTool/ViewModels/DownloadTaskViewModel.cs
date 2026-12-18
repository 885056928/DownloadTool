using System.IO;
using System.Windows.Input;
using DownloadTool.Services;

namespace DownloadTool.ViewModels;

internal enum DownloadState
{
    Queued,
    Downloading,
    Pausing,
    Paused,
    Cancelling,
    Completed,
    Cancelled,
    Failed
}

internal sealed class DownloadTaskViewModel : ObservableObject
{
    public DownloadTaskViewModel(DownloadRequest request, DownloadDestination destination)
    {
        _request = request;
        _fileName = request.DisplayName;
        _category = DownloadFileClassifier.FromMetadata(_fileName);
        Destination = destination;
    }

    public DownloadTaskViewModel(DownloadTaskSnapshot snapshot)
    {
        Id = snapshot.Id;
        Destination = snapshot.Destination;
        _request = snapshot.Request;
        _fileName = snapshot.FileName;
        _category = snapshot.Category;
        _savedPath = snapshot.SavedPath;
        if (_savedPath is not null)
        {
            _percentage = 100;
            _progressText = "100%";
            _downloadMethod = "—";
            SetState(DownloadState.Completed, File.Exists(_savedPath) ? "已保存" : "暂时找不到已保存的文件");
            return;
        }

        if (_request is null)
        {
            throw new InvalidDataException("下载任务缺少下载地址。");
        }

        _canResume = snapshot.CanResume;
        RestorePartialProgress();
        if (snapshot.Failure is { } reason)
        {
            Fail(reason);
        }
        else
        {
            Pause();
        }
    }

    private DownloadRequest? _request;
    private DownloadState _state;
    private string _fileName;
    private string _statusText = "排队中";
    private string _speedText = "0 B/s";
    private string _progressText = "—";
    private double _percentage;
    private bool _isIndeterminate;
    private string? _savedPath;
    private bool? _canResume;
    private DownloadCategory _category;
    private string _downloadMethod = "待检测";
    private IReadOnlyList<DownloadSegmentViewModel> _segments = [];

    #region 属性

    public string Id { get; } = Guid.NewGuid().ToString("N")[..16];
    public DownloadDestination Destination { get; }
    public string Folder => Destination.RootFolder;
    public DownloadState State => _state;
    public string FileName => _fileName;
    public string CategoryLabel => DownloadFileClassifier.GetLabel(_category);
    public string DownloadMethod => _downloadMethod;
    public IReadOnlyList<DownloadSegmentViewModel> Segments => _segments;
    public bool HasParallelSegments => _segments.Count > 1;
    public int SegmentColumns => Math.Min(_segments.Count, 8);
    public string StatusText => _statusText;
    public string SpeedText => _speedText;
    public string ProgressText => _progressText;
    public double Percentage => _percentage;
    public bool IsIndeterminate => _isIndeterminate;
    public string? SavedPath => _savedPath;
    public DownloadRequest Request => _request!;

    #endregion

    #region 命令

    #endregion

    #region 方法

    public DownloadTaskSnapshot Capture() => new(Id, _request, Destination, FileName, _category, SavedPath,
        _canResume, State == DownloadState.Failed ? StatusText : null);

    public bool Matches(DownloadRequest request, string folder)
    {
        return _request is not null && _request.Address == request.Address &&
            _request.RequestedFileName == request.RequestedFileName &&
            Folder.Equals(folder, StringComparison.OrdinalIgnoreCase);
    }

    public void Begin()
    {
        SetState(DownloadState.Downloading, _canResume is null ? "正在连接" : "正在重新连接");
        SetProperty(ref _isIndeterminate, _canResume is null, nameof(IsIndeterminate));
    }

    public void ReportProgress(DownloadProgress progress)
    {
        if (State is not (DownloadState.Downloading or DownloadState.Pausing))
        {
            return;
        }

        SetProperty(ref _fileName, progress.FileName, nameof(FileName));
        SetProperty(ref _category, progress.Category, nameof(CategoryLabel));
        UpdateDownloadMethod(progress);
        if (State == DownloadState.Downloading)
        {
            SetProperty(ref _isIndeterminate, !progress.TotalBytes.HasValue, nameof(IsIndeterminate));
            SetProperty(ref _speedText, $"{FormatBytes((long)progress.BytesPerSecond)}/s", nameof(SpeedText));
            string status = HasParallelSegments && progress.BytesReceived == progress.TotalBytes ? "正在合并" : "下载中";
            SetProperty(ref _statusText, status, nameof(StatusText));
        }
        UpdateProgressText(progress);
    }

    private void UpdateProgressText(DownloadProgress progress)
    {
        if (progress.TotalBytes is long total)
        {
            var percent = total == 0 ? 0 : Math.Min(progress.BytesReceived * 100.0 / total, 100);
            SetProperty(ref _percentage, percent, nameof(Percentage));
            SetProperty(ref _progressText, $"{percent:0.0}% · {FormatBytes(progress.BytesReceived)} / {FormatBytes(total)}",
                nameof(ProgressText));
        }
        else
        {
            SetProperty(ref _progressText, $"{FormatBytes(progress.BytesReceived)} 已接收", nameof(ProgressText));
        }
    }

    private void RestorePartialProgress()
    {
        try
        {
            var checkpoint = new DownloadCheckpoint(Request, Folder);
            if (checkpoint.ReadProgress(FileName, _category) is { } partial)
            {
                UpdateDownloadMethod(partial);
                UpdateProgressText(partial);
                return;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 保存目录可能暂时离线，保留任务，继续时由下载服务报告目录错误。
            System.Diagnostics.Trace.TraceWarning("无法读取下载断点。");
        }

        if (_canResume.HasValue)
        {
            _canResume = false;
        }
    }

    public void Complete(DownloadResult result)
    {
        _request = null;
        UpdateDownloadMethod(result.Progress);
        SetProperty(ref _fileName, Path.GetFileName(result.FilePath), nameof(FileName));
        SetProperty(ref _category, result.Category, nameof(CategoryLabel));
        SetProperty(ref _savedPath, result.FilePath, nameof(SavedPath));
        SetProperty(ref _percentage, 100, nameof(Percentage));
        SetProperty(ref _progressText, "100%", nameof(ProgressText));
        SetState(DownloadState.Completed, "已保存");
    }

    public void RequestPause() => SetState(DownloadState.Pausing, "正在暂停");

    public void Pause() => SetState(DownloadState.Paused, _canResume == false ? "已暂停 · 继续时从头下载" : "已暂停");

    public void Requeue(DownloadRequest request)
    {
        // 重新推送相同链接时允许带入新的会话头。
        _request = request;
        SetState(DownloadState.Queued, "排队中");
    }

    public void RequestCancellation() => SetState(DownloadState.Cancelling, "正在取消");

    public void Cancel()
    {
        _request = null;
        SetState(DownloadState.Cancelled, "已取消");
    }

    public void Fail(string reason) => SetState(DownloadState.Failed, reason);

    private void UpdateDownloadMethod(DownloadProgress progress)
    {
        _canResume = progress.CanResume;
        int visibleSegments = progress.SegmentCount > 1 ? progress.SegmentCount : 0;
        string method = visibleSegments > 0
            ? $"{visibleSegments} 段并行"
            : progress.CanResume ? "单段续传" : "单连接";
        SetProperty(ref _downloadMethod, method, nameof(DownloadMethod));
        if (_segments.Count != visibleSegments)
        {
            // 保留现有分段项，只刷新数值，避免进度更新时重建工具提示和控件。
            _segments = Enumerable.Range(1, visibleSegments)
                .Select(number => new DownloadSegmentViewModel(number))
                .ToArray();
            NotifyPropertyChanged(nameof(Segments));
            NotifyPropertyChanged(nameof(HasParallelSegments));
            NotifyPropertyChanged(nameof(SegmentColumns));
        }

        for (int index = 0; index < visibleSegments; index++)
        {
            _segments[index].Update(progress.Segments[index]);
        }
    }

    private void SetState(DownloadState state, string statusText)
    {
        SetProperty(ref _state, state, nameof(State));
        SetProperty(ref _statusText, statusText, nameof(StatusText));
        if (state != DownloadState.Downloading)
        {
            SetProperty(ref _speedText, "0 B/s", nameof(SpeedText));
            SetProperty(ref _isIndeterminate, false, nameof(IsIndeterminate));
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private static string FormatBytes(long bytes)
    {
        const double kibibyte = 1024;
        return bytes switch
        {
            >= 1L << 30 => $"{bytes / (kibibyte * kibibyte * kibibyte):0.0} GB",
            >= 1L << 20 => $"{bytes / (kibibyte * kibibyte):0.0} MB",
            >= 1L << 10 => $"{bytes / kibibyte:0.0} KB",
            _ => $"{bytes} B"
        };
    }

    #endregion
}
