using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using DownloadTool.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class RangeDownloadTests
{
    public static async Task RunAsync(string folder)
    {
        const int length = 8 * 1024 * 1024 + 3;
        const string firstVersion = "\"test-1\"";
        const string secondVersion = "\"test-2\"";
        var first = new byte[length];
        var second = new byte[length];
        new Random(55).NextBytes(first);
        new Random(91).NextBytes(second);
        var connections = new ConcurrentQueue<long>();
        var resumedRequests = new ConcurrentQueue<(long Start, long Count, string IfRange)>();
        var fourConnections = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var threadRequests = new ConcurrentDictionary<int, ConcurrentQueue<long>>();
        var threadBarriers = new ConcurrentDictionary<int, TaskCompletionSource>();
        bool resume = false;
        bool replace = false;
        bool temporarilyReject = false;
        bool fallbackReported = false;
        bool fallbackReportedBeforeRequest = false;
        int cdnDisconnects = 0;
        var cdnOffsets = new ConcurrentQueue<long>();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        server.MapGet("/range", async (HttpContext context) =>
        {
            if (context.Request.Headers.Cookie != "session=range-test" ||
                context.Request.Headers.UserAgent != "FerryLink-range-test")
            {
                context.Response.StatusCode = 403;
                return;
            }

            bool continuing = Volatile.Read(ref resume);
            await ServeAsync(context, first, firstVersion, hold: !continuing, (start, count) =>
            {
                if (continuing)
                {
                    resumedRequests.Enqueue((start, count, context.Request.Headers.IfRange.ToString()));
                }
                else
                {
                    connections.Enqueue(start);
                    if (connections.Count == 4)
                    {
                        fourConnections.TrySetResult();
                    }
                }
            });
        });
        server.MapGet("/changed", async (HttpContext context) =>
        {
            if (Volatile.Read(ref temporarilyReject))
            {
                context.Response.StatusCode = 403;
                return;
            }
            bool changed = Volatile.Read(ref replace);
            await ServeAsync(context, changed ? second : first, changed ? secondVersion : firstVersion,
                hold: !changed, onRange: null);
        });
        server.MapGet("/ignores-range-after-probe", async (HttpContext context) =>
        {
            if (context.Request.Headers.Range == "bytes=0-0")
            {
                await ServeAsync(context, first, firstVersion, hold: false, onRange: null);
                return;
            }
            if (!context.Request.Headers.ContainsKey("Range"))
            {
                fallbackReportedBeforeRequest = Volatile.Read(ref fallbackReported);
            }
            await context.Response.Body.WriteAsync(second, context.RequestAborted);
        });
        server.MapGet("/rejects-range", async (HttpContext context) =>
        {
            if (context.Request.Headers.ContainsKey("Range"))
            {
                context.Response.StatusCode = 412;
                return;
            }
            await context.Response.Body.WriteAsync(second, context.RequestAborted);
        });
        server.MapGet("/overlong-range", async (HttpContext context) =>
        {
            string range = context.Request.Headers.Range.ToString();
            if (range == "bytes=0-0")
            {
                await ServeAsync(context, first, firstVersion, hold: false, onRange: null);
                return;
            }
            if (range.Length == 0)
            {
                await context.Response.Body.WriteAsync(second, context.RequestAborted);
                return;
            }

            var requested = RangeHeaderValue.Parse(range).Ranges.Single();
            int start = (int)requested.From!.Value;
            int end = (int)requested.To!.Value;
            context.Response.StatusCode = 206;
            context.Response.Headers.ContentRange = $"bytes {start}-{end}/{first.Length}";
            await context.Response.Body.WriteAsync(first.AsMemory(start, end - start + 1), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await context.Response.Body.WriteAsync(new byte[] { 1 }, context.RequestAborted);
        });
        server.MapGet("/changing-target", (HttpRequest request) => Results.Redirect(
            request.Headers.Range.ToString().StartsWith("bytes=0-", StringComparison.Ordinal) ? "/first" : "/second"));
        server.MapGet("/first", (HttpContext context) => ServeAsync(context, first, firstVersion, hold: false, onRange: null));
        server.MapGet("/second", (HttpContext context) => ServeAsync(context, second, firstVersion, hold: false, onRange: null));
        server.MapGet("/cdn-router", (HttpRequest request) =>
        {
            // 用不同主机名模拟网盘在探测和各段请求之间重新选择 CDN 节点。
            string name = request.Headers.Range == "bytes=0-0" ? "cdn-probed" : "second";
            return Results.Redirect($"http://localhost:{request.Host.Port}/{name}");
        });
        server.MapGet("/cdn-probed", async (HttpContext context) =>
        {
            if (context.Request.Headers.ContainsKey("Cookie") || context.Request.Headers.ContainsKey("Authorization") ||
                context.Request.Headers.UserAgent != "FerryLink-range-test")
            {
                context.Response.StatusCode = 400;
                return;
            }
            var range = RangeHeaderValue.Parse(context.Request.Headers.Range.ToString()).Ranges.Single();
            if (range.From == 0 && range.To > 0 && Interlocked.Increment(ref cdnDisconnects) == 1)
            {
                context.Response.StatusCode = 206;
                context.Response.Headers.ETag = firstVersion;
                context.Response.Headers.ContentRange = $"bytes 0-{range.To}/{first.Length}";
                context.Response.ContentLength = range.To + 1;
                await context.Response.Body.WriteAsync(first.AsMemory(0, 65536), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                return;
            }
            await ServeAsync(context, first, firstVersion, hold: false, (start, _) => cdnOffsets.Enqueue(start));
        });
        server.MapGet("/threads/{count:int}", async (HttpContext context, int count) =>
        {
            if (context.Request.Headers.Range.ToString() is { Length: > 0 } header && header != "bytes=0-0")
            {
                long start = RangeHeaderValue.Parse(header).Ranges.Single().From!.Value;
                var starts = threadRequests.GetOrAdd(count, _ => new ConcurrentQueue<long>());
                var barrier = threadBarriers.GetOrAdd(count,
                    _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                starts.Enqueue(start);
                if (starts.Count == count)
                {
                    barrier.TrySetResult();
                }
                await barrier.Task.WaitAsync(context.RequestAborted);
            }
            await ServeAsync(context, first, firstVersion, hold: false, onRange: null);
        });
        await server.StartAsync();
        string address = server.Urls.Single();
        var headers = new Dictionary<string, string>
        {
            ["Cookie"] = "session=range-test",
            ["User-Agent"] = "FerryLink-range-test"
        };
        var request = DownloadRequest.Create(address + "/range?signature=local-only", "分段.bin", headers);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using (var downloader = new HttpDownloadService())
        {
            await PauseAfterFirstBytesAsync(downloader, request, folder, fourConnections.Task, guard.Token);
        }

        Require(connections.Distinct().Count() == 4, "大文件发起了四个独立且重叠进行的分段请求");
        Require(!File.Exists(Path.Combine(folder, "分段.bin")), "暂停时目标文件尚未完成");
        Volatile.Write(ref resume, true);
        using var reopened = new HttpDownloadService();
        var progress = new List<DownloadProgress>();
        var resumed = await reopened.DownloadAsync(request, new DownloadDestination(folder, ThreadCount: 16),
            new ProgressRecorder(progress.Add), guard.Token);
        string file = resumed.FilePath;
        Require(progress[0].BytesReceived > 0 && progress[0].TotalBytes == length, "新实例从磁盘断点恢复进度");
        Require(resumedRequests.Sum(range => range.Count) + progress[0].BytesReceived == length,
            "继续下载只请求缺失的字节");
        Require(resumedRequests.All(range => range.IfRange == firstVersion), "请求使用断点对应的 If-Range");
        Require(File.ReadAllBytes(file).SequenceEqual(first), "各段按原顺序合并后的字节完整");
        Require(!Directory.EnumerateFiles(folder, ".download-*").Any(), "完成下载后清理分段和断点文件");
        Console.WriteLine("PASS 四段并发、会话头、跨实例续传、换档后保留原分段");

        Require(progress[0].Segments.Count == 4 &&
            progress[0].Segments.Sum(segment => segment.BytesReceived) == progress[0].BytesReceived &&
            progress[0].Segments.Any(segment => segment.BytesReceived < segment.TotalBytes),
            "续传时展示四段各自的断点，后续更新不改写旧进度");
        Require(progress.All(snapshot => snapshot.Segments.Sum(segment => segment.BytesReceived) == snapshot.BytesReceived &&
                snapshot.Segments.Sum(segment => segment.TotalBytes) == length) &&
            progress.SkipLast(1).Any(snapshot => snapshot.BytesReceived == length) &&
            progress[^1].Segments.All(segment => segment.BytesReceived == segment.TotalBytes),
            "分段进度始终等于总进度，并在合并前报告所有分段达到目标长度");
        Console.WriteLine("PASS 四段实时进度快照与续传展示数据");

        Volatile.Write(ref resume, false);
        resumedRequests.Clear();
        await BatchDownloadTests.RunRestartAsync(request, DownloadRequest.Create(address + "/second"), first, second,
            () => Volatile.Write(ref resume, true), () => resumedRequests.Sum(range => range.Count));

        var changing = DownloadRequest.Create(address + "/changed", "更新.bin");
        await PauseAfterFirstBytesAsync(reopened, changing, folder, Task.CompletedTask, guard.Token);
        string[] savedParts = Directory.GetFiles(folder, ".download-*.part");
        Volatile.Write(ref temporarilyReject, true);
        try
        {
            await reopened.DownloadAsync(changing, folder, new ProgressRecorder(_ => { }), guard.Token);
            throw new InvalidOperationException("暂时被拒绝的下载应报告失败");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden)
        {
            Require(savedParts.Length > 0 && savedParts.All(File.Exists), "服务器暂时拒绝访问时保留断点");
        }
        Volatile.Write(ref temporarilyReject, false);
        Volatile.Write(ref replace, true);
        var changeProgress = new List<DownloadProgress>();
        string changedFile = await reopened.DownloadAsync(changing, folder, new ProgressRecorder(changeProgress.Add), guard.Token);
        Require(changeProgress[0].BytesReceived == 0 && File.ReadAllBytes(changedFile).SequenceEqual(second),
            "同长度文件更新 ETag 后不复用旧内容");
        Console.WriteLine("PASS 临时拒绝时保留分段，版本变化时重新下载");

        var fallback = DownloadRequest.Create(address + "/ignores-range-after-probe", "回退.bin");
        var fallbackProgress = new List<DownloadProgress>();
        string fallbackFile = await reopened.DownloadAsync(fallback, folder, new ProgressRecorder(snapshot =>
        {
            fallbackProgress.Add(snapshot);
            if (!snapshot.CanResume)
            {
                Volatile.Write(ref fallbackReported, true);
            }
        }), guard.Token);
        Require(File.ReadAllBytes(fallbackFile).SequenceEqual(second) &&
            !Directory.EnumerateFiles(folder, ".download-*").Any(), "范围失效时回退单连接并清理旧分段");
        Require(fallbackReportedBeforeRequest && fallbackProgress[0].SegmentCount == 4 && fallbackProgress[^1].SegmentCount == 1 &&
            fallbackProgress[^1].Segments.Count == 0, "回退后不再显示并行分段");
        Console.WriteLine("PASS 分段请求返回完整响应时回退单连接");

        var probeRejected = DownloadRequest.Create(address + "/rejects-range", "拒绝探测.bin");
        string normalFile = await reopened.DownloadAsync(probeRejected, folder, new ProgressRecorder(_ => { }), guard.Token);
        Require(File.ReadAllBytes(normalFile).SequenceEqual(second), "范围探测被服务器拒绝时仍能尝试正常下载");
        Console.WriteLine("PASS 仅拒绝范围请求的端点");

        var overlong = DownloadRequest.Create(address + "/overlong-range", "超长分段.bin");
        string repairedFile = await reopened.DownloadAsync(overlong, folder, new ProgressRecorder(_ => { }), guard.Token);
        Require(File.ReadAllBytes(repairedFile).SequenceEqual(second) &&
            !Directory.EnumerateFiles(folder, ".download-*").Any(), "超出字节范围的响应不得留下可恢复的分段");
        Console.WriteLine("PASS 拒绝超出范围的分段响应");

        var redirected = DownloadRequest.Create(address + "/changing-target", "重定向.bin");
        string redirectedFile = await reopened.DownloadAsync(redirected, folder, new ProgressRecorder(_ => { }), guard.Token);
        Require(File.ReadAllBytes(redirectedFile).SequenceEqual(second),
            "不同重定向资源即使 ETag 相同也不能混合拼接");
        Console.WriteLine("PASS 分段重定向目标变化时回退");

        var cdnRequest = DownloadRequest.Create(address + "/cdn-router", "固定-CDN.bin", headers);
        var cdnProgress = new List<DownloadProgress>();
        string cdnFile = await reopened.DownloadAsync(cdnRequest, folder, new ProgressRecorder(cdnProgress.Add), guard.Token);
        Require(File.ReadAllBytes(cdnFile).SequenceEqual(first) && cdnProgress[^1].SegmentCount == 4 && cdnOffsets.Contains(65536),
            "各段应从同一个经过探测的 CDN 下载，中断后从已写入偏移继续，且不传站点凭据");
        Console.WriteLine("PASS 使用同一跨站 CDN，分段提前断开后重新请求缺失字节且不转发来源站 Cookie");

        foreach (int count in new[] { 1, 4, 8, 16 })
        {
            var threaded = DownloadRequest.Create(address + $"/threads/{count}", $"线程-{count}.bin");
            if (count == 1)
            {
                var emptyCheckpoint = new DownloadCheckpoint(threaded, folder);
                using var lease = emptyCheckpoint.Acquire();
                emptyCheckpoint.Prepare(length, threaded.Address, firstVersion, 16);
            }
            var result = await reopened.DownloadAsync(threaded, new DownloadDestination(folder, ThreadCount: count),
                new ProgressRecorder(_ => { }), guard.Token);
            Require(threadRequests.TryGetValue(count, out var starts) && starts.Distinct().Count() == count &&
                result.Progress.SegmentCount == count && File.ReadAllBytes(result.FilePath).SequenceEqual(first),
                $"配置 {count} 线程时并发请求对应范围并完整保存");
        }
        Require(!Directory.EnumerateFiles(folder, ".download-*").Any(), "16 段完成后所有断点均被清理");
        Console.WriteLine("PASS 1、4、8、16 线程实际范围请求和分段合并");
    }

    private static async Task PauseAfterFirstBytesAsync(HttpDownloadService downloader, DownloadRequest request,
        string folder, Task connectionsReady, CancellationToken token)
    {
        using var pause = CancellationTokenSource.CreateLinkedTokenSource(token);
        var bytesReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> download = downloader.DownloadAsync(request, folder, new ProgressRecorder(value =>
        {
            if (value.BytesReceived > 0)
            {
                bytesReady.TrySetResult();
            }
        }), pause.Token);
        await Task.WhenAll(connectionsReady, bytesReady.Task).WaitAsync(token);
        await pause.CancelAsync();
        try
        {
            await download;
            throw new InvalidOperationException("已暂停的下载应结束本次传输");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
        }
    }

    private static async Task ServeAsync(HttpContext context, byte[] bytes, string version, bool hold,
        Action<long, long>? onRange)
    {
        string range = context.Request.Headers.Range.ToString();
        context.Response.Headers.ETag = version;
        if (range.Length == 0)
        {
            context.Response.ContentLength = bytes.LongLength;
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
            return;
        }

        var requested = RangeHeaderValue.Parse(range).Ranges.Single();
        int start = checked((int)requested.From!.Value);
        int end = checked((int)requested.To!.Value);
        int count = end - start + 1;
        context.Response.StatusCode = 206;
        context.Response.ContentLength = count;
        context.Response.Headers.ContentRange = $"bytes {start}-{end}/{bytes.Length}";
        if (count > 1)
        {
            onRange?.Invoke(start, count);
        }
        bool blockBody = hold && count > 1;
        await context.Response.Body.WriteAsync(bytes.AsMemory(start, blockBody ? 65536 : count), context.RequestAborted);
        if (blockBody)
        {
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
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
