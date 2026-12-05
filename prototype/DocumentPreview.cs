using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// Reads one stored document out of the local engine and turns it into something the page can
/// show without ever opening the Anything web UI.
///
/// The engine keeps every parsed document as a JSON file under
/// <c>&lt;data&gt;/knowledge/anythingllm/storage/documents/&lt;folder&gt;/&lt;name&gt;.json</c>.
/// The file holds the extracted text (<c>pageContent</c>) and the metadata the collector
/// recorded. The host reads that file directly instead of asking the page to render the
/// Anything document page, so no remote content is ever loaded into the WebView.
///
/// Two rules apply to every read:
/// the location must stay inside the documents folder (no <c>..</c>, no absolute path), and
/// only text is handed to the page — the page never receives a path it could open by itself.
/// </summary>
internal static class DocumentPreview
{
    /// <summary>
    /// The largest number of characters handed to the page. A document longer than this is
    /// truncated and the UI says so, instead of pushing megabytes of text over the bridge.
    /// </summary>
    public const int MaxPreviewCharacters = 120_000;

    /// <summary>The outcome of reading one document.</summary>
    public sealed record Result
    {
        public bool Ok { get; init; }
        public string? Error { get; init; }
        public string Location { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Text { get; init; } = string.Empty;
        public bool Truncated { get; init; }
        public int? WordCount { get; init; }
        public int? TokenCountEstimate { get; init; }
        public string? DocAuthor { get; init; }
        public string? Description { get; init; }
        public string? DocSource { get; init; }
        public string? Published { get; init; }
        public string? Url { get; init; }

        /// <summary>The file the document was imported from, when it was a local file.</summary>
        public string? OriginalPath { get; init; }
    }

    /// <summary>
    /// Reads a document by its upstream location, e.g. <c>custom-documents/x.json</c>.
    /// </summary>
    public static Result Read(string documentsDir, string location)
    {
        if (string.IsNullOrWhiteSpace(documentsDir))
        {
            return new Result { Ok = false, Error = "文档目录未配置。" };
        }

        if (string.IsNullOrWhiteSpace(location))
        {
            return new Result { Ok = false, Error = "缺少文档位置。" };
        }

        var resolved = ResolvePath(documentsDir, location);
        if (resolved is null)
        {
            return new Result { Ok = false, Error = "文档位置不合法。" };
        }

        if (!File.Exists(resolved))
        {
            return new Result { Ok = false, Error = "文档不在本地存储中。" };
        }

        try
        {
            var json = File.ReadAllText(resolved);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            var text = ReadString(root, "pageContent") ?? ReadString(root, "content") ?? string.Empty;
            var truncated = false;
            if (text.Length > MaxPreviewCharacters)
            {
                text = text[..MaxPreviewCharacters];
                truncated = true;
            }

            var url = ReadString(root, "url");

            return new Result
            {
                Ok = true,
                Location = location,
                Title = ReadString(root, "title") ?? Path.GetFileNameWithoutExtension(location),
                Text = text,
                Truncated = truncated,
                WordCount = ReadInt(root, "wordCount"),
                TokenCountEstimate = ReadInt(root, "token_count_estimate") ?? ReadInt(root, "tokenCountEstimate"),
                DocAuthor = ReadString(root, "docAuthor"),
                Description = ReadString(root, "description"),
                DocSource = ReadString(root, "docSource"),
                Published = ReadString(root, "published"),
                Url = url,
                OriginalPath = LocalPathFrom(url),
            };
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading the document preview failed: {exception}");
            return new Result { Ok = false, Error = $"读取文档失败：{exception.Message}" };
        }
    }

    /// <summary>
    /// Turns an upstream location into a full path inside the documents folder, or null when
    /// the location would escape it.
    ///
    /// The upstream stores documents one folder deep (<c>custom-documents/x.json</c>). A
    /// location that is deeper, that contains a drive letter, or that walks up with
    /// <c>..</c> is refused rather than normalised: silently rewriting a path is how a
    /// traversal bug turns into a file read.
    /// </summary>
    public static string? ResolvePath(string documentsDir, string location)
    {
        var normalised = location.Replace('\\', '/').Trim();
        if (normalised.Length == 0) return null;
        if (normalised.StartsWith('/')) return null;
        if (normalised.Contains(':')) return null;

        var segments = normalised.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Length > 2) return null;
        if (segments.Any(segment => segment is "." or "..")) return null;

        var root = Path.GetFullPath(documentsDir);
        var candidate = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));

        // Belt and braces: even with clean segments the result has to stay under the root.
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)) return null;

        return candidate;
    }

    /// <summary>
    /// The local file behind a <c>file://</c> url, which is how the collector records where a
    /// document came from. Returns null for anything else.
    /// </summary>
    public static string? LocalPathFrom(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!url.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;

        var path = url["file://".Length..];
        if (string.IsNullOrWhiteSpace(path)) return null;

        // The collector writes "file://C:\path\file.txt" on Windows.
        if (path.Length > 2 && path[1] == ':') return path;

        try
        {
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.LocalPath : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static int? ReadInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    }
}
