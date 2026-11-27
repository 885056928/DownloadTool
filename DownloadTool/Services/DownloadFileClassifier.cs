using System.Buffers.Binary;
using System.IO;

namespace DownloadTool.Services;

internal enum DownloadCategory
{
    Documents,
    Videos,
    Installers,
    Archives,
    Audio,
    Images,
    Other
}

internal static class DownloadFileClassifier
{
    public static string GetLabel(DownloadCategory category) => category switch
    {
        DownloadCategory.Documents => "文档",
        DownloadCategory.Videos => "视频",
        DownloadCategory.Installers => "安装包",
        DownloadCategory.Archives => "压缩包",
        DownloadCategory.Audio => "音频",
        DownloadCategory.Images => "图片",
        _ => "其他"
    };

    public static DownloadCategory FromMetadata(string fileName, string? mediaType = null, bool hasProvidedName = true)
    {
        var category = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".odt" or ".ods" or ".odp"
                or ".wps" or ".et" or ".dps" or ".xps" or ".epub" or ".mobi" or ".txt" or ".rtf" or ".md"
                or ".csv" or ".tsv" or ".html" or ".htm" or ".json" or ".xml" => DownloadCategory.Documents,
            ".mp4" or ".m4v" or ".mkv" or ".mov" or ".avi" or ".wmv" or ".webm" or ".flv" or ".mpg" or ".mpeg"
                or ".m2ts" or ".3gp" or ".rmvb" => DownloadCategory.Videos,
            ".exe" or ".msi" or ".msp" or ".msix" or ".msixbundle" or ".appx" or ".appxbundle" or ".apk"
                or ".xapk" or ".aab" or ".ipa" or ".deb" or ".rpm" or ".dmg" or ".pkg" => DownloadCategory.Installers,
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".tgz" or ".bz2" or ".xz" or ".zst"
                or ".cab" or ".iso" => DownloadCategory.Archives,
            ".mp3" or ".wav" or ".flac" or ".aac" or ".m4a" or ".wma" or ".ogg" or ".oga" or ".opus"
                or ".aiff" or ".alac" or ".mid" or ".midi" or ".ape" => DownloadCategory.Audio,
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".svg" or ".webp" or ".ico" or ".tif" or ".tiff"
                or ".avif" or ".heic" or ".heif" or ".psd" => DownloadCategory.Images,
            _ => DownloadCategory.Other
        };
        if (string.IsNullOrEmpty(mediaType))
        {
            return category;
        }

        string type = mediaType.ToLowerInvariant();
        // 服务器文件名可区分 DOCX、APK 等 ZIP 容器。只有 URL 名称时，明确的 HTTP 类型更可靠。
        if (category != DownloadCategory.Other &&
            (hasProvidedName || type is "application/zip" or "application/x-zip-compressed"))
        {
            return category;
        }

        if (type.StartsWith("video/", StringComparison.Ordinal)) return DownloadCategory.Videos;
        if (type.StartsWith("audio/", StringComparison.Ordinal)) return DownloadCategory.Audio;
        if (type.StartsWith("image/", StringComparison.Ordinal)) return DownloadCategory.Images;
        if (type.StartsWith("text/", StringComparison.Ordinal) ||
            type.StartsWith("application/vnd.openxmlformats-officedocument.", StringComparison.Ordinal) ||
            type.StartsWith("application/vnd.oasis.opendocument.", StringComparison.Ordinal)) return DownloadCategory.Documents;

        return type switch
        {
            "application/pdf" or "application/msword" or "application/vnd.ms-excel" or "application/vnd.ms-powerpoint"
                or "application/rtf" or "application/epub+zip" or "application/json" or "application/xml"
                => DownloadCategory.Documents,
            "application/vnd.android.package-archive" or "application/x-msdownload" or "application/x-msi"
                or "application/vnd.microsoft.portable-executable" or "application/x-apple-diskimage"
                or "application/vnd.apple.installer+xml" or "application/vnd.debian.binary-package" or "application/x-rpm"
                => DownloadCategory.Installers,
            "application/zip" or "application/x-zip-compressed" or "application/vnd.rar" or "application/x-rar-compressed"
                or "application/x-7z-compressed" or "application/x-tar" or "application/gzip" or "application/x-bzip2"
                or "application/x-xz" or "application/zstd" => DownloadCategory.Archives,
            _ => category
        };
    }

    public static async Task<DownloadCategory> FromFileHeaderAsync(string path, CancellationToken cancellationToken)
    {
        // 只读暂存文件开头的少量字节。分类不解压、不运行下载内容。
        byte[] buffer = new byte[4096];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        int length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken)
            .ConfigureAwait(false);
        return FromHeader(buffer.AsSpan(0, length));
    }

    private static DownloadCategory FromHeader(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith("%PDF-"u8)) return DownloadCategory.Documents;
        if (header.StartsWith<byte>([0xff, 0xd8, 0xff]) || header.StartsWith<byte>([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]) ||
            header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8))
        {
            return DownloadCategory.Images;
        }
        if (header.StartsWith("ID3"u8) || header.StartsWith("fLaC"u8)) return DownloadCategory.Audio;
        if (header.StartsWith("Rar!\x1a\x07"u8) || header.StartsWith<byte>([0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c]) ||
            header.StartsWith<byte>([0x1f, 0x8b, 0x08]) || header.StartsWith("PK\x03\x04"u8) || header.StartsWith("PK\x05\x06"u8))
        {
            return DownloadCategory.Archives;
        }
        if (header.Length >= 64 && header.StartsWith("MZ"u8))
        {
            int offset = BinaryPrimitives.ReadInt32LittleEndian(header[60..]);
            if (offset >= 64 && offset <= header.Length - 4 && header[offset..].StartsWith("PE\0\0"u8))
            {
                return DownloadCategory.Installers;
            }
        }
        if (header.Length >= 12 && header.StartsWith("RIFF"u8))
        {
            var form = header[8..];
            if (form.StartsWith("WEBP"u8)) return DownloadCategory.Images;
            if (form.StartsWith("WAVE"u8)) return DownloadCategory.Audio;
            if (form.StartsWith("AVI "u8)) return DownloadCategory.Videos;
        }
        if (header.Length >= 12 && header[4..].StartsWith("ftyp"u8))
        {
            var brand = header[8..];
            if (brand.StartsWith("M4A "u8) || brand.StartsWith("M4B "u8)) return DownloadCategory.Audio;
            if (brand.StartsWith("avif"u8) || brand.StartsWith("avis"u8) || brand.StartsWith("heic"u8) ||
                brand.StartsWith("heix"u8) || brand.StartsWith("mif1"u8) || brand.StartsWith("msf1"u8))
                return DownloadCategory.Images;
            if (brand.StartsWith("isom"u8) || brand.StartsWith("iso2"u8) || brand.StartsWith("mp4"u8) ||
                brand.StartsWith("qt  "u8) || brand.StartsWith("3gp"u8)) return DownloadCategory.Videos;
        }
        return DownloadCategory.Other;
    }
}
