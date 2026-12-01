using System.IO;

namespace DownloadTool.Services;

internal sealed record DownloadRequest(
    Uri Address,
    string? RequestedFileName,
    IReadOnlyDictionary<string, string> Headers)
{
    public long? BrowserFileSize { get; init; }

    public string DisplayName => SafeFileName(RequestedFileName ?? FileNameFromUrl(Address));

    public static DownloadRequest Create(
        string address,
        string? fileName = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        return new DownloadRequest(ParseAddress(address), string.IsNullOrWhiteSpace(fileName) ? null : fileName,
            headers ?? new Dictionary<string, string>());
    }

    public static Uri ParseAddress(string address)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out Uri? uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length != 0)
        {
            throw new ArgumentException("请输入有效的 HTTP 或 HTTPS 下载链接。");
        }

        return uri;
    }

    public static string FileNameFromUrl(Uri address)
    {
        return Uri.UnescapeDataString(address.Segments.LastOrDefault()?.Trim('/') ?? "");
    }

    public static string SafeFileName(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string name = new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray())
            .Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(name))
        {
            return "download";
        }

        // 保留同名编号和扩展名的空间，并防止 Windows 将名称解释为设备。
        string stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3])))
        {
            name = "_" + name;
        }

        const int maxLength = 160;
        if (name.Length <= maxLength)
        {
            return name;
        }

        string extension = Path.GetExtension(name);
        if (extension.Length > 24)
        {
            extension = "";
        }

        int length = maxLength - extension.Length;
        if (char.IsHighSurrogate(name[length - 1]))
        {
            length--;
        }
        return name[..length].TrimEnd(' ', '.') + extension;
    }
}
