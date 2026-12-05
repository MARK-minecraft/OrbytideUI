using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

/// <summary>
/// One document the app has already imported, with the fingerprint used to recognise it.
///
/// The upstream stores every import under a fresh UUID file name, so the file name alone
/// cannot tell a copy from the original. The content hash can: the same bytes always
/// produce the same SHA-256, no matter when or under which name they were imported.
/// </summary>
internal sealed record DocumentIndexEntry
{
    /// <summary>The upstream location, e.g. <c>custom-documents/x.json</c>.</summary>
    public string Location { get; set; } = string.Empty;

    /// <summary>The stored file name, e.g. <c>x.txt-1f0c….json</c>.</summary>
    public string Name { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    /// <summary>The size of the original source in bytes.</summary>
    public long Size { get; set; }

    /// <summary>SHA-256 of the original source, lower-case hex.</summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>The file the user picked, when the source was a local file.</summary>
    public string? SourcePath { get; set; }

    /// <summary>The link the user gave, when the source was a URL.</summary>
    public string? Url { get; set; }

    /// <summary><c>file</c>, <c>link</c> or <c>text</c>.</summary>
    public string Kind { get; set; } = "file";

    public DateTimeOffset ImportedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// The app's own index of what it has imported.
///
/// The upstream library has no duplicate detection: importing the same file twice produces
/// two documents with two vector sets, and the user has no way to tell them apart. This
/// index keeps the fingerprint of every import next to the user's data, so the app can
/// offer "skip / keep a copy / re-embed" instead of silently doubling the library.
///
/// The index is a hint, not the truth: it can be lost, and the upstream library is still
/// the source of truth for what exists. Entries are therefore only used to *detect* a
/// candidate, never to decide on their own that an import must be skipped.
/// </summary>
internal sealed class DocumentIndex
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string path;
    private readonly object gate = new();
    private readonly List<DocumentIndexEntry> entries;

    public DocumentIndex(string? dataRoot = null)
    {
        var root = dataRoot ?? DataRoot.Resolve();
        Directory.CreateDirectory(root);
        path = Path.Combine(root, "knowledge", "document-index.json");
        entries = Load();
    }

    /// <summary>Where the index lives, so diagnostics can point at it.</summary>
    public string FilePath => path;

    /// <summary>Every known import, newest last.</summary>
    public IReadOnlyList<DocumentIndexEntry> Entries
    {
        get { lock (gate) return entries.ToList(); }
    }

    private List<DocumentIndexEntry> Load()
    {
        lock (gate)
        {
            if (!File.Exists(path)) return [];
            try
            {
                var json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<List<DocumentIndexEntry>>(json, Options) ?? [];
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Reading the document index failed: {exception}");
                return [];
            }
        }
    }

    /// <summary>Writes the index back, atomically enough that a crash cannot truncate it.</summary>
    public void Save()
    {
        lock (gate)
        {
            try
            {
                var directory = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var json = JsonSerializer.Serialize(entries, Options);
                var temp = path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Writing the document index failed: {exception}");
            }
        }
    }

    /// <summary>
    /// Records an import. The same location is replaced rather than duplicated, so a
    /// re-import of the same document does not grow the index. A replaced entry moves to the
    /// end: the list is kept in the order things were recorded, and the lookups rely on it.
    /// </summary>
    public void Record(DocumentIndexEntry entry)
    {
        lock (gate)
        {
            entries.RemoveAll(e => e.Location == entry.Location);
            entries.Add(entry);
            Save();
        }
    }

    /// <summary>
    /// Finds an earlier import with the same content. When several copies share the hash the
    /// newest one wins: that is the copy the user dealt with last, so "重新嵌入" refreshes the
    /// document they are looking at instead of an older twin.
    /// </summary>
    public DocumentIndexEntry? FindByHash(string sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256)) return null;
        lock (gate)
        {
            return entries.LastOrDefault(e =>
                string.Equals(e.Sha256, sha256, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// Finds an earlier import with the same file name and size. This is the weaker signal
    /// used alongside the hash: it catches a re-import whose content changed but whose
    /// identity did not.
    /// </summary>
    public DocumentIndexEntry? FindByNameAndSize(string name, long size)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        lock (gate)
        {
            return entries.LastOrDefault(e =>
                e.Size == size &&
                string.Equals(Path.GetFileNameWithoutExtension(e.Name), Path.GetFileNameWithoutExtension(name),
                    StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Drops the entry of a document that no longer exists.</summary>
    public void Remove(string location)
    {
        lock (gate)
        {
            var removed = entries.RemoveAll(e => e.Location == location);
            if (removed > 0) Save();
        }
    }
}
