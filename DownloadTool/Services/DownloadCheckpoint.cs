using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DownloadTool.Services;

internal sealed class DownloadCheckpoint
{
    public DownloadCheckpoint(DownloadRequest request, string folder)
    {
        // 只持久化链接的指纹和文件校验信息，断点文件不保存网盘直链和会话头。
        string identity = request.Address.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped)
            + "\n" + request.RequestedFileName;
        _prefix = Path.Combine(folder, ".download-" + Hash(identity));
    }

    private readonly string _prefix;

    private string ManifestPath => _prefix + ".checkpoint";

    public FileStream Acquire() => new(_prefix + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
        FileShare.None, 1, FileOptions.DeleteOnClose);

    public DownloadProgress? ReadProgress(string fileName, DownloadCategory category)
    {
        var saved = ReadManifest();
        if (saved is null || saved.Length < saved.SegmentCount ||
            !DownloadDestination.SupportedThreadCounts.Contains(saved.SegmentCount))
        {
            return null;
        }

        // 用实际分段文件的长度恢复显示，继续下载时仍会重新校验源文件版本。
        var segments = CreateSegments(saved.Length, saved.SegmentCount)
            .Select(segment => new DownloadSegmentProgress(segment.Written, segment.Length)).ToArray();
        if (segments.Any(segment => segment.BytesReceived > segment.TotalBytes))
        {
            return null;
        }

        return new DownloadProgress(fileName, segments.Sum(segment => segment.BytesReceived), saved.Length,
            true, 0, category, segments);
    }

    public DownloadSegment[] Prepare(long length, Uri resource, string validator, int segmentCount)
    {
        // ETag 只在同一资源内有意义，重定向目标变化时不能把旧分段拼到新文件。
        string resourceId = Hash(resource.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped));
        var saved = ReadManifest();
        if (saved is not null && saved.Length == length && saved.ResourceId == resourceId &&
            saved.Validator == validator && saved.SegmentCount <= length &&
            DownloadDestination.SupportedThreadCounts.Contains(saved.SegmentCount))
        {
            // 换档后有数据的断点保留原边界，空断点可以直接采用新线程数。
            var checkpointSegments = CreateSegments(length, saved.SegmentCount);
            if ((saved.SegmentCount == segmentCount || checkpointSegments.Any(segment => segment.Written > 0)) &&
                checkpointSegments.All(segment => segment.Written <= segment.Length))
            {
                return checkpointSegments;
            }
        }

        Discard();
        // 只有完整写出清单后才写各段，重启后才能按相同版本和边界恢复。
        string pendingPath = _prefix + ".checkpoint.new";
        File.WriteAllText(pendingPath, JsonSerializer.Serialize(new Manifest(length, resourceId, validator, segmentCount)));
        File.Move(pendingPath, ManifestPath, overwrite: true);
        return CreateSegments(length, segmentCount);
    }

    private DownloadSegment[] CreateSegments(long length, int segmentCount)
    {
        var segments = new DownloadSegment[segmentCount];
        long start = 0;
        for (int index = 0; index < segmentCount; index++)
        {
            long size = length / segmentCount + (index < length % segmentCount ? 1 : 0);
            segments[index] = new DownloadSegment(start, size, PartPath(index));
            start += size;
        }

        return segments;
    }

    public void Discard()
    {
        File.Delete(ManifestPath);
        File.Delete(_prefix + ".checkpoint.new");
        for (int index = 0; index < DownloadDestination.SupportedThreadCounts[^1]; index++)
        {
            File.Delete(PartPath(index));
        }
    }

    public void CleanUpAfterSave()
    {
        try
        {
            Discard();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 最终文件已经保存。清理失败不能把这次下载改报为失败，也不记录文件名或直链。
            Trace.TraceWarning("下载完成，但无法清除部分断点文件。");
        }
    }

    private Manifest? ReadManifest()
    {
        try
        {
            using var stream = File.OpenRead(ManifestPath);
            return JsonSerializer.Deserialize<Manifest>(stream);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string PartPath(int index) => $"{_prefix}.{index}.part";

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record Manifest(long Length, string ResourceId, string Validator, int SegmentCount);
}

internal readonly record struct DownloadSegment(long Start, long Length, string Path)
{
    public long Written
    {
        get
        {
            var file = new FileInfo(Path);
            return file.Exists ? file.Length : 0;
        }
    }
}
