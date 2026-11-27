using System.Windows;
using DownloadTool.Services;
using DownloadTool.ViewModels;

namespace DownloadTool;

public partial class DownloadSettingsWindow : Window
{
    internal DownloadSettingsWindow(DownloadDestination current, Action<DownloadDestination> save)
    {
        InitializeComponent();
        DataContext = new DownloadSettingsViewModel(current, save, CloseAfterSave);
    }

    private void CloseAfterSave() => DialogResult = true;
}
