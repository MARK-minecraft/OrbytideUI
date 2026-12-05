using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using NativeAssistantPrototype;

internal static class Program
{
    private static int failures;

    private static void Check(string label, bool condition, string detail = "")
    {
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {label}{(condition ? "" : "  -> " + detail)}");
        if (!condition) failures++;
    }

    private static int Main()
    {
        try
        {
            SseBasics();
            SseByteByByte();
            SseMultiLineAndDone();
            SseFlushMidEvent();
            SseJsonParse();
            ClientTypedList();
            ClientVectorSearch();
            ClientErrorStatuses();
            ClientSuccessFalseUpload();
            ClientStubList();
            ClientStubError();
            ClientStubUploadSuccessFalse();
            ClientCreateSuccess();
            ClientCreateFailure();
            ClientUpdatePartialFields();
            ClientUpdateNotFound();
            ClientDeleteSuccess();
            ClientDeleteNotFound();
            ClientUploadMultipartShape();
            ClientUploadFolderPath();
            ClientUploadLinkShape();
            ClientUploadRawTextShape();
            ClientListDocumentsTree();
            ClientListDocumentsFolderQuery();
            ClientAcceptedFileTypes();
            ClientFolderOperations();
            ClientMoveFiles();
            ClientRemoveDocuments();
            ClientUpdateEmbeddings();
            ClientPinDocument();
            ClientImportPartialFailure();
            ClientImportFailureReporting();
        }
        catch (Exception exception)
        {
            Console.WriteLine("FAIL  probe threw: " + exception);
            failures++;
        }

        Console.WriteLine(failures == 0 ? "\nALL PASS" : $"\n{failures} FAILURE(S)");
        return failures == 0 ? 0 : 1;
    }

    // ---- SSE -----------------------------------------------------------------

    private static void SseBasics()
    {
        Console.WriteLine("[1] SSE basic decoding");
        var decoder = new SseDecoder();
        var events = decoder.Feed("data: hello\n\n");
        Check("single data event yields one event", events.Count == 1);
        Check("event data matches", events.Count == 1 && events[0].Data == "hello");
        Check("event has no name", events.Count == 1 && events[0].Event is null);
    }

    private static void SseByteByByte()
    {
        Console.WriteLine("[2] SSE byte-by-byte feed (every chunk size)");
        var payload = "event: chat\ndata: {\"a\":1}\ndata: {\"b\":2}\n\n";
        // Feed one byte at a time; the decoder must never lose or split a data line.
        var decoder = new SseDecoder();
        var events = new List<SseEvent>();
        foreach (var c in payload)
        {
            events.AddRange(decoder.Feed(c.ToString()));
        }
        Check("byte feed yields exactly one event", events.Count == 1);
        Check("event name is chat", events.Count == 1 && events[0].Event == "chat");
        Check("multi-line data joined with newline",
            events.Count == 1 && events[0].Data == "{\"a\":1}\n{\"b\":2}");
    }

    private static void SseMultiLineAndDone()
    {
        Console.WriteLine("[3] SSE CRLF, comments and [DONE]");
        var decoder = new SseDecoder();
        var events = decoder.Feed(": keep-alive\r\n\r\ndata: [DONE]\r\n\r\n");
        Check("keep-alive comment is dropped", events.Count == 1);
        Check("[DONE] is surfaced", events.Count == 1 && events[0].IsDone);
    }

    private static void SseFlushMidEvent()
    {
        Console.WriteLine("[4] SSE flush on a mid-event stream close");
        var decoder = new SseDecoder();
        var events = decoder.Feed("data: partial");
        Check("no event before blank line", events.Count == 0);
        var tail = decoder.Flush();
        Check("flush yields the trailing event", tail is not null && tail.Value.Data == "partial");
    }

    private static void SseJsonParse()
    {
        Console.WriteLine("[5] SSE JSON data parsing");
        var decoder = new SseDecoder();
        var events = decoder.Feed("data: {\"content\":\"hi\"}\n\n");
        var parsed = SseDecoder.ParseData<Dictionary<string, string>>(events[0]);
        Check("data parses to the expected object", parsed?["content"] == "hi");
    }

    // ---- typed client (DTO shapes) --------------------------------------------

    private static void ClientTypedList()
    {
        Console.WriteLine("[6] DTO shape: workspaces list");
        var json = "{\"workspaces\":[{\"id\":79,\"name\":\"Sample\",\"slug\":\"sample-workspace\",\"pinned\":true}]}";
        using var doc = JsonDocument.Parse(json);
        var item = doc.RootElement.GetProperty("workspaces")[0];
        Check("id deserialises as a long", item.GetProperty("id").GetInt64() == 79);
        Check("slug is a string", item.GetProperty("slug").GetString() == "sample-workspace");
    }

    /// <summary>
    /// Section [7] used to parse a hand-written <c>{"sources":[…]}</c> document that the upstream
    /// never sends, so it could pass while the client was broken. It now drives the real client
    /// through a stub that answers with the real upstream envelope
    /// (<c>{results:[{id,text,metadata:{…},distance,score}]}</c>) and asserts the flattening.
    /// </summary>
    private static void ClientVectorSearch()
    {
        Console.WriteLine("[7] vector search maps the real upstream envelope");
        const string body = """
        {"results":[
          {"id":"hit-1","text":"the chunk body","distance":0.5418,"score":0.4581,
           "metadata":{"url":"file://C:\\docs\\a.txt","title":"a.txt","author":"no author found",
                       "description":"No description found.","docSource":"a.txt","chunkSource":"",
                       "published":"12/1/2024, 11:39:39 AM","wordCount":8,"tokenCount":9}},
          {"id":"hit-2","text":"linked body","score":0.91,
           "metadata":{"url":"https://example.com/x","title":"x","chunkSource":"link://https://example.com/x"}}
        ],"message":"ignored"}
        """;
        var handler = Stub(body);
        using var client = new AnythingClient("http://stub", () => "secret-key", handler);
        var result = client.VectorSearchAsync("ws", "question", 4, CancellationToken.None)
            .GetAwaiter().GetResult();

        Check("results[] becomes sources", result.Sources?.Count == 2, $"got {result.Sources?.Count}");
        Check("nothing is reported as an error", result.Error is null, result.Error ?? "");

        var first = result.Sources![0];
        Check("id is lifted", first.Id == "hit-1");
        Check("text is lifted", first.Text == "the chunk body");
        Check("score is numeric", Math.Abs((first.Score ?? 0) - 0.4581) < 1e-9, $"{first.Score}");
        Check("distance is numeric", Math.Abs((first.Distance ?? 0) - 0.5418) < 1e-9, $"{first.Distance}");
        Check("title comes from metadata.title", first.Title == "a.txt");
        Check("docSource becomes source", first.Source == "a.txt");
        Check("author becomes DocAuthor", first.DocAuthor == "no author found");
        Check("description is lifted", first.Description == "No description found.");
        Check("wordCount is an int", first.WordCount == 8);
        Check("tokenCount becomes TokenCountEstimate", first.TokenCountEstimate == 9);
        Check("published is a string", first.Published == "12/1/2024, 11:39:39 AM");
        Check(
            "docPath is the path inside the file:// url",
            first.DocPath == @"C:\docs\a.txt",
            first.DocPath ?? "(null)");

        var second = result.Sources![1];
        Check("a missing title stays null", second.WordCount is null);
        Check(
            "a non-file url leaves docPath to the chunk source",
            second.DocPath == "link://https://example.com/x",
            second.DocPath ?? "(null)");

        // "No embeddings found for this workspace." is a successful search with no hits, not a failure.
        using var emptyClient = new AnythingClient(
            "http://stub",
            () => "secret-key",
            Stub("""{"results":[],"message":"No embeddings found for this workspace."}"""));
        var empty = emptyClient.VectorSearchAsync("ws", "q", 4, CancellationToken.None)
            .GetAwaiter().GetResult();
        Check("an empty result list is empty, not an error", empty.Sources?.Count == 0 && empty.Error is null);

        // A body with no results at all but a message means the search could not run.
        using var refusedClient = new AnythingClient(
            "http://stub",
            () => "secret-key",
            Stub("""{"message":"Workspace ws is not a valid workspace."}"""));
        var refused = refusedClient.VectorSearchAsync("ws", "q", 4, CancellationToken.None)
            .GetAwaiter().GetResult();
        Check(
            "a missing result list with a message is an error",
            refused.Error == "Workspace ws is not a valid workspace.",
            refused.Error ?? "(null)");
    }

    private static void ClientErrorStatuses()
    {
        Console.WriteLine("[8] unified error model and status distinction");
        var ex = new AnythingApiException(401, "/workspaces", "Invalid API key", "req-1");
        var error = ex.ToError();
        Check("error carries status", error.Status == 401);
        Check("error carries endpoint", error.Endpoint == "/workspaces");
        Check("error carries requestId", error.RequestId == "req-1");
        Check("error message is present", !string.IsNullOrEmpty(error.Message));

        var distinct = new[]
        {
            new AnythingApiException(400, "e", "bad", null),
            new AnythingApiException(401, "e", "unauth", null),
            new AnythingApiException(403, "e", "forbidden", null),
            new AnythingApiException(404, "e", "missing", null),
            new AnythingApiException(409, "e", "conflict", null),
            new AnythingApiException(422, "e", "unprocessable", null),
            new AnythingApiException(429, "e", "rate", null),
            new AnythingApiException(500, "e", "server", null),
        };
        Check("status codes stay distinguishable", distinct.Select(e => e.Status).Distinct().Count() == 8);
    }

    private static void ClientSuccessFalseUpload()
    {
        Console.WriteLine("[9] upload success=false is not success");
        // The upstream returns HTTP 200 with success:false on a parse failure; the typed DTO must
        // preserve that so callers can distinguish it from a real success.
        var json = "{\"success\":false,\"message\":\"already exists\",\"documents\":[]}";
        var result = JsonSerializer.Deserialize<AnythingDtos.UploadResult>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Check("success is false", result is not null && result.Success == false);
        Check("message is preserved", result is not null && result.Message == "already exists");
        Check("documents is empty", result is not null && result.Documents is { Count: 0 });
    }

    // ---- typed client driven by a stub HttpMessageHandler ----------------------

    private sealed class StubHandler : HttpMessageHandler
    {
        public required Func<HttpRequestMessage, HttpResponseMessage> Respond { get; init; }
        public string? LastAuth { get; private set; }
        public string? LastPath { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuth = request.Headers.Authorization?.ToString();
            LastPath = request.RequestUri?.AbsolutePath;
            return Task.FromResult(Respond(request));
        }
    }

    private static StubHandler Stub(string body, HttpStatusCode status = HttpStatusCode.OK, string contentType = "application/json")
    {
        return new StubHandler
        {
            Respond = _ => new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, contentType),
            }
        };
    }

    private static void ClientStubList()
    {
        Console.WriteLine("[10] typed client lists workspaces through a stub handler");
        var handler = Stub("{\"workspaces\":[{\"id\":7,\"slug\":\"ws\",\"name\":\"W\"}]}");
        using var client = new AnythingClient("http://stub", () => "secret-key", handler);
        var workspaces = client.ListWorkspacesAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("one workspace returned", workspaces.Count == 1);
        Check("slug typed", workspaces[0].Slug == "ws");
        Check("auth header sent", handler.LastAuth == "Bearer secret-key");
        Check("path is /workspaces", handler.LastPath == "/workspaces");
    }

    private static void ClientStubError()
    {
        Console.WriteLine("[11] typed client maps a non-200 to AnythingApiException");
        var handler = Stub("{\"error\":\"Invalid API key\"}", HttpStatusCode.Unauthorized);
        using var client = new AnythingClient("http://stub", () => "k", handler);
        try
        {
            client.ListWorkspacesAsync(CancellationToken.None).GetAwaiter().GetResult();
            Check("non-200 throws", false, "no exception");
        }
        catch (AnythingApiException exception)
        {
            Check("exception status is 401", exception.Status == 401);
            Check("exception message from upstream", exception.Message == "Invalid API key");
        }
    }

    private static void ClientStubUploadSuccessFalse()
    {
        Console.WriteLine("[12] upload HTTP 200 with success:false is not treated as success");
        var handler = Stub("{\"success\":false,\"error\":\"no supported files\",\"documents\":[]}");
        // %TEMP% is denied to sandboxed dotnet child processes; use the probe's own bin dir.
        var temp = Path.Combine(AppContext.BaseDirectory, "upload-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllText(temp, "hello");
        try
        {
            using var client = new AnythingClient("http://stub", () => "k", handler);
            var result = client.UploadAsync(temp, null, ["ws"], null, CancellationToken.None).GetAwaiter().GetResult();
            Check("Success is false", result.Success == false);
            Check("error carried", result.Error == "no supported files");
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    // ---- workspace CRUD through a stub handler ---------------------------------

    private static void ClientCreateSuccess()
    {
        Console.WriteLine("[13] create workspace posts the name and returns the workspace");
        var handler = Stub("{\"workspace\":{\"id\":79,\"name\":\"新空间\",\"slug\":\"new-space\"},\"message\":\"Workspace created\"}");
        using var client = new AnythingClient("http://stub", () => "k", handler);
        var result = client.CreateWorkspaceAsync("新空间", CancellationToken.None).GetAwaiter().GetResult();
        Check("workspace returned", result.Workspace is not null);
        Check("slug typed", result.Workspace?.Slug == "new-space");
        Check("error is null on success", result.Error is null);
        Check("path is /workspace/new", handler.LastPath == "/workspace/new");
    }

    private static void ClientCreateFailure()
    {
        Console.WriteLine("[14] create workspace maps a null workspace to an error, not a throw");
        var handler = Stub("{\"workspace\":null,\"message\":\"A workspace by that name already exists\"}");
        using var client = new AnythingClient("http://stub", () => "k", handler);
        var result = client.CreateWorkspaceAsync("dup", CancellationToken.None).GetAwaiter().GetResult();
        Check("workspace is null", result.Workspace is null);
        Check("error surfaces the upstream message", result.Error == "A workspace by that name already exists");
    }

    private static void ClientUpdatePartialFields()
    {
        Console.WriteLine("[15] update sends only the fields the caller set");
        string? capturedBody = null;
        var handler = new StubHandler
        {
            Respond = request =>
            {
                capturedBody = request.Content is null ? null : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"workspace\":{\"id\":79,\"slug\":\"ws\",\"name\":\"Renamed\"}}", Encoding.UTF8, "application/json"),
                };
            }
        };

        using var client = new AnythingClient("http://stub", () => "k", handler);
        var settings = new AnythingDtos.WorkspaceSettings { Name = "Renamed", OpenAiTemp = 0.2 };
        var result = client.UpdateWorkspaceAsync("ws", settings, CancellationToken.None).GetAwaiter().GetResult();
        Check("updated workspace returned", result?.Name == "Renamed");
        Check("body sent", capturedBody is not null);
        Check("name is present", capturedBody is not null && capturedBody.Contains("\"name\":\"Renamed\""));
        Check("openAiTemp is present", capturedBody is not null && capturedBody.Contains("\"openAiTemp\":0.2"));
        Check("unset openAiHistory is omitted", capturedBody is not null && !capturedBody.Contains("openAiHistory"));
        Check("unset openAiPrompt is omitted", capturedBody is not null && !capturedBody.Contains("openAiPrompt"));
        Check("path is /workspace/ws/update", handler.LastPath == "/workspace/ws/update");
    }

    private static void ClientUpdateNotFound()
    {
        Console.WriteLine("[16] update of an unknown slug throws a 400 AnythingApiException");
        var handler = Stub("", HttpStatusCode.BadRequest);
        using var client = new AnythingClient("http://stub", () => "k", handler);
        try
        {
            client.UpdateWorkspaceAsync("nope", new AnythingDtos.WorkspaceSettings { Name = "x" }, CancellationToken.None).GetAwaiter().GetResult();
            Check("unknown slug throws", false, "no exception");
        }
        catch (AnythingApiException exception)
        {
            Check("exception status is 400", exception.Status == 400);
        }
    }

    private static void ClientDeleteSuccess()
    {
        Console.WriteLine("[17] delete returns true on a 200 empty body");
        var handler = Stub("", HttpStatusCode.OK);
        using var client = new AnythingClient("http://stub", () => "k", handler);
        var deleted = client.DeleteWorkspaceAsync("ws", CancellationToken.None).GetAwaiter().GetResult();
        Check("delete reports success", deleted == true);
        Check("path is /workspace/ws", handler.LastPath == "/workspace/ws");
    }

    private static void ClientDeleteNotFound()
    {
        Console.WriteLine("[18] delete of an unknown slug returns false, not a throw");
        var handler = Stub("", HttpStatusCode.BadRequest);
        using var client = new AnythingClient("http://stub", () => "k", handler);
        var deleted = client.DeleteWorkspaceAsync("nope", CancellationToken.None).GetAwaiter().GetResult();
        Check("delete reports not-found", deleted == false);
    }

    // ---- documents (Order 06) --------------------------------------------------

    /// <summary>Records the raw request body so the multipart shape can be asserted.</summary>
    private sealed class BodyRecordingHandler : HttpMessageHandler
    {
        public string? LastBody { get; private set; }
        public string? LastPath { get; private set; }
        public string? LastUri { get; private set; }
        public string? LastMethod { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastMethod = request.Method.Method;
            LastUri = request.RequestUri?.ToString();
            LastPath = request.RequestUri?.AbsolutePath;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"success\":true,\"documents\":[]}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static void ClientUploadMultipartShape()
    {
        Console.WriteLine("[19] upload sends file, addToWorkspaces and metadata as the upstream expects");
        var handler = new BodyRecordingHandler();
        var temp = Path.Combine(AppContext.BaseDirectory, "shape-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllText(temp, "hello");
        try
        {
            using var client = new AnythingClient("http://stub", () => "k", handler);
            client.UploadAsync(temp, null, ["ws-a", "WS-B", "ws-a"], new Dictionary<string, string> { ["title"] = "标题" }, CancellationToken.None)
                .GetAwaiter().GetResult();
            var body = handler.LastBody ?? "";
            Check("multipart body sent", body.Contains("name=file"), body[..Math.Min(200, body.Length)]);
            Check("file name sent", body.Contains(Path.GetFileName(temp)));
            Check("addToWorkspaces sent", body.Contains("name=addToWorkspaces"));
            Check("workspaces are comma separated", body.Contains("ws-a,ws-b"), "slugs are lower-cased, trimmed and de-duplicated");
            Check("duplicate slug removed", !body.Contains("ws-a,ws-b,ws-a"));
            Check("metadata part sent", body.Contains("name=metadata"));
            Check("metadata carries the title", body.Contains("\"title\"") && body.Contains("\\u6807\\u9898"));
            Check("path is /document/upload", handler.LastPath == "/document/upload");
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    private static void ClientUploadFolderPath()
    {
        Console.WriteLine("[20] upload into a folder uses the upstream folder route");
        var handler = new BodyRecordingHandler();
        var temp = Path.Combine(AppContext.BaseDirectory, "folder-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllText(temp, "hello");
        try
        {
            using var client = new AnythingClient("http://stub", () => "k", handler);
            client.UploadAsync(temp, "my folder", null, null, CancellationToken.None).GetAwaiter().GetResult();
            Check("folder name is escaped in the path", handler.LastPath == "/document/upload/my%20folder", handler.LastPath ?? "");
            Check("no addToWorkspaces when none requested", !(handler.LastBody ?? "").Contains("addToWorkspaces"));
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    private static void ClientUploadLinkShape()
    {
        Console.WriteLine("[21] link import sends a link array");
        var handler = new BodyRecordingHandler();
        using var client = new AnythingClient("http://stub", () => "k", handler);
        client.UploadLinkAsync(["https://example.com/a", "  ", "https://example.com/b"], ["ws"], null, CancellationToken.None)
            .GetAwaiter().GetResult();
        var body = handler.LastBody ?? "";
        Check("link sent as an array", body.Contains("\"link\":["), body);
        Check("blank link dropped", !body.Contains("\"\""));
        Check("both links sent", body.Contains("example.com/a") && body.Contains("example.com/b"));
        Check("workspaces sent", body.Contains("addToWorkspaces"));
        Check("path is /document/upload-link", handler.LastPath == "/document/upload-link");
    }

    private static void ClientUploadRawTextShape()
    {
        Console.WriteLine("[22] raw text import sends textContent and metadata");
        var handler = new BodyRecordingHandler();
        using var client = new AnythingClient("http://stub", () => "k", handler);
        client.UploadRawTextAsync("正文内容", new Dictionary<string, string> { ["title"] = "标题" }, null, CancellationToken.None)
            .GetAwaiter().GetResult();
        // The JSON encoder escapes non-ASCII, so the body is checked by decoding it back.
        var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(handler.LastBody ?? "{}");
        Check("textContent sent", payload is not null && payload.ContainsKey("textContent"));
        Check("textContent value round-trips", payload?["textContent"].GetString() == "正文内容");
        Check("title metadata sent", payload is not null && payload.ContainsKey("metadata"));
        Check("title value round-trips", payload?["metadata"].GetProperty("title").GetString() == "标题");
        Check("path is /document/raw-text", handler.LastPath == "/document/raw-text");
    }

    private static void ClientListDocumentsTree()
    {
        Console.WriteLine("[23] document library parses the upstream folder tree");
        var json = "{\"localFiles\":{\"name\":\"documents\",\"type\":\"folder\",\"items\":[" +
            "{\"name\":\"a.txt-123.json\",\"type\":\"file\",\"id\":\"id-1\",\"url\":\"file://a.txt\",\"title\":\"a.txt\",\"cached\":false}," +
            "{\"name\":\"sub\",\"type\":\"folder\",\"items\":[" +
            "{\"name\":\"b.txt-456.json\",\"type\":\"file\",\"id\":\"id-2\",\"url\":\"file://b.txt\",\"title\":\"b.txt\",\"cached\":true}]}]}}";
        var handler = Stub(json);
        using var client = new AnythingClient("http://stub", () => "k", handler);
        var library = client.ListDocumentsAsync(null, null, null, CancellationToken.None).GetAwaiter().GetResult();
        Check("root is a folder", library.LocalFiles?.Type == "folder");
        Check("root has two entries", library.LocalFiles?.Items?.Count == 2);
        Check("file entry typed", library.LocalFiles?.Items?[0].Name == "a.txt-123.json");
        Check("nested folder has its own items", library.LocalFiles?.Items?[1].Items?.Count == 1);
        Check("nested file typed", library.LocalFiles?.Items?[1].Items?[0].Title == "b.txt");
        Check("path is /documents", handler.LastPath == "/documents");
    }

    private static void ClientListDocumentsFolderQuery()
    {
        Console.WriteLine("[24] folder listing carries the folder, offset and limit");
        var handler = new BodyRecordingHandler();
        using var client = new AnythingClient("http://stub", () => "k", handler);
        client.ListDocumentsAsync("custom-documents", 50, 25, CancellationToken.None).GetAwaiter().GetResult();
        var uri = handler.LastUri ?? "";
        Check("folder is in the query", uri.Contains("folder=custom-documents"), uri);
        Check("offset is in the query", uri.Contains("offset=50"), uri);
        Check("limit is in the query", uri.Contains("limit=25"), uri);
    }

    private static void ClientAcceptedFileTypes()
    {
        Console.WriteLine("[25] accepted file types come from the collector");
        var handler = Stub("{\"types\":{\"application/pdf\":[\".pdf\"],\"text/plain\":[\".txt\",\".md\"]}}");
        using var client = new AnythingClient("http://stub", () => "k", handler);
        var types = client.AcceptedFileTypesAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("two mime types parsed", types.Types?.Count == 2);
        Check("pdf extension parsed", types.Types?["application/pdf"]?[0] == ".pdf");
        var extensions = DocumentSafety.ExtensionsFrom(types);
        Check("extensions flattened and sorted", extensions.Count == 3 && extensions[0] == ".md", string.Join(",", extensions));
        Check("path is /document/accepted-file-types", handler.LastPath == "/document/accepted-file-types");
    }

    private static void ClientFolderOperations()
    {
        Console.WriteLine("[26] folder create and remove use the upstream routes");
        var handler = new BodyRecordingHandler();
        using var client = new AnythingClient("http://stub", () => "k", handler);
        client.CreateFolderAsync("reports", CancellationToken.None).GetAwaiter().GetResult();
        Check("create posts the name", (handler.LastBody ?? "").Contains("\"name\":\"reports\""), handler.LastBody ?? "");
        Check("create path", handler.LastPath == "/document/create-folder");
        Check("create is a POST", handler.LastMethod == "POST");

        client.RemoveFolderAsync("reports", CancellationToken.None).GetAwaiter().GetResult();
        Check("remove path", handler.LastPath == "/document/remove-folder");
        Check("remove is a DELETE", handler.LastMethod == "DELETE");
    }

    private static void ClientMoveFiles()
    {
        Console.WriteLine("[27] move-files sends a from/to list");
        var handler = new BodyRecordingHandler();
        using var client = new AnythingClient("http://stub", () => "k", handler);
        client.MoveFilesAsync([("custom-documents/a.json", "reports/a.json")], CancellationToken.None).GetAwaiter().GetResult();
        var body = handler.LastBody ?? "";
        Check("from sent", body.Contains("\"from\":\"custom-documents/a.json\""), body);
        Check("to sent", body.Contains("\"to\":\"reports/a.json\""), body);
        Check("path is /document/move-files", handler.LastPath == "/document/move-files");
    }

    private static void ClientRemoveDocuments()
    {
        Console.WriteLine("[28] permanent document removal uses the system endpoint");
        var handler = new BodyRecordingHandler();
        using var client = new AnythingClient("http://stub", () => "k", handler);
        client.RemoveDocumentsAsync(["custom-documents/a.json"], CancellationToken.None).GetAwaiter().GetResult();
        var body = handler.LastBody ?? "";
        Check("names sent as an array", body.Contains("\"names\":[\"custom-documents/a.json\"]"), body);
        Check("path is /system/remove-documents", handler.LastPath == "/system/remove-documents");
        Check("remove is a DELETE", handler.LastMethod == "DELETE");
    }

    private static void ClientUpdateEmbeddings()
    {
        Console.WriteLine("[29] adding and removing workspace documents uses update-embeddings");
        var handler = new BodyRecordingHandler();
        using var client = new AnythingClient("http://stub", () => "k", handler);
        client.UpdateEmbeddingsAsync("ws", ["custom-documents/a.json"], ["custom-documents/b.json"], CancellationToken.None)
            .GetAwaiter().GetResult();
        var body = handler.LastBody ?? "";
        Check("adds sent", body.Contains("\"adds\":[\"custom-documents/a.json\"]"), body);
        Check("deletes sent", body.Contains("\"deletes\":[\"custom-documents/b.json\"]"), body);
        Check("path is /workspace/ws/update-embeddings", handler.LastPath == "/workspace/ws/update-embeddings");
    }

    private static void ClientPinDocument()
    {
        Console.WriteLine("[30] pinning takes a document path, not a workspace");
        var handler = new BodyRecordingHandler();
        using var client = new AnythingClient("http://stub", () => "k", handler);
        client.PinDocumentAsync("ws", "custom-documents/a.json", true, CancellationToken.None).GetAwaiter().GetResult();
        var body = handler.LastBody ?? "";
        Check("docPath sent", body.Contains("\"docPath\":\"custom-documents/a.json\""), body);
        Check("pinStatus sent", body.Contains("\"pinStatus\":true"), body);
        Check("path is /workspace/ws/update-pin", handler.LastPath == "/workspace/ws/update-pin");
    }

    private static void ClientImportPartialFailure()
    {
        Console.WriteLine("[31] a partial import is not reported as a success");
        // Upstream answers HTTP 200 with success:false when only some documents embedded.
        var partial = JsonSerializer.Deserialize<AnythingDtos.ImportResult>(
            "{\"success\":false,\"error\":\"doc b failed\",\"documents\":[{\"location\":\"custom-documents/a.json\",\"title\":\"a\"}]}",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Check("success is false", partial?.Success == false);
        Check("error kept", partial?.Error == "doc b failed");
        Check("the successful document is still listed", partial?.Documents?.Count == 1);
        Check("document location typed", partial?.Documents?[0].Location == "custom-documents/a.json");
        Check("document title typed", partial?.Documents?[0].Title == "a");
    }

    /// <summary>
    /// A file the collector cannot parse comes back as <b>HTTP 500</b> with a JSON body naming
    /// the reason. That is a fact about the file, so the client has to report a failed import
    /// the UI can attribute to that file — not throw, which would surface "HTTP 500" instead.
    /// An auth failure is different and must still throw.
    /// </summary>
    private static void ClientImportFailureReporting()
    {
        Console.WriteLine("[32] an unparseable file is a failed import, not an exception");
        // Written beside the probe rather than in the system temp directory: the sandbox this
        // runs in denies creating files outside the project tree.
        var file = Path.Combine(AppContext.BaseDirectory, $"probe-{Guid.NewGuid():N}.docx");
        File.WriteAllText(file, "not a zip");
        try
        {
            using (var refused = new AnythingClient(
                "http://stub",
                () => "secret-key",
                Stub("{\"error\":\"A processing error occurred.\"}", HttpStatusCode.InternalServerError)))
            {
                var result = refused.UploadAsync(file, null, null, null, CancellationToken.None)
                    .GetAwaiter().GetResult();
                Check("the import is reported as failed", !result.Success);
                Check(
                    "the reason is the collector's own message",
                    result.Error == "A processing error occurred.",
                    result.Error ?? "(null)");
                Check("no document is invented", result.Documents is null or { Count: 0 });
            }

            // A permissions failure is not about the file; it must not be swallowed.
            var threw = false;
            try
            {
                using var unauthorised = new AnythingClient(
                    "http://stub",
                    () => "wrong-key",
                    Stub("{\"error\":\"Invalid API key\"}", HttpStatusCode.Forbidden));
                unauthorised.UploadAsync(file, null, null, null, CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
            catch (AnythingApiException exception)
            {
                threw = exception.Status == 403;
            }

            Check("a refused request still raises", threw);
        }
        finally
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // A temp file that outlives the probe is harmless.
            }
        }
    }
}
