using DownloadTool.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class DownloadCategoryTests
{
    public static async Task RunAsync()
    {
        string workspace = Directory.CreateTempSubdirectory("DownloadTool-categories-").FullName;
        string folder = Path.Combine(workspace, "下载");
        string videoFolder = Path.Combine(workspace, "自定义视频目录");
        var destinations = new DownloadDestination(folder, true, new Dictionary<DownloadCategory, string>
        {
            [DownloadCategory.Videos] = videoFolder
        });
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var origin = builder.Build();
        byte[] image = [0xff, 0xd8, 0xff, 0xe0, 0x01, 0xff, 0xd9];
        byte[] archive = [0x50, 0x4b, 0x03, 0x04, 0x00];
        origin.MapGet("/disposition", () => Results.File("测试文件"u8.ToArray(), fileDownloadName: "说明书.DOCX"));
        origin.MapGet("/track", () => Results.File(new byte[] { 1, 2, 3 }, "audio/mpeg"));
        origin.MapGet("/image", () => Results.File(image, "application/octet-stream"));
        origin.MapGet("/archive", () => Results.File(archive, "application/octet-stream"));
        origin.MapGet("/package.apk", () => Results.File(archive, "application/zip"));
        origin.MapGet("/unknown", () => Results.File(new byte[] { 1, 2, 3 }, "application/octet-stream"));
        origin.MapGet("/manifest.json", () => Results.File(new byte[] { 1, 2, 3 }, "video/mp4"));
        origin.MapGet("/film", () => Results.File(new byte[8 * 1024 * 1024], "video/mp4", "影片.mp4",
            entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue("\"film-1\""), enableRangeProcessing: true));
        await origin.StartAsync();
        string address = origin.Urls.Single();
        using var downloader = new HttpDownloadService();

        try
        {
            await CheckAsync("/disposition", DownloadCategory.Documents, Path.Combine(folder, "文档"), "说明书.DOCX");
            await CheckAsync("/track", DownloadCategory.Audio, Path.Combine(folder, "音频"), "track");
            await CheckAsync("/image", DownloadCategory.Images, Path.Combine(folder, "图片"), "image");
            await CheckAsync("/archive", DownloadCategory.Archives, Path.Combine(folder, "压缩包"), "archive");
            await CheckAsync("/package.apk", DownloadCategory.Installers, Path.Combine(folder, "安装包"), "package.apk");
            await CheckAsync("/unknown", DownloadCategory.Other, Path.Combine(folder, "其他"), "unknown");
            await CheckAsync("/manifest.json", DownloadCategory.Videos, videoFolder, "manifest.json");
            await CheckAsync("/film", DownloadCategory.Videos, videoFolder, "影片.mp4");
            Require(File.ReadAllBytes(Path.Combine(folder, "图片", "image")).SequenceEqual(image),
                "文件头识别和归档不能改变原文件字节");
            Console.WriteLine("PASS 扩展名、响应类型、文件头识别与分类目录");

            var shared = destinations with { SeparateCategories = false };
            var sharedProgress = new List<DownloadProgress>();
            var result = await downloader.DownloadAsync(DownloadRequest.Create(address + "/film"), shared,
                new ProgressRecorder(sharedProgress.Add), default);
            Require(result.Category == DownloadCategory.Videos && result.FilePath == Path.Combine(folder, "影片.mp4") &&
                sharedProgress[^1].SegmentCount == 4,
                "统一目录仍识别类别且直接保存");
            Console.WriteLine("PASS 分类模式和统一目录模式均支持四段下载");

            string settingsPath = Path.Combine(workspace, "settings.json");
            var store = new DownloadSettingsStore(settingsPath);
            Require(store.Load().ThreadCount == 4, "首次启动使用四线程");
            File.WriteAllText(settingsPath, System.Text.Json.JsonSerializer.Serialize(new { RootFolder = folder }));
            Require(store.Load().ThreadCount == 4, "旧设置缺少线程数时使用四线程");

            store.Save(destinations with { ThreadCount = 16 });
            var selected = store.Load();
            Require(selected.ThreadCount == 16 && selected.GetFolder(DownloadCategory.Videos) == videoFolder,
                "重启后同时保留线程数和分类路径");
            store.Save(selected with { ThreadCount = 3 });
            var normalized = store.Load();
            Require(normalized.ThreadCount == 4 && normalized.GetFolder(DownloadCategory.Videos) == videoFolder,
                "无效线程数使用默认值并保留其他设置");
            Console.WriteLine("PASS 线程数默认值、旧配置兼容和重启恢复");

            store.Save(destinations);
            var loaded = store.Load();
            Require(loaded.RootFolder == folder && loaded.SeparateCategories &&
                loaded.GetFolder(DownloadCategory.Videos) == videoFolder &&
                loaded.GetFolder(DownloadCategory.Audio) == Path.Combine(folder, "音频"),
                "重启后保留模式和自定义分类目录");
            store.Save(loaded with { SeparateCategories = false });
            loaded = store.Load();
            Require(loaded.GetFolder(DownloadCategory.Videos) == folder &&
                (loaded with { SeparateCategories = true }).GetFolder(DownloadCategory.Videos) == videoFolder,
                "切换到统一目录后保留用户选择的类别路径");
            Console.WriteLine("PASS 保存与重载分类设置");

            store.Save(loaded with { RootFolder = folder + "\0" });
            try
            {
                store.Load();
                throw new InvalidOperationException("包含空字符的路径应在加载时拒绝");
            }
            catch (InvalidDataException)
            {
                Console.WriteLine("PASS 损坏的保存路径配置在启动时被拒绝");
            }
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }

        async Task CheckAsync(string endpoint, DownloadCategory category, string target, string name)
        {
            var progress = new List<DownloadProgress>();
            var result = await downloader.DownloadAsync(DownloadRequest.Create(address + endpoint), destinations,
                new ProgressRecorder(progress.Add), default);
            Require(result.Category == category && result.FilePath == Path.Combine(target, name) &&
                File.Exists(result.FilePath), $"正确识别并保存 {endpoint}");
            Require(progress[^1].Category == category, $"任务进度报告 {endpoint} 的最终分类");
            if (endpoint == "/film")
            {
                Require(progress[^1].SegmentCount == 4, "分类目录中的视频使用四段下载");
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
