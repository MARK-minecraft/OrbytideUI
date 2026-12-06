using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// The document half of the AnythingLLM knowledge base: the global library, the documents
/// inside a workspace, and the import jobs that move content in.
///
/// Three rules shape this file. First, the page never names a file on disk: it asks the
/// host to open the native file dialog, and the host reads what the user chose. Second, an
/// import only reports success when the upstream really succeeded — an HTTP 200 with
/// <c>success:false</c> is a failure and is reported as one. Third, the library and the
/// workspace members are two different views of two different upstream shapes, and they are
/// never merged into one list: a document can be in the library without being in a space.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>How many documents one page of the library holds.</summary>
    private const int DocumentPageSize = 50;

    /// <summary>
    /// The library listing as the page sees it. One flat row per document, already enriched
    /// with what the host knows about it (the original size, the workspaces it is embedded
    /// in) and with what the upstream recorded (title, author, source, pinned, watched).
    /// </summary>
    private sealed record DocumentRow
    {
        public string Name { get; init; } = string.Empty;
        public string Location { get; init; } = string.Empty;
        public string Folder { get; init; } = string.Empty;
        public string? Title { get; init; }
        public string? Url { get; init; }
        public string? Id { get; init; }
        public bool Cached { get; init; }
        public bool? CanWatch { get; init; }
        public bool Watched { get; init; }
        public List<int> PinnedWorkspaces { get; init; } = [];
        public string? DocAuthor { get; init; }
        public string? Description { get; init; }
        public string? DocSource { get; init; }
        public string? Published { get; init; }
        public int? WordCount { get; init; }
        public int? TokenCountEstimate { get; init; }
        public long? Size { get; init; }
        public string? Type { get; init; }
        public string? SourcePath { get; init; }
        public List<string> EmbeddedIn { get; init; } = [];
    }

    /// <summary>Cached "which workspaces contain which document" map.</summary>
    private (DateTimeOffset At, Dictionary<string, List<string>> Map)? membership;

    private readonly object membershipGate = new();

    // ---- library ---------------------------------------------------------------

    /// <summary>
    /// Lists the global document library.
    ///
    /// The upstream has two shapes for this: the whole library is a folder tree, and one
    /// folder is a flat page with counters. The host reads the tree — it is the complete
    /// picture — and then filters, searches, sorts and pages it itself, so the page always
    /// gets the same shape and the same counters no matter which folder is open.
    /// </summary>
    private async Task ListAnythingDocumentsAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var folder = GetString(message, "folder");
        var search = GetString(message, "search");
        var sort = GetString(message, "sort");
        var offset = Math.Max(0, GetInt(message, "offset") ?? 0);
        var limit = GetInt(message, "limit");
        var pageSize = limit is > 0 && limit <= 500 ? limit.Value : DocumentPageSize;

        try
        {
            var library = await anything.Client.ListDocumentsAsync(null, null, null, CancellationToken.None);

            var folderNames = new List<string>();
            var rows = new List<DocumentRow>();
            FlattenLibrary(library.LocalFiles, folderNames, rows);
            var folders = FolderPayload(folderNames, rows);

            // The host's own index knows the original size and the file the user picked,
            // which the upstream does not record.
            var known = new Dictionary<string, DocumentIndexEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in ingestion.Index.Entries)
            {
                known[entry.Location] = entry;
            }

            var embeddedIn = await WorkspaceMembershipAsync(CancellationToken.None);

            var filtered = rows.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(folder))
            {
                filtered = filtered.Where(row =>
                    string.Equals(row.Folder, folder, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var needle = search.Trim();
                filtered = filtered.Where(row => Matches(row, needle));
            }

            var sorted = SortRows(filtered.ToList(), sort);
            var totalCount = sorted.Count;
            var page = sorted.Skip(offset).Take(pageSize).ToList();

            var items = page.Select(row => DocumentPayload(row, known, embeddedIn)).ToList();

            Post("anything.documents", new
            {
                ok = true,
                requestId,
                error = (string?)null,
                view = string.IsNullOrWhiteSpace(folder) ? "library" : "folder",
                folder = string.IsNullOrWhiteSpace(folder) ? null : folder,
                folders,
                items,
                itemsCount = items.Count,
                totalCount,
                hasMore = offset + items.Count < totalCount,
                offset,
                limit = pageSize
            });
        }
        catch (AnythingApiException exception)
        {
            Post("anything.documents", new
            {
                ok = false,
                requestId,
                error = exception.ToError(),
                view = "library",
                folder = (string?)null,
                folders = new List<object>(),
                items = new List<object>(),
                itemsCount = 0,
                totalCount = 0,
                hasMore = false,
                offset = 0,
                limit = pageSize
            });
        }
        catch (Exception exception)
        {
            Post("anything.documents", new
            {
                ok = false,
                requestId,
                error = new { status = 0, endpoint = "documents", message = exception.Message },
                view = "library",
                folder = (string?)null,
                folders = new List<object>(),
                items = new List<object>(),
                itemsCount = 0,
                totalCount = 0,
                hasMore = false,
                offset = 0,
                limit = pageSize
            });
        }
    }

    /// <summary>
    /// Turns the upstream folder tree into two flat lists: the folders and the documents.
    /// A file's location is <c>folder/name.json</c>, which is what the embedding and delete
    /// endpoints expect.
    /// </summary>
    private static void FlattenLibrary(AnythingDtos.LibraryEntry? entry, List<string> folders, List<DocumentRow> rows)
    {
        if (entry is null) return;

        if (entry.Type == "folder")
        {
            foreach (var child in entry.Items ?? [])
            {
                if (child.Type == "folder")
                {
                    folders.Add(child.Name ?? string.Empty);
                    FlattenLibrary(child, folders, rows);
                }
                else
                {
                    var name = child.Name ?? string.Empty;
                    var folderName = entry.Name ?? string.Empty;
                    rows.Add(BuildRow(child, name, $"{folderName}/{name}", folderName));
                }
            }
            return;
        }

        // The root is itself a file in the single-folder case.
        var rootName = entry.Name ?? string.Empty;
        rows.Add(BuildRow(entry, rootName, rootName, string.Empty));
    }

    /// <summary>
    /// 文件夹要连"里面有几篇"一起给出。空文件夹以前在文档树里是看不见的，用户刚建完就觉得
    /// 没建成；带上计数，0 篇也能明确写成"空文件夹"。
    /// </summary>
    private static List<object> FolderPayload(List<string> names, List<DocumentRow> rows)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var key = row.Folder ?? string.Empty;
            counts[key] = counts.TryGetValue(key, out var current) ? current + 1 : 1;
        }

        return names.Select(name => (object)new
        {
            name,
            count = counts.TryGetValue(name, out var count) ? count : 0
        }).ToList();
    }

    private static DocumentRow BuildRow(AnythingDtos.LibraryEntry child, string name, string location, string folder) => new()
    {
        Name = name,
        Location = location,
        Folder = folder,
        Title = child.Title,
        Url = child.Url,
        Id = child.Id,
        Cached = child.Cached == true,
        CanWatch = child.CanWatch,
        Watched = child.Watched == true,
        PinnedWorkspaces = child.PinnedWorkspaces ?? [],
        DocAuthor = child.DocAuthor,
        Description = child.Description,
        DocSource = child.DocSource,
        Published = child.Published,
        WordCount = child.WordCount,
        TokenCountEstimate = GetIntFromExtra(child.Extra, "token_count_estimate"),
        Size = GetLong(child.Extra, "size"),
        Type = GetStringFromExtra(child.Extra, "type") ?? child.Type,
    };

    /// <summary>
    /// The row as the page receives it: the upstream metadata plus what the host knows.
    /// </summary>
    private static object DocumentPayload(
        DocumentRow row,
        IReadOnlyDictionary<string, DocumentIndexEntry> known,
        IReadOnlyDictionary<string, List<string>> embeddedIn)
    {
        known.TryGetValue(row.Location, out var entry);
        var spaces = embeddedIn.TryGetValue(row.Location, out var list) ? list : [];

        return new
        {
            name = row.Name,
            location = row.Location,
            folder = row.Folder,
            title = row.Title ?? row.Name,
            url = row.Url,
            id = row.Id,
            cached = row.Cached,
            canWatch = row.CanWatch,
            watched = row.Watched,
            pinnedWorkspaces = row.PinnedWorkspaces,
            docAuthor = row.DocAuthor,
            description = row.Description,
            docSource = row.DocSource,
            published = row.Published,
            wordCount = row.WordCount,
            tokenCountEstimate = row.TokenCountEstimate,
            size = row.Size ?? entry?.Size,
            type = row.Type,
            sourcePath = entry?.SourcePath,
            sha256 = entry?.Sha256,
            importedAt = entry?.ImportedAt.ToString("o"),
            embeddedIn = spaces
        };
    }

    /// <summary>True when a row matches the free-text search.</summary>
    private static bool Matches(DocumentRow row, string needle)
    {
        return Contains(row.Title, needle)
            || Contains(row.Name, needle)
            || Contains(row.DocAuthor, needle)
            || Contains(row.Description, needle)
            || Contains(row.DocSource, needle)
            || Contains(row.Folder, needle);
    }

    private static bool Contains(string? value, string needle)
    {
        return !string.IsNullOrEmpty(value) && value.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Sorts the library. The sort is the page's choice, so the host only has to honour the
    /// ones it knows; an unknown name falls back to the title.
    /// </summary>
    private static List<DocumentRow> SortRows(List<DocumentRow> rows, string? sort) => (sort ?? "name").ToLowerInvariant() switch
    {
        "title" => rows.OrderBy(row => row.Title ?? row.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
        "size" => rows.OrderByDescending(row => row.Size ?? 0).ThenBy(row => row.Title ?? row.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
        "words" => rows.OrderByDescending(row => row.WordCount ?? 0).ThenBy(row => row.Title ?? row.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
        "updated" => rows.OrderByDescending(row => row.Published ?? string.Empty, StringComparer.CurrentCultureIgnoreCase).ToList(),
        _ => rows.OrderBy(row => row.Title ?? row.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
    };

    private static long? GetLong(Dictionary<string, JsonElement>? extra, string key)
    {
        if (extra is null) return null;
        if (!extra.TryGetValue(key, out var value)) return null;
        return value.ValueKind == JsonValueKind.Number ? value.GetInt64() : null;
    }

    private static string? GetStringFromExtra(Dictionary<string, JsonElement>? extra, string key)
    {
        if (extra is null) return null;
        if (!extra.TryGetValue(key, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>
    /// Reads an integer the upstream wrote with a snake_case name, e.g.
    /// <c>token_count_estimate</c>, which the typed client cannot map onto a property.
    /// </summary>
    private static int? GetIntFromExtra(Dictionary<string, JsonElement>? extra, string key)
    {
        if (extra is null) return null;
        if (!extra.TryGetValue(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed)) return parsed;
        return null;
    }

    /// <summary>
    /// Which workspaces contain which document.
    ///
    /// The upstream keeps this in the <c>workspace_documents</c> table, so it has to be read
    /// workspace by workspace. The answer changes only when the user edits a space, so it is
    /// cached for a few seconds instead of being rebuilt for every keystroke in the search box.
    /// </summary>
    private async Task<Dictionary<string, List<string>>> WorkspaceMembershipAsync(CancellationToken cancellationToken)
    {
        lock (membershipGate)
        {
            if (membership is { } cached && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromSeconds(5))
            {
                return cached.Map;
            }
        }

        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var workspaces = await anything.Client.ListWorkspacesAsync(cancellationToken);
            foreach (var workspace in workspaces)
            {
                var slug = workspace.Slug;
                if (string.IsNullOrWhiteSpace(slug)) continue;

                var members = await anything.Client.ListWorkspaceMembersAsync(slug, cancellationToken);
                foreach (var member in members)
                {
                    var location = member.DocPath;
                    if (string.IsNullOrWhiteSpace(location)) continue;
                    if (!map.TryGetValue(location, out var list))
                    {
                        list = [];
                        map[location] = list;
                    }
                    if (!list.Contains(slug)) list.Add(slug);
                }
            }
        }
        catch (Exception exception)
        {
            // The membership is an extra: the library is still usable without it.
            PrototypeLog.Write($"Reading the workspace membership failed: {exception}");
        }

        lock (membershipGate)
        {
            membership = (DateTimeOffset.UtcNow, map);
        }
        return map;
    }

    /// <summary>Asks the collector which file types it can parse, so the dialog filter is real.</summary>
    private async Task ListAnythingDocumentTypesAsync(string requestId)
    {
        try
        {
            var types = await anything.Client.AcceptedFileTypesAsync(CancellationToken.None);
            var extensions = DocumentSafety.ExtensionsFrom(types);
            Post("anything.documents.types", new
            {
                ok = true,
                requestId,
                extensions,
                error = (string?)null
            });
        }
        catch (Exception exception)
        {
            Post("anything.documents.types", new
            {
                ok = false,
                requestId,
                extensions = new List<string>(),
                error = new { status = 0, endpoint = "document/accepted-file-types", message = exception.Message }
            });
        }
    }

    // ---- workspace members ----------------------------------------------------

    /// <summary>
    /// Lists the documents that belong to one workspace.
    ///
    /// This is the second of the two views. The upstream keeps the rows in the
    /// <c>workspace_documents</c> table, so the answer carries the pinned and watched state
    /// and the document metadata, which the library tree does not have.
    /// </summary>
    private async Task ListAnythingWorkspaceMembersAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var slug = GetString(message, "slug");

        if (string.IsNullOrWhiteSpace(slug))
        {
            Post("anything.documents.members", new
            {
                ok = false,
                requestId,
                slug = (string?)null,
                items = new List<object>(),
                itemsCount = 0,
                error = new { status = 0, endpoint = "workspace", message = "请先选择知识空间。" }
            });
            return;
        }

        try
        {
            var members = await anything.Client.ListWorkspaceMembersAsync(slug, CancellationToken.None);
            var items = members.Select(member =>
            {
                var metadata = member.Metadata ?? [];
                return new
                {
                    docId = member.DocId,
                    filename = member.Filename,
                    location = member.DocPath,
                    workspaceId = member.WorkspaceId,
                    pinned = member.Pinned == true,
                    watched = member.Watched == true,
                    createdAt = member.CreatedAt,
                    updatedAt = member.LastUpdatedAt,
                    title = ReadMetadataString(metadata, "title") ?? member.Filename,
                    docAuthor = ReadMetadataString(metadata, "docAuthor"),
                    description = ReadMetadataString(metadata, "description"),
                    docSource = ReadMetadataString(metadata, "docSource"),
                    published = ReadMetadataString(metadata, "published"),
                    url = ReadMetadataString(metadata, "url"),
                    wordCount = ReadMetadataInt(metadata, "wordCount"),
                    tokenCountEstimate = ReadMetadataInt(metadata, "token_count_estimate")
                };
            }).ToList();

            Post("anything.documents.members", new
            {
                ok = true,
                requestId,
                slug,
                items,
                itemsCount = items.Count,
                error = (string?)null
            });
        }
        catch (AnythingApiException exception)
        {
            Post("anything.documents.members", new
            {
                ok = false,
                requestId,
                slug,
                items = new List<object>(),
                itemsCount = 0,
                error = exception.ToError()
            });
        }
        catch (Exception exception)
        {
            Post("anything.documents.members", new
            {
                ok = false,
                requestId,
                slug,
                items = new List<object>(),
                itemsCount = 0,
                error = new { status = 0, endpoint = "workspace", message = exception.Message }
            });
        }
    }

    private static string? ReadMetadataString(Dictionary<string, JsonElement> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static int? ReadMetadataInt(Dictionary<string, JsonElement> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed)) return parsed;
        return null;
    }

    // ---- duplicates -----------------------------------------------------------

    /// <summary>
    /// Checks local files against the index of earlier imports.
    ///
    /// The upstream has no duplicate detection at all: every import is written under a fresh
    /// UUID, so importing the same file twice produces two documents and two vector sets.
    /// The host keeps a fingerprint of every import and reports the matches here, so the user
    /// can decide — skip, keep a copy, or re-embed what is already there.
    /// </summary>
    private void CheckAnythingDocumentDuplicates(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var paths = GetStringList(message, "files");

        try
        {
            var candidates = ingestion.CheckDuplicates(paths);
            var files = candidates.Select(candidate => new
            {
                path = candidate.Path,
                name = candidate.Name,
                size = candidate.Size,
                sha256 = candidate.Sha256,
                isDuplicate = candidate.IsDuplicate,
                match = candidate.Match,
                existingLocation = candidate.ExistingLocation,
                existingTitle = candidate.ExistingTitle,
                existingImportedAt = candidate.ExistingImportedAt?.ToString("o"),
                reason = candidate.Reason
            }).ToList();

            Post("anything.documents.duplicates", new
            {
                ok = true,
                requestId,
                files,
                error = (string?)null
            });
        }
        catch (Exception exception)
        {
            Post("anything.documents.duplicates", new
            {
                ok = false,
                requestId,
                files = new List<object>(),
                error = new { status = 0, endpoint = "document-index", message = exception.Message }
            });
        }
    }

    // ---- preview --------------------------------------------------------------

    /// <summary>
    /// Reads one document out of the local store and sends the page a controlled view of it.
    ///
    /// The page never opens the Anything document page and never receives a path it could
    /// open by itself: the host reads the file, keeps the text, and hands over the body.
    /// </summary>
    private void PreviewAnythingDocument(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var location = GetString(message, "location");

        var preview = DocumentPreview.Read(anything.DocumentsDir, location);
        if (!preview.Ok)
        {
            Post("anything.documents.preview", new
            {
                ok = false,
                requestId,
                error = new { status = 0, endpoint = "documents/preview", message = preview.Error ?? "无法预览该文档。" },
                location,
                title = (string?)null,
                text = "",
                truncated = false,
                wordCount = (int?)null,
                tokenCountEstimate = (int?)null,
                docAuthor = (string?)null,
                description = (string?)null,
                docSource = (string?)null,
                published = (string?)null,
                url = (string?)null,
                canOpenOriginal = false,
                originalPath = (string?)null
            });
            return;
        }

        // The original file is only opened when the user asks for it, and only when the
        // document really came from a file on this machine.
        var original = preview.OriginalPath;
        var canOpen = !string.IsNullOrWhiteSpace(original) && File.Exists(original);

        Post("anything.documents.preview", new
        {
            ok = true,
            requestId,
            error = (string?)null,
            location,
            title = preview.Title,
            text = preview.Text,
            truncated = preview.Truncated,
            wordCount = preview.WordCount,
            tokenCountEstimate = preview.TokenCountEstimate,
            docAuthor = preview.DocAuthor,
            description = preview.Description,
            docSource = preview.DocSource,
            published = preview.Published,
            url = preview.Url,
            canOpenOriginal = canOpen,
            originalPath = canOpen ? original : null
        });
    }

    /// <summary>
    /// Opens the original file of a document in the system's default application.
    ///
    /// This only ever runs after the user pressed the button — the page cannot ask for it on
    /// its own — and only for a file that exists on this machine.
    /// </summary>
    private void OpenAnythingDocument(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var location = GetString(message, "location");

        var preview = DocumentPreview.Read(anything.DocumentsDir, location);
        var original = preview.OriginalPath;

        if (string.IsNullOrWhiteSpace(original) || !File.Exists(original))
        {
            Post("anything.notice", new
            {
                ok = false,
                message = "该文档没有可在本机打开的原文件。"
            });
            _ = requestId;
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(original)
            {
                UseShellExecute = true
            });
            Post("anything.notice", new { ok = true, message = "已在系统默认应用中打开原文件。" });
        }
        catch (Exception exception)
        {
            Post("anything.notice", new { ok = false, message = $"打开原文件失败：{exception.Message}" });
        }
        _ = requestId;
    }

    // ---- import ---------------------------------------------------------------

    /// <summary>
    /// Opens the native file dialog. The page gets back the chosen paths so it can show what
    /// will be imported, but the bytes are read by the host, never by the page.
    /// </summary>
    private void PickAnythingDocuments(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择要加入知识库的文档",
                Multiselect = true,
                CheckFileExists = true,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            var extensions = ingestion.AcceptedExtensionsAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (extensions.Count > 0)
            {
                var filter = string.Join(";", extensions.Select(e => "*" + e));
                dialog.Filter = $"支持的文档 ({filter})|{filter}|所有文件 (*.*)|*.*";
            }

            var files = dialog.ShowDialog() == true ? dialog.FileNames : [];
            Post("anything.documents.picked", new
            {
                ok = true,
                requestId,
                files,
                error = (string?)null
            });
        }
        catch (Exception exception)
        {
            Post("anything.documents.picked", new
            {
                ok = false,
                requestId,
                files = new List<string>(),
                error = new { status = 0, endpoint = "file-dialog", message = exception.Message }
            });
        }
    }

    /// <summary>
    /// Queues local files for import.
    ///
    /// The duplicate policy decides what happens to a file that was imported before:
    /// <c>ask</c> leaves it alone and reports it, <c>skip</c> drops it, <c>keep</c> imports
    /// it as a second copy, and <c>reembed</c> only embeds the copy that is already in the
    /// library — the one choice that cannot produce a duplicate vector set.
    /// </summary>
    private async Task ImportAnythingDocumentsAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var folder = GetString(message, "folder");
        var workspaces = GetStringList(message, "workspaces");
        var metadata = ReadMetadata(message);
        var policy = ParsePolicy(GetString(message, "duplicatePolicy"));

        try
        {
            var paths = GetStringList(message, "files");
            if (paths.Count == 0)
            {
                Post("anything.documents.imported", new
                {
                    ok = false,
                    requestId,
                    jobId = (string?)null,
                    importedCount = 0,
                    skippedCount = 0,
                    duplicates = new List<object>(),
                    error = new { status = 0, endpoint = "document/import", message = "没有选择文件。" }
                });
                return;
            }

            var extensions = await ingestion.AcceptedExtensionsAsync(CancellationToken.None);
            var accepted = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
            var rejected = new List<string>();
            var allowed = new List<string>();
            foreach (var path in paths)
            {
                var check = DocumentSafety.CheckFile(path, accepted.Count > 0 ? accepted : null);
                if (check.Ok) allowed.Add(path);
                else rejected.Add($"{Path.GetFileName(path)}：{check.Reason}");
            }

            if (allowed.Count == 0)
            {
                Post("anything.documents.imported", new
                {
                    ok = false,
                    requestId,
                    jobId = (string?)null,
                    importedCount = 0,
                    skippedCount = 0,
                    duplicates = new List<object>(),
                    error = new { status = 0, endpoint = "document/import", message = string.Join("；", rejected) }
                });
                return;
            }

            // The duplicate check and the policy run on the host, whatever the page asked
            // for: the page cannot talk the host into uploading the same bytes twice
            // without the user having seen the duplicate.
            var plan = ingestion.Plan(allowed, policy);

            var jobs = new List<IngestionJob>();
            if (plan.ToUpload.Count > 0)
            {
                jobs = ingestion.EnqueueFiles(plan.ToUpload, workspaces, string.IsNullOrWhiteSpace(folder) ? null : folder, metadata);
            }

            // "Re-embed" does not upload: it embeds the copy that is already in the library.
            foreach (var candidate in plan.ToReembed)
            {
                jobs.Add(ingestion.EnqueueExisting(
                    candidate.Path,
                    candidate.ExistingLocation!,
                    workspaces,
                    candidate.Sha256));
            }

            var duplicatePayload = plan.Duplicates.Select(candidate => new
            {
                path = candidate.Path,
                name = candidate.Name,
                size = candidate.Size,
                sha256 = candidate.Sha256,
                isDuplicate = candidate.IsDuplicate,
                match = candidate.Match,
                existingLocation = candidate.ExistingLocation,
                existingTitle = candidate.ExistingTitle,
                existingImportedAt = candidate.ExistingImportedAt?.ToString("o"),
                reason = candidate.Reason
            }).ToList();

            var messageText = policy == DuplicatePolicy.Ask && plan.Duplicates.Count > 0
                ? $"有 {plan.Duplicates.Count} 个文件与已有文档重复，已等待你选择处理方式。"
                : policy == DuplicatePolicy.Skip
                    ? $"已跳过 {plan.Skipped.Count} 个重复文件。"
                    : policy == DuplicatePolicy.Reembed
                        ? $"已跳过 {plan.Skipped.Count} 个重复文件，改为重新嵌入 {plan.ToReembed.Count} 个已有文档。"
                        : null;

            Post("anything.documents.imported", new
            {
                ok = true,
                requestId,
                jobId = jobs.Count > 0 ? jobs[0].JobId : null,
                importedCount = jobs.Count,
                skippedCount = plan.Skipped.Count,
                duplicates = duplicatePayload,
                error = rejected.Count > 0
                    ? new { status = 0, endpoint = "document/import", message = string.Join("；", rejected) }
                    : messageText is null ? (object?)null : new { status = 0, endpoint = "document/import", message = messageText }
            });
            SendIngestionJobs();
        }
        catch (Exception exception)
        {
            Post("anything.documents.imported", new
            {
                ok = false,
                requestId,
                jobId = (string?)null,
                importedCount = 0,
                skippedCount = 0,
                duplicates = new List<object>(),
                error = new { status = 0, endpoint = "document/import", message = exception.Message }
            });
        }
    }

    /// <summary>Reads the duplicate policy the page asked for.</summary>
    private static DuplicatePolicy ParsePolicy(string? value) => (value ?? "ask").ToLowerInvariant() switch
    {
        "skip" => DuplicatePolicy.Skip,
        "keep" => DuplicatePolicy.Keep,
        "reembed" => DuplicatePolicy.Reembed,
        _ => DuplicatePolicy.Ask
    };

    /// <summary>Queues one link for collection.</summary>
    private void ImportAnythingLink(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var link = GetString(message, "link");
        var workspaces = GetStringList(message, "workspaces");
        var metadata = ReadMetadata(message);

        var check = DocumentSafety.CheckLink(link);
        if (!check.Ok)
        {
            Post("anything.documents.imported", new
            {
                ok = false,
                requestId,
                jobId = (string?)null,
                importedCount = 0,
                skippedCount = 0,
                duplicates = new List<object>(),
                error = new { status = 0, endpoint = "document/upload-link", message = check.Reason ?? "链接无效。" }
            });
            return;
        }

        var job = ingestion.EnqueueLink(link, workspaces, metadata);
        Post("anything.documents.imported", new
        {
            ok = true,
            requestId,
            jobId = job.JobId,
            importedCount = 1,
            skippedCount = 0,
            duplicates = new List<object>(),
            error = (object?)null
        });
        SendIngestionJobs();
    }

    /// <summary>Queues a block of raw text.</summary>
    private void ImportAnythingText(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var text = GetString(message, "text");
        var title = GetString(message, "title");
        var workspaces = GetStringList(message, "workspaces");
        var metadata = ReadMetadata(message);

        if (string.IsNullOrWhiteSpace(text))
        {
            Post("anything.documents.imported", new
            {
                ok = false,
                requestId,
                jobId = (string?)null,
                importedCount = 0,
                skippedCount = 0,
                duplicates = new List<object>(),
                error = new { status = 0, endpoint = "document/raw-text", message = "文本内容不能为空。" }
            });
            return;
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            Post("anything.documents.imported", new
            {
                ok = false,
                requestId,
                jobId = (string?)null,
                importedCount = 0,
                skippedCount = 0,
                duplicates = new List<object>(),
                error = new { status = 0, endpoint = "document/raw-text", message = "标题不能为空。" }
            });
            return;
        }

        var body = new Dictionary<string, string>(metadata) { ["body"] = text };
        var job = ingestion.EnqueueText(text, title, workspaces, body);
        Post("anything.documents.imported", new
        {
            ok = true,
            requestId,
            jobId = job.JobId,
            importedCount = 1,
            skippedCount = 0,
            duplicates = new List<object>(),
            error = (object?)null
        });
        SendIngestionJobs();
    }

    /// <summary>Reads the metadata object the page sends (title, author, description, source).</summary>
    private static Dictionary<string, string> ReadMetadata(JsonElement message)
    {
        var metadata = new Dictionary<string, string>();
        if (!message.TryGetProperty("metadata", out var element) || element.ValueKind != JsonValueKind.Object) return metadata;
        foreach (var property in element.EnumerateObject())
        {
            var value = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()
                : property.Value.ToString();
            if (!string.IsNullOrWhiteSpace(value)) metadata[property.Name] = value!;
        }
        return metadata;
    }

    // ---- job centre -----------------------------------------------------------

    /// <summary>Sends the whole job list to the page.</summary>
    private void SendIngestionJobs()
    {
        var jobs = ingestion.Jobs;
        Post("anything.jobs", new
        {
            ok = true,
            requestId = (string?)null,
            items = jobs.Select(IngestionJobPayload).ToList(),
            itemsCount = jobs.Count,
            error = (string?)null
        });
    }

    /// <summary>
    /// Called by the ingestion service whenever a job changes. The payload has no request id
    /// because it is a push, not an answer to a question.
    /// </summary>
    private void SendIngestionJobsChanged(List<IngestionJob> jobs)
    {
        Post("anything.jobs", new
        {
            ok = true,
            requestId = (string?)null,
            items = jobs.Select(IngestionJobPayload).ToList(),
            itemsCount = jobs.Count,
            error = (string?)null
        });
    }

    /// <summary>Lists the import jobs.</summary>
    private void ListIngestionJobs(string requestId)
    {
        var jobs = ingestion.Jobs;
        Post("anything.jobs", new
        {
            ok = true,
            requestId,
            items = jobs.Select(IngestionJobPayload).ToList(),
            itemsCount = jobs.Count,
            error = (string?)null
        });
    }

    private static object IngestionJobPayload(IngestionJob job) => new
    {
        jobId = job.JobId,
        kind = job.Kind.ToString().ToLowerInvariant(),
        source = job.Source,
        workspaces = job.Workspaces,
        folder = job.Folder,
        state = job.State.ToString(),
        message = job.Message,
        error = job.Error,
        failureKind = job.FailureKind,
        locations = job.Locations,
        titles = job.Titles,
        attempts = job.Attempts,
        canRetry = job.CanRetry,
        isActive = job.IsActive,
        createdAt = job.CreatedAt.ToString("o"),
        updatedAt = job.UpdatedAt.ToString("o")
    };

    /// <summary>Asks a running job to stop.</summary>
    private void CancelIngestionJob(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var jobId = GetString(message, "jobId");
        var cancelled = ingestion.Cancel(jobId);
        Post("anything.notice", new
        {
            ok = cancelled,
            message = cancelled ? "已请求取消该任务。" : "该任务已结束，无法取消。"
        });
        SendIngestionJobs();
        _ = requestId;
    }

    /// <summary>Runs a failed job again.</summary>
    private void RetryIngestionJob(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var jobId = GetString(message, "jobId");
        var job = ingestion.Retry(jobId);
        Post("anything.notice", new
        {
            ok = job is not null,
            message = job is not null
                ? "已重新排队该任务。"
                : "该任务无法重试（可能仍在进行或已经成功）。"
        });
        SendIngestionJobs();
        _ = requestId;
    }

    /// <summary>Drops the finished jobs.</summary>
    private void ClearIngestionJobs(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var jobs = ingestion.ClearCompleted();
        Post("anything.jobs", new
        {
            ok = true,
            requestId,
            items = jobs.Select(IngestionJobPayload).ToList(),
            itemsCount = jobs.Count,
            error = (string?)null
        });
    }

    // ---- folders, moves, deletes, embedding -----------------------------------

    private async Task CreateAnythingFolderAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var name = GetString(message, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            Post("anything.notice", new { ok = false, message = "文件夹名称不能为空。" });
            return;
        }

        try
        {
            var result = await anything.Client.CreateFolderAsync(name, CancellationToken.None);
            Post("anything.notice", new { ok = result.Success, message = result.Message ?? (result.Success ? "已创建文件夹。" : "创建失败。") });
        }
        catch (Exception exception)
        {
            Post("anything.notice", new { ok = false, message = $"创建文件夹失败：{exception.Message}" });
        }
        await RefreshAnythingDocumentsAsync(requestId);
    }

    private async Task RemoveAnythingFolderAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var name = GetString(message, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            Post("anything.notice", new { ok = false, message = "文件夹名称不能为空。" });
            return;
        }

        try
        {
            var result = await anything.Client.RemoveFolderAsync(name, CancellationToken.None);
            Post("anything.notice", new { ok = result.Success, message = result.Message ?? (result.Success ? "已删除文件夹及其内容。" : "删除失败。") });
        }
        catch (Exception exception)
        {
            Post("anything.notice", new { ok = false, message = $"删除文件夹失败：{exception.Message}" });
        }
        await RefreshAnythingDocumentsAsync(requestId);
    }

    private async Task MoveAnythingDocumentsAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var folder = GetString(message, "folder");
        var locations = GetStringList(message, "locations");
        if (string.IsNullOrWhiteSpace(folder) || locations.Count == 0)
        {
            Post("anything.notice", new { ok = false, message = "请选择目标文件夹和要移动的文档。" });
            return;
        }

        try
        {
            var moves = locations
                .Select(location => (From: location, To: $"{folder}/{Path.GetFileName(location)}"))
                .ToArray();
            var result = await anything.Client.MoveFilesAsync(moves, CancellationToken.None);
            Post("anything.notice", new
            {
                ok = result.Success,
                message = result.Message ?? (result.Success ? "已移动文档。" : "移动失败。")
            });
        }
        catch (Exception exception)
        {
            Post("anything.notice", new { ok = false, message = $"移动失败：{exception.Message}" });
        }
        await RefreshAnythingDocumentsAsync(requestId);
    }

    /// <summary>
    /// Permanently removes documents. The upstream answer only means "the request was
    /// processed", so the library is re-read afterwards and the page is told what is left.
    /// </summary>
    private async Task DeleteAnythingDocumentsAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var locations = GetStringList(message, "locations");
        if (locations.Count == 0)
        {
            Post("anything.documents.deleted", new
            {
                ok = false,
                requestId,
                locations = new List<string>(),
                error = new { status = 0, endpoint = "system/remove-documents", message = "没有选择要删除的文档。" }
            });
            return;
        }

        try
        {
            var result = await anything.Client.RemoveDocumentsAsync(locations, CancellationToken.None);
            // The host's own index has to forget the documents too, or the next import of the
            // same file would be reported as a duplicate of something that no longer exists.
            if (result.Success)
            {
                foreach (var location in locations)
                {
                    ingestion.Index.Remove(location);
                }
            }

            Post("anything.documents.deleted", new
            {
                ok = result.Success,
                requestId,
                locations,
                error = result.Success ? (string?)null : (result.Message ?? "删除失败。")
            });
        }
        catch (Exception exception)
        {
            Post("anything.documents.deleted", new
            {
                ok = false,
                requestId,
                locations,
                error = new { status = 0, endpoint = "system/remove-documents", message = exception.Message }
            });
        }
        await RefreshAnythingDocumentsAsync(requestId);
    }

    /// <summary>Adds documents to a workspace or removes them from it.</summary>
    private async Task UpdateAnythingEmbeddingsAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var slug = GetString(message, "slug");
        var adds = GetStringList(message, "adds");
        var deletes = GetStringList(message, "deletes");

        if (string.IsNullOrWhiteSpace(slug))
        {
            Post("anything.notice", new { ok = false, message = "请先选择知识空间。" });
            return;
        }

        try
        {
            var result = await anything.Client.UpdateEmbeddingsAsync(slug, adds, deletes, CancellationToken.None);
            Post("anything.notice", new
            {
                ok = true,
                message = deletes.Count > 0 && adds.Count == 0
                    ? "已从知识空间移除文档。"
                    : "已写入知识空间并生成向量。"
            });
        }
        catch (Exception exception)
        {
            Post("anything.notice", new { ok = false, message = $"更新嵌入失败：{exception.Message}" });
        }
        lock (membershipGate)
        {
            membership = null;
        }
        await RefreshAnythingDocumentsAsync(requestId);
    }

    /// <summary>Pins or unpins one document inside a workspace.</summary>
    private async Task PinAnythingDocumentAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var slug = GetString(message, "slug");
        var docPath = GetString(message, "docPath");
        var pinned = GetBool(message, "pinned");

        if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(docPath))
        {
            Post("anything.notice", new { ok = false, message = "请选择知识空间和文档。" });
            return;
        }

        try
        {
            await anything.Client.PinDocumentAsync(slug, docPath, pinned, CancellationToken.None);
            Post("anything.notice", new { ok = true, message = pinned ? "已固定该文档。" : "已取消固定。" });
        }
        catch (Exception exception)
        {
            Post("anything.notice", new { ok = false, message = $"固定失败：{exception.Message}" });
        }
        await RefreshAnythingDocumentsAsync(requestId);
    }

    /// <summary>Re-reads the library and sends it to the page.</summary>
    private async Task RefreshAnythingDocumentsAsync(string requestId)
    {
        try
        {
            var library = await anything.Client.ListDocumentsAsync(null, null, null, CancellationToken.None);
            var folderNames = new List<string>();
            var rows = new List<DocumentRow>();
            FlattenLibrary(library.LocalFiles, folderNames, rows);
            var folders = FolderPayload(folderNames, rows);

            var known = new Dictionary<string, DocumentIndexEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in ingestion.Index.Entries)
            {
                known[entry.Location] = entry;
            }

            var embeddedIn = await WorkspaceMembershipAsync(CancellationToken.None);
            var items = rows.Select(row => DocumentPayload(row, known, embeddedIn)).ToList();

            Post("anything.documents", new
            {
                ok = true,
                requestId,
                error = (string?)null,
                view = "library",
                folder = (string?)null,
                folders,
                items,
                itemsCount = items.Count,
                totalCount = items.Count,
                hasMore = false,
                offset = 0,
                limit = items.Count
            });
        }
        catch (Exception exception)
        {
            Post("anything.documents", new
            {
                ok = false,
                requestId,
                error = new { status = 0, endpoint = "documents", message = exception.Message },
                view = "library",
                folder = (string?)null,
                folders = new List<object>(),
                items = new List<object>(),
                itemsCount = 0,
                totalCount = 0,
                hasMore = false,
                offset = 0,
                limit = 0
            });
        }
    }
}
