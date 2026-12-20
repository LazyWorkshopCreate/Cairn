using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Cairn.Server.Files;

public readonly record struct ValidatedFile(
    FileNodeKind Kind, string ContentType, bool IsAttachment, long MaxBytes, string Extension);

public enum OoxmlKind { Word, Excel, Presentation }

public static class FileContentValidator
{
    public const long TextLimit = 2L * 1024 * 1024;
    public const long ViewableAssetLimit = 10L * 1024 * 1024;
    public const long AttachmentLimit = 100L * 1024 * 1024;
    public const long HardBodyLimit = AttachmentLimit;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // 可查看资产：扩展名 -> 规范 MIME。均需签名校验。
    private static readonly Dictionary<string, string> ViewableAssets = new(StringComparer.Ordinal)
    {
        [".pdf"] = "application/pdf",
        [".mp4"] = "video/mp4",
        [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4"
    };

    // 附件白名单（设计 §3.4 A；U2 后含归档包与设计源文件）。仅用于卡片展示的规范 MIME。
    private static readonly Dictionary<string, string> AttachmentMime = new(StringComparer.Ordinal)
    {
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".doc"] = "application/msword",
        [".xls"] = "application/vnd.ms-excel",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        [".odp"] = "application/vnd.oasis.opendocument.presentation",
        [".rtf"] = "application/rtf",
        [".txt"] = "text/plain",
        [".csv"] = "text/csv",
        [".tsv"] = "text/tab-separated-values",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".yaml"] = "application/yaml",
        [".yml"] = "application/yaml",
        [".log"] = "text/plain",
        [".sql"] = "application/sql",
        [".tex"] = "application/x-tex",
        [".bmp"] = "image/bmp",
        [".avif"] = "image/avif",
        [".tif"] = "image/tiff",
        [".tiff"] = "image/tiff",
        [".heic"] = "image/heic",
        [".ico"] = "image/x-icon",
        [".webm"] = "video/webm",
        [".mov"] = "video/quicktime",
        [".avi"] = "video/x-msvideo",
        [".mkv"] = "video/x-matroska",
        [".flv"] = "video/x-flv",
        [".wmv"] = "video/x-ms-wmv",
        [".m4v"] = "video/x-m4v",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".opus"] = "audio/ogg",
        [".flac"] = "audio/flac",
        [".aac"] = "audio/aac",
        [".zip"] = "application/zip",
        [".rar"] = "application/vnd.rar",
        [".7z"] = "application/x-7z-compressed",
        [".tar"] = "application/x-tar",
        [".gz"] = "application/gzip",
        [".tgz"] = "application/gzip",
        [".psd"] = "image/vnd.adobe.photoshop",
        [".ai"] = "application/illustrator",
        [".sketch"] = "application/zip",
        [".fig"] = "application/zip",
        [".dwg"] = "image/vnd.dwg",
        [".bin"] = "application/octet-stream"
    };

    // 明确禁止上传（设计 §3.4 B/C）。.html 作为文档类型在 Validate 前部分支处理，不在此表。
    private static readonly HashSet<string> BannedExtensions = new(StringComparer.Ordinal)
    {
        ".exe", ".dll", ".so", ".dylib", ".msi", ".com", ".scr", ".jar", ".app", ".deb", ".rpm",
        ".apk", ".ipa", ".bat", ".cmd", ".ps1", ".sh", ".vbs", ".wsf", ".hta", ".js", ".mjs",
        ".cjs", ".php", ".jsp", ".asp", ".aspx",
        ".svg", ".htm", ".xhtml", ".mhtml", ".epub",
        ".pptm", ".docm", ".xlsm", ".dotm", ".xltm", ".potm", ".ppsm",
        ".iso", ".img", ".vhd", ".vhdx", ".vmdk", ".pem", ".key", ".p12", ".pfx", ".keystore", ".env",
        ".py", ".cs", ".java", ".go", ".rs", ".ts"
    };

    private static readonly HashSet<string> KnownExtensions = BuildKnownExtensions();

    private static HashSet<string> BuildKnownExtensions()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var extension in new[] { ".md", ".html", ".png", ".jpg", ".jpeg", ".gif", ".webp" })
            set.Add(extension);
        foreach (var extension in ViewableAssets.Keys) set.Add(extension);
        foreach (var extension in AttachmentMime.Keys) set.Add(extension);
        foreach (var extension in BannedExtensions) set.Add(extension);
        return set;
    }

    public const long PlainTextAttachmentDiffLimit = 1L * 1024 * 1024;

    private static readonly HashSet<string> PlainTextAttachmentExtensions = new(StringComparer.Ordinal)
    {
        ".txt", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml", ".log", ".sql", ".tex"
    };

    internal static bool IsBannedName(string name) => BannedExtensions.Contains(ExtensionOf(name));

    private static string ExtensionOf(string name) => Path.GetExtension(name).ToLowerInvariant();

    public static bool IsAttachmentName(string name) => AttachmentMime.ContainsKey(ExtensionOf(name));
    public static bool IsViewableAssetName(string name) => ViewableAssets.ContainsKey(ExtensionOf(name));
    public static bool IsAssetName(string name) => IsAttachmentName(name) || IsViewableAssetName(name);
    public static bool IsPlainTextAttachment(string name) => PlainTextAttachmentExtensions.Contains(ExtensionOf(name));

    public static bool IsStrictUtf8WithoutNull(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IndexOf((byte)0) >= 0) return false;
        try
        {
            _ = StrictUtf8.GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    // MIME metadata is independent of the download response content type.
    public static string RegistryMime(string name)
    {
        var extension = ExtensionOf(name);
        if (AttachmentMime.TryGetValue(extension, out var mime)) return mime;
        return ViewableAssets.TryGetValue(extension, out var viewable) ? viewable : "application/octet-stream";
    }

    public static long LimitFor(string name)
    {
        var extension = ExtensionOf(name);
        if (extension is ".md" or ".html") return TextLimit;
        if (AttachmentMime.ContainsKey(extension)) return AttachmentLimit;
        return ViewableAssetLimit;
    }

    // 多扩展名组合（bundle.tar.gz / report.pdf.exe）必须先拒绝，不能只看最后一段。
    public static bool HasUnsafeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200) return true;
        if (name != Path.GetFileName(name)) return true;
        if (name.Any(ch => char.IsControl(ch) || ch is ':' or '\\' or '/' or '\0')) return true;
        var second = Path.GetExtension(Path.GetFileNameWithoutExtension(name)).ToLowerInvariant();
        return second.Length > 0 && KnownExtensions.Contains(second);
    }

    public static void StrictDecode(byte[] bytes) => StrictUtf8.GetString(bytes);

    // 既有测试与文本路径使用的全字节重载。
    public static ValidatedFile? Validate(string name, string? declaredContentType, ReadOnlySpan<byte> bytes) =>
        Validate(name, declaredContentType, bytes,
            bytes.Length >= 2 ? bytes[^2..] : bytes, bytes.Length);

    // 流式路径：head 为开头的签名窗口，tail 为末尾两字节，length 为总长度。
    public static ValidatedFile? Validate(string name, string? declaredContentType,
        ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail, long length)
    {
        if (HasUnsafeName(name)) return null;
        var extension = ExtensionOf(name);
        var mediaType = declaredContentType?.Split(';', 2)[0].Trim().ToLowerInvariant();

        if (extension is ".md" or ".html")
        {
            if (mediaType != (extension == ".md" ? "text/markdown" : "text/html")
                && !(extension == ".md" && mediaType == "text/plain")) return null;
            if (head.Length == length)
            {
                try { StrictUtf8.GetString(head); }
                catch (DecoderFallbackException) { return null; }
            }
            return extension == ".md"
                ? new ValidatedFile(FileNodeKind.Markdown, "text/markdown", false, TextLimit, extension)
                : new ValidatedFile(FileNodeKind.Html, "text/html", false, TextLimit, extension);
        }

        if (extension == ".png" && mediaType == "image/png"
            && head.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            return new ValidatedFile(FileNodeKind.Image, "image/png", false, ViewableAssetLimit, extension);
        if (extension is ".jpg" or ".jpeg" && mediaType == "image/jpeg"
            && head.Length >= 3 && head.StartsWith(new byte[] { 255, 216, 255 })
            && tail.Length >= 2 && tail[0] == 255 && tail[1] == 217)
            return new ValidatedFile(FileNodeKind.Image, "image/jpeg", false, ViewableAssetLimit, extension);
        if (extension == ".gif" && mediaType == "image/gif"
            && (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8)))
            return new ValidatedFile(FileNodeKind.Image, "image/gif", false, ViewableAssetLimit, extension);
        if (extension == ".webp" && mediaType == "image/webp" && head.Length >= 12
            && head.StartsWith("RIFF"u8) && head[8..].StartsWith("WEBP"u8))
            return new ValidatedFile(FileNodeKind.Image, "image/webp", false, ViewableAssetLimit, extension);

        if (ViewableAssets.TryGetValue(extension, out var assetMime))
        {
            if (mediaType is not null && mediaType.Length > 0
                && mediaType != assetMime && mediaType != "application/octet-stream") return null;
            if (!SignatureMatches(extension, head)) return null;
            return new ValidatedFile(FileNodeKind.Asset, assetMime, false, ViewableAssetLimit, extension);
        }

        if (AttachmentMime.ContainsKey(extension))
        {
            // 声明 MIME 不参与渲染判断，但主动内容类型一律拒绝（OWASP：Content-Type 可伪造）。
            if (mediaType is "text/html" or "image/svg+xml" or "application/xhtml+xml"
                or "text/javascript" or "application/javascript") return null;
            return new ValidatedFile(FileNodeKind.Asset, "application/octet-stream", true,
                AttachmentLimit, extension);
        }
        return null;
    }

    private static bool SignatureMatches(string extension, ReadOnlySpan<byte> head) => extension switch
    {
        ".pdf" => head.StartsWith("%PDF-"u8),
        ".mp4" or ".m4a" => head.Length >= 8 && head[4..8].SequenceEqual("ftyp"u8),
        ".mp3" => head.StartsWith("ID3"u8)
            || (head.Length >= 2 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0),
        _ => false
    };

    private const int MaxOoxmlEntries = 4096;
    private const int MaxPptxXmlBytes = 1024 * 1024;
    private const string RelationshipsNamespace =
        "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string XmlNamespace = "http://www.w3.org/XML/1998/namespace";
    private static readonly byte[] CompoundFileMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private sealed record OoxmlSpec(
        string MainPart, string RootLocalName, string RequiredContentType, long MaxUncompressed);

    // 解压上限按 kind 分别设定：Word/Excel 的主部件是文本型 XML、压缩比可达 15 倍以上，
    // 10 MiB 上传解压后常超 64 MiB，沿用 PPTX 的阈值会误拒合法的大表格与长文档；
    // PPT/PPTX 以已压缩的图片为主，64 MiB 足够，保持既有阈值不变。
    // 上限只约束服务端本次读取的解压总量，不落盘、不驻留内存（主部件流式解析）。
    private static readonly Dictionary<OoxmlKind, OoxmlSpec> OoxmlSpecs = new()
    {
        [OoxmlKind.Word] = new("word/document.xml", "document",
            "wordprocessingml.document.main+xml", 256L * 1024 * 1024),
        [OoxmlKind.Excel] = new("xl/workbook.xml", "workbook",
            "spreadsheetml.sheet.main+xml", 256L * 1024 * 1024),
        [OoxmlKind.Presentation] = new("ppt/presentation.xml", "presentation",
            "presentationml.presentation.main+xml", 64L * 1024 * 1024),
    };

    public static bool TryOoxmlKind(string name, out OoxmlKind kind)
    {
        switch (ExtensionOf(name))
        {
            case ".docx": kind = OoxmlKind.Word; return true;
            case ".xlsx": kind = OoxmlKind.Excel; return true;
            case ".pptx": kind = OoxmlKind.Presentation; return true;
            default: kind = default; return false;
        }
    }

    // OOXML 容器只读预校验（codex review R5 + WP-03b 的推广版）：
    // 强制跨全包累计真实解压计数 <= kind 上限、拒绝负/低报长度、通过禁用 DTD 的 XmlReader
    // 做语义校验（禁止原始字符串匹配与 xml:base），并拦截外链、包根越界与宏/OLE/嵌入部件。
    // 此校验用于需要验证 OOXML 容器结构的附件入口。
    public static bool ValidateOoxmlContainer(Stream stream, OoxmlKind kind)
    {
        var spec = OoxmlSpecs[kind];
        try
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count > MaxOoxmlEntries) return false;
            long declaredTotal = 0;
            long cumulativeActual = 0;
            var hasContentTypes = false;
            var hasMainPart = false;
            var buffer = new byte[81920];
            foreach (var entry in zip.Entries)
            {
                var fullName = entry.FullName;
                if (!IsSafeEntryPath(fullName) || ForbiddenPart(fullName)) return false;
                if (entry.Length < 0 || entry.CompressedLength < 0) return false;
                if (entry.Length > spec.MaxUncompressed
                    || entry.Length > spec.MaxUncompressed - declaredTotal) return false;
                declaredTotal += entry.Length;

                using (var data = entry.Open())
                {
                    long actual = 0;
                    int read;
                    while ((read = data.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        actual += read;
                        cumulativeActual += read;
                        if (actual > entry.Length || cumulativeActual > spec.MaxUncompressed)
                            return false;
                    }
                }
                if (fullName == "[Content_Types].xml")
                {
                    if (!XmlPartIsSafe(entry, "Types", spec.RequiredContentType)) return false;
                    hasContentTypes = true;
                }
                else if (fullName == spec.MainPart)
                {
                    if (!MainPartIsSafe(entry, spec.RootLocalName, spec.MaxUncompressed)) return false;
                    hasMainPart = true;
                }
                else if (fullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)
                    && !RelationshipsAreSafe(entry, fullName))
                {
                    return false;
                }
            }
            return hasContentTypes && hasMainPart;
        }
        catch (InvalidDataException) { return false; }
        catch (IOException) { return false; }
        catch (XmlException) { return false; }
    }

    // 保留演示文稿容器的专用校验入口。
    public static bool ValidatePptxContainer(Stream stream) =>
        ValidateOoxmlContainer(stream, OoxmlKind.Presentation);

    // 主部件可能很大（word/document.xml 在长文档中可达数十 MB），只做流式扫描：
    // 根元素名、xml:base、被禁止的部件引用。内存增量与文件大小无关。
    private static bool MainPartIsSafe(ZipArchiveEntry entry, string rootLocalName, long maxCharacters)
    {
        using var data = entry.Open();
        var settings = SafeXmlSettings();
        settings.MaxCharactersInDocument = maxCharacters;
        using var reader = XmlReader.Create(data, settings);
        var seenRoot = false;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (!seenRoot)
            {
                if (reader.LocalName != rootLocalName) return false;
                seenRoot = true;
            }
            if (HasXmlBase(reader)) return false;
            if (reader.GetAttribute("PartName") is string partName && ForbiddenPart(partName))
                return false;
        }
        return seenRoot;
    }

    // 旧二进制格式（.doc/.xls/.ppt）是 OLE 复合文档，没有 OPC 部件结构可校验：
    // 只核对 CFB 头结构（魔数、版本、字节序、扇区大小），其余风险由「强制下载 + 未做病毒扫描提示」承接。
    public static bool ValidateLegacyOfficeContainer(Stream stream)
    {
        var header = new byte[512];
        var read = 0;
        while (read < header.Length)
        {
            var chunk = stream.Read(header, read, header.Length - read);
            if (chunk <= 0) break;
            read += chunk;
        }
        if (read < header.Length || !header.AsSpan(0, 8).SequenceEqual(CompoundFileMagic)) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26)) is not (3 or 4)) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28)) != 0xFFFE) return false;
        return BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(30)) is 9 or 12;
    }

    private static bool IsSafeEntryPath(string fullName)
    {
        if (string.IsNullOrEmpty(fullName) || fullName.StartsWith('/')
            || fullName.Contains('\\') || fullName.Contains('\0'))
            return false;
        var decoded = DecodeTargetSafely(fullName);
        if (decoded is null || decoded.StartsWith('/') || decoded.Contains('\\')) return false;
        foreach (var segment in decoded.Split('/'))
        {
            if (segment is "." or "..") return false;
        }
        return true;
    }

    private static bool ForbiddenPart(string name) =>
        name.Contains("vbaProject", StringComparison.OrdinalIgnoreCase)
        || name.Contains("EncryptedPackage", StringComparison.OrdinalIgnoreCase)
        || name.Contains("EncryptionInfo", StringComparison.OrdinalIgnoreCase)
        || name.Contains("oleObject", StringComparison.OrdinalIgnoreCase)
        || name.Contains("activeX", StringComparison.OrdinalIgnoreCase)
        || name.Contains("embeddings", StringComparison.OrdinalIgnoreCase);

    private static byte[]? ReadBounded(ZipArchiveEntry entry)
    {
        using var data = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = data.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > MaxPptxXmlBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static XmlReaderSettings SafeXmlSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersFromEntities = 0,
        MaxCharactersInDocument = MaxPptxXmlBytes,
    };

    private static bool XmlPartIsSafe(ZipArchiveEntry entry, string rootLocalName, string? requiredContentType)
    {
        var bytes = ReadBounded(entry);
        if (bytes is null) return false;
        using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), SafeXmlSettings());
        var seenRoot = false;
        var foundRequiredType = requiredContentType is null;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (!seenRoot)
            {
                if (reader.LocalName != rootLocalName) return false;
                seenRoot = true;
            }
            if (HasXmlBase(reader)) return false;
            if (!foundRequiredType
                && reader.GetAttribute("ContentType") is string contentType
                && contentType.Contains(requiredContentType!, StringComparison.Ordinal))
            {
                foundRequiredType = true;
            }
            if (reader.GetAttribute("PartName") is string partName && ForbiddenPart(partName))
                return false;
        }
        return seenRoot && foundRequiredType;
    }

    private static bool RelationshipsAreSafe(ZipArchiveEntry entry, string entryPath)
    {
        var bytes = ReadBounded(entry);
        if (bytes is null) return false;
        var baseSegments = ResolveRelsBaseSegments(entryPath);
        if (baseSegments is null) return false;

        using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), SafeXmlSettings());
        var seenRoot = false;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (!seenRoot)
            {
                if (reader.LocalName != "Relationships"
                    || reader.NamespaceURI != RelationshipsNamespace)
                    return false;
                seenRoot = true;
            }
            if (HasXmlBase(reader)) return false;
            if (reader.LocalName != "Relationship") continue;

            var targetMode = reader.GetAttribute("TargetMode");
            if (!string.IsNullOrEmpty(targetMode)
                && !string.Equals(targetMode, "Internal", StringComparison.OrdinalIgnoreCase))
                return false;

            var target = reader.GetAttribute("Target");
            if (string.IsNullOrWhiteSpace(target)) return false;
            if (!ValidateInternalRelationshipTarget(baseSegments, target)) return false;

            var relType = reader.GetAttribute("Type");
            if (relType is not null && ForbiddenPart(relType)) return false;
        }
        return seenRoot;
    }

    private static bool HasXmlBase(XmlReader reader) =>
        reader.GetAttribute("base", XmlNamespace) is not null
        || reader.GetAttribute("xml:base") is not null;

    private static string[]? ResolveRelsBaseSegments(string entryPath)
    {
        var segments = entryPath.Split('/');
        if (segments.Length < 2) return null;
        if (!string.Equals(segments[^2], "_rels", StringComparison.OrdinalIgnoreCase)) return null;
        return segments[..^2];
    }

    private static bool ValidateInternalRelationshipTarget(string[] baseSegments, string rawTarget)
    {
        if (rawTarget.Contains('\\') || rawTarget.Contains('\0')
            || rawTarget.Contains(':') || rawTarget.StartsWith("//", StringComparison.Ordinal))
            return false;

        var decoded = DecodeTargetSafely(rawTarget);
        if (decoded is null || decoded.Contains('\\') || decoded.Contains('\0')
            || decoded.Contains(':') || decoded.Contains('?') || decoded.Contains('#')
            || decoded.StartsWith("//", StringComparison.Ordinal))
            return false;

        if (ForbiddenPart(rawTarget) || ForbiddenPart(decoded)) return false;

        var stack = new List<string>();
        if (!decoded.StartsWith('/'))
            stack.AddRange(baseSegments);

        var relativePart = decoded.TrimStart('/');
        if (relativePart.Length == 0) return false;
        foreach (var segment in relativePart.Split('/'))
        {
            if (segment.Length == 0) return false;
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (stack.Count == 0) return false;
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(segment);
        }
        if (stack.Count == 0) return false;
        var resolved = string.Join('/', stack);
        return !ForbiddenPart(resolved);
    }

    private static string? DecodeTargetSafely(string value)
    {
        var current = value;
        for (var pass = 0; pass < 2; pass++)
        {
            string unescaped;
            try { unescaped = Uri.UnescapeDataString(current); }
            catch (UriFormatException) { return null; }
            if (unescaped == current) return current;
            current = unescaped;
        }
        return current.Contains('%') ? null : current;
    }
}
