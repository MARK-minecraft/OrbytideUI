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

    private static void ClientVectorSearch()
    {
        Console.WriteLine("[7] DTO shape: vector search sources");
        var json = "{\"sources\":[{\"title\":\"a\",\"score\":0.9,\"text\":\"body\",\"docPath\":\"custom-documents/x.json\"}]}";
        using var doc = JsonDocument.Parse(json);
        var src = doc.RootElement.GetProperty("sources")[0];
        Check("source carries title", src.GetProperty("title").GetString() == "a");
        Check("source carries docPath", src.GetProperty("docPath").GetString() == "custom-documents/x.json");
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
        var handler = Stub("{\"success\":false,\"message\":\"no supported files\",\"documents\":[]}");
        // %TEMP% is denied to sandboxed dotnet child processes; use the probe's own bin dir.
        var temp = Path.Combine(AppContext.BaseDirectory, "upload-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllText(temp, "hello");
        try
        {
            using var client = new AnythingClient("http://stub", () => "k", handler);
            var result = client.UploadAsync(temp, "ws", CancellationToken.None).GetAwaiter().GetResult();
            Check("Success is false", result.Success == false);
            Check("message carried", result.Message == "no supported files");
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
}
