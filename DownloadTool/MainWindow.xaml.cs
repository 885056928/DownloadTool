using System.Windows;
using System.Windows.Controls;
using DownloadTool.ViewModels;

namespace DownloadTool;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void OnTaskSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is DataGrid grid && grid.DataContext is MainWindowViewModel model)
        {
            // DataGrid 的 SelectedItems 是只读集合，将当前多选快照交给命令使用。
            model.UpdateTaskSelection(grid.SelectedItems.OfType<DownloadTaskViewModel>().ToArray());
        }
    }
}
