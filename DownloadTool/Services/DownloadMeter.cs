using System.Diagnostics;

namespace DownloadTool.Services;

internal readonly record struct DownloadSegmentProgress(long BytesReceived, long TotalBytes);

internal readonly record struct DownloadProgress(
    string FileName, long BytesReceived, long? TotalBytes,
    bool CanResume, double BytesPerSecond, DownloadCategory Category, IReadOnlyList<DownloadSegmentProgress> Segments)
{
    public int SegmentCount => Math.Max(1, Segments.Count);
}

internal sealed class DownloadMeter
{
    public DownloadMeter(string fileName, DownloadCategory category, long? totalBytes, bool canResume,
        IProgress<DownloadProgress> progress, DownloadSegmentProgress[]? segments = null)
    {
        _fileName = fileName;
        _category = category;
        _totalBytes = totalBytes;
        _segments = segments ?? [];
        _canResume = canResume;
        _progress = progress;
        _written = _segments.Sum(segment => segment.BytesReceived);
        _sampleBytes = _written;
        Report(0);
    }

    private readonly string _fileName;
    private readonly DownloadCategory _category;
    private readonly long? _totalBytes;
    private readonly DownloadSegmentProgress[] _segments;
    private readonly bool _canResume;
    private readonly IProgress<DownloadProgress> _progress;
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private readonly object _gate = new();
    private long _written;
    private long _sampleBytes;
    private long _sampleTime;
    private long _lastReport;
    private double _speed;

    public void Add(int bytes, int segmentIndex)
    {
        // 各分段只能增加各自实际写入的字节，汇报时合并并节制 UI 更新频率。
        lock (_gate)
        {
            _written += bytes;
            if (_segments.Length != 0)
            {
                var segment = _segments[segmentIndex];
                _segments[segmentIndex] = segment with { BytesReceived = segment.BytesReceived + bytes };
            }
            long now = _watch.ElapsedMilliseconds;
            if (now - _sampleTime >= 1000)
            {
                _speed = (_written - _sampleBytes) * 1000.0 / (now - _sampleTime);
                _sampleBytes = _written;
                _sampleTime = now;
            }

            if (_lastReport == 0 || now - _lastReport >= 125)
            {
                _lastReport = Math.Max(1, now);
                Report(_speed);
            }
        }
    }

    public void ReportCurrent() => Report(0);

    public DownloadProgress Complete(string fileName, DownloadCategory category)
    {
        var snapshot = Capture(fileName, category, _totalBytes ?? _written, 0);
        _progress.Report(snapshot);
        return snapshot;
    }

    private void Report(double speed) =>
        _progress.Report(Capture(_fileName, _category, _totalBytes, speed));

    private DownloadProgress Capture(string fileName, DownloadCategory category, long? totalBytes, double speed)
    {
        // WPF 异步接收快照，后续分段写入不能改变已经排入 UI 队列的字节数。
        return new DownloadProgress(fileName, _written, totalBytes, _canResume, speed, category, _segments.ToArray());
    }
}
