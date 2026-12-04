using System.IO;
using System.Text;

namespace DownloadTool.Services;

internal sealed record DownloadRequest(
    Uri Address,
    string? RequestedFileName,
    IReadOnlyDictionary<string, string> Headers)
{
    private const string ThunderPrefix = "thunder://";
    private const string InvalidThunderLinkMessage = "迅雷链接格式无效。";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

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

    public static DownloadRequest CreateManual(string input)
    {
        string address = input.Trim();
        return address.StartsWith(ThunderPrefix, StringComparison.OrdinalIgnoreCase)
            ? CreateThunder(address)
            : Create(address);
    }

    public static DownloadRequest CreateThunder(string address)
    {
        address = address.Trim();
        if (!address.StartsWith(ThunderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(InvalidThunderLinkMessage);
        }

        string decoded;
        try
        {
            // 浏览器复制的专用链可能转义 Base64 字符，只还原外层，保留内层地址的签名参数。
            string payload = Uri.UnescapeDataString(address[ThunderPrefix.Length..]);
            decoded = StrictUtf8.GetString(Convert.FromBase64String(payload));
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            throw new ArgumentException(InvalidThunderLinkMessage, error);
        }

        if (decoded.Length <= 4 || !decoded.StartsWith("AA", StringComparison.Ordinal) ||
            !decoded.EndsWith("ZZ", StringComparison.Ordinal) || decoded.Any(char.IsControl))
        {
            throw new ArgumentException(InvalidThunderLinkMessage);
        }

        return Create(decoded[2..^2]);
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

    public static string DecodeLegacyHeaderFileName(string value)
    {
        // 部分服务器把 UTF-8 原始字节写入旧式 filename，误读为 Latin-1 后会出现 C1 控制字符。
        // 只在有该特征且能严格还原时修复，以保留正常的 Latin-1 文件名。
        if (!value.Any(character => character is >= '\u0080' and <= '\u009F') ||
            value.Any(character => character > '\u00FF'))
        {
            return value;
        }

        try
        {
            string decoded = StrictUtf8.GetString(Encoding.Latin1.GetBytes(value));
            return decoded.Any(char.IsControl) ? value : decoded;
        }
        catch (DecoderFallbackException)
        {
            return value;
        }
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
