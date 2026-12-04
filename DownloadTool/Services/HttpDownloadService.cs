using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace DownloadTool.Services;

internal readonly record struct DownloadResult(string FilePath, DownloadProgress Progress)
{
    public DownloadCategory Category => Progress.Category;
}

internal sealed class HttpDownloadService : IDisposable
{
    public HttpDownloadService(TimeSpan? readIdleTimeout = null)
    {
        _readIdleTimeout = readIdleTimeout ?? TimeSpan.FromSeconds(30);
    }

    private const long ParallelThreshold = 8L * 1024 * 1024;
    private const int SegmentRetries = 3;
    private readonly TimeSpan _readIdleTimeout;
    private readonly HttpClient _client = CreateClient(
        DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli);
    private readonly HttpClient _rangeClient = CreateClient(DecompressionMethods.None);

    public async Task<bool> CanTakeOverBrowserDownloadAsync(DownloadRequest request, CancellationToken cancellationToken)
    {
        if (request.BrowserFileSize is not > 0)
        {
            return false;
        }

        // 只读取响应头，使用不带浏览器会话的 GET 验证同一长度的可下载文件。
        using var response = await SendAsync(_rangeClient, request, cancellationToken, new RangeHeaderValue(0, 0))
            .ConfigureAwait(false);
        return MatchesBrowserFile(request, response);
    }

    public async Task<string> DownloadAsync(
        DownloadRequest request,
        string folder,
        IProgress<DownloadProgress> progress,
        CancellationToken cancellationToken)
    {
        var result = await DownloadAsync(request, new DownloadDestination(folder), progress, cancellationToken)
            .ConfigureAwait(false);
        return result.FilePath;
    }

    public async Task<DownloadResult> DownloadAsync(
        DownloadRequest request,
        DownloadDestination destination,
        IProgress<DownloadProgress> progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination.RootFolder);
        // 分段始终用原下载目录保存断点，文件类别不参与断点定位。
        var checkpoint = new DownloadCheckpoint(request, destination.RootFolder);
        using var lease = checkpoint.Acquire();
        using var probe = await SendAsync(_rangeClient, request, cancellationToken, new RangeHeaderValue(0, 0))
            .ConfigureAwait(false);
        if (probe.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed
            or HttpStatusCode.PreconditionFailed or HttpStatusCode.RequestedRangeNotSatisfiable or HttpStatusCode.NotImplemented))
        {
            probe.EnsureSuccessStatusCode();
        }

        if (probe.StatusCode == HttpStatusCode.PartialContent &&
            probe.Content.Headers.ContentRange is { Length: > 1 } range &&
            IsRange(probe, 0, 0, range.Length.Value) &&
            StrongValidator(probe) is { } validator)
        {
            VerifyBrowserFile(request, probe);
            var (fileName, category) = GetFileDetails(request, probe);
            long length = range.Length.Value;
            Uri resource = probe.RequestMessage?.RequestUri ?? request.Address;
            probe.Dispose();
            try
            {
                return await DownloadRangesAsync(request, destination, fileName, category, length, resource, validator, checkpoint,
                    progress, cancellationToken).ConfigureAwait(false);
            }
            catch (RangeRejectedException)
            {
                // 服务器忽略条件范围或文件已变化。丢弃旧段，重新读取完整响应。
                checkpoint.Discard();
                progress.Report(new DownloadProgress(fileName, 0, null, false, 0, category, []));
            }
        }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (probe.StatusCode == HttpStatusCode.OK && UsesIdentityEncoding(probe))
            {
                // 不支持 Range 时，直接消费探测返回的完整内容，避免重复请求。
                return await DownloadSingleAsync(request, destination, probe, checkpoint, progress, cancellationToken)
                    .ConfigureAwait(false);
            }
            probe.Dispose();
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var response = await SendAsync(_client, request, cancellationToken).ConfigureAwait(false);
        return await DownloadSingleAsync(request, destination, response, checkpoint, progress, cancellationToken)
            .ConfigureAwait(false);
    }

    public void DiscardPartial(DownloadRequest request, string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        var checkpoint = new DownloadCheckpoint(request, folder);
        using var lease = checkpoint.Acquire();
        checkpoint.Discard();
    }

    private async Task<DownloadResult> DownloadSingleAsync(DownloadRequest request, DownloadDestination destination,
        HttpResponseMessage response,
        DownloadCheckpoint checkpoint, IProgress<DownloadProgress> progress, CancellationToken cancellationToken)
    {
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.PartialContent || !UsesIdentityEncoding(response))
        {
            throw new IOException("服务器未返回可直接保存的完整文件。");
        }
        VerifyBrowserFile(request, response);

        // 收到可用的完整响应后再放弃旧断点，避免认证或网络故障擦除仍可恢复的分段。
        cancellationToken.ThrowIfCancellationRequested();
        checkpoint.Discard();
        var (name, category) = GetFileDetails(request, response);
        long? total = response.Content.Headers.ContentLength;
        var meter = new DownloadMeter(name, category, total, canResume: false, progress);

        // 先写同目录临时文件，确认完整后再改名，避免把未完成的文件当成下载结果。
        string stagingFolder = category == DownloadCategory.Other ? destination.RootFolder : destination.GetFolder(category);
        Directory.CreateDirectory(stagingFolder);
        string temporaryPath = TemporaryPath(stagingFolder);
        try
        {
            await using (var target = OpenTarget(temporaryPath, FileMode.CreateNew))
            {
                await CopyContentAsync(response, target, total, meter, cancellationToken).ConfigureAwait(false);
            }

            if (category == DownloadCategory.Other)
            {
                category = await DownloadFileClassifier.FromFileHeaderAsync(temporaryPath, cancellationToken).ConfigureAwait(false);
            }
            string targetFolder = destination.GetFolder(category);
            string path = await SaveStagedFileAsync(temporaryPath, targetFolder, name, cancellationToken).ConfigureAwait(false);
            return new DownloadResult(path, meter.Complete(Path.GetFileName(path), category));
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private async Task<DownloadResult> DownloadRangesAsync(DownloadRequest request, DownloadDestination destination, string name,
        DownloadCategory category,
        long length, Uri resource, RangeConditionHeaderValue validator, DownloadCheckpoint checkpoint,
        IProgress<DownloadProgress> progress, CancellationToken cancellationToken)
    {
        // 网盘入口可能为每次请求分配不同的 CDN。跨站分段直接使用本次探测确认的地址，只保留客户端标识。
        var rangeRequest = SameOrigin(request.Address, resource) ? request : request with
        {
            Address = resource,
            Headers = request.Headers.Where(header => header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(header => header.Key, header => header.Value)
        };
        int count = length >= ParallelThreshold ? DownloadDestination.NormalizeThreadCount(destination.ThreadCount) : 1;
        var segments = checkpoint.Prepare(length, resource, validator.ToString(), count);
        var savedSegments = segments.Select(segment => new DownloadSegmentProgress(segment.Written, segment.Length)).ToArray();
        var meter = new DownloadMeter(name, category, length, canResume: true, progress, savedSegments);
        using var workers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task all = Task.WhenAll(segments.Select((segment, index) => DownloadSegmentAsync(segment, index)));
        try
        {
            await all.ConfigureAwait(false);
        }
        catch
        {
            if (all.Exception?.InnerExceptions.OfType<RangeRejectedException>().FirstOrDefault() is { } rejected)
            {
                throw new RangeRejectedException(rejected);
            }
            meter.ReportCurrent();
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        // 网络传输结束后立即显示所有分段完成，合并文件仍可能耗时或被暂停。
        meter.ReportCurrent();

        if (category == DownloadCategory.Other)
        {
            category = await DownloadFileClassifier.FromFileHeaderAsync(segments[0].Path, cancellationToken).ConfigureAwait(false);
        }
        string folder = destination.GetFolder(category);
        Directory.CreateDirectory(folder);
        string temporaryPath = TemporaryPath(folder);
        try
        {
            await using (var target = OpenTarget(temporaryPath, FileMode.CreateNew))
            {
                // 分段按原文件的字节顺序合并。合并期间取消时，各段仍可用于下次继续。
                foreach (var segment in segments)
                {
                    if (segment.Written != segment.Length)
                    {
                        throw new IOException("分段文件长度与清单不一致。");
                    }
                    await using var source = OpenSource(segment.Path);
                    await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            string path = MoveToAvailableName(temporaryPath, folder, name);
            checkpoint.CleanUpAfterSave();
            return new DownloadResult(path, meter.Complete(Path.GetFileName(path), category));
        }
        finally
        {
            File.Delete(temporaryPath);
        }

        async Task DownloadSegmentAsync(DownloadSegment segment, int index)
        {
            try
            {
                for (int attempt = 0; ; attempt++)
                {
                    long written = segment.Written;
                    if (written == segment.Length)
                    {
                        return;
                    }

                    try
                    {
                        await DownloadSegmentAttemptAsync(segment, index, written).ConfigureAwait(false);
                        return;
                    }
                    catch (HttpIOException error) when (error.HttpRequestError == HttpRequestError.ResponseEnded &&
                        attempt < SegmentRetries && !workers.IsCancellationRequested)
                    {
                        // 写入流已释放，下次从实际文件长度继续，既保留已收数据也不重复计入进度。
                        continue;
                    }
                }
            }
            catch
            {
                // 某一段失败后停止其余各段，等所有文件句柄释放再处理暂停或回退。
                await workers.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        async Task DownloadSegmentAttemptAsync(DownloadSegment segment, int index, long written)
        {
            long remaining = segment.Length - written;
            long from = segment.Start + written;
            long to = segment.Start + segment.Length - 1;
            using var response = await SendAsync(_rangeClient, rangeRequest, workers.Token,
                new RangeHeaderValue(from, to), validator).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                throw new RangeRejectedException();
            }
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri != resource ||
                !IsRange(response, from, to, length) || !MatchesValidator(response, validator) ||
                (response.Content.Headers.ContentLength is long actual && actual != remaining))
            {
                throw new RangeRejectedException();
            }

            await using var target = OpenTarget(segment.Path, FileMode.Append);
            if (target.Length != written)
            {
                throw new IOException("分段文件在下载过程中发生变化。");
            }
            await CopyContentAsync(response, target, remaining, meter, workers.Token, index).ConfigureAwait(false);
        }
    }

    private async Task CopyContentAsync(HttpResponseMessage response, Stream target, long? expectedLength,
        DownloadMeter meter, CancellationToken cancellationToken, int segmentIndex = 0)
    {
        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        byte[] buffer = new byte[64 * 1024];
        long received = 0;
        int length;
        while ((length = await ReadWithTimeoutAsync(source, buffer, readCancellation, cancellationToken)
            .ConfigureAwait(false)) > 0)
        {
            if (expectedLength.HasValue && length > expectedLength.Value - received)
            {
                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    throw new RangeRejectedException();
                }
                throw new IOException("收到的字节数超过服务器声明的长度。");
            }

            // 写入一段已收到的数据后才更新进度，暂停时文件长度就是下次请求的偏移。
            await target.WriteAsync(buffer.AsMemory(0, length), CancellationToken.None).ConfigureAwait(false);
            received += length;
            meter.Add(length, segmentIndex);
        }

        if (expectedLength.HasValue && received != expectedLength.Value)
        {
            throw new IOException("收到的字节数与服务器声明的长度不一致。");
        }
    }

    private async ValueTask<int> ReadWithTimeoutAsync(
        Stream source,
        Memory<byte> buffer,
        CancellationTokenSource readCancellation,
        CancellationToken cancellationToken)
    {
        // 仅限制等待下一批数据的时间，正常传输的大文件不会因下载总用时而中止。
        readCancellation.CancelAfter(_readIdleTimeout);
        try
        {
            return await source.ReadAsync(buffer, readCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("服务器长时间未发送下载数据。", error);
        }
        finally
        {
            readCancellation.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, DownloadRequest request,
        CancellationToken cancellationToken, RangeHeaderValue? range = null, RangeConditionHeaderValue? validator = null)
    {
        const int maxRedirects = 10;
        Uri address = request.Address;
        bool sendSiteHeaders = true;
        for (int redirect = 0; redirect <= maxRedirects; redirect++)
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, address);
            foreach (var header in request.Headers)
            {
                if (sendSiteHeaders || header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    message.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            if (range is not null)
            {
                // 文件偏移以原始字节为单位，禁止把压缩传输的字节混入分段。
                message.Headers.AcceptEncoding.ParseAdd("identity");
                message.Headers.Range = range;
                message.Headers.IfRange = validator;
            }
            HttpResponseMessage response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
            {
                return response;
            }

            using (response)
            {
                if (response.Headers.Location is not Uri location || !Uri.TryCreate(address, location, out var next) ||
                    next.Scheme is not ("http" or "https") || next.UserInfo.Length != 0 ||
                    (address.Scheme == "https" && next.Scheme == "http"))
                {
                    throw new HttpRequestException("服务器返回了无法使用的下载重定向。");
                }

                // 跨站跳转时保留客户端标识，避免把原网站的 Cookie 等请求头转发给新地址。
                sendSiteHeaders &= SameOrigin(address, next);
                address = next;
            }
        }

        throw new HttpRequestException("下载链接重定向次数过多。");
    }

    private static bool SameOrigin(Uri first, Uri second) =>
        first.Scheme == second.Scheme && first.Host == second.Host && first.Port == second.Port;

    private static bool IsRange(HttpResponseMessage response, long start, long end, long total)
    {
        var range = response.Content.Headers.ContentRange;
        return response.StatusCode == HttpStatusCode.PartialContent && UsesIdentityEncoding(response) &&
            range is not null && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
            range.From == start && range.To == end && range.Length == total;
    }

    private static bool UsesIdentityEncoding(HttpResponseMessage response) =>
        response.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase));

    private static bool MatchesBrowserFile(DownloadRequest request, HttpResponseMessage response)
    {
        if (request.BrowserFileSize is not long size || !UsesIdentityEncoding(response) ||
            response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is "text/html" or "application/xhtml+xml")
        {
            return false;
        }

        return (response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength == size) ||
            IsRange(response, 0, 0, size);
    }

    private static void VerifyBrowserFile(DownloadRequest request, HttpResponseMessage response)
    {
        if (request.BrowserFileSize.HasValue && !MatchesBrowserFile(request, response))
        {
            throw new IOException("服务器文件在浏览器交接后发生变化。");
        }
    }

    private static RangeConditionHeaderValue? StrongValidator(HttpResponseMessage response)
    {
        if (response.Headers.ETag is { } tag)
        {
            return tag.IsWeak ? null : new RangeConditionHeaderValue(tag);
        }

        // HTTP 规范要求没有 ETag 时，只使用足够早于响应 Date 的修改时间作为强验证器。
        var lastModified = response.Content.Headers.LastModified;
        return lastModified is { } modified && response.Headers.Date is { } date && date - modified >= TimeSpan.FromMinutes(1)
            ? new RangeConditionHeaderValue(modified)
            : null;
    }

    private static bool MatchesValidator(HttpResponseMessage response, RangeConditionHeaderValue validator)
    {
        // 206 响应在 If-Range 成功时可以省略验证头。服务器若仍返回该头，必须与探测值相同。
        if (validator.EntityTag is { } tag)
        {
            return response.Headers.ETag is null || tag.Equals(response.Headers.ETag);
        }
        return response.Content.Headers.LastModified is null || response.Content.Headers.LastModified == validator.Date;
    }

    private static (string Name, DownloadCategory Category) GetFileDetails(DownloadRequest request, HttpResponseMessage response)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        string? providedName = request.RequestedFileName ?? disposition?.FileNameStar;
        if (providedName is null && disposition?.FileName is { } legacyName)
        {
            providedName = DownloadRequest.DecodeLegacyHeaderFileName(legacyName.Trim('"'));
        }
        string name = DownloadRequest.SafeFileName(providedName ??
            DownloadRequest.FileNameFromUrl(response.RequestMessage?.RequestUri ?? request.Address));
        return (name, DownloadFileClassifier.FromMetadata(name, response.Content.Headers.ContentType?.MediaType,
            hasProvidedName: providedName is not null));
    }

    private static string TemporaryPath(string folder) => Path.Combine(folder, $".download-{Guid.NewGuid():N}.part");

    private static FileStream OpenTarget(string path, FileMode mode) => new(path, mode, FileAccess.Write, FileShare.None,
        64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static FileStream OpenSource(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<string> SaveStagedFileAsync(string stagedPath, string folder, string name,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string stagingFolder = Path.GetDirectoryName(stagedPath)!;
        if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingFolder)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), StringComparison.OrdinalIgnoreCase))
        {
            return MoveToAvailableName(stagedPath, folder, name);
        }

        // 文件头识别后才确定目标目录。跨目录时先复制到目标目录的临时文件，再以最终名称提交。
        Directory.CreateDirectory(folder);
        string temporaryPath = TemporaryPath(folder);
        try
        {
            await using (var source = OpenSource(stagedPath))
            await using (var target = OpenTarget(temporaryPath, FileMode.CreateNew))
            {
                await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return MoveToAvailableName(temporaryPath, folder, name);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static HttpClient CreateClient(DecompressionMethods decompression) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = decompression,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private static string MoveToAvailableName(string temporaryPath, string folder, string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        for (int number = 0; ; number++)
        {
            string fileName = number == 0 ? name : $"{stem} ({number}){extension}";
            string path = Path.Combine(folder, fileName);
            try
            {
                File.Move(temporaryPath, path);
                return path;
            }
            catch (IOException) when (File.Exists(path) || Directory.Exists(path))
            {
                // 目标可能刚被其他程序创建，直接尝试下一个文件名。
            }
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _rangeClient.Dispose();
    }

    private sealed class RangeRejectedException(Exception? inner = null) : IOException("服务器未按指定范围返回文件。", inner);
}
