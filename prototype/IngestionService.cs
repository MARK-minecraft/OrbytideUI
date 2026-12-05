namespace NativeAssistantPrototype;

/// <summary>
/// What to do when the same content was already imported.
///
/// The upstream has no duplicate detection: every import is written under a fresh UUID, so
/// importing the same file twice produces two documents and two vector sets. The app offers
/// the user the choice instead of deciding for them.
/// </summary>
public enum DuplicatePolicy
{
    /// <summary>Report the duplicate and do not import it yet.</summary>
    Ask,

    /// <summary>Do not import the duplicate.</summary>
    Skip,

    /// <summary>Import it anyway as a separate copy.</summary>
    Keep,

    /// <summary>
    /// Do not upload it again: embed the copy that is already in the library into the target
    /// workspaces. This is the only choice that cannot produce a second copy.
    /// </summary>
    Reembed
}

/// <summary>
/// Runs import jobs and reports what really happened.
///
/// The upstream gives no progress percentage, so this service reports stages only: the file
/// is being uploaded, the collector is parsing it, the document is being embedded. A job that
/// was interrupted by a restart is marked as such instead of being resumed silently, because
/// the collector may already have finished the part the host never heard about.
/// </summary>
internal sealed class IngestionService : IDisposable
{
    /// <summary>
    /// How many imports may run at once. Embedding is CPU and RAM heavy, so a small number
    /// keeps the app responsive and the collector from queueing work it cannot finish.
    /// </summary>
    public const int MaxConcurrentJobs = 2;

    private readonly AnythingClient client;
    private readonly IngestionJobStore store;
    private readonly DocumentIndex index;
    private readonly Action<List<IngestionJob>> onChanged;
    private readonly object gate = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly Dictionary<string, CancellationTokenSource> running = [];
    private readonly ConcurrencyGate slots = new(MaxConcurrentJobs);
    private int active;
    private int queued;

    public IngestionService(
        AnythingClient client,
        Action<List<IngestionJob>> onChanged,
        IngestionJobStore? store = null,
        DocumentIndex? index = null)
    {
        this.client = client;
        this.onChanged = onChanged;
        this.store = store ?? new IngestionJobStore();
        this.index = index ?? new DocumentIndex();
        Jobs = this.store.Load();
    }

    /// <summary>Every job the app knows about, newest last.</summary>
    public List<IngestionJob> Jobs { get; private set; }

    /// <summary>The index of what has already been imported.</summary>
    public DocumentIndex Index => index;

    /// <summary>How many jobs are running right now.</summary>
    public int ActiveCount
    {
        get { lock (gate) return active; }
    }

    /// <summary>How many jobs are waiting for a free slot.</summary>
    public int QueuedCount
    {
        get { lock (gate) return queued; }
    }

    /// <summary>The collector's currently accepted file extensions, refreshed on demand.</summary>
    public async Task<List<string>> AcceptedExtensionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var types = await client.AcceptedFileTypesAsync(cancellationToken);
            return DocumentSafety.ExtensionsFrom(types);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading accepted file types failed: {exception}");
            return [];
        }
    }

    /// <summary>
    /// One file that was checked against the index of earlier imports.
    /// </summary>
    public sealed record DuplicateCandidate
    {
        /// <summary>The local path the user picked.</summary>
        public string Path { get; init; } = string.Empty;

        public string Name { get; init; } = string.Empty;

        /// <summary>The size of the file in bytes.</summary>
        public long Size { get; init; }

        /// <summary>The SHA-256 of the file, lower-case hex.</summary>
        public string Sha256 { get; init; } = string.Empty;

        /// <summary>True when this file was imported before.</summary>
        public bool IsDuplicate { get; init; }

        /// <summary><c>hash</c> when the content matched, <c>name</c> when only the name and size matched.</summary>
        public string? Match { get; init; }

        /// <summary>The upstream location of the earlier import.</summary>
        public string? ExistingLocation { get; init; }

        public string? ExistingTitle { get; init; }

        public DateTimeOffset? ExistingImportedAt { get; init; }

        /// <summary>Why this file is (or is not) a duplicate.</summary>
        public string? Reason { get; init; }
    }

    /// <summary>
    /// Checks a set of local files against the index of earlier imports.
    ///
    /// The content hash is the strong signal: two imports of the same bytes always hash the
    /// same, whatever the upstream named the copy. The file name and size are the weak
    /// signal that catches a re-import whose content changed but whose identity did not.
    ///
    /// The result is only a hint. The upstream library is still the truth about what
    /// exists, and the user decides what to do with a match.
    /// </summary>
    public List<DuplicateCandidate> CheckDuplicates(IEnumerable<string> paths)
    {
        var results = new List<DuplicateCandidate>();
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            long size = 0;
            try
            {
                size = new FileInfo(path).Length;
            }
            catch (Exception)
            {
                // The size is only used for the weak signal; a file that cannot be measured
                // is still checked by hash.
            }

            string hash;
            try
            {
                hash = DocumentSafety.ComputeHash(path);
            }
            catch (Exception exception)
            {
                results.Add(new DuplicateCandidate
                {
                    Path = path,
                    Name = name,
                    Size = size,
                    Reason = $"无法计算内容哈希：{exception.Message}",
                });
                continue;
            }

            var entry = index.FindByHash(hash);
            var match = "hash";
            if (entry is null)
            {
                entry = index.FindByNameAndSize(name, size);
                match = "name";
            }

            results.Add(new DuplicateCandidate
            {
                Path = path,
                Name = name,
                Size = size,
                Sha256 = hash,
                IsDuplicate = entry is not null,
                Match = entry is null ? null : match,
                ExistingLocation = entry?.Location,
                ExistingTitle = entry?.Title,
                ExistingImportedAt = entry?.ImportedAt,
                Reason = entry is null
                    ? null
                    : match == "hash" ? "内容与已有文档完全相同。" : "与已有文档同名且大小相同。",
            });
        }

        return results;
    }

    /// <summary>
    /// What the host decided to do with a set of files.
    /// </summary>
    public sealed class ImportPlan
    {
        /// <summary>Every file that was checked.</summary>
        public List<DuplicateCandidate> Candidates { get; set; } = [];

        /// <summary>The files that were already imported before.</summary>
        public List<DuplicateCandidate> Duplicates { get; set; } = [];

        /// <summary>The files that will be uploaded.</summary>
        public List<string> ToUpload { get; set; } = [];

        /// <summary>The duplicates that will be embedded again instead of uploaded.</summary>
        public List<DuplicateCandidate> ToReembed { get; set; } = [];

        /// <summary>The files that will not be imported at all.</summary>
        public List<DuplicateCandidate> Skipped { get; set; } = [];
    }

    /// <summary>
    /// Decides what to do with a set of files before any of them is imported.
    ///
    /// The decision lives here rather than in the page, because the page must not be able to
    /// talk the host into uploading the same bytes twice without the user having seen the
    /// duplicate. The four policies are the four answers the user can give:
    /// wait for an answer, skip the duplicate, keep a second copy, or embed the copy that is
    /// already in the library instead of uploading it again.
    /// </summary>
    public ImportPlan Plan(IEnumerable<string> paths, DuplicatePolicy policy)
    {
        var candidates = CheckDuplicates(paths);
        var duplicates = candidates.Where(candidate => candidate.IsDuplicate).ToList();
        var fresh = candidates.Where(candidate => !candidate.IsDuplicate).ToList();

        var plan = new ImportPlan
        {
            Candidates = candidates,
            Duplicates = duplicates,
        };

        switch (policy)
        {
            case DuplicatePolicy.Keep:
                // Everything goes in, duplicates included: the user asked for a second copy.
                plan.ToUpload = candidates.Select(candidate => candidate.Path).ToList();
                break;

            case DuplicatePolicy.Reembed:
                plan.ToUpload = fresh.Select(candidate => candidate.Path).ToList();
                plan.ToReembed = duplicates
                    .Where(candidate => !string.IsNullOrWhiteSpace(candidate.ExistingLocation))
                    .ToList();
                plan.Skipped = duplicates
                    .Where(candidate => string.IsNullOrWhiteSpace(candidate.ExistingLocation))
                    .ToList();
                break;

            case DuplicatePolicy.Ask:
            case DuplicatePolicy.Skip:
            default:
                // The duplicates are held back. With "ask" the page still shows them and the
                // user decides; with "skip" they are simply dropped.
                plan.ToUpload = fresh.Select(candidate => candidate.Path).ToList();
                plan.Skipped = duplicates;
                break;
        }

        return plan;
    }

    /// <summary>Queues a set of local files. Each file becomes its own job.</summary>
    public List<IngestionJob> EnqueueFiles(
        IEnumerable<string> paths,
        IEnumerable<string>? workspaces,
        string? folder,
        IDictionary<string, string>? metadata)
    {
        var slugs = (workspaces ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var jobs = new List<IngestionJob>();
        foreach (var path in paths)
        {
            var job = new IngestionJob
            {
                JobId = Guid.NewGuid().ToString("N"),
                Kind = IngestionKind.File,
                Source = path,
                Workspaces = slugs,
                Folder = folder,
                Metadata = metadata is null ? [] : new Dictionary<string, string>(metadata),
                State = IngestionState.Queued,
                Message = "排队等待上传。",
            };
            jobs.Add(job);
            Queue(job);
        }

        return jobs;
    }

    /// <summary>
    /// Queues a file that is already in the library so it only has to be embedded again.
    /// This is the "re-embed" half of the duplicate choice: no second copy is created.
    /// </summary>
    public IngestionJob EnqueueExisting(
        string source,
        string location,
        IEnumerable<string>? workspaces,
        string? contentHash = null)
    {
        var job = new IngestionJob
        {
            JobId = Guid.NewGuid().ToString("N"),
            Kind = IngestionKind.File,
            Source = source,
            ExistingLocation = location,
            ContentHash = contentHash,
            Workspaces = (workspaces ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
            State = IngestionState.Queued,
            Message = "排队等待嵌入已有文档。",
        };
        Queue(job);
        return job;
    }

    /// <summary>Queues one link import.</summary>
    public IngestionJob EnqueueLink(
        string link,
        IEnumerable<string>? workspaces,
        IDictionary<string, string>? metadata)
    {
        var job = new IngestionJob
        {
            JobId = Guid.NewGuid().ToString("N"),
            Kind = IngestionKind.Link,
            Source = link,
            Workspaces = (workspaces ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
            Metadata = metadata is null ? [] : new Dictionary<string, string>(metadata),
            State = IngestionState.Queued,
            Message = "排队等待采集。",
        };
        Queue(job);
        return job;
    }

    /// <summary>Queues one raw-text import.</summary>
    public IngestionJob EnqueueText(
        string text,
        string title,
        IEnumerable<string>? workspaces,
        IDictionary<string, string>? metadata)
    {
        var merged = metadata is null ? new Dictionary<string, string>() : new Dictionary<string, string>(metadata);
        merged["title"] = title;
        var job = new IngestionJob
        {
            JobId = Guid.NewGuid().ToString("N"),
            Kind = IngestionKind.RawText,
            Source = title,
            Workspaces = (workspaces ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
            Metadata = merged,
            State = IngestionState.Queued,
            Message = "排队等待写入。",
        };
        Queue(job);
        return job;
    }

    private void Queue(IngestionJob job)
    {
        lock (gate)
        {
            Jobs.Add(job);
            queued++;
            Save();
        }

        var token = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        lock (gate)
        {
            running[job.JobId] = token;
        }

        _ = Task.Run(() => RunQueuedAsync(job, token.Token), CancellationToken.None);
    }

    /// <summary>
    /// Waits for a free slot and then runs the job.
    ///
    /// The upstream embeds documents on the machine, so running every import at once would
    /// eat every core and leave the app unresponsive. The queue therefore keeps at most
    /// <see cref="MaxConcurrentJobs"/> jobs in flight; the rest wait and are reported as
    /// queued, not as running.
    /// </summary>
    private async Task RunQueuedAsync(IngestionJob job, CancellationToken cancellationToken)
    {
        IDisposable? slot = null;
        try
        {
            slot = await slots.AcquireAsync(cancellationToken);
        }
        catch (Exception)
        {
            slot = null;
        }

        if (slot is null)
        {
            lock (gate)
            {
                queued--;
            }
            Update(job,
                state: IngestionState.Cancelled,
                message: "已取消。",
                error: "任务在开始执行前被取消。",
                failureKind: "cancelled");
            return;
        }

        lock (gate)
        {
            queued--;
            active++;
        }

        try
        {
            await RunJobAsync(job, cancellationToken);
        }
        finally
        {
            lock (gate)
            {
                active--;
                running.Remove(job.JobId);
            }
            slot.Dispose();
        }
    }

    /// <summary>
    /// Runs one job. The stage is written before every upstream call so the UI shows what is
    /// actually happening rather than an invented percentage.
    /// </summary>
    private async Task RunJobAsync(IngestionJob job, CancellationToken cancellationToken)
    {
        try
        {
            switch (job.Kind)
            {
                case IngestionKind.File:
                    await RunFileAsync(job, cancellationToken);
                    break;
                case IngestionKind.Link:
                    await RunLinkAsync(job, cancellationToken);
                    break;
                case IngestionKind.RawText:
                    await RunTextAsync(job, cancellationToken);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            Update(job, state: IngestionState.Cancelled, message: "已取消。", error: "任务被用户取消。", failureKind: "cancelled");
        }
        catch (AnythingApiException exception)
        {
            Update(job, state: IngestionState.Failed, message: "导入失败。", error: exception.Message, failureKind: "api:" + exception.Status);
        }
        catch (Exception exception)
        {
            Update(job, state: IngestionState.Failed, message: "导入失败。", error: exception.Message, failureKind: "unexpected");
        }
    }

    private async Task RunFileAsync(IngestionJob job, CancellationToken cancellationToken)
    {
        // A job that carries an existing location only has to be embedded: the document is
        // already in the library and uploading it again would create a second copy.
        if (!string.IsNullOrWhiteSpace(job.ExistingLocation))
        {
            await RunEmbedOnlyAsync(job, [job.ExistingLocation!], cancellationToken);
            return;
        }

        Update(job, state: IngestionState.Uploading, message: "正在上传文件到本地引擎…");

        var result = await client.UploadAsync(
            job.Source,
            job.Folder,
            job.Workspaces,
            job.Metadata,
            cancellationToken);

        // The upstream answers HTTP 200 with success:false when the collector refused the
        // file, and 500 with the reason. Both are failures, not successes.
        if (!result.Success)
        {
            Update(job,
                state: result.Documents is { Count: > 0 } ? IngestionState.PartiallyFailed : IngestionState.Failed,
                message: result.Documents is { Count: > 0 } ? "部分成功：解析完成但未能全部嵌入。" : "导入失败。",
                error: result.Error ?? "上游未给出失败原因。",
                failureKind: "import");
            ApplyDocuments(job, result.Documents);
            return;
        }

        Update(job, state: IngestionState.Parsing, message: "正在解析并写入文档库…");
        ApplyDocuments(job, result.Documents);

        if (job.Workspaces.Count == 0)
        {
            Update(job, state: IngestionState.Completed, message: "已写入文档库（未嵌入任何知识空间）。", error: null, failureKind: null);
            RecordInIndex(job);
            return;
        }

        Update(job, state: IngestionState.Embedding, message: "正在生成向量并写入知识空间…");
        // The upstream already embedded the documents into the workspaces when
        // addToWorkspaces was supplied, so reaching here means the embedding finished.
        Update(job, state: IngestionState.Completed, message: "已写入文档库并嵌入知识空间。", error: null, failureKind: null);
        RecordInIndex(job);
    }

    /// <summary>
    /// Embeds documents that are already in the library.
    ///
    /// The upstream creates a new row and a new vector set every time a document is added to
    /// a workspace, so the documents that are already members are skipped. That is what
    /// keeps a retry from doubling the vectors of a workspace.
    /// </summary>
    private async Task RunEmbedOnlyAsync(
        IngestionJob job,
        IReadOnlyList<string> locations,
        CancellationToken cancellationToken)
    {
        Update(job, state: IngestionState.Embedding, message: "正在把已有文档嵌入知识空间…");

        var skipped = new List<string>();
        var embedded = new List<string>();

        foreach (var slug in job.Workspaces)
        {
            var members = await client.ListWorkspaceMembersAsync(slug, cancellationToken);
            var existing = new HashSet<string>(
                members.Select(m => m.DocPath ?? string.Empty),
                StringComparer.OrdinalIgnoreCase);

            var adds = locations.Where(location => !existing.Contains(location)).ToList();
            skipped.AddRange(locations.Where(existing.Contains));

            if (adds.Count == 0) continue;

            var result = await client.UpdateEmbeddingsAsync(slug, adds, [], cancellationToken);
            if (result.Error is not null)
            {
                Update(job, state: IngestionState.Failed, message: "嵌入失败。", error: result.Error, failureKind: "embed");
                return;
            }
            embedded.AddRange(adds);
        }

        job.Locations = locations.ToList();
        var message = skipped.Count > 0
            ? $"已嵌入 {embedded.Count} 个文档；{skipped.Count} 个已在知识空间中，未重复生成向量。"
            : "已嵌入知识空间。";
        Update(job, state: IngestionState.Completed, message: message, error: null, failureKind: null);
    }

    /// <summary>
    /// Remembers what was imported, so the same content can be recognised next time.
    /// The hash of the source is computed again here rather than in the bridge: this is the
    /// one place that knows the import really happened.
    /// </summary>
    private void RecordInIndex(IngestionJob job)
    {
        if (job.Locations.Count == 0) return;
        try
        {
            string hash;
            string name;
            long size = 0;
            string? sourcePath = null;
            string? url = null;

            switch (job.Kind)
            {
                case IngestionKind.File:
                    if (!File.Exists(job.Source)) return;
                    hash = DocumentSafety.ComputeHash(job.Source);
                    name = Path.GetFileName(job.Source);
                    size = new FileInfo(job.Source).Length;
                    sourcePath = job.Source;
                    break;
                case IngestionKind.Link:
                    hash = DocumentSafety.ComputeHash(job.Source, "link");
                    name = job.Source;
                    url = job.Source;
                    break;
                case IngestionKind.RawText:
                    var body = job.Metadata.TryGetValue("body", out var text) ? text : string.Empty;
                    hash = DocumentSafety.ComputeHash(body, "text");
                    name = job.Metadata.TryGetValue("title", out var title) ? title : job.Source;
                    break;
                default:
                    return;
            }

            index.Record(new DocumentIndexEntry
            {
                Location = job.Locations[0],
                Name = name,
                Title = job.Titles.FirstOrDefault() ?? name,
                Size = size,
                Sha256 = hash,
                SourcePath = sourcePath,
                Url = url,
                Kind = job.Kind.ToString().ToLowerInvariant(),
                ImportedAt = DateTimeOffset.UtcNow,
            });
            job.ContentHash = hash;
        }
        catch (Exception exception)
        {
            // The index is an aid, not a requirement: a failure here must not fail the import.
            PrototypeLog.Write($"Recording the import in the document index failed: {exception}");
        }
    }

    private async Task RunLinkAsync(IngestionJob job, CancellationToken cancellationToken)
    {
        Update(job, state: IngestionState.Uploading, message: "正在采集链接…");

        var result = await client.UploadLinkAsync(
            [job.Source],
            job.Workspaces,
            job.Metadata,
            cancellationToken);

        if (!result.Success)
        {
            Update(job,
                state: result.Documents is { Count: > 0 } ? IngestionState.PartiallyFailed : IngestionState.Failed,
                message: result.Documents is { Count: > 0 } ? "部分成功：部分链接未能采集。" : "链接采集失败。",
                error: result.Error ?? "上游未给出失败原因。",
                failureKind: "import");
            ApplyDocuments(job, result.Documents);
            return;
        }

        Update(job, state: IngestionState.Parsing, message: "正在解析采集内容…");
        ApplyDocuments(job, result.Documents);

        if (job.Workspaces.Count == 0)
        {
            Update(job, state: IngestionState.Completed, message: "已写入文档库（未嵌入任何知识空间）。", error: null, failureKind: null);
            RecordInIndex(job);
            return;
        }

        Update(job, state: IngestionState.Embedding, message: "正在生成向量并写入知识空间…");
        Update(job, state: IngestionState.Completed, message: "已写入文档库并嵌入知识空间。", error: null, failureKind: null);
        RecordInIndex(job);
    }

    private async Task RunTextAsync(IngestionJob job, CancellationToken cancellationToken)
    {
        Update(job, state: IngestionState.Uploading, message: "正在写入文本…");

        var result = await client.UploadRawTextAsync(
            job.Metadata.TryGetValue("body", out var body) ? body : string.Empty,
            job.Metadata,
            job.Workspaces,
            cancellationToken);

        if (!result.Success)
        {
            Update(job,
                state: result.Documents is { Count: > 0 } ? IngestionState.PartiallyFailed : IngestionState.Failed,
                message: "文本写入失败。",
                error: result.Error ?? "上游未给出失败原因。",
                failureKind: "import");
            ApplyDocuments(job, result.Documents);
            return;
        }

        Update(job, state: IngestionState.Parsing, message: "正在解析文本…");
        ApplyDocuments(job, result.Documents);

        if (job.Workspaces.Count == 0)
        {
            Update(job, state: IngestionState.Completed, message: "已写入文档库（未嵌入任何知识空间）。", error: null, failureKind: null);
            RecordInIndex(job);
            return;
        }

        Update(job, state: IngestionState.Embedding, message: "正在生成向量并写入知识空间…");
        Update(job, state: IngestionState.Completed, message: "已写入文档库并嵌入知识空间。", error: null, failureKind: null);
        RecordInIndex(job);
    }

    /// <summary>Copies the upstream document locations and titles into the job record.</summary>
    private void ApplyDocuments(IngestionJob job, List<AnythingDtos.ParsedDocument>? documents)
    {
        if (documents is null or { Count: 0 }) return;
        lock (gate)
        {
            job.Locations = documents
                .Select(d => d.Location)
                .Where(location => !string.IsNullOrWhiteSpace(location))
                .Select(location => location!)
                .ToList();
            job.Titles = documents
                .Select(d => d.Title)
                .Where(title => !string.IsNullOrWhiteSpace(title))
                .Select(title => title!)
                .ToList();
        }
    }

    /// <summary>
    /// Asks a running job to stop. The upstream has no cancel endpoint for an upload, so the
    /// honest outcome is "the request is abandoned" — the job reports Cancelled, and a job
    /// that already finished keeps its real result.
    /// </summary>
    public bool Cancel(string jobId)
    {
        CancellationTokenSource? source;
        lock (gate)
        {
            running.TryGetValue(jobId, out source);
        }

        if (source is null) return false;

        var job = Find(jobId);
        if (job is null) return false;

        Update(job, state: IngestionState.Cancelling, message: "正在取消…");
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The job finished between the lookup and the cancel; nothing to do.
            return false;
        }

        return true;
    }

    /// <summary>
    /// Runs a failed job again.
    ///
    /// The retry is idempotent on purpose. When the document was already written to the
    /// library, the retry only embeds it again — and even that skips the documents that are
    /// already members of the target workspace, because the upstream would otherwise create
    /// a second row and a second vector set. A retry can therefore never double the
    /// vectors of a workspace.
    /// </summary>
    public IngestionJob? Retry(string jobId)
    {
        var previous = Find(jobId);
        if (previous is null) return null;
        if (!previous.CanRetry) return null;

        var job = new IngestionJob
        {
            JobId = Guid.NewGuid().ToString("N"),
            Kind = previous.Kind,
            Source = previous.Source,
            Workspaces = new List<string>(previous.Workspaces),
            Folder = previous.Folder,
            Metadata = new Dictionary<string, string>(previous.Metadata),
            State = IngestionState.Queued,
            Message = "排队重试。",
            Attempts = previous.Attempts + 1,
            ContentHash = previous.ContentHash,
        };

        // The document already exists in the library: embed it again instead of uploading
        // a second copy of the same content.
        if (previous.Locations.Count > 0)
        {
            job.ExistingLocation = previous.Locations[0];
            job.Locations = new List<string>(previous.Locations);
        }
        else if (!string.IsNullOrWhiteSpace(previous.ContentHash))
        {
            var known = index.FindByHash(previous.ContentHash);
            if (known is not null) job.ExistingLocation = known.Location;
        }

        Queue(job);
        return job;
    }

    /// <summary>Drops the finished jobs from the list.</summary>
    public List<IngestionJob> ClearCompleted()
    {
        lock (gate)
        {
            Jobs = store.ClearCompleted();
            Save();
            return Jobs;
        }
    }

    /// <summary>Finds one job by id.</summary>
    public IngestionJob? Find(string jobId)
    {
        lock (gate)
        {
            return Jobs.FirstOrDefault(j => j.JobId == jobId);
        }
    }

    /// <summary>Applies a state change to a job, persists it and tells the UI.</summary>
    private void Update(
        IngestionJob job,
        IngestionState? state = null,
        string? message = null,
        string? error = null,
        string? failureKind = null)
    {
        lock (gate)
        {
            if (state is not null) job.State = state.Value;
            if (message is not null) job.Message = message;
            job.Error = error;
            job.FailureKind = failureKind;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            if (!job.IsActive && job.FinishedAt is null) job.FinishedAt = DateTimeOffset.UtcNow;
            Save();
        }

        try
        {
            onChanged(Jobs);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Notifying about an ingestion job failed: {exception}");
        }
    }

    private void Save()
    {
        try
        {
            store.Save(Jobs);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Saving ingestion jobs failed: {exception}");
        }
    }

    public void Dispose()
    {
        try
        {
            shutdown.Cancel();
        }
        catch (Exception)
        {
            // Nothing to do while shutting down.
        }
        shutdown.Dispose();
        slots.Dispose();
    }
}
