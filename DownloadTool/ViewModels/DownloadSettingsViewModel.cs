using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Input;
using DownloadTool.Services;
using Microsoft.Win32;

namespace DownloadTool.ViewModels;

internal sealed class DownloadSettingsViewModel : ObservableObject
{
    public DownloadSettingsViewModel(DownloadDestination current, bool startWithWindows,
        Action<DownloadDestination, bool> save, Action close)
    {
        _current = current;
        _save = save;
        _close = close;
        RootFolder = current.RootFolder;
        _startWithWindows = startWithWindows;
        _silentStartup = current.SilentStartup;
        _shutdownAfterDownloads = current.ShutdownAfterDownloads;
        _separateCategories = current.SeparateCategories;
        Categories = Enum.GetValues<DownloadCategory>()
            .Select(category => new CategoryFolderViewModel(category, current))
            .ToArray();
        SaveCommand = new RelayCommand(ExecuteSave);
    }

    private readonly DownloadDestination _current;
    private readonly Action<DownloadDestination, bool> _save;
    private readonly Action _close;
    private bool _separateCategories;
    private bool _startWithWindows;
    private bool _silentStartup;
    private bool _shutdownAfterDownloads;
    private string _errorMessage = "";

    #region 属性

    public string RootFolder { get; }
    public IReadOnlyList<CategoryFolderViewModel> Categories { get; }
    public string ErrorMessage => _errorMessage;

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set => SetProperty(ref _startWithWindows, value);
    }

    public bool SilentStartup
    {
        get => _silentStartup;
        set => SetProperty(ref _silentStartup, value);
    }

    public bool ShutdownAfterDownloads
    {
        get => _shutdownAfterDownloads;
        set => SetProperty(ref _shutdownAfterDownloads, value);
    }

    public bool SeparateCategories
    {
        get => _separateCategories;
        set => SetProperty(ref _separateCategories, value);
    }

    #endregion

    #region 命令

    public ICommand SaveCommand { get; }

    #endregion

    #region 方法

    private void ExecuteSave()
    {
        var folders = Categories.Where(item => item.CustomFolder is not null)
            .ToDictionary(item => item.Category, item => item.CustomFolder!);
        try
        {
            _save(_current with
            {
                SeparateCategories = SeparateCategories,
                CategoryFolders = folders,
                SilentStartup = SilentStartup,
                ShutdownAfterDownloads = ShutdownAfterDownloads
            }, StartWithWindows);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            SetProperty(ref _errorMessage, $"无法保存设置。{error.Message}", nameof(ErrorMessage));
            return;
        }
        _close();
    }

    #endregion
}

internal sealed class CategoryFolderViewModel : ObservableObject
{
    public CategoryFolderViewModel(DownloadCategory category, DownloadDestination destination)
    {
        Category = category;
        Label = DownloadFileClassifier.GetLabel(category);
        _defaultFolder = Path.Combine(destination.RootFolder, Label);
        _customFolder = destination.CategoryFolders?.GetValueOrDefault(category);
        ChooseFolderCommand = new RelayCommand(ExecuteChooseFolder);
        ResetFolderCommand = new RelayCommand(ExecuteResetFolder, HasCustomFolder);
    }

    private readonly string _defaultFolder;
    private string? _customFolder;

    #region 属性

    public DownloadCategory Category { get; }
    public string Label { get; }
    public string Folder => CustomFolder ?? _defaultFolder;
    public string? CustomFolder => _customFolder;

    #endregion

    #region 命令

    public ICommand ChooseFolderCommand { get; }
    public ICommand ResetFolderCommand { get; }

    #endregion

    #region 方法

    private void ExecuteChooseFolder()
    {
        if (DownloadFolderPicker.Choose(Folder, $"选择{Label}保存目录") is { } selected)
        {
            SetFolder(selected);
        }
    }

    private void ExecuteResetFolder() => SetFolder(null);

    private bool HasCustomFolder() => CustomFolder is not null;

    private void SetFolder(string? path)
    {
        if (SetProperty(ref _customFolder, path, nameof(CustomFolder)))
        {
            NotifyPropertyChanged(nameof(Folder));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    #endregion
}

internal static class DownloadFolderPicker
{
    public static string? Choose(string currentFolder, string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (Directory.Exists(currentFolder))
        {
            dialog.InitialDirectory = currentFolder;
        }

        Window? owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive);
        bool? confirmed = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        return confirmed == true ? dialog.FolderName : null;
    }
}
