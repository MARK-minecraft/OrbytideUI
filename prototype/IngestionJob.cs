using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

/// <summary>
/// The lifecycle of one import. The stages mirror what the upstream collector actually does:
/// the file is uploaded, the collector parses it, and only then is it embedded into a
/// workspace. There is no percentage anywhere because the upstream reports none.
/// </summary>
public enum IngestionState
{
    Queued,
    Uploading,
    Parsing,
    Embedding,
    Completed,
    PartiallyFailed,
    Failed,
    Cancelling,
    Cancelled,
    Interrupted
}

/// <summary>What kind of source an import job carries.</summary>
public enum IngestionKind
{
    File,
    Link,
    RawText
}

/// <summary>
/// One import job. The record is the whole truth about a job: it survives a restart, it names
/// the source and the target workspace, and it carries the documents the upstream produced.
/// </summary>
public sealed record IngestionJob
{
    public string JobId { get; set; } = string.Empty;

    public IngestionKind Kind { get; set; }

    /// <summary>Human-readable source: a file path, a link, or a raw-text title.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Workspace slugs the document should end up in. May be empty.</summary>
    public List<string> Workspaces { get; set; } = [];

    /// <summary>Target folder inside the upstream document store, if any.</summary>
    public string? Folder { get; set; }

    /// <summary>Metadata the user filled in (title, author, description, source).</summary>
    public Dictionary<string, string> Metadata { get; set; } = [];

    public IngestionState State { get; set; } = IngestionState.Queued;

    /// <summary>The last thing that actually happened, in plain words for the user.</summary>
    public string? Message { get; set; }

    /// <summary>The upstream error, when there was one.</summary>
    public string? Error { get; set; }

    /// <summary>Document locations the upstream produced, e.g. <c>custom-documents/x.json</c>.</summary>
    public List<string> Locations { get; set; } = [];

    /// <summary>Per-document titles as the collector reported them.</summary>
    public List<string> Titles { get; set; } = [];

    /// <summary>Set when the job failed; the reason the retry would hit again.</summary>
    public string? FailureKind { get; set; }

    /// <summary>
    /// Set when the document was already imported under another name. The job then skips the
    /// upload and only embeds the existing document, so a retry cannot create a second copy
    /// of the same file.
    /// </summary>
    public string? ExistingLocation { get; set; }

    /// <summary>The SHA-256 of the imported source, so a retry can find the copy again.</summary>
    public string? ContentHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>How many times the job has been retried.</summary>
    public int Attempts { get; set; }

    /// <summary>
    /// True when the job can be run again. An interrupted job counts: the app stopped while
    /// it was still going, and the user is the one who decides whether to try again.
    /// </summary>
    public bool CanRetry => State is IngestionState.Failed or IngestionState.PartiallyFailed
        or IngestionState.Cancelled or IngestionState.Interrupted;

    /// <summary>True when the job is still doing something.</summary>
    public bool IsActive => State is IngestionState.Queued or IngestionState.Uploading
        or IngestionState.Parsing or IngestionState.Embedding or IngestionState.Cancelling;
}

/// <summary>
/// The persisted job list. Jobs are written next to the other user data so a restart shows
/// the real history: what finished, what failed, and what was interrupted mid-flight.
/// </summary>
internal sealed class IngestionJobStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string path;
    private readonly object gate = new();

    public IngestionJobStore(string? dataRoot = null)
    {
        var root = dataRoot ?? DataRoot.Resolve();
        Directory.CreateDirectory(root);
        path = Path.Combine(root, "knowledge", "ingestion-jobs.json");
    }

    /// <summary>The file the jobs live in. Exposed so diagnostics can point at it.</summary>
    public string FilePath => path;

    /// <summary>
    /// Reads the saved jobs. A job that was still running when the app stopped is reported as
    /// <see cref="IngestionState.Interrupted"/>: it is not restarted silently, because the
    /// upstream may have completed the upload without the host ever hearing about it.
    /// </summary>
    public List<IngestionJob> Load()
    {
        lock (gate)
        {
            if (!File.Exists(path)) return [];
            try
            {
                var json = File.ReadAllText(path);
                var jobs = JsonSerializer.Deserialize<List<IngestionJob>>(json, Options) ?? [];
                var changed = false;
                foreach (var job in jobs)
                {
                    if (job.IsActive)
                    {
                        job.State = IngestionState.Interrupted;
                        job.Message = "应用上次退出时该任务仍在进行，已标记为中断。";
                        job.Error = "任务在应用退出时被中断。";
                        job.FailureKind = "interrupted";
                        job.UpdatedAt = DateTimeOffset.UtcNow;
                        changed = true;
                    }
                }
                if (changed) Save(jobs);
                return jobs;
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Reading ingestion jobs failed: {exception}");
                return [];
            }
        }
    }

    /// <summary>Writes the job list back to disk.</summary>
    public void Save(List<IngestionJob> jobs)
    {
        lock (gate)
        {
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var json = JsonSerializer.Serialize(jobs, Options);
                var temp = path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Writing ingestion jobs failed: {exception}");
            }
        }
    }

    /// <summary>Adds or replaces one job and persists the list.</summary>
    public void Upsert(IngestionJob job)
    {
        lock (gate)
        {
            var jobs = Load();
            var index = jobs.FindIndex(j => j.JobId == job.JobId);
            if (index >= 0) jobs[index] = job;
            else jobs.Add(job);
            Save(jobs);
        }
    }

    /// <summary>Removes the finished jobs, keeping anything still running or failed.</summary>
    public List<IngestionJob> ClearCompleted()
    {
        lock (gate)
        {
            var jobs = Load();
            var kept = jobs.Where(j => !j.IsActive && j.State != IngestionState.Completed).ToList();
            Save(kept);
            return kept;
        }
    }
}
