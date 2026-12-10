using System.IO;
using System.Text.Json;

namespace DownloadTool.Services;

internal sealed record DownloadDestination(
    string RootFolder,
    bool SeparateCategories = false,
    IReadOnlyDictionary<DownloadCategory, string>? CategoryFolders = null,
    int ThreadCount = DownloadDestination.DefaultThreadCount,
    bool ShutdownAfterDownloads = false)
{
    public const int DefaultThreadCount = 4;

    public bool SilentStartup { get; init; }

    public static IReadOnlyList<int> SupportedThreadCounts { get; } = [1, 4, 8, 16];

    public static string DefaultRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public static int NormalizeThreadCount(int count) =>
        SupportedThreadCounts.Contains(count) ? count : DefaultThreadCount;

    public string GetFolder(DownloadCategory category)
    {
        if (!SeparateCategories)
        {
            return RootFolder;
        }

        return CategoryFolders is not null && CategoryFolders.TryGetValue(category, out string? path)
            ? path
            : Path.Combine(RootFolder, DownloadFileClassifier.GetLabel(category));
    }
}

internal sealed class DownloadSettingsStore(string path)
{
    public DownloadDestination Load()
    {
        try
        {
            using var stream = File.OpenRead(path);
            var settings = JsonSerializer.Deserialize<DownloadDestination>(stream);
            if (settings is null || !IsAbsoluteFolder(settings.RootFolder) ||
                settings.CategoryFolders?.Any(pair => !Enum.IsDefined(pair.Key) || !IsAbsoluteFolder(pair.Value)) == true)
            {
                throw new InvalidDataException("下载保存目录设置无效。");
            }
            return settings with { ThreadCount = DownloadDestination.NormalizeThreadCount(settings.ThreadCount) };
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new DownloadDestination(DownloadDestination.DefaultRoot);
        }
    }

    public void Save(DownloadDestination settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            // 先写完整设置再替换旧文件，保存失败时继续使用上一次成功的配置。
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static bool IsAbsoluteFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
        {
            return false;
        }

        try
        {
            _ = Path.GetFullPath(folder);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}
