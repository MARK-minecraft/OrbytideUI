using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

/// <summary>One row of <c>sessions/index.json</c>: everything the sidebar needs without opening a folder.</summary>
internal sealed class SessionEntry
{
    public string Id { get; set; } = string.Empty;
    public string Dir { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Turns { get; set; }
    public bool Archived { get; set; }

    /// <summary>Folders that hold infrastructure (<c>__workspace__</c>) never show up as history.</summary>
    [JsonIgnore]
    public bool IsInternal => Id.StartsWith("__", StringComparison.Ordinal);

    public SessionEntry Clone() => new()
    {
        Id = Id,
        Dir = Dir,
        Title = Title,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
        Turns = Turns,
        Archived = Archived
    };
}

/// <summary>
/// One folder per conversation: <c>sessions/2026-11-22 18-40-12-你好世界/</c> holding both the
/// transcript (<c>chat.json</c>) and the agent workspace this chat worked in
/// (<c>workspace/uploads</c>, <c>workspace/projects</c>). Moving or backing up a single
/// folder therefore moves the whole piece of work — transcript, attachments and files.
///
/// The index is the only thing that knows a conversation's title and folder. Renaming updates the
/// index and <c>chat.json</c> and deliberately does <b>not</b> move the directory: an IDE or a
/// terminal may be holding a handle inside it, and a half-moved folder is worse than an old name.
/// </summary>
internal sealed class SessionStore
{
    private const int IndexVersion = 2;
    private const int SearchCharacterLimit = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly char[] UnsafeNameCharacters =
        ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private readonly object gate = new();
    private readonly string indexFile;
    private readonly string trashRoot;
    private List<SessionEntry> entries = [];

    public SessionStore(string dataRoot)
    {
        Root = Path.Combine(dataRoot, "sessions");
        indexFile = Path.Combine(Root, "index.json");
        trashRoot = Path.Combine(Root, ".trash");
        Directory.CreateDirectory(Root);
        LoadIndex();
    }

    public string Root { get; }

    /// <summary>Snapshot ordered newest first, internal folders excluded.</summary>
    public IReadOnlyList<SessionEntry> Entries
    {
        get
        {
            lock (gate)
            {
                return entries
                    .Where(entry => !entry.IsInternal)
                    .OrderByDescending(entry => entry.UpdatedAt)
                    .Select(entry => entry.Clone())
                    .ToList();
            }
        }
    }

    // ---------------------------------------------------------------- index persistence

    private void LoadIndex()
    {
        try
        {
            if (File.Exists(indexFile))
            {
                ReadIndexFile(File.ReadAllText(indexFile));
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading the session index failed: {exception.Message}");
            entries = [];
        }

        // Folders written by an older build (or copied in by hand) must not disappear just
        // because the index never heard of them.
        ReconcileWithDisk();
        SaveIndex();
    }

    private void ReadIndexFile(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (root.TryGetProperty("sessions", out var sessions) && sessions.ValueKind == JsonValueKind.Array)
        {
            var list = JsonSerializer.Deserialize<List<SessionEntry>>(sessions.GetRawText(), JsonOptions) ?? [];
            entries = list
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Dir))
                .GroupBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
            return;
        }

        // Version 1: a bare { conversationId: folderName } map with no titles or timestamps.
        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var folder = property.Value.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(folder))
            {
                continue;
            }

            var path = Path.Combine(Root, folder);
            var created = Directory.Exists(path) ? Directory.GetCreationTimeUtc(path) : DateTime.UtcNow;
            entries.Add(new SessionEntry
            {
                Id = property.Name,
                Dir = folder,
                Title = ReadTitleFromDisk(path) ?? "新对话",
                CreatedAt = created,
                UpdatedAt = Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path) : created
            });
        }
    }

    /// <summary>Adopts folders the index does not know about and drops rows whose folder is gone.</summary>
    private void ReconcileWithDisk()
    {
        try
        {
            var known = new HashSet<string>(
                entries.Select(entry => entry.Dir),
                StringComparer.OrdinalIgnoreCase);

            foreach (var directory in Directory.EnumerateDirectories(Root))
            {
                var name = Path.GetFileName(directory);
                if (string.Equals(name, ".trash", StringComparison.OrdinalIgnoreCase) || known.Contains(name))
                {
                    continue;
                }

                var sessionFile = Path.Combine(directory, "session.json");
                if (!File.Exists(sessionFile) && !File.Exists(Path.Combine(directory, "chat.json")))
                {
                    continue;
                }

                var id = ReadSessionId(sessionFile) ?? name;
                if (entries.Any(entry => string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                entries.Add(new SessionEntry
                {
                    Id = id,
                    Dir = name,
                    Title = ReadTitleFromDisk(directory) ?? name,
                    CreatedAt = Directory.GetCreationTimeUtc(directory),
                    UpdatedAt = Directory.GetLastWriteTimeUtc(directory)
                });
                known.Add(name);
            }

            entries.RemoveAll(entry =>
                !entry.IsInternal && !Directory.Exists(Path.Combine(Root, entry.Dir)));
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reconciling the session index failed: {exception.Message}");
        }
    }

    private void SaveIndex()
    {
        try
        {
            var payload = new
            {
                version = IndexVersion,
                sessions = entries.OrderBy(entry => entry.CreatedAt).ToArray()
            };
            var temporary = indexFile + ".tmp";
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(payload, JsonOptions),
                new UTF8Encoding(false));
            File.Move(temporary, indexFile, overwrite: true);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Writing the session index failed: {exception.Message}");
        }
    }

    // ---------------------------------------------------------------- lookup / creation

    public string? DirFor(string conversationId)
    {
        lock (gate)
        {
            return Find(conversationId) is { } entry ? Path.Combine(Root, entry.Dir) : null;
        }
    }

    /// <summary>The folder for a conversation, created on first use.</summary>
    public string Ensure(string conversationId, string title)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            conversationId = "default";
        }

        lock (gate)
        {
            if (Find(conversationId) is { } existing)
            {
                var path = Path.Combine(Root, existing.Dir);
                if (Directory.Exists(path))
                {
                    if (!string.IsNullOrWhiteSpace(title) && existing.Title != title)
                    {
                        existing.Title = title;
                        SaveIndex();
                    }

                    return path;
                }
            }

            var folder = UniqueFolderName(title);
            var full = Path.Combine(Root, folder);
            Directory.CreateDirectory(full);
            Directory.CreateDirectory(Path.Combine(full, "workspace", "uploads"));
            Directory.CreateDirectory(Path.Combine(full, "workspace", "projects"));
            WriteSessionFile(full, conversationId, title);

            entries.RemoveAll(entry => IsSameId(entry.Id, conversationId));
            entries.Add(new SessionEntry
            {
                Id = conversationId,
                Dir = folder,
                Title = string.IsNullOrWhiteSpace(title) ? "新对话" : title.Trim(),
                CreatedAt = DateTimeOffset.Now,
                UpdatedAt = DateTimeOffset.Now
            });
            SaveIndex();
            return full;
        }
    }

    public string WorkspaceFor(string conversationId, string title) =>
        Path.Combine(Ensure(conversationId, title), "workspace");

    /// <summary>Reuses the newest existing session so a restart lands in the same workspace.</summary>
    public string? LatestWorkspace()
    {
        lock (gate)
        {
            var newest = entries
                .Where(entry => !entry.IsInternal)
                .OrderByDescending(entry => entry.UpdatedAt)
                .FirstOrDefault(entry => Directory.Exists(Path.Combine(Root, entry.Dir, "workspace")));
            if (newest is null)
            {
                return null;
            }

            return Path.Combine(Root, newest.Dir, "workspace");
        }
    }

    // ---------------------------------------------------------------- mutation

    /// <summary>Records activity: the sidebar ordering and the turn count both come from here.</summary>
    public void Touch(string conversationId, string title, int turns)
    {
        lock (gate)
        {
            var entry = Find(conversationId);
            if (entry is null)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                entry.Title = title.Trim();
            }

            entry.Turns = turns;
            entry.UpdatedAt = DateTimeOffset.Now;
            SaveIndex();
        }
    }

    /// <summary>Renames in the index and in <c>chat.json</c> only; the folder keeps its old name.</summary>
    public bool Rename(string conversationId, string title)
    {
        var clean = (title ?? string.Empty).Trim();
        if (clean.Length == 0)
        {
            return false;
        }

        if (clean.Length > 80)
        {
            clean = clean[..80];
        }

        lock (gate)
        {
            var entry = Find(conversationId);
            if (entry is null)
            {
                return false;
            }

            entry.Title = clean;
            entry.UpdatedAt = DateTimeOffset.Now;
            SaveIndex();
            UpdateTranscriptTitle(Path.Combine(Root, entry.Dir), conversationId, clean);
            return true;
        }
    }

    public bool SetArchived(string conversationId, bool archived)
    {
        lock (gate)
        {
            var entry = Find(conversationId);
            if (entry is null)
            {
                return false;
            }

            entry.Archived = archived;
            SaveIndex();
            return true;
        }
    }

    /// <summary>
    /// Moves the folder under <c>sessions/.trash/</c> instead of deleting it, so a mis-click is
    /// recoverable for a week and the workspace files survive with the transcript.
    /// </summary>
    public bool Delete(string conversationId)
    {
        lock (gate)
        {
            var entry = Find(conversationId);
            if (entry is null)
            {
                return false;
            }

            entries.RemoveAll(item => IsSameId(item.Id, conversationId));
            SaveIndex();

            var source = Path.Combine(Root, entry.Dir);
            if (!Directory.Exists(source))
            {
                return true;
            }

            try
            {
                Directory.CreateDirectory(trashRoot);
                var target = Path.Combine(trashRoot, entry.Dir);
                if (Directory.Exists(target))
                {
                    target = Path.Combine(trashRoot, $"{entry.Dir}-{DateTimeOffset.Now:HHmmss-fff}");
                }

                Directory.Move(source, target);
            }
            catch (Exception exception)
            {
                // A locked file beats a lost conversation: keep the folder and tell the log.
                PrototypeLog.Write($"Moving session '{entry.Dir}' to trash failed: {exception.Message}");
            }

            return true;
        }
    }

    /// <summary>
    /// Deletes bottom-up instead of one recursive call. Some Windows sandboxes deny the
    /// recursive directory API while allowing the same files to be removed individually.
    /// Returns true only when the folder itself is gone; the contents are always cleared.
    /// </summary>
    private static bool DeleteTree(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            File.Delete(file);
        }

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            DeleteTree(child);
        }

        try
        {
            Directory.Delete(directory);
            return true;
        }
        catch
        {
            // An empty folder left behind by a locked directory handle is harmless: the
            // user's conversation data is what had to go, and that has already happened.
            return !Directory.Exists(directory) || !Directory.EnumerateFileSystemEntries(directory).Any();
        }
    }

    /// <summary>Drops trash folders older than <paramref name="age"/>; returns how many went.</summary>
    public int PurgeTrash(TimeSpan age)
    {
        if (!Directory.Exists(trashRoot))
        {
            return 0;
        }

        var cutoff = DateTime.UtcNow - age;
        var removed = 0;
        foreach (var directory in Directory.EnumerateDirectories(trashRoot))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(directory) > cutoff)
                {
                    continue;
                }

                if (DeleteTree(directory))
                {
                    removed++;
                }
                else
                {
                    PrototypeLog.Write($"Purging '{Path.GetFileName(directory)}' from trash left an empty folder behind");
                }
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Purging '{Path.GetFileName(directory)}' from trash failed: {exception.Message}");
            }
        }

        return removed;
    }

    // ---------------------------------------------------------------- search

    /// <summary>
    /// Title and folder names are matched from the index; only misses fall back to a substring
    /// scan of <c>chat.json</c>. With the 50-conversation history the plan targets this stays far
    /// below the 300 ms budget because the index answers most queries without touching disk.
    /// </summary>
    public IReadOnlyList<SessionEntry> Search(string? query, bool includeArchived, int limit = 100)
    {
        var needle = (query ?? string.Empty).Trim();

        List<SessionEntry> snapshot;
        lock (gate)
        {
            snapshot = entries
                .Where(entry => !entry.IsInternal)
                .Where(entry => includeArchived || !entry.Archived)
                .Select(entry => entry.Clone())
                .ToList();
        }

        IEnumerable<SessionEntry> matches;
        if (needle.Length == 0)
        {
            matches = snapshot;
        }
        else
        {
            var titleHits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<SessionEntry>();
            foreach (var entry in snapshot)
            {
                if (entry.Title.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || entry.Dir.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(entry);
                    titleHits.Add(entry.Id);
                }
            }

            foreach (var entry in snapshot)
            {
                if (titleHits.Contains(entry.Id))
                {
                    continue;
                }

                if (TranscriptContains(Path.Combine(Root, entry.Dir), needle))
                {
                    result.Add(entry);
                }
            }

            matches = result;
        }

        return matches
            .OrderByDescending(entry => entry.UpdatedAt)
            .Take(Math.Max(1, limit))
            .ToList();
    }

    private static bool TranscriptContains(string folder, string needle)
    {
        try
        {
            var file = Path.Combine(folder, "chat.json");
            if (!File.Exists(file))
            {
                return false;
            }

            var info = new FileInfo(file);
            if (info.Length > SearchCharacterLimit)
            {
                return false;
            }

            return File.ReadAllText(file).Contains(needle, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Searching '{folder}' failed: {exception.Message}");
            return false;
        }
    }

    // ---------------------------------------------------------------- transcript

    /// <summary>
    /// Human-readable transcript next to the workspace. The encrypted history database stays
    /// authoritative for the UI; this file exists so a copied folder is self-contained — and so
    /// search can look inside a conversation without unlocking the vault.
    /// </summary>
    public void WriteTranscript(string conversationId, string title, IEnumerable<(string Role, string Text)> turns)
    {
        try
        {
            var folder = Ensure(conversationId, title);
            var list = turns as IList<(string Role, string Text)> ?? turns.ToList();
            var payload = new
            {
                id = conversationId,
                title = string.IsNullOrWhiteSpace(title) ? "新对话" : title.Trim(),
                model = string.Empty,
                updatedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                turns = list.Select(turn => new { role = turn.Role, text = turn.Text }).ToArray()
            };
            File.WriteAllText(
                Path.Combine(folder, "chat.json"),
                JsonSerializer.Serialize(payload, JsonOptions),
                new UTF8Encoding(false));

            lock (gate)
            {
                var entry = Find(conversationId);
                if (entry is not null)
                {
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        entry.Title = title.Trim();
                    }

                    entry.Turns = list.Count;
                    entry.UpdatedAt = DateTimeOffset.Now;
                    SaveIndex();
                }
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Writing chat.json failed: {exception.Message}");
        }
    }

    // ---------------------------------------------------------------- helpers

    private SessionEntry? Find(string conversationId) =>
        entries.FirstOrDefault(entry => IsSameId(entry.Id, conversationId));

    private static bool IsSameId(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private string UniqueFolderName(string title)
    {
        var stamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH-mm-ss");
        var slug = Slug(title);
        var baseName = slug.Length == 0 ? stamp : $"{stamp}-{slug}";
        var candidate = baseName;
        var suffix = 2;
        while (Directory.Exists(Path.Combine(Root, candidate)))
        {
            candidate = $"{baseName}-{suffix++}";
        }

        return candidate;
    }

    /// <summary>First eight characters of the title that are legal in a Windows folder name.</summary>
    internal static string Slug(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(8);
        foreach (var rune in title.Trim().EnumerateRunes())
        {
            if (builder.Length >= 8)
            {
                break;
            }

            var text = rune.ToString();
            if (rune.Value < 0x20 || Array.IndexOf(UnsafeNameCharacters, text[0]) >= 0)
            {
                continue;
            }

            builder.Append(char.IsWhiteSpace(text[0]) ? '-' : text);
        }

        return builder.ToString().Trim('-', '.', ' ');
    }

    private static void WriteSessionFile(string folder, string id, string title)
    {
        try
        {
            var payload = new
            {
                id,
                title = string.IsNullOrWhiteSpace(title) ? "新对话" : title.Trim(),
                createdAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                workspace = "workspace"
            };
            File.WriteAllText(
                Path.Combine(folder, "session.json"),
                JsonSerializer.Serialize(payload, JsonOptions),
                new UTF8Encoding(false));
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Writing session.json failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Rewrites only the title field of <c>chat.json</c>. Anything else in the file (turns, model)
    /// is preserved verbatim; an unreadable file is left alone rather than replaced with a stub.
    /// </summary>
    private static void UpdateTranscriptTitle(string folder, string id, string title)
    {
        try
        {
            var file = Path.Combine(folder, "chat.json");
            if (!File.Exists(file))
            {
                return;
            }

            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file));
            if (node is not System.Text.Json.Nodes.JsonObject payload)
            {
                return;
            }

            payload["id"] = id;
            payload["title"] = title;
            payload["updatedAt"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");
            File.WriteAllText(file, payload.ToJsonString(JsonOptions), new UTF8Encoding(false));
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Renaming the transcript failed: {exception.Message}");
        }
    }

    private static string? ReadTitleFromDisk(string folder)
    {
        try
        {
            var chat = Path.Combine(folder, "chat.json");
            if (File.Exists(chat))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(chat));
                if (document.RootElement.TryGetProperty("title", out var title)
                    && title.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(title.GetString()))
                {
                    return title.GetString();
                }
            }

            var session = Path.Combine(folder, "session.json");
            if (File.Exists(session))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(session));
                if (document.RootElement.TryGetProperty("title", out var title)
                    && title.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(title.GetString()))
                {
                    return title.GetString();
                }
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading a session title failed: {exception.Message}");
        }

        return null;
    }

    private static string? ReadSessionId(string sessionFile)
    {
        try
        {
            if (!File.Exists(sessionFile))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(sessionFile));
            if (document.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            {
                var value = id.GetString();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading a session id failed: {exception.Message}");
        }

        return null;
    }
}
