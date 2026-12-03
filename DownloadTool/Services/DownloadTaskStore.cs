using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace DownloadTool.Services;

internal sealed record DownloadTaskSnapshot(
    string Id, DownloadRequest? Request, DownloadDestination Destination, string FileName,
    DownloadCategory Category, string? SavedPath, bool? CanResume, string? Failure);

internal sealed class DownloadTaskStore(string path)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { IgnoreReadOnlyProperties = true };

    public IReadOnlyList<DownloadTaskSnapshot> Load()
    {
        byte[] protectedData;
        try
        {
            protectedData = File.ReadAllBytes(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }

        byte[] data = ProtectedData.Unprotect(protectedData, null, DataProtectionScope.CurrentUser);
        try
        {
            var tasks = JsonSerializer.Deserialize<DownloadTaskSnapshot[]>(data, JsonOptions)
                ?? throw new InvalidDataException("下载任务记录无效。");
            if (tasks.Any(task => task is null || string.IsNullOrEmpty(task.Id) ||
                task.Destination?.RootFolder is not { } folder || !Path.IsPathFullyQualified(folder) ||
                string.IsNullOrEmpty(task.FileName) ||
                (task.SavedPath is null ? task.Request?.Address is null : !Path.IsPathFullyQualified(task.SavedPath))))
            {
                throw new InvalidDataException("下载任务记录不完整。");
            }
            return tasks;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    public void Save(IEnumerable<DownloadTaskSnapshot> tasks)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".new";
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(tasks, JsonOptions);
        try
        {
            // 下载地址和会话头可能带有登录凭据，使用 Windows 用户级加密后再写入磁盘。
            File.WriteAllBytes(temporary, ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            File.Delete(temporary);
        }
    }
}
