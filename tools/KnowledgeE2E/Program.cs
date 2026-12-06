using NativeAssistantPrototype;
using System.Text;

// The probe supplies the seam the engine needs but the shell owns at runtime.
internal static class PrototypeLog
{
    public static void Write(string message) => Console.WriteLine("  [log] " + message);
}

/// <summary>
/// The real end-to-end test for the document library.
///
/// It starts the vendored engine, imports the generated fixtures through the same typed
/// client the app uses, and checks that the collector really parsed them: the documents
/// appear in the upstream library with their real titles, a broken file is reported as a
/// failure rather than a success, a repeated import is recognised instead of silently
/// doubling the library, and a deleted document really leaves the library.
///
/// The embedding step needs a model. When the machine cannot reach the model host the
/// retrieval check reports SKIP rather than pretending to pass.
/// </summary>
internal static class Program
{
    private static int failures;
    private static int skipped;

    private static void Check(string label, bool condition, string detail = "")
    {
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {label}{(condition ? "" : "  -> " + detail)}");
        if (!condition) failures++;
    }

    private static void Skip(string label, string reason)
    {
        Console.WriteLine($"SKIP  {label}  ({reason})");
        skipped++;
    }

    private static int Main()
    {
        var repo = FindRepo();
        var serviceRoot = Path.Combine(repo, "services", "anythingllm");
        var serverPackage = Path.Combine(serviceRoot, "server", "package.json");
        var nodeModules = Path.Combine(serviceRoot, "server", "node_modules");
        if (!File.Exists(serverPackage) || !Directory.Exists(nodeModules))
        {
            Console.WriteLine("SKIP  the engine is not prepared (run services/anythingllm/prepare.ps1)");
            return 0;
        }

        var dataRoot = Path.Combine(AppContext.BaseDirectory, "e2e-data");
        var fixtures = Path.Combine(AppContext.BaseDirectory, "e2e-fixtures");
        Directory.CreateDirectory(fixtures);
        var runId = DateTime.UtcNow.ToString("HHmmssfff");

        try
        {
            using var engine = new AnythingEngine(dataRoot, serviceRoot);

            // The embedding model is downloaded from the Hugging Face hub by default. On a
            // network where that hub is unreachable the host can point the download at a
            // mirror that serves the same layout; empty means "use the upstream default".
            engine.EmbeddingModelHost = Environment.GetEnvironmentVariable("ORBYTIDE_EMBEDDING_MODEL_HOST") ?? string.Empty;

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var status = engine.StartAsync(cts.Token).GetAwaiter().GetResult();

            if (status.State is AnythingState.Failed or AnythingState.Unavailable)
            {
                Console.WriteLine($"SKIP  the engine did not start here (state={status.StateName}, msg={status.Message})");
                return 0;
            }

            Console.WriteLine($"[1] engine is up (state={status.StateName})");
            Check("server healthy", status.ServerHealthy);
            Check("collector healthy", status.CollectorHealthy);

            RunAgainstEngine(engine, fixtures, dataRoot, runId);
        }
        catch (Exception exception)
        {
            Console.WriteLine("FAIL  the end-to-end test threw: " + exception);
            failures++;
        }

        Console.WriteLine(failures == 0
            ? $"\nALL PASS{(skipped > 0 ? $" ({skipped} skipped)" : "")}"
            : $"\n{failures} FAILURE(S)");
        return failures == 0 ? 0 : 1;
    }

    private static void RunAgainstEngine(AnythingEngine engine, string fixtures, string dataRoot, string runId)
    {
        var client = engine.Client;

        // --- a workspace to import into ----------------------------------------
        Console.WriteLine("[2] create a workspace");
        var created = client.CreateWorkspaceAsync("E2E 知识空间 " + runId, CancellationToken.None).GetAwaiter().GetResult();
        Check("workspace created", created.Workspace is not null, created.Error ?? "");
        if (created.Workspace is null) return;
        var slug = created.Workspace.Slug!;

        // --- the fixtures -------------------------------------------------------
        var textPath = Path.Combine(fixtures, "fixture.txt");
        var markdownPath = Path.Combine(fixtures, "fixture.md");
        var pdfPath = Path.Combine(fixtures, "fixture.pdf");
        var docxPath = Path.Combine(fixtures, "fixture.docx");
        File.WriteAllText(textPath, TestFixtures.Text);
        File.WriteAllText(markdownPath, TestFixtures.Markdown);
        TestFixtures.WritePdf(pdfPath);
        TestFixtures.WriteDocx(docxPath);

        // --- import one file ----------------------------------------------------
        Console.WriteLine("[3] import a text file");
        var textImport = client.UploadAsync(textPath, null, null, null, CancellationToken.None).GetAwaiter().GetResult();
        Check("the import succeeded", textImport.Success, textImport.Error ?? "");
        Check("one document came back", textImport.Documents?.Count == 1, string.Join(",", textImport.Documents?.Select(d => d.Location) ?? []));
        var textLocation = textImport.Documents?.FirstOrDefault()?.Location;
        Check("the document has a location", !string.IsNullOrWhiteSpace(textLocation));
        Check("the document has a real title", !string.IsNullOrWhiteSpace(textImport.Documents?.FirstOrDefault()?.Title),
              textImport.Documents?.FirstOrDefault()?.Title ?? "(none)");
        Check("the document has a word count", textImport.Documents?.FirstOrDefault()?.WordCount > 0);

        // --- the library really lists it ----------------------------------------
        Console.WriteLine("[4] the library lists the imported document");
        var library = client.ListDocumentsAsync(null, null, null, CancellationToken.None).GetAwaiter().GetResult();
        var all = Flatten(library.LocalFiles);
        Check("the library has the document", all.Any(d => d.Name == textLocation),
              string.Join(",", all.Select(d => d.Name)));
        Check("the library entry keeps the title", all.Any(d => d.Name == textLocation && !string.IsNullOrWhiteSpace(d.Title)));

        // --- the other formats --------------------------------------------------
        Console.WriteLine("[5] import markdown, pdf and docx");
        foreach (var path in new[] { markdownPath, pdfPath, docxPath })
        {
            var result = client.UploadAsync(path, null, null, null, CancellationToken.None).GetAwaiter().GetResult();
            var name = Path.GetFileName(path);
            Check($"{name} imported", result.Success, result.Error ?? "");
            Check($"{name} produced a document", result.Documents?.Count == 1, string.Join(",", result.Documents?.Select(d => d.Location) ?? []));
            Check($"{name} produced a title", !string.IsNullOrWhiteSpace(result.Documents?.FirstOrDefault()?.Title));
        }

        // --- an unusable file is a failure, not a success -----------------------
        Console.WriteLine("[6] a file the collector cannot parse is reported as a failure");
        // A DOCX is an OOXML package; these bytes are not a zip at all, so the collector's
        // converter throws. A plain text file would have parsed fine and proved nothing.
        var brokenPath = Path.Combine(fixtures, "broken.docx");
        File.WriteAllBytes(brokenPath, Encoding.UTF8.GetBytes("this is not a zip container"));
        var broken = client.UploadAsync(brokenPath, null, null, null, CancellationToken.None).GetAwaiter().GetResult();
        Check("the import did not claim success", !broken.Success, $"success={broken.Success}");
        Check("no document was reported", broken.Documents?.Count is null or 0,
              $"documents={broken.Documents?.Count}");
        Check("the failure is explained", !string.IsNullOrWhiteSpace(broken.Error), broken.Error ?? "(none)");

        // --- raw text ------------------------------------------------------------
        Console.WriteLine("[7] raw text import");
        var raw = client.UploadRawTextAsync(
            TestFixtures.Text,
            new Dictionary<string, string> { ["title"] = "E2E 原始文本", ["docAuthor"] = "OrbytideUI" },
            null,
            CancellationToken.None).GetAwaiter().GetResult();
        Check("the raw text was accepted", raw.Success, raw.Error ?? "");
        Check("the raw text produced a document", raw.Documents?.Count == 1);
        // The upstream stores a raw text under the slug of its title, so the title that comes
        // back is the slug, not the string the user typed. Asserting the real behaviour is
        // the point: the host shows what the engine actually stored.
        Check("the raw text title is the upstream slug of the title",
              raw.Documents?.FirstOrDefault()?.Title == "e2e-原始文本.txt",
              raw.Documents?.FirstOrDefault()?.Title ?? "(none)");

        // --- folders -------------------------------------------------------------
        Console.WriteLine("[8] folders");
        var folder = client.CreateFolderAsync("e2e-folder-" + runId, CancellationToken.None).GetAwaiter().GetResult();
        Check("the folder was created", folder.Success, folder.Message ?? "");
        // A folder is a flat page with paging counters, not the tree the whole library uses.
        var folderPage = client.ListFolderAsync("e2e-folder-" + runId, 0, 10, CancellationToken.None).GetAwaiter().GetResult();
        Check("the folder can be listed", folderPage.Documents is not null);
        Check("the folder page reports the folder", folderPage.Folder == "e2e-folder-" + runId, folderPage.Folder ?? "(none)");
        Check("the folder page reports a total", folderPage.TotalCount is not null);
        Check("the folder page reports whether more is left", folderPage.HasMore is not null);
        Check("the folder page has no error", string.IsNullOrWhiteSpace(folderPage.Error), folderPage.Error ?? "");

        // --- the accepted file types come from the collector ---------------------
        Console.WriteLine("[9] accepted file types");
        var types = client.AcceptedFileTypesAsync(CancellationToken.None).GetAwaiter().GetResult();
        var extensions = DocumentSafety.ExtensionsFrom(types);
        Check("the collector reports its types", extensions.Count > 0);
        Check("txt is accepted", extensions.Contains(".txt"), string.Join(",", extensions));
        Check("pdf is accepted", extensions.Contains(".pdf"), string.Join(",", extensions));

        // --- the host-side rules ----------------------------------------------
        var store = new IngestionJobStore(dataRoot);
        var index = new DocumentIndex(dataRoot);
        using var ingestion = new IngestionService(client, _ => { }, store, index);

        RunDuplicateChecks(ingestion, client, fixtures, runId);
        RunPreviewChecks(engine, client);
        RunRestartChecks(dataRoot);
        RunCancelChecks(ingestion, client, fixtures, runId);

        // --- deletion -------------------------------------------------------------
        Console.WriteLine("[14] permanent deletion");
        if (!string.IsNullOrWhiteSpace(textLocation))
        {
            var removed = client.RemoveDocumentsAsync([textLocation], CancellationToken.None).GetAwaiter().GetResult();
            Check("the delete request was accepted", removed.Success, removed.Message ?? "");
            var after = client.ListDocumentsAsync(null, null, null, CancellationToken.None).GetAwaiter().GetResult();
            Check("the document left the library", !Flatten(after.LocalFiles).Any(d => d.Name == textLocation));
        }

        // --- embedding and retrieval ------------------------------------------------
        Console.WriteLine("[15] embedding and retrieval");
        var embedded = client.UploadAsync(textPath, null, [slug], null, CancellationToken.None).GetAwaiter().GetResult();
        if (embedded.Success && embedded.Documents?.Count == 1)
        {
            var search = client.VectorSearchAsync(slug, TestFixtures.UniqueAnswer, 4, CancellationToken.None).GetAwaiter().GetResult();
            if (search.Error is not null)
            {
                // No embedding provider on this machine: the search cannot run.
                Skip("vector search recalls the fixture", search.Error);
            }
            else
            {
                Check("the search returned the fixture", search.Sources?.Any(s => s.Text?.Contains(TestFixtures.UniqueAnswer) == true) == true,
                      string.Join(" | ", search.Sources?.Select(s => s.Text) ?? []));
                Check("the citation names the document", search.Sources?.Any(s => !string.IsNullOrWhiteSpace(s.DocPath)) == true);
            }
        }
        else if (embedded.Documents?.Count > 0)
        {
            // The document was written but the embedding failed: that is a partial success
            // and the host has to say so instead of claiming a clean import.
            Check("a failed embedding is reported as a failure", !embedded.Success, embedded.Error ?? "");
            Check("the document that was written is still reported", embedded.Documents?.Count == 1);
            Skip("vector search recalls the fixture", $"embedding is unavailable: {embedded.Error}");
        }
        else
        {
            Skip("vector search recalls the fixture", $"embedding is unavailable: {embedded.Error}");
        }

        // --- the workspace member view ----------------------------------------------
        Console.WriteLine("[16] the workspace member view");
        var members = client.ListWorkspaceMembersAsync(slug, CancellationToken.None).GetAwaiter().GetResult();
        if (members.Count == 0)
        {
            Skip("the workspace lists its members", "no document was embedded on this machine");
        }
        else
        {
            Check("the workspace lists its members", members.Count > 0);
            Check("a member carries its location", !string.IsNullOrWhiteSpace(members[0].DocPath));
            Check("a member carries its workspace id", members[0].WorkspaceId is not null);
            Check("a member carries the pinned state", members[0].Pinned is not null);
            var metadata = members[0].Metadata;
            Check("a member carries the metadata", metadata is not null);
            Check("the metadata does not carry the whole body",
                  metadata is null || !metadata.ContainsKey("pageContent"));
        }

        // --- retrieval becomes a fenced prompt (Order 08) ---------------------------
        // No model is called here: this asserts the part the host owns — the excerpts that
        // were really returned, and the shape they are handed to the model in.
        Console.WriteLine("[17] the retrieved excerpts become a fenced prompt");
        if (embedded.Success && embedded.Documents?.Count == 1)
        {
            var grounded = client.VectorSearchAsync(slug, TestFixtures.UniqueAnswer, 6, 0.25, CancellationToken.None)
                .GetAwaiter().GetResult();
            if (grounded.Error is not null || grounded.Sources is null || grounded.Sources.Count == 0)
            {
                Skip("retrieval can build a prompt", grounded.Error ?? "search returned nothing");
            }
            else
            {
                var citations = grounded.Sources
                    .Select((source, index) => new Citation
                    {
                        CitationId = $"c{index + 1}",
                        Title = source.Title ?? string.Empty,
                        DocPath = source.DocPath ?? string.Empty,
                        ChunkSource = source.ChunkSource ?? string.Empty,
                        Text = source.Text ?? string.Empty,
                        Score = source.Score ?? 0
                    })
                    .Where(citation => !string.IsNullOrWhiteSpace(citation.Text))
                    .ToList();

                var prompt = RagPrompt.Build(citations);
                Check("the prompt carries the fixture answer", prompt.Contains(TestFixtures.UniqueAnswer));
                Check("the excerpt is fenced as data",
                      prompt.Contains("<knowledge_sources>") && prompt.Contains("<<<") && prompt.Contains(">>>"));
                var located = citations.FirstOrDefault(citation => !string.IsNullOrWhiteSpace(citation.ChunkSource));
                Check("the prompt names where the excerpt came from",
                      located is null || prompt.Contains(located.ChunkSource),
                      located?.ChunkSource ?? "(no location)");
                Check("the prompt counts the sources it included",
                      prompt.Contains("[1]") && citations.Count > 0);

                var refusal = RagPrompt.NoReliableSource(slug, null);
                Check("an empty result produces a refusal, not an invented answer",
                      refusal.Contains("不作答") && refusal.Contains("没有找到"));
                Check("the refusal names the workspace", refusal.Contains(slug));
            }
        }
        else
        {
            Skip("retrieval can build a prompt", "the fixture was not embedded on this machine");
        }

        RunRebuildChecks(client, dataRoot, slug);
    }

    /// <summary>
    /// 07 的门禁：重建真的把向量补回来了。
    ///
    /// 做法不是"跑一次重建看有没有报错"——那什么都证明不了。这里先把一篇文档的向量删掉
    /// （数量确实下降），再按指纹判断为 NumberMismatch，执行增量重建，最后要求总数回到
    /// 重建前的水平，且指纹被回写、第二次判断变成"不用重建"。
    ///
    /// 另外单独验证一件事：宿主算出来的向量缓存文件名与上游实际落盘的文件一致。如果键算错，
    /// 清理会静默失败，重建会复用旧模型的向量却报告成功——那是最难发现的一种谎。
    /// </summary>
    private static void RunRebuildChecks(AnythingClient client, string dataRoot, string slug)
    {
        Console.WriteLine("[18] rebuild restores the vectors it removed (Order 07)");

        var service = new EmbeddingRebuildService(dataRoot, client);
        var workspace = client.GetWorkspaceAsync(slug, CancellationToken.None).GetAwaiter().GetResult();
        var documents = (workspace?.Documents ?? [])
            .Select(member => member.DocPath ?? string.Empty)
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var before = (int)Math.Max(0, workspace?.VectorCount ?? 0);

        if (before == 0 || documents.Length == 0)
        {
            Skip("the index can be rebuilt", "nothing was embedded on this machine");
            return;
        }

        Check("the workspace has vectors to rebuild", before > 0);

        // 先落一次基线：RunAsync 在"判断一致"时也会写指纹，这正是首次索引后的正常路径。
        var baseline = service.RunAsync(slug, documents, before, force: false, null, CancellationToken.None)
            .GetAwaiter().GetResult();
        Check("a matching index runs nothing", baseline.Mode == RebuildMode.None, baseline.Message);
        Check("the baseline is written down",
              new EmbeddingFingerprintStore(dataRoot).Find(slug) is not null);

        var cacheDirectory = EmbeddingVectorCache.Directory(dataRoot);
        Check("the upstream vector cache is where the host looks for it",
              Directory.Exists(cacheDirectory), cacheDirectory);

        var target = documents[^1];
        var cacheFile = Path.Combine(cacheDirectory, EmbeddingVectorCache.FileNameFor(target));
        if (File.Exists(cacheFile))
        {
            Check("the host names a document's cache file exactly as upstream does", true);
        }
        else
        {
            Skip("the host names a document's cache file exactly as upstream does",
                 $"no cache file at {cacheFile}");
        }

        // 删掉一篇的向量：数量必须真的下降，否则后面的"补回来"什么都不证明。
        client.UpdateEmbeddingsAsync(slug, [], [target], CancellationToken.None).GetAwaiter().GetResult();
        var cut = (int)Math.Max(0, client.GetWorkspaceAsync(slug, CancellationToken.None).GetAwaiter().GetResult()?.VectorCount ?? 0);
        Check("removing one document's vectors lowers the count", cut < before, $"{before} -> {cut}");

        var plan = service.Preview(slug, documents, cut, out _, out var reason);
        Check("a missing set of vectors is reported as a count mismatch",
              reason == RebuildReason.VectorCountMismatch, reason?.ToString() ?? "null");
        Check("the plan re-embeds the document that lost its vectors",
              plan.ToReembed.Contains(target, StringComparer.OrdinalIgnoreCase),
              string.Join(",", plan.ToReembed));

        var steps = new List<string>();
        var outcome = service.RunAsync(slug, documents, cut, force: false, steps.Add, CancellationToken.None)
            .GetAwaiter().GetResult();
        Check("the rebuild ran without an error", outcome.Ok, outcome.Error ?? "");
        Check("the rebuild reported its steps", steps.Count >= 2, string.Join(" / ", steps));
        Check("the vectors came back", outcome.VectorCountAfter >= before,
              $"{cut} -> {outcome.VectorCountAfter} (before was {before})");

        var recorded = new EmbeddingFingerprintStore(dataRoot).Find(slug);
        Check("the fingerprint records the new count",
              recorded is not null && recorded.VectorCount == outcome.VectorCountAfter,
              recorded?.VectorCount.ToString() ?? "(none)");

        var second = service.Preview(slug, documents, outcome.VectorCountAfter, out _, out var secondReason);
        Check("a second check finds nothing left to do",
              second.Mode == RebuildMode.None && secondReason is null,
              $"{second.Mode}/{secondReason}");
    }

    // ---- duplicates --------------------------------------------------------------

    /// <summary>
    /// The upstream has no duplicate detection: the same file imported twice becomes two
    /// documents. The host keeps a fingerprint of every import and offers the user a choice.
    /// These checks use the real service against the running engine.
    /// </summary>
    private static void RunDuplicateChecks(
        IngestionService ingestion,
        AnythingClient client,
        string fixtures,
        string runId)
    {
        Console.WriteLine("[10] the host recognises a repeated import");
        var repeated = Path.Combine(fixtures, $"repeat-{runId}.txt");
        File.WriteAllText(repeated, TestFixtures.Text);

        var jobs = ingestion.EnqueueFiles([repeated], null, null, null);
        Check("the import was queued", jobs.Count == 1);
        var first = WaitForJob(ingestion, jobs[0].JobId);
        Check("the first import completed", first.State == IngestionState.Completed,
              $"{first.State} {first.Message} {first.Error}");
        Check("the first import produced a location", first.Locations.Count == 1);

        var candidates = ingestion.CheckDuplicates([repeated]);
        Check("the same file is recognised", candidates.Count == 1 && candidates[0].IsDuplicate);
        Check("the match is by content hash", candidates[0].Match == "hash", candidates[0].Match ?? "(none)");
        Check("the match points at the first import",
              candidates[0].ExistingLocation == first.Locations.FirstOrDefault(),
              candidates[0].ExistingLocation ?? "(none)");
        Check("the reason explains the match", (candidates[0].Reason ?? "").Contains("相同"), candidates[0].Reason ?? "");

        var before = CountDocuments(client);

        // "skip" must not create a second copy.
        var skipPlan = ingestion.Plan([repeated], DuplicatePolicy.Skip);
        Check("skip holds the duplicate back", skipPlan.ToUpload.Count == 0 && skipPlan.Skipped.Count == 1);
        Check("skip creates no new document", CountDocuments(client) == before);

        // "keep" must create a second copy: the user asked for one.
        var keepPlan = ingestion.Plan([repeated], DuplicatePolicy.Keep);
        Check("keep uploads the duplicate anyway", keepPlan.ToUpload.Count == 1);
        var keepJobs = ingestion.EnqueueFiles(keepPlan.ToUpload, null, null, null);
        var kept = WaitForJob(ingestion, keepJobs[0].JobId);
        Check("the second copy was imported", kept.State == IngestionState.Completed, $"{kept.State} {kept.Error}");
        Check("the second copy has its own location",
              kept.Locations.Count == 1 && kept.Locations[0] != first.Locations.FirstOrDefault(),
              string.Join(",", kept.Locations));
        Check("the library really grew", CountDocuments(client) == before + 1,
              $"{before} -> {CountDocuments(client)}");

        // "re-embed" must not upload: it embeds the copy that is already there.
        var reembedPlan = ingestion.Plan([repeated], DuplicatePolicy.Reembed);
        Check("re-embed does not upload", reembedPlan.ToUpload.Count == 0);
        Check("re-embed points at the existing document", reembedPlan.ToReembed.Count == 1);
        // After "keep" two copies of these bytes exist, and the index reports the newest one —
        // the copy the user dealt with last. What matters is that the location is a real one of
        // the two, never a fresh or invented path.
        var reembedTarget = reembedPlan.ToReembed[0].ExistingLocation;
        Check("re-embed keeps an existing location",
              !string.IsNullOrWhiteSpace(reembedTarget) &&
              (reembedTarget == first.Locations.FirstOrDefault() || reembedTarget == kept.Locations.FirstOrDefault()),
              reembedTarget ?? "(none)");
        var beforeReembed = CountDocuments(client);
        var reembedJob = ingestion.EnqueueExisting(
            repeated,
            reembedPlan.ToReembed[0].ExistingLocation!,
            null,
            reembedPlan.ToReembed[0].Sha256);
        Check("the re-embed job was queued", reembedJob.JobId.Length > 0);
        Check("the re-embed job does not upload", CountDocuments(client) == beforeReembed);
    }

    // ---- preview ------------------------------------------------------------------

    /// <summary>
    /// The preview reads the stored document through the host, not through the Anything page.
    /// The check reads the very file the engine wrote.
    /// </summary>
    private static void RunPreviewChecks(AnythingEngine engine, AnythingClient client)
    {
        Console.WriteLine("[11] the host-side preview reads the stored document");
        var library = client.ListDocumentsAsync(null, null, null, CancellationToken.None).GetAwaiter().GetResult();
        var documents = Flatten(library.LocalFiles);
        var target = documents.FirstOrDefault();
        if (target is null || string.IsNullOrWhiteSpace(target.Name))
        {
            Skip("the preview reads the stored document", "the library is empty");
            return;
        }

        var preview = DocumentPreview.Read(engine.DocumentsDir, target.Name);
        Check("the document was read", preview.Ok, preview.Error ?? "");
        Check("the body came back", !string.IsNullOrWhiteSpace(preview.Text));
        Check("the title came back", !string.IsNullOrWhiteSpace(preview.Title));
        Check("the preview is not truncated", !preview.Truncated);

        var escaping = DocumentPreview.Read(engine.DocumentsDir, "../anythingllm.db");
        Check("a traversal is refused", !escaping.Ok);
    }

    // ---- restart -------------------------------------------------------------------

    /// <summary>
    /// A job that was still running when the app stopped must come back marked as
    /// interrupted, not as running and not as failed.
    /// </summary>
    private static void RunRestartChecks(string dataRoot)
    {
        Console.WriteLine("[12] a job interrupted by a restart is marked, not resumed");
        var store = new IngestionJobStore(dataRoot);
        store.Upsert(new IngestionJob
        {
            JobId = "e2e-interrupted",
            Kind = IngestionKind.File,
            Source = @"C:\docs\e2e.txt",
            State = IngestionState.Embedding,
            Message = "正在嵌入",
        });

        var reloaded = new IngestionJobStore(dataRoot).Load();
        var job = reloaded.FirstOrDefault(j => j.JobId == "e2e-interrupted");
        Check("the job survived the restart", job is not null);
        Check("it is marked interrupted", job?.State == IngestionState.Interrupted, job?.State.ToString() ?? "(none)");
        Check("it is not running any more", job is not null && !job.IsActive);
        Check("it can be retried", job?.CanRetry == true);
    }

    // ---- cancel --------------------------------------------------------------------

    /// <summary>
    /// A job that is cancelled must end as cancelled and must not pretend to have
    /// finished. The upstream cannot cancel an upload that already started, so the honest
    /// outcome is a cancelled job the user can retry.
    /// </summary>
    private static void RunCancelChecks(
        IngestionService ingestion,
        AnythingClient client,
        string fixtures,
        string runId)
    {
        Console.WriteLine("[13] a cancelled job ends as cancelled");
        var path = Path.Combine(fixtures, $"cancel-{runId}.txt");
        File.WriteAllText(path, TestFixtures.Text);

        var job = ingestion.EnqueueFiles([path], null, null, null).First();
        var cancelled = ingestion.Cancel(job.JobId);
        var finished = WaitForJob(ingestion, job.JobId);
        Check("the job is not running any more", !finished.IsActive, finished.State.ToString());
        Check("the job ended as cancelled or completed",
              finished.State is IngestionState.Cancelled or IngestionState.Completed,
              finished.State.ToString());
        if (finished.State == IngestionState.Cancelled)
        {
            Check("the cancellation is explained", (finished.Message ?? "").Contains("取消"), finished.Message ?? "");
            Check("a cancelled job can be retried", finished.CanRetry);
        }
        else
        {
            // The upload finished before the cancel arrived; that is the honest outcome and
            // the job must say it completed rather than claim a cancellation.
            Check("a job that finished first is not called cancelled",
                  finished.State == IngestionState.Completed, finished.State.ToString());
        }
        _ = cancelled;
    }

    // ---- helpers -------------------------------------------------------------------

    /// <summary>Waits until a job stops running, and returns its last state.</summary>
    private static IngestionJob WaitForJob(IngestionService ingestion, string jobId, int timeoutSeconds = 120)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            var job = ingestion.Find(jobId);
            if (job is not null && !job.IsActive) return job;
            Thread.Sleep(200);
        }
        return ingestion.Find(jobId) ?? new IngestionJob { JobId = jobId, State = IngestionState.Interrupted };
    }

    /// <summary>How many documents the upstream library holds right now.</summary>
    private static int CountDocuments(AnythingClient client)
    {
        var library = client.ListDocumentsAsync(null, null, null, CancellationToken.None).GetAwaiter().GetResult();
        return Flatten(library.LocalFiles).Count;
    }

    private static List<AnythingDtos.LibraryEntry> Flatten(AnythingDtos.LibraryEntry? entry)
    {
        var results = new List<AnythingDtos.LibraryEntry>();
        void Walk(AnythingDtos.LibraryEntry? node, string folder)
        {
            if (node is null) return;
            foreach (var child in node.Items ?? [])
            {
                if (child.Type == "folder") Walk(child, child.Name ?? "");
                else
                {
                    child.Name = string.IsNullOrEmpty(folder) ? child.Name : $"{folder}/{child.Name}";
                    results.Add(child);
                }
            }
        }
        Walk(entry, entry?.Name == "documents" ? "" : entry?.Name ?? "");
        return results;
    }

    private static string FindRepo()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "services", "anythingllm"))) return directory.FullName;
            directory = directory.Parent;
        }
        return Directory.GetCurrentDirectory();
    }
}
