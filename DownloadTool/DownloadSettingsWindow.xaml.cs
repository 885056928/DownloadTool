using System.Windows;
using DownloadTool.Services;
using DownloadTool.ViewModels;

namespace DownloadTool;

public partial class DownloadSettingsWindow : Window
{
    internal DownloadSettingsWindow(DownloadDestination current, bool startWithWindows, Action<DownloadDestination, bool> save)
    {
        InitializeComponent();
        DataContext = new DownloadSettingsViewModel(current, startWithWindows, save, CloseAfterSave);
    }

    private void CloseAfterSave() => DialogResult = true;
}
