using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DownloadTool.ViewModels;

namespace DownloadTool;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void OnTaskActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DownloadTaskViewModel task, Tag: ICommand command })
        {
            return;
        }

        // 行内操作只针对当前行，先同步选中项，再执行原有的单任务命令。
        TaskGrid.SelectedItems.Clear();
        TaskGrid.SetCurrentValue(DataGrid.SelectedItemProperty, task);
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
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
