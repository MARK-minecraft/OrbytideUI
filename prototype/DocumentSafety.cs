namespace NativeAssistantPrototype;

/// <summary>The outcome of checking one candidate file or link before it is imported.</summary>
public sealed record DocumentCheck(bool Ok, string? Reason = null)
{
    public static DocumentCheck Pass { get; } = new(true);

    public static DocumentCheck Fail(string reason) => new(false, reason);
}

/// <summary>
/// Guards what may be imported into the knowledge base.
///
/// The rules exist because an import reads the disk and, for links, makes the machine fetch a
/// URL on the user's behalf. Both are done only for content the user explicitly picked, and
/// both are checked before anything leaves the app.
/// </summary>
internal static class DocumentSafety
{
    /// <summary>
    /// The largest file we accept. Anything bigger is rejected up front rather than after the
    /// browser and the collector have both buffered it.
    /// </summary>
    public const long MaxFileBytes = 128L * 1024 * 1024;

    /// <summary>
    /// Extensions that carry executable content. They are not on the collector's list, but a
    /// user can pick any file, and a macro document is a document that runs code.
    /// </summary>
    private static readonly string[] ExecutableExtensions =
    [
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".msi", ".scr", ".hta", ".jar", ".lnk", ".reg", ".sys",
    ];

    /// <summary>
    /// Checks a local file that the user picked through the native dialog.
    ///
    /// The path must be an existing regular file, must not be a link that escapes its own
    /// directory, must have an extension the collector accepts, and must be small enough.
    /// </summary>
    public static DocumentCheck CheckFile(string path, IReadOnlyCollection<string>? acceptedExtensions)
    {
        if (string.IsNullOrWhiteSpace(path)) return DocumentCheck.Fail("文件路径为空。");

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception exception)
        {
            return DocumentCheck.Fail($"路径无效：{exception.Message}");
        }

        if (!File.Exists(full)) return DocumentCheck.Fail("文件不存在。");

        // A reparse point (symlink or junction) can point anywhere; the user's intent when
        // picking "C:\docs\a.txt" was that file, not whatever it redirects to.
        try
        {
            var info = new FileInfo(full);
            if (info.LinkTarget is not null)
            {
                return DocumentCheck.Fail("不支持符号链接或快捷方式指向的文件，请选择实际文件。");
            }
        }
        catch (Exception)
        {
            // Reading link metadata is best effort; a failure here must not block a normal file.
        }

        var extension = Path.GetExtension(full).ToLowerInvariant();
        if (ExecutableExtensions.Contains(extension))
        {
            return DocumentCheck.Fail($"不允许导入可执行文件（{extension}）。");
        }

        long size;
        try
        {
            size = new FileInfo(full).Length;
        }
        catch (Exception exception)
        {
            return DocumentCheck.Fail($"无法读取文件：{exception.Message}");
        }

        if (size == 0) return DocumentCheck.Fail("文件为空。");
        if (size > MaxFileBytes)
        {
            return DocumentCheck.Fail($"文件超过 {MaxFileBytes / 1024 / 1024} MB 上限。");
        }

        // When the collector told us what it can parse, honour that list instead of guessing.
        if (acceptedExtensions is { Count: > 0 } && !acceptedExtensions.Contains(extension))
        {
            return DocumentCheck.Fail($"知识引擎不支持 {extension} 格式。");
        }

        return DocumentCheck.Pass;
    }

    /// <summary>
    /// Checks a link the user typed. Only http and https are allowed: <c>file://</c> would read
    /// the local disk, and other schemes have no business reaching a collector.
    /// </summary>
    public static DocumentCheck CheckLink(string link, bool allowLocalAddresses = false)
    {
        if (string.IsNullOrWhiteSpace(link)) return DocumentCheck.Fail("链接为空。");

        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri))
        {
            return DocumentCheck.Fail("链接格式无效。");
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return DocumentCheck.Fail("只允许 http 或 https 链接。");
        }

        if (!allowLocalAddresses && IsLocalHost(uri))
        {
            return DocumentCheck.Fail("默认不允许采集本机或内网地址的链接。");
        }

        return DocumentCheck.Pass;
    }

    /// <summary>
    /// True when the host part points at this machine or a private range. Link collection is
    /// a request the app makes on the user's behalf, so the default is to refuse these.
    /// </summary>
    public static bool IsLocalHost(Uri uri)
    {
        var host = uri.Host;
        if (string.IsNullOrEmpty(host)) return true;

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (host.Equals("::1", StringComparison.Ordinal)) return true;
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return true;
        if (host.Equals("0.0.0.0", StringComparison.Ordinal)) return true;

        if (!System.Net.IPAddress.TryParse(host, out var address)) return false;

        if (System.Net.IPAddress.IsLoopback(address)) return true;
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 4)
        {
            if (bytes[0] == 10) return true;                                  // 10.0.0.0/8
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true; // 172.16.0.0/12
            if (bytes[0] == 192 && bytes[1] == 168) return true;              // 192.168.0.0/16
            if (bytes[0] == 169 && bytes[1] == 254) return true;              // link-local
            if (bytes[0] == 127) return true;                                  // 127.0.0.0/8
        }
        else if (bytes.Length == 16)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal) return true;
            if (address.IsIPv6UniqueLocal) return true;
        }

        return false;
    }

    /// <summary>
    /// Turns the collector's MIME-to-extension map into a flat list of extensions the file
    /// dialog can filter on. The list always comes from the collector, never from a constant
    /// in this file.
    /// </summary>
    public static List<string> ExtensionsFrom(AnythingDtos.AcceptedFileTypes? types)
    {
        var extensions = new List<string>();
        if (types?.Types is null) return extensions;
        foreach (var pair in types.Types)
        {
            foreach (var extension in pair.Value ?? [])
            {
                var normalised = extension.ToLowerInvariant();
                if (!normalised.StartsWith('.')) normalised = "." + normalised;
                if (!extensions.Contains(normalised)) extensions.Add(normalised);
            }
        }
        extensions.Sort(StringComparer.Ordinal);
        return extensions;
    }

    /// <summary>
    /// The SHA-256 of a file, read in chunks so a large document is never held in memory.
    /// This is the fingerprint the duplicate detection compares: two imports of the same
    /// bytes always produce the same hash, whatever the upstream named the copy.
    /// </summary>
    public static string ComputeHash(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// The SHA-256 of a string, used for text and link imports that have no file on disk.
    /// </summary>
    public static string ComputeHash(string content, string salt)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(salt + "\n" + content);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    }
}
