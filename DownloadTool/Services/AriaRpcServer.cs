using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DownloadTool.Services;

internal sealed class AriaRpcServer(
    string secret,
    Func<DownloadRequest, CancellationToken, Task<string>> enqueue,
    Func<DownloadRequest, CancellationToken, Task<bool>>? canTakeOverBrowserDownload = null) : IAsyncDisposable
{
    public const int DefaultPort = 16880;

    private static readonly HashSet<string> ForwardedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "User-Agent", "Cookie", "Referer", "Origin", "Authorization"
    };

    private readonly byte[] _expectedToken = Encoding.UTF8.GetBytes("token:" + secret);
    private WebApplication? _app;

    public string Address { get; private set; } = $"http://127.0.0.1:{DefaultPort}";

    public async Task StartAsync(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        // RPC 请求携带网盘会话和临时直链，关闭 Web 主机请求日志。
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = 128 * 1024;
        });

        var app = builder.Build();
        app.MapPost("/jsonrpc", HandleAsync).RequireHost("127.0.0.1:*", "localhost:*");
        try
        {
            await app.StartAsync().ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        _app = app;
        Address = app.Urls.Single();
    }

    private async Task<IResult> HandleAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Error(null, -32700, "JSON 请求格式错误。");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("id", out JsonElement id) ||
                id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String or JsonValueKind.Null) ||
                ReadString(root, "jsonrpc") != "2.0" ||
                ReadString(root, "method") is not string method)
            {
                return Error(null, -32600, "RPC 请求无效。");
            }

            id = id.Clone();
            if (!root.TryGetProperty("params", out JsonElement parameters) ||
                parameters.ValueKind != JsonValueKind.Array || parameters.GetArrayLength() == 0 ||
                parameters[0].ValueKind != JsonValueKind.String ||
                !CryptographicOperations.FixedTimeEquals(
                    _expectedToken, Encoding.UTF8.GetBytes(parameters[0].GetString()!)))
            {
                return Error(id, 1, "RPC 密钥不正确。");
            }

            if (method == "aria2.getVersion")
            {
                // FerryLink 使用 result.version 判断本机服务是否可用。
                string[] features = canTakeOverBrowserDownload is null ? ["HTTPS"] : ["HTTPS", "BrowserAutoHandoff"];
                return Success(id, new { version = "1.1.5-downloadtool", enabledFeatures = features });
            }

            if (method == "downloadtool.addBrowserDownload" && canTakeOverBrowserDownload is not null)
            {
                return await HandleBrowserDownloadAsync(id, parameters, cancellationToken).ConfigureAwait(false);
            }

            if (method is not ("aria2.addUri" or "downloadtool.addThunderDownload"))
            {
                return Error(id, -32601, "此 RPC 方法不可用。");
            }

            DownloadRequest download;
            try
            {
                // 网页专用链接没有浏览器下载编号或文件大小，交给客户端复用手动入口的解析规则。
                download = method == "aria2.addUri" ? ParseDownload(parameters) : ParseThunderDownload(parameters);
            }
            catch (ArgumentException exception)
            {
                return Error(id, -32602, exception.Message);
            }

            try
            {
                return Success(id, await enqueue(download, CancellationToken.None).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                return Error(id, -32603, "下载工具正在退出。");
            }
        }
    }

    private async Task<IResult> HandleBrowserDownloadAsync(JsonElement id, JsonElement parameters, CancellationToken cancellationToken)
    {
        if (parameters.GetArrayLength() != 3 || parameters[1].ValueKind != JsonValueKind.String ||
            parameters[2].ValueKind != JsonValueKind.Number || !parameters[2].TryGetInt64(out long size) || size <= 0)
        {
            return Error(id, -32602, "自动接管需要链接和已知的文件大小。");
        }

        // 交接检查时间有上限，客户端无法及时接收时让浏览器尽快继续原下载。
        using var handoff = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handoff.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var request = DownloadRequest.Create(parameters[1].GetString()!) with { BrowserFileSize = size };
            if (!await canTakeOverBrowserDownload!(request, handoff.Token).ConfigureAwait(false))
            {
                return Error(id, -32001, "客户端无法独立下载该文件，请继续在浏览器下载。");
            }

            handoff.Token.ThrowIfCancellationRequested();
            return Success(id, await enqueue(request, handoff.Token).ConfigureAwait(false));
        }
        catch (ArgumentException exception)
        {
            return Error(id, -32602, exception.Message);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            return Error(id, -32001, "客户端未能接管，请继续在浏览器下载。");
        }
    }

    private static DownloadRequest ParseThunderDownload(JsonElement parameters)
    {
        if (parameters.GetArrayLength() != 2 || parameters[1].ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException("迅雷接管需要一条迅雷链接。");
        }

        return DownloadRequest.CreateThunder(parameters[1].GetString()!);
    }

    private static DownloadRequest ParseDownload(JsonElement parameters)
    {
        if (parameters.GetArrayLength() is < 2 or > 3 ||
            parameters[1].ValueKind != JsonValueKind.Array || parameters[1].GetArrayLength() != 1 ||
            parameters[1][0].ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException("每个下载任务需要一个 HTTP 或 HTTPS 链接。");
        }

        string url = parameters[1][0].GetString()!;
        if (parameters.GetArrayLength() == 2)
        {
            return DownloadRequest.Create(url);
        }

        var options = parameters[2];
        if (options.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("下载选项必须是对象。");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (options.TryGetProperty("header", out JsonElement customHeaders) &&
            customHeaders.ValueKind == JsonValueKind.Array)
        {
            foreach (var header in customHeaders.EnumerateArray())
            {
                string? line = header.ValueKind == JsonValueKind.String ? header.GetString() : null;
                int separator = line?.IndexOf(':') ?? -1;
                if (line is not null && separator > 0)
                {
                    SetHeader(headers, line[..separator].Trim(), line[(separator + 1)..]);
                }
            }
        }

        SetHeader(headers, "User-Agent", ReadString(options, "user-agent"));
        SetHeader(headers, "Referer", ReadString(options, "referer"));
        // 保存目录由桌面程序选择，FerryLink 只提供文件名和下载请求头。
        return DownloadRequest.Create(url, ReadString(options, "out"), headers);
    }

    private static void SetHeader(Dictionary<string, string> headers, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && ForwardedHeaders.Contains(name) && !value.Any(char.IsControl))
        {
            headers[name] = value.Trim();
        }
    }

    private static string? ReadString(JsonElement parent, string name)
    {
        return parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static IResult Success(JsonElement id, object result) =>
        Results.Json(new { jsonrpc = "2.0", id, result });

    private static IResult Error(JsonElement? id, int code, string message) =>
        Results.Json(new { jsonrpc = "2.0", id, error = new { code, message } });

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
