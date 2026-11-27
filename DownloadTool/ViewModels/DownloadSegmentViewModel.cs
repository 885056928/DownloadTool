using DownloadTool.Services;

namespace DownloadTool.ViewModels;

internal sealed class DownloadSegmentViewModel : ObservableObject
{
    public DownloadSegmentViewModel(int number)
    {
        _number = number;
    }

    private readonly int _number;
    private double _percentage;

    #region 属性

    public double Percentage => _percentage;
    public string Description => $"第 {_number} 段 · {Percentage:0.0}%";

    #endregion

    #region 命令

    #endregion

    #region 方法

    public void Update(DownloadSegmentProgress progress)
    {
        double percentage = progress.BytesReceived * 100.0 / progress.TotalBytes;
        if (SetProperty(ref _percentage, percentage, nameof(Percentage)))
        {
            NotifyPropertyChanged(nameof(Description));
        }
    }

    #endregion
}
