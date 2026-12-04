using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DownloadTool.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

const string token = "test-rpc-secret";
byte[] content = Encoding.UTF8.GetBytes("用于验证下载落盘的本地文件。");
string folder = Directory.CreateTempSubdirectory("DownloadTool-tests-").FullName;
var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.WebHost.ConfigureKestrel(options =>
    options.ResponseHeaderEncodingSelector = name =>
        name.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase) ? Encoding.Latin1 : null);
await using var origin = builder.Build();
origin.MapGet("/manual", () => Results.File(content, fileDownloadName: "手动下载.txt"));
origin.MapGet("/legacy-filename/{kind}", async (HttpContext context, string kind) =>
{
    // 模拟百度网盘旧式 filename 参数直接发送 UTF-8 字节，也覆盖正常 Latin-1 和标准扩展参数。
    string legacyName = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes("漂流，奇幻之旅.mp4"));
    context.Response.Headers.ContentDisposition = kind switch
    {
        "latin1" => "attachment; filename=\"café.txt\"",
        "extended" => $"attachment; filename=\"{legacyName}\"; filename*=UTF-8''%E6%A0%87%E5%87%86.mp4",
        _ => $"attachment; filename=\"{legacyName}\""
    };
    await context.Response.Body.WriteAsync(content, context.RequestAborted);
});
origin.MapGet("/quark", (HttpRequest request) =>
    request.Headers.Cookie == "session=local-test" &&
    request.Headers.UserAgent == "FerryLink-test" &&
    request.Headers.Referer == "https://pan.quark.cn/"
        ? Results.File(content)
        : Results.StatusCode(412));
origin.MapGet("/blocked", () => Results.StatusCode(403));
origin.MapGet("/browser-file", () => Results.File(content, "application/octet-stream", "浏览器下载.txt"));
origin.MapGet("/browser-login", () => Results.Content(Encoding.UTF8.GetString(content), "text/html", Encoding.UTF8));
origin.MapGet("/encoded", async (HttpContext context) =>
{
    context.Response.Headers.ContentEncoding = "gzip";
    await using var encoded = new GZipStream(context.Response.Body, CompressionMode.Compress, leaveOpen: true);
    await encoded.WriteAsync(content);
});
origin.MapGet("/stream", async (HttpContext context) =>
{
    await context.Response.Body.WriteAsync(content, context.RequestAborted);
    await context.Response.Body.FlushAsync(context.RequestAborted);
    await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
});
await origin.StartAsync();
string baseUrl = origin.Urls.Single();
using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
using var downloader = new HttpDownloadService();
var received = new Queue<DownloadRequest>();
await using var rpc = new AriaRpcServer(token, (request, _) =>
{
    received.Enqueue(request);
    return Task.FromResult("0123456789abcdef");
}, downloader.CanTakeOverBrowserDownloadAsync);
await rpc.StartAsync(0);
string rpcUrl = rpc.Address + "/jsonrpc";

try
{
    var progress = new List<DownloadProgress>();
    var manual = DownloadRequest.Create(baseUrl + "/manual");
    string file = await downloader.DownloadAsync(manual, folder, new ProgressRecorder(progress.Add), default);
    Require(Path.GetFileName(file) == "手动下载.txt", "采用响应中的文件名");
    Require(File.ReadAllBytes(file).SequenceEqual(content), "手动添加的文件完整落盘");
    Require(progress[^1].BytesReceived == content.Length && progress[^1].TotalBytes == content.Length,
        "记录实际已下载和文件总字节数");
    string duplicate = await downloader.DownloadAsync(manual, folder, new ProgressRecorder(_ => { }), default);
    Require(file != duplicate && File.ReadAllBytes(file).SequenceEqual(content), "同名任务不会覆盖已有文件");
    Console.WriteLine("PASS 手动下载、文件名、进度和同名保护");

    foreach (var (kind, expectedName) in new[]
    {
        ("utf8", "漂流，奇幻之旅.mp4"),
        ("latin1", "café.txt"),
        ("extended", "标准.mp4")
    })
    {
        var request = DownloadRequest.Create(baseUrl + "/legacy-filename/" + kind);
        string saved = await downloader.DownloadAsync(request, folder, new ProgressRecorder(_ => { }), default);
        Require(Path.GetFileName(saved) == expectedName && File.ReadAllBytes(saved).SequenceEqual(content),
            $"响应文件名和内容应完整保留（{kind}）");
        File.Delete(saved);
    }
    Console.WriteLine("PASS 修复旧式中文文件名，保留标准及 Latin-1 文件名");

    using var version = await CallAsync(new
    {
        jsonrpc = "2.0", id = 41, method = "aria2.getVersion", @params = new[] { $"token:{token}" }
    });
    Require(version.RootElement.GetProperty("id").GetInt32() == 41 &&
        !string.IsNullOrWhiteSpace(version.RootElement.GetProperty("result").GetProperty("version").GetString()),
        "FerryLink 测试连接获得对应 ID 和版本");
    var options = new Dictionary<string, object>
    {
        ["dir"] = folder + ".unexpected",
        ["out"] = "视频.mp4",
        ["header"] = new[] { "User-Agent: FerryLink-test", "Cookie: session=local-test" },
        ["user-agent"] = "FerryLink-test",
        ["referer"] = "https://pan.quark.cn/"
    };
    using var response = await CallAsync(new
    {
        jsonrpc = "2.0", id = "push", method = "aria2.addUri",
        @params = new object[] { $"token:{token}", new[] { baseUrl + "/quark" }, options }
    });
    Require(response.RootElement.GetProperty("id").GetString() == "push" &&
        response.RootElement.GetProperty("result").GetString() == "0123456789abcdef", "返回 FerryLink 可识别的任务 ID");
    var remote = received.Dequeue();
    string video = await downloader.DownloadAsync(remote, folder, new ProgressRecorder(_ => { }), default);
    Require(Path.GetFileName(video) == "视频.mp4" && File.ReadAllBytes(video).SequenceEqual(content),
        "夸克形状的任务保留文件名及请求头并在选定目录内落盘");
    Require(!Directory.Exists(folder + ".unexpected"), "RPC 不得改变下载保存目录");
    Console.WriteLine("PASS JSON-RPC 连接测试、夸克任务请求头和落盘");

    using var rejected = await CallAsync(new
    {
        jsonrpc = "2.0", id = 42, method = "aria2.addUri",
        @params = new object[] { "token:wrong", new[] { baseUrl + "/quark" }, options }
    });
    Require(rejected.RootElement.TryGetProperty("error", out _) && received.Count == 0, "错误密钥不得添加任务");
    using var invalid = await CallAsync(new
    {
        jsonrpc = "2.0", id = 43, method = "aria2.addUri",
        @params = new object[] { $"token:{token}", new[] { "file:///C:/Windows/win.ini" }, options }
    });
    Require(invalid.RootElement.GetProperty("error").GetProperty("code").GetInt32() == -32602 && received.Count == 0,
        "拒绝非 HTTP(S) 任务");
    Console.WriteLine("PASS RPC 密钥和链接校验");

    using var handedOff = await CallAsync(new
    {
        jsonrpc = "2.0", id = 44, method = "downloadtool.addBrowserDownload",
        @params = new object[] { $"token:{token}", baseUrl + "/browser-file", content.Length }
    });
    Require(handedOff.RootElement.GetProperty("result").GetString() == "0123456789abcdef" && received.Count == 1,
        "能够独立访问文件且大小匹配时才接管浏览器任务");
    var browserFile = await downloader.DownloadAsync(received.Dequeue(), folder, new ProgressRecorder(_ => { }), default);
    Require(Path.GetFileName(browserFile) == "浏览器下载.txt" && File.ReadAllBytes(browserFile).SequenceEqual(content),
        "自动接管保留服务器文件名并完整落盘");
    File.Delete(browserFile);

    foreach (var (path, length) in new[] { ("/blocked", content.Length), ("/browser-login", content.Length),
        ("/browser-file", content.Length + 1) })
    {
        using var unsupported = await CallAsync(new
        {
            jsonrpc = "2.0", id = 45, method = "downloadtool.addBrowserDownload",
            @params = new object[] { $"token:{token}", baseUrl + path, length }
        });
        Require(unsupported.RootElement.TryGetProperty("error", out _) && received.Count == 0,
            "无权限、登录页和大小不匹配的文件必须留给浏览器");
    }
    Console.WriteLine("PASS 浏览器自动接管、文件落盘和拒绝不匹配的响应");

    string thunder = "thunder://" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"AA{baseUrl}/browser-fileZZ"));
    using var thunderHandoff = await CallAsync(new
    {
        jsonrpc = "2.0", id = 46, method = "downloadtool.addThunderDownload",
        @params = new[] { $"token:{token}", thunder }
    });
    Require(thunderHandoff.RootElement.TryGetProperty("result", out var thunderResult) &&
        thunderResult.GetString() == "0123456789abcdef" && received.Count == 1,
        "浏览器应能发送原始迅雷链接并获得入队确认");
    string thunderFile = await downloader.DownloadAsync(received.Dequeue(), folder, new ProgressRecorder(_ => { }), default);
    Require(File.ReadAllBytes(thunderFile).SequenceEqual(content), "迅雷接管任务应解析并完整落盘");
    File.Delete(thunderFile);
    foreach (string invalidThunder in new[] { "thunder://invalid!", baseUrl + "/browser-file",
        "thunder://" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("AAfile:///tmp/fileZZ")) })
    {
        using var rejectedThunder = await CallAsync(new
        {
            jsonrpc = "2.0", id = 47, method = "downloadtool.addThunderDownload",
            @params = new[] { $"token:{token}", invalidThunder }
        });
        Require(rejectedThunder.RootElement.GetProperty("error").GetProperty("code").GetInt32() == -32602 &&
            received.Count == 0, "迅雷接管应拒绝格式错误和非 HTTP(S) 的专用链接");
    }
    Console.WriteLine("PASS 浏览器迅雷链接的 RPC 入队、完整落盘和格式校验");

    var blocked = DownloadRequest.Create(baseUrl + "/blocked", "blocked.txt");
    try
    {
        await downloader.DownloadAsync(blocked, folder, new ProgressRecorder(_ => { }), default);
        throw new InvalidOperationException("HTTP 403 不应成功");
    }
    catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden)
    {
        Require(!File.Exists(Path.Combine(folder, "blocked.txt")), "HTTP 错误不会产生目标文件");
    }
    using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var streaming = DownloadRequest.Create(baseUrl + "/stream", "未完成.txt");
    var streamed = new TaskCompletionSource<DownloadProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<string> pending = downloader.DownloadAsync(streaming, folder, new ProgressRecorder(value =>
    {
        if (value.BytesReceived > 0)
        {
            streamed.TrySetResult(value);
        }
    }), cancel.Token);
    var first = await streamed.Task.WaitAsync(cancel.Token);
    Require(first.TotalBytes == null, "长度未知时也能报告已下载字节数");
    await cancel.CancelAsync();
    try
    {
        await pending;
        throw new InvalidOperationException("取消后不应报告成功");
    }
    catch (OperationCanceledException)
    {
        Require(Directory.EnumerateFiles(folder).Count() == 3, "取消后不会留下目标文件或部分下载文件");
    }
    Console.WriteLine("PASS HTTP 失败、未知长度进度和取消清理");

    using var idleLimit = new HttpDownloadService(readIdleTimeout: TimeSpan.FromMilliseconds(500));
    using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        await idleLimit.DownloadAsync(streaming, folder, new ProgressRecorder(_ => { }), watchdog.Token);
        throw new InvalidOperationException("响应体停滞后不应报告成功");
    }
    catch (TimeoutException)
    {
        Require(!watchdog.IsCancellationRequested && Directory.EnumerateFiles(folder).Count() == 3,
            "无数据超时可释放队列并清除临时文件");
    }
    Console.WriteLine("PASS 响应体超时");

    var encodedRequest = DownloadRequest.Create(baseUrl + "/encoded", "传输编码.txt");
    string decodedFile = await downloader.DownloadAsync(encodedRequest, folder, new ProgressRecorder(_ => { }), default);
    Require(File.ReadAllBytes(decodedFile).SequenceEqual(content), "HTTP 内容编码不会保存成压缩后的传输字节");
    Console.WriteLine("PASS HTTP gzip 内容解码");

    await RangeDownloadTests.RunAsync(folder);
    await DownloadCategoryTests.RunAsync();
    await BatchDownloadTests.RunAsync(baseUrl, content);
}
finally
{
    foreach (string file in Directory.EnumerateFiles(folder))
    {
        File.Delete(file);
    }
    Directory.Delete(folder);
}

async Task<JsonDocument> CallAsync(object request)
{
    using var response = await client.PostAsJsonAsync(rpcUrl, request);
    response.EnsureSuccessStatusCode();
    return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
}

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

internal sealed class ProgressRecorder(Action<DownloadProgress> record) : IProgress<DownloadProgress>
{
    public void Report(DownloadProgress value) => record(value);
}
