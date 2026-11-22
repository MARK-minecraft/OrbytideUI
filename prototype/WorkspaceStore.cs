using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using UglyToad.PdfPig;

namespace NativeAssistantPrototype;

/// <summary>
/// One file inside the local code workspace. Files live on disk under
/// %LOCALAPPDATA%\OrbytideUI\workspace and are also served to the WebView2 UI through
/// the "orbytide-files.local" virtual host. The manifest only stores metadata.
/// </summary>
internal sealed class WorkspaceFileEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public long Size { get; set; }
    public string Mime { get; set; } = "application/octet-stream";
    /// <summary>image | text | code | binary</summary>
    public string Kind { get; set; } = "binary";
    public string Source { get; set; } = "upload";
    public string ConversationId { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string PreviewUrl { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
}

/// <summary>
/// A Codex-style local workspace: user uploads, AI-generated code and project files all
/// share one folder so the embedded VS Code Server can open them in a single window.
/// </summary>
internal sealed class WorkspaceStore
{
    public const string PreviewHost = "orbytide-files.local";
    // Only the vision payload is capped (API bodies explode with very large images).
    // Documents and plain text have no file-size cap: text is streamed in as a prefix.
    private const long MaxImageBytes = 8 * 1024 * 1024;
    private const int MaxTextChars = 60_000;
    // Roughly 24k-36k tokens for Chinese text: enough to be useful, far below a 128k window.
    private const int DefaultPromptBudget = 24_000;
    private const long LargeFileNoticeBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["csharp"] = ".cs", ["cs"] = ".cs", ["c#"] = ".cs",
        ["javascript"] = ".js", ["js"] = ".js", ["jsx"] = ".jsx",
        ["typescript"] = ".ts", ["ts"] = ".ts", ["tsx"] = ".tsx",
        ["python"] = ".py", ["py"] = ".py",
        ["java"] = ".java", ["kotlin"] = ".kt", ["go"] = ".go", ["golang"] = ".go",
        ["rust"] = ".rs", ["ruby"] = ".rb", ["php"] = ".php", ["swift"] = ".swift",
        ["cpp"] = ".cpp", ["c++"] = ".cpp", ["c"] = ".c", ["objective-c"] = ".m",
        ["html"] = ".html", ["css"] = ".css", ["scss"] = ".scss", ["less"] = ".less",
        ["json"] = ".json", ["yaml"] = ".yaml", ["yml"] = ".yml", ["toml"] = ".toml",
        ["xml"] = ".xml", ["sql"] = ".sql", ["shell"] = ".sh", ["bash"] = ".sh",
        ["powershell"] = ".ps1", ["ps1"] = ".ps1", ["batch"] = ".bat",
        ["markdown"] = ".md", ["md"] = ".md", ["dockerfile"] = ".dockerfile",
        ["vue"] = ".vue", ["svelte"] = ".svelte", ["dart"] = ".dart", ["lua"] = ".lua"
    };

    private sealed class UploadDraft
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Mime { get; init; }
        public required string ConversationId { get; init; }
        public required string TempPath { get; init; }
        public long DeclaredSize { get; init; }
        public long Received { get; set; }
        public FileStream? Stream { get; set; }
    }

    private readonly object gate = new();
    private readonly Dictionary<string, UploadDraft> drafts = new(StringComparer.Ordinal);
    private string manifestPath;
    private List<WorkspaceFileEntry> files = [];

    public string Root { get; private set; }
    public string UploadsRoot => Path.Combine(Root, "uploads");
    public string ProjectsRoot => Path.Combine(Root, "projects");

    public WorkspaceStore(string dataRoot)
    {
        Root = Path.Combine(dataRoot, "workspace");
        manifestPath = Path.Combine(Root, "manifest.json");
        EnsureDirectories();
        LoadManifest();
    }

    /// <summary>
    /// Points this workspace at another folder (one per chat session). The manifest is
    /// reloaded so the UI shows that session's files, not the previous one's.
    /// </summary>
    public void Rebase(string root)
    {
        lock (gate)
        {
            // Same convention as the constructor: the caller passes the session folder and
            // the actual files live in its "workspace" child.
            Root = Path.Combine(Path.GetFullPath(root), "workspace");
            manifestPath = Path.Combine(Root, "manifest.json");
            files = [];
            EnsureDirectories();
            LoadManifest();
        }
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(UploadsRoot);
        Directory.CreateDirectory(ProjectsRoot);
        var readme = Path.Combine(Root, "README.md");
        if (!File.Exists(readme))
        {
            File.WriteAllText(readme,
                "# OrbytideUI 代码工作区\n\n" +
                "- `uploads/` 保存拖入或粘贴到对话里的图片与文件。\n" +
                "- `projects/generated/` 保存回答里生成的代码块。\n" +
                "- `projects/` 也可以直接放入你自己的代码项目。\n\n" +
                "在左侧「代码工作区」可一键打开内置 IDE 查看与编辑这些文件。\n",
                new UTF8Encoding(false));
        }
    }

    private void LoadManifest()
    {
        try
        {
            if (File.Exists(manifestPath))
            {
                files = JsonSerializer.Deserialize<List<WorkspaceFileEntry>>(
                            File.ReadAllText(manifestPath), JsonOptions) ?? [];
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading the workspace manifest failed: {exception.Message}");
            files = [];
        }

        // Drop stale entries so the UI never shows a broken thumbnail.
        files.RemoveAll(entry => !File.Exists(ResolvePath(entry)));
        SaveManifest();
    }

    private void SaveManifest()
    {
        try
        {
            var snapshot = files.Select(entry => new WorkspaceFileEntry
            {
                Id = entry.Id,
                Name = entry.Name,
                RelativePath = entry.RelativePath,
                Size = entry.Size,
                Mime = entry.Mime,
                Kind = entry.Kind,
                Source = entry.Source,
                ConversationId = entry.ConversationId,
                CreatedAt = entry.CreatedAt
            }).ToList();
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(snapshot, JsonOptions), new UTF8Encoding(false));
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Writing the workspace manifest failed: {exception.Message}");
        }
    }

    private string ResolvePath(WorkspaceFileEntry entry) =>
        Path.GetFullPath(Path.Combine(Root, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));

    private static string SafeName(string name)
    {
        var cleaned = Path.GetFileName(name ?? "file").Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            cleaned = cleaned.Replace(invalid, '_');
        }

        cleaned = Regex.Replace(cleaned, @"[\r\n\t]+", "_").Trim('.', ' ');
        if (cleaned.Length > 80)
        {
            var extension = Path.GetExtension(cleaned);
            var keep = Math.Max(1, 80 - extension.Length);
            cleaned = cleaned[..Math.Min(keep, cleaned.Length)] + extension;
        }

        return string.IsNullOrWhiteSpace(cleaned) ? "file" : cleaned;
    }

    private static string PreviewUrlFor(string relativePath) =>
        "https://" + PreviewHost + "/" + string.Join('/',
            relativePath.Split('/').Select(Uri.EscapeDataString));

    private static string KindOf(string name, string mime)
    {
        if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return "image";
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (TextExtensions.Contains(extension)) return extension is ".cs" or ".js" or ".ts" or ".py" or ".java"
            ? "code" : "text";
        return mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ? "text" : "binary";
    }

    private static readonly HashSet<string> TextExtensions =
    [
        ".txt", ".md", ".csv", ".json", ".yaml", ".yml", ".xml", ".toml", ".ini", ".log",
        ".cs", ".js", ".jsx", ".ts", ".tsx", ".py", ".java", ".kt", ".go", ".rs", ".rb",
        ".php", ".c", ".h", ".cpp", ".hpp", ".html", ".htm", ".css", ".scss", ".less",
        ".sql", ".sh", ".ps1", ".bat", ".vue", ".svelte", ".dart", ".lua", ".swift"
    ];

    private static void AssertInside(string root, string path)
    {
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)
                             + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(path).StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The file path escapes the workspace.");
        }
    }

    // ---------------------------------------------------------------- uploads

    public string BeginUpload(string id, string name, string mime, long declaredSize, string conversationId)
    {
        lock (gate)
        {
            CancelUploadCore(id);
            var safeId = Regex.Replace(id, @"[^a-zA-Z0-9_-]", string.Empty);
            if (string.IsNullOrEmpty(safeId)) safeId = Guid.NewGuid().ToString("N");
            var temp = Path.Combine(Path.GetTempPath(), $"orbytide-upload-{safeId}.tmp");
            var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
            drafts[safeId] = new UploadDraft
            {
                Id = safeId,
                Name = SafeName(name),
                Mime = string.IsNullOrWhiteSpace(mime) ? "application/octet-stream" : mime,
                ConversationId = Regex.Replace(conversationId ?? string.Empty, @"[^a-zA-Z0-9_-]", string.Empty),
                TempPath = temp,
                DeclaredSize = Math.Max(0, declaredSize),
                Stream = stream
            };
            return safeId;
        }
    }

    public void AppendChunk(string id, string base64)
    {
        lock (gate)
        {
            if (!drafts.TryGetValue(id, out var draft) || draft.Stream is null) return;
            var bytes = Convert.FromBase64String(base64);
            draft.Stream.Write(bytes, 0, bytes.Length);
            draft.Received += bytes.Length;
        }
    }

    public WorkspaceFileEntry? FinishUpload(string id)
    {
        lock (gate)
        {
            if (!drafts.TryGetValue(id, out var draft)) return null;
            drafts.Remove(id);
            draft.Stream?.Dispose();
            draft.Stream = null;
            try
            {
                var conversation = string.IsNullOrEmpty(draft.ConversationId) ? "inbox" : draft.ConversationId;
                var folder = Path.Combine(UploadsRoot, conversation);
                Directory.CreateDirectory(folder);
                var relative = $"uploads/{conversation}/{draft.Id}__{draft.Name}";
                var destination = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
                AssertInside(Root, destination);
                File.Copy(draft.TempPath, destination, overwrite: true);

                var size = new FileInfo(destination).Length;
                var entry = new WorkspaceFileEntry
                {
                    Id = draft.Id,
                    Name = draft.Name,
                    RelativePath = relative,
                    Size = size,
                    Mime = draft.Mime,
                    Kind = KindOf(draft.Name, draft.Mime),
                    Source = "upload",
                    ConversationId = conversation,
                    CreatedAt = DateTimeOffset.Now.ToString("O")
                };
                Hydrate(entry);
                files.RemoveAll(item => item.Id == entry.Id);
                files.Insert(0, entry);
                SaveManifest();
                return entry;
            }
            finally
            {
                TryDelete(draft.TempPath);
            }
        }
    }

    public void CancelUpload(string id)
    {
        lock (gate) CancelUploadCore(id);
    }

    private void CancelUploadCore(string id)
    {
        if (!drafts.TryGetValue(id, out var draft)) return;
        drafts.Remove(id);
        draft.Stream?.Dispose();
        TryDelete(draft.TempPath);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best effort */ }
    }

    private void Hydrate(WorkspaceFileEntry entry)
    {
        entry.FullPath = ResolvePath(entry);
        entry.PreviewUrl = PreviewUrlFor(entry.RelativePath);
    }

    // ---------------------------------------------------------------- queries

    public IReadOnlyList<WorkspaceFileEntry> List(string? conversationId = null)
    {
        lock (gate)
        {
            return files
                .Where(entry => conversationId is null || entry.ConversationId == conversationId)
                .Select(entry => { Hydrate(entry); return entry; })
                .ToList();
        }
    }

    public WorkspaceFileEntry? Get(string id)
    {
        lock (gate)
        {
            var entry = files.FirstOrDefault(item => item.Id == id);
            if (entry is null) return null;
            Hydrate(entry);
            return entry;
        }
    }

    public bool Delete(string id)
    {
        lock (gate)
        {
            var entry = files.FirstOrDefault(item => item.Id == id);
            if (entry is null) return false;
            var path = ResolvePath(entry);
            AssertInside(Root, path);
            if (File.Exists(path)) File.Delete(path);
            files.Remove(entry);
            SaveManifest();
            return true;
        }
    }

    public void DeleteConversationUploads(string conversationId)
    {
        lock (gate)
        {
            foreach (var entry in files.Where(e => e.ConversationId == conversationId && e.Source == "upload").ToList())
            {
                var path = ResolvePath(entry);
                AssertInside(Root, path);
                if (File.Exists(path)) File.Delete(path);
                files.Remove(entry);
            }
            SaveManifest();
        }
    }

    /// <summary>
    /// Extracts a bounded, prompt-friendly text body. Every path is streamed or capped:
    /// plain text reads only a prefix, PDF stops after enough pages, and Office XML entries
    /// above 8 MB are skipped rather than materialised as an XDocument. A 32 MB upload can
    /// therefore never turn into a 32 MB+ managed string (or a million-token request).
    /// </summary>
    public string? ReadForPrompt(WorkspaceFileEntry entry, int maxChars = MaxTextChars)
    {
        if (!File.Exists(entry.FullPath)) return null;
        maxChars = Math.Clamp(maxChars, 500, MaxTextChars);
        var extension = Path.GetExtension(entry.Name).ToLowerInvariant();
        try
        {
            string extracted;
            if (extension is ".pdf" or ".docx" or ".xlsx" or ".xlsm" or ".pptx")
            {
                extracted = extension switch
                {
                    ".pdf" => ExtractPdf(entry.FullPath, maxChars),
                    ".docx" => ExtractDocx(entry.FullPath, maxChars),
                    ".xlsx" or ".xlsm" => ExtractXlsx(entry.FullPath, maxChars),
                    _ => ExtractPptx(entry.FullPath, maxChars)
                };
            }
            else
            {
                var raw = ReadTextPrefix(entry.FullPath, maxChars + 1);
                extracted = extension switch
                {
                    ".html" or ".htm" or ".xml" or ".svg" => StripMarkup(raw),
                    ".rtf" => StripRtf(raw),
                    _ => TextExtensions.Contains(extension) ? raw : string.Empty
                };
                if (extracted.Length == 0) return null;
            }

            if (string.IsNullOrWhiteSpace(extracted))
            {
                return "（此文件没有可提取的文本层，可能是扫描件或纯图片文档）";
            }
            return extracted.Length > maxChars
                ? extracted[..maxChars] + TruncationNotice(entry, maxChars)
                : extracted;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Extracting text from {entry.Name} failed: {exception.Message}");
            return null;
        }
    }

    private static string TruncationNotice(WorkspaceFileEntry entry, int maxChars) =>
        $"\n…（已摘录前 {maxChars} 字符；文件共 {FormatSize(entry.Size)}，" +
        $"完整内容保存在工作区：{entry.FullPath}。需要更多内容请用 read_file 或在 IDE 中查看。）";

    private static string FormatSize(long size) => size switch
    {
        < 1024 => $"{size} B",
        < 1024 * 1024 => $"{size / 1024d:0.#} KB",
        _ => $"{size / 1024d / 1024d:0.#} MB"
    };

    private static string ReadTextPrefix(string path, int maxChars)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[4096];
        var builder = new StringBuilder();
        while (builder.Length < maxChars)
        {
            var read = reader.Read(buffer, 0, Math.Min(buffer.Length, maxChars - builder.Length));
            if (read == 0) break;
            builder.Append(buffer, 0, read);
        }
        return builder.ToString();
    }

    private static string ExtractPdf(string path, int maxChars)
    {
        using var document = PdfDocument.Open(path);
        var builder = new StringBuilder();
        var pageNumber = 0;
        foreach (var page in document.GetPages())
        {
            pageNumber++;
            builder.Append("[第 ").Append(pageNumber).AppendLine(" 页]");
            builder.AppendLine(page.Text);
            if (builder.Length >= maxChars) break;
        }
        return builder.ToString();
    }

    private const long MaxXmlEntryBytes = 8 * 1024 * 1024;

    private static readonly System.Xml.XmlReaderSettings SafeXmlSettings = new()
    {
        DtdProcessing = System.Xml.DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true
    };

    private static bool TooLarge(ZipArchiveEntry entry, StringBuilder builder)
    {
        if (entry.Length <= MaxXmlEntryBytes) return false;
        builder.AppendLine("[该 XML 部件超过 8 MB，已跳过全文解析；完整内容请在工作区查看]");
        return true;
    }

    private static string ExtractDocx(string path, int maxChars)
    {
        XNamespace word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("word/document.xml")
                    ?? throw new InvalidDataException("不是有效的 .docx 文档");
        var builder = new StringBuilder();
        if (TooLarge(entry, builder)) return builder.ToString();
        using var stream = entry.Open();
        using var reader = System.Xml.XmlReader.Create(stream, SafeXmlSettings);
        var inParagraph = false;
        while (builder.Length < maxChars && reader.Read())
        {
            if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.LocalName == "p")
            {
                inParagraph = true;
            }
            else if (reader.NodeType == System.Xml.XmlNodeType.EndElement && reader.LocalName == "p")
            {
                builder.Append('\n');
                inParagraph = false;
            }
            else if (inParagraph && reader.NodeType is System.Xml.XmlNodeType.Text or System.Xml.XmlNodeType.CDATA)
            {
                builder.Append(reader.Value);
            }
        }
        return builder.ToString();
    }

    private static string ExtractPptx(string path, int maxChars)
    {
        using var zip = ZipFile.OpenRead(path);
        var slides = zip.Entries
            .Where(item => Regex.IsMatch(item.FullName, @"^ppt/slides/slide\d+\.xml$", RegexOptions.IgnoreCase))
            .OrderBy(item => int.Parse(Regex.Match(item.FullName, @"slide(\d+)\.xml", RegexOptions.IgnoreCase).Groups[1].Value));
        var builder = new StringBuilder();
        var slideNumber = 0;
        foreach (var slide in slides)
        {
            if (builder.Length >= maxChars) break;
            slideNumber++;
            builder.Append("[幻灯片 ").Append(slideNumber).Append("] ");
            if (TooLarge(slide, builder)) continue;
            using var stream = slide.Open();
            using var reader = System.Xml.XmlReader.Create(stream, SafeXmlSettings);
            var inText = false;
            while (builder.Length < maxChars && reader.Read())
            {
                if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.LocalName == "t") inText = true;
                else if (reader.NodeType == System.Xml.XmlNodeType.EndElement && reader.LocalName == "t") { builder.Append(' '); inText = false; }
                else if (inText && reader.NodeType is System.Xml.XmlNodeType.Text or System.Xml.XmlNodeType.CDATA)
                    builder.Append(reader.Value);
            }
        }
        return builder.ToString();
    }

    private static string ExtractXlsx(string path, int maxChars)
    {
        XNamespace sheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        using var zip = ZipFile.OpenRead(path);
        var builder = new StringBuilder();
        var shared = new List<string>();
        var sharedEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (sharedEntry is not null && !TooLarge(sharedEntry, builder))
        {
            using var stream = sharedEntry.Open();
            using var reader = System.Xml.XmlReader.Create(stream, SafeXmlSettings);
            var current = new StringBuilder();
            var inItem = false;
            var total = 0;
            while (total < maxChars && reader.Read())
            {
                if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.LocalName == "si")
                {
                    inItem = true; current.Clear();
                }
                else if (reader.NodeType == System.Xml.XmlNodeType.EndElement && reader.LocalName == "si")
                {
                    var value = current.ToString();
                    shared.Add(value); total += value.Length; inItem = false; current.Clear();
                }
                else if (inItem && reader.NodeType is System.Xml.XmlNodeType.Text or System.Xml.XmlNodeType.CDATA)
                {
                    current.Append(reader.Value);
                }
            }
        }

        var worksheets = zip.Entries
            .Where(item => Regex.IsMatch(item.FullName, @"^xl/worksheets/sheet\d+\.xml$", RegexOptions.IgnoreCase))
            .OrderBy(item => int.Parse(Regex.Match(item.FullName, @"sheet(\d+)\.xml", RegexOptions.IgnoreCase).Groups[1].Value));
        foreach (var worksheet in worksheets)
        {
            if (builder.Length >= maxChars) break;
            builder.AppendLine($"[工作表 {worksheet.FullName}]");
            if (TooLarge(worksheet, builder)) continue;
            using var stream = worksheet.Open();
            using var reader = System.Xml.XmlReader.Create(stream, SafeXmlSettings);
            var cells = new List<string>();
            var inCell = false; var inInline = false;
            var cellType = string.Empty; var value = string.Empty; var inline = new StringBuilder();
            while (builder.Length < maxChars && reader.Read())
            {
                if (reader.NodeType == System.Xml.XmlNodeType.Element)
                {
                    switch (reader.LocalName)
                    {
                        case "row": cells.Clear(); break;
                        case "c": inCell = true; cellType = reader.GetAttribute("t") ?? string.Empty; value = string.Empty; inline.Clear(); break;
                        case "v": if (inCell) value = reader.ReadElementContentAsString(); break;
                        case "is": inInline = true; break;
                        case "t": if (inInline) inline.Append(reader.ReadElementContentAsString()); break;
                    }
                }
                else if (reader.NodeType == System.Xml.XmlNodeType.EndElement)
                {
                    if (reader.LocalName == "is") inInline = false;
                    else if (reader.LocalName == "c" && inCell)
                    {
                        if (cellType == "s" && int.TryParse(value, out var index) && index < shared.Count) cells.Add(shared[index]);
                        else if (cellType == "inlineStr") cells.Add(inline.ToString());
                        else if (value.Length > 0) cells.Add(value);
                        inCell = false;
                    }
                    else if (reader.LocalName == "row")
                    {
                        if (cells.Count > 0) builder.AppendLine(string.Join("\t", cells));
                        cells.Clear();
                    }
                }
            }
        }
        return builder.ToString();
    }

    private static string StripMarkup(string markup)
    {
        var text = Regex.Replace(markup, @"<(script|style)[^>]*>[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        return Regex.Replace(text, @"[ \t]{2,}", " ").Trim();
    }

    private static string StripRtf(string rtf)
    {
        var text = Regex.Replace(rtf, @"\\(?:[a-zA-Z]+-?\d*|\'[0-9a-fA-F]{2})", " ");
        return Regex.Replace(text, @"[{}]", string.Empty).Trim();
    }

    /// <summary>Returns a data URL suitable for an OpenAI image_url / Ollama images field.</summary>
    public string? ReadImageDataUrl(WorkspaceFileEntry entry)
    {
        if (entry.Kind != "image" || entry.Size > MaxImageBytes || !File.Exists(entry.FullPath)) return null;
        try
        {
            var mime = entry.Mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                ? entry.Mime : "image/png";
            return $"data:{mime};base64,{Convert.ToBase64String(File.ReadAllBytes(entry.FullPath))}";
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading image {entry.Name} failed: {exception.Message}");
            return null;
        }
    }

    // ---------------------------------------------------------- generated code

    private static readonly Regex CodeBlockPattern = new(
        @"```([a-zA-Z0-9+#._-]*)[ \t]*\r?\n([\s\S]*?)```",
        RegexOptions.Compiled);

    /// <summary>
    /// Persists fenced code blocks from an assistant answer into the workspace so the user
    /// can open the IDE and actually see/edit what the model wrote. Content hashes prevent
    /// duplicate files when a conversation is re-rendered or compacted.
    /// </summary>
    public int SaveGeneratedCodeBlocks(string markdown, string conversationId)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return 0;
        var safeConversation = Regex.Replace(conversationId ?? string.Empty, @"[^a-zA-Z0-9_-]", string.Empty);
        if (string.IsNullOrEmpty(safeConversation)) safeConversation = "inbox";
        var folder = Path.Combine(ProjectsRoot, "generated", safeConversation);
        var added = 0;

        foreach (Match match in CodeBlockPattern.Matches(markdown))
        {
            var language = match.Groups[1].Value.Trim().ToLowerInvariant();
            var code = match.Groups[2].Value.TrimEnd();
            if (code.Length < 12) continue;
            var extension = Extensions.TryGetValue(language.Split('.')[0], out var mapped) ? mapped : ".txt";
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)))[..10].ToLowerInvariant();
            var name = $"snippet-{hash}{extension}";
            var relative = $"projects/generated/{safeConversation}/{name}";
            lock (gate)
            {
                if (files.Any(entry => entry.RelativePath == relative)) continue;
                var destination = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
                AssertInside(Root, destination);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.WriteAllText(destination, code + Environment.NewLine, new UTF8Encoding(false));
                var entry = new WorkspaceFileEntry
                {
                    Id = "gen-" + hash,
                    Name = name,
                    RelativePath = relative,
                    Size = new FileInfo(destination).Length,
                    Mime = "text/plain",
                    Kind = "code",
                    Source = "generated",
                    ConversationId = safeConversation,
                    CreatedAt = DateTimeOffset.Now.ToString("O")
                };
                Hydrate(entry);
                files.Insert(0, entry);
                added++;
            }
        }

        if (added > 0) lock (gate) SaveManifest();
        return added;
    }

    /// <summary>
    /// Builds the final user prompt: the question first, then one labelled block per
    /// attachment containing its extracted text. Images are only referenced here (their
    /// bytes travel on the vision channel). A shared budget keeps long documents from
    /// exhausting the model's context window.
    /// </summary>
    public string BuildPrompt(
        string question,
        IReadOnlyList<WorkspaceFileEntry> attachments,
        IReadOnlyList<string>? skippedImageIds = null,
        int charBudget = DefaultPromptBudget)
    {
        if (attachments.Count == 0) return question;
        charBudget = Math.Clamp(charBudget, 2_000, MaxTextChars * 2);
        var builder = new StringBuilder();
        var hasLargeFile = false;
        builder.Append("用户提问：")
               .AppendLine(string.IsNullOrWhiteSpace(question) ? "（未填写，请直接分析以下附件）" : question);
        builder.AppendLine();

        for (var index = 0; index < attachments.Count; index++)
        {
            var file = attachments[index];
            var number = index + 1;
            if (file.Kind == "image")
            {
                if (skippedImageIds is not null
                    && skippedImageIds.Contains(file.Id, StringComparer.OrdinalIgnoreCase))
                {
                    builder.Append("【附件").Append(number).Append('：').Append(file.Name)
                           .Append("】（图片超过单次视觉请求大小上限，未随消息发送；文件已保存到工作区：")
                           .Append(file.FullPath).AppendLine("）");
                }
                else
                {
                    builder.Append("【附件").Append(number).Append('：').Append(file.Name)
                           .AppendLine("】（此图片通过 Base64 图像通道一并发送，请结合图像内容回答）");
                }
                continue;
            }

            var remaining = charBudget - builder.Length;
            if (remaining < 200)
            {
                builder.Append("【附件").Append(number).Append('：').Append(file.Name)
                       .Append("】（附件过多，正文因上下文预算省略；完整文件：")
                       .Append(file.FullPath).AppendLine("）");
                continue;
            }

            var large = file.Size > LargeFileNoticeBytes;
            hasLargeFile |= large;
            var body = ReadForPrompt(file, Math.Min(remaining, MaxTextChars));
            if (body is null)
            {
                builder.Append("【附件").Append(number).Append('：').Append(file.Name)
                       .Append("】（此格式暂不支持正文提取，文件已保存到工作区：")
                       .Append(file.FullPath).AppendLine("，可在代码工作区中查看）");
                continue;
            }
            if (body.Length > remaining)
            {
                body = body[..remaining] + "\n…（已按上下文预算截断，完整文件见代码工作区）";
            }

            builder.Append("【附件").Append(number).Append('：').Append(file.Name)
                   .Append(large ? " 的内容如下（大文件，仅摘录部分，完整文件已保存在工作区）" : " 的内容如下")
                   .AppendLine("】：");
            builder.AppendLine(body);
            builder.AppendLine();
        }

        if (hasLargeFile)
        {
            builder.AppendLine("注意：大附件只提供了摘录，不要假设已读到全文；需要更多内容请用 read_file 或在 IDE 中查看。");
        }
        builder.AppendLine("请根据以上附件内容回答「用户提问」。");
        return builder.ToString();
    }

    public object Payload(string? conversationId = null) => new
    {
        root = Root,
        files = List(conversationId)
    };
}
