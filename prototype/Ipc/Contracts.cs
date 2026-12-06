namespace NativeAssistantPrototype;

/// <summary>
/// Which way a message travels. <see cref="ToWeb"/> payloads end up in the page's
/// <c>handleMessage</c> switch; <see cref="ToHost"/> payloads are the JSON body the page posts,
/// where <c>type</c> is the command name and the remaining keys are the fields below.
/// </summary>
public enum IpcDirection
{
    ToWeb,
    ToHost
}

/// <summary>
/// One name on the bridge: the event a page listens for, or the command it may send.
/// <paramref name="Fields"/> lists the payload keys this side writes today; an empty list means
/// the payload is assembled elsewhere (a helper returning a record) and is not enumerated here.
/// </summary>
public sealed class IpcMessage
{
    public IpcMessage(string name, IpcDirection direction, params string[] fields)
    {
        Name = name;
        Direction = direction;
        Fields = fields;
    }

    public string Name { get; }

    public IpcDirection Direction { get; }

    public string[] Fields { get; }
}

/// <summary>
/// The complete bridge vocabulary, in both directions.
///
/// This table is the single source of truth: <c>tools/IpcGen</c> turns it into
/// <c>web/ipc.generated.js</c> and <c>web/ipc.d.ts</c>, and <c>tools/IpcProbe</c> fails the build
/// when a <c>Send</c>/<c>Post</c> call, an <c>IpcRouter</c> case, or a page handler drifts away
/// from it. Adding a message means adding it here first — the probe will not let the rest slide.
/// </summary>
public static class IpcContract
{
    public static readonly IpcMessage[] All =
    [
        // ---------------------------------------------------------------- host → web
        new("agent.prompt", IpcDirection.ToWeb, "mode", "text"),
        new("agent.round", IpcDirection.ToWeb, "maxRounds", "round"),
        new("agent.tool", IpcDirection.ToWeb, "args", "name", "ok", "output", "requestId"),
        new("anything.embedding", IpcDirection.ToWeb, "after", "before", "documents", "error", "estimatedBatches", "explanation", "message", "mode", "model", "ok", "provider", "purgedCacheFiles", "reason", "recorded", "requestId", "slug", "state", "vectorCount"),
        new("anything.embedding.progress", IpcDirection.ToWeb, "message", "requestId", "slug"),
        new("anything.notice", IpcDirection.ToWeb, "message", "ok"),
        new("anything.documents", IpcDirection.ToWeb, "error", "folder", "folders", "hasMore", "items", "itemsCount", "limit", "offset", "ok", "requestId", "totalCount", "view"),
        new("anything.documents.imported", IpcDirection.ToWeb, "duplicates", "error", "importedCount", "jobId", "ok", "requestId", "skippedCount"),
        new("anything.documents.deleted", IpcDirection.ToWeb, "error", "locations", "ok", "requestId"),
        new("anything.documents.picked", IpcDirection.ToWeb, "error", "files", "ok", "requestId"),
        new("anything.documents.types", IpcDirection.ToWeb, "error", "extensions", "ok", "requestId"),
        new("anything.documents.members", IpcDirection.ToWeb, "error", "items", "itemsCount", "ok", "requestId", "slug"),
        new("anything.documents.duplicates", IpcDirection.ToWeb, "error", "files", "ok", "requestId"),
        new("anything.documents.preview", IpcDirection.ToWeb, "canOpenOriginal", "description", "docAuthor", "docSource", "error", "location", "ok", "originalPath", "published", "requestId", "text", "title", "tokenCountEstimate", "truncated", "url", "wordCount"),
        new("anything.jobs", IpcDirection.ToWeb, "error", "items", "itemsCount", "ok", "requestId"),
        new("anything.search", IpcDirection.ToWeb, "error", "items", "itemsCount", "ok", "requestId"),
        new("anything.state", IpcDirection.ToWeb, "attempts", "collectorHealthy", "collectorPort", "hasKey", "logDirectory", "message", "ready", "running", "serverHealthy", "serverPort", "state"),
        new("anything.workspace", IpcDirection.ToWeb, "error", "item", "ok", "requestId"),
        new("anything.workspace.deleted", IpcDirection.ToWeb, "error", "ok", "requestId", "slug"),
        new("anything.workspaces", IpcDirection.ToWeb, "error", "items", "itemsCount", "ok", "requestId"),
        new("app.error", IpcDirection.ToWeb, "message", "path"),
        new("attachment.added", IpcDirection.ToWeb, "file"),
        new("attachment.error", IpcDirection.ToWeb, "message"),
        new("attachment.notice", IpcDirection.ToWeb, "message"),
        new("attachment.removed", IpcDirection.ToWeb, "id"),
        new("bootstrap", IpcDirection.ToWeb, "vaultState", "model", "connectionId", "catalog", "context", "diagnostics", "crashLog", "dataRoot"),
        new("catalog.error", IpcDirection.ToWeb, "message", "source"),
        new("catalog.progress", IpcDirection.ToWeb, "done", "message", "source", "total"),
        new("catalog.synced", IpcDirection.ToWeb, "source", "syncedAt", "warning"),
        new("catalog.syncing", IpcDirection.ToWeb, "source"),
        new("chat.cancelled", IpcDirection.ToWeb, "requestId"),
        new("chat.delta", IpcDirection.ToWeb, "content", "requestId"),
        new("chat.done", IpcDirection.ToWeb, "chars", "okCalls", "requestId", "rounds", "toolCalls"),
        new("chat.error", IpcDirection.ToWeb, "message", "requestId"),
        new("chat.retrieval", IpcDirection.ToWeb, "count", "message", "query", "requestId", "sources", "state", "workspace"),
        new("chat.retry.denied", IpcDirection.ToWeb, "message", "requestId"),
        new("chat.started", IpcDirection.ToWeb, "attachments", "budgetEstimated", "connectionName", "conversationId", "maxInputTokens", "model", "text", "title"),
        new("chat.thinking", IpcDirection.ToWeb, "content", "requestId"),
        new("chat.usage", IpcDirection.ToWeb, "cachedTokens", "costUsd", "inputTokens", "local", "outputTokens", "tokensPerSecond", "totals"),
        new("chat.transcript", IpcDirection.ToWeb, "conversationId", "entries", "reason", "source"),
        new("compact.done", IpcDirection.ToWeb, "afterTokens", "costUsd", "inputTokens", "local", "outputTokens", "priced", "totals"),
        new("compact.error", IpcDirection.ToWeb, "message", "requestId"),
        new("compact.started", IpcDirection.ToWeb, "beforeTokens", "messages", "requestId"),
        new("conversation.exported", IpcDirection.ToWeb, "message", "path"),
        new("conversation.new", IpcDirection.ToWeb, "budgetEstimated", "connectionId", "connectionName", "id", "maxInputTokens", "model", "title"),
        new("conversation.opened", IpcDirection.ToWeb, "budgetEstimated", "connectionId", "connectionName", "id", "maxInputTokens", "model", "title", "totals", "turns"),
        new("conversation.renamed", IpcDirection.ToWeb, "id", "title"),
        new("diagnostics.state", IpcDirection.ToWeb, "items"),
        new("error", IpcDirection.ToWeb, "message"),
        new("history", IpcDirection.ToWeb, "activeId", "items"),
        new("history.disabled", IpcDirection.ToWeb, "message", "vaultState"),
        new("history.search", IpcDirection.ToWeb, "error", "items", "requestId"),
        new("history.warning", IpcDirection.ToWeb, "message"),
        new("ide.installed", IpcDirection.ToWeb, "message"),
        new("ide.opening", IpcDirection.ToWeb, "message"),
        new("ide.state", IpcDirection.ToWeb, "installing", "message", "phase", "progress", "running"),
        new("ipc.error", IpcDirection.ToWeb, "message", "type"),
        new("model.selected", IpcDirection.ToWeb, "budgetEstimated", "connectionId", "connectionName", "generating", "maxInputTokens", "maxOutputTokens", "model", "modelName"),
        new("models.discovered", IpcDirection.ToWeb, "local", "warning"),
        new("models.discovering", IpcDirection.ToWeb, "connectionId"),
        new("net.notice", IpcDirection.ToWeb, "level", "message"),
        new("net.stats", IpcDirection.ToWeb, "connections", "down", "downTotal", "up", "upTotal"),
        new("proxy.delays", IpcDirection.ToWeb, "delays", "message", "pending"),
        new("proxy.imported", IpcDirection.ToWeb, "added", "message", "skipped"),
        new("proxy.log", IpcDirection.ToWeb, "text"),
        new("proxy.saved", IpcDirection.ToWeb, "message"),
        new("proxy.state", IpcDirection.ToWeb, "added", "available", "config", "delays", "message", "skipped", "status"),
        new("proxy.state.changed", IpcDirection.ToWeb, "available", "clashPort", "downTotal", "elevated", "installed", "lastError", "mixedPort", "mode", "pid", "restarts", "running", "selectedTag", "upTotal", "version"),
        new("settings.embedding", IpcDirection.ToWeb, "baseUrl", "batchSize", "configPath", "dimensions", "error", "keyPresent", "model", "modelPath", "modelPresent", "needsRestart", "ok", "provider", "providers", "requestId", "similarityThreshold", "topN"),
        new("settings.embedding.diagnostic", IpcDirection.ToWeb, "cacheBytes", "error", "keyPresent", "latencyMs", "model", "modelPresent", "ok", "provider", "reachable", "requestId"),
        new("settings.error", IpcDirection.ToWeb, "message"),
        new("settings.resources", IpcDirection.ToWeb, "defaultRoot", "error", "ideBytes", "modelBytes", "ok", "origin", "requestId", "root", "writable"),
        new("settings.saved", IpcDirection.ToWeb, "editId", "message"),
        new("settings.state", IpcDirection.ToWeb, "approvedTools", "catalog", "chatEngine", "developerMode", "dsh", "local", "permissionConfirm", "providers", "selectedConnectionId", "selectedModelId", "version"),
        new("tool.confirm", IpcDirection.ToWeb, "args", "detail", "name", "title"),
        new("tool.confirm.closed", IpcDirection.ToWeb, "decision", "id"),
        new("trajectory.state", IpcDirection.ToWeb, "conversationId", "ok", "requestId", "stats", "title", "turns", "updatedAt"),
        new("vault.error", IpcDirection.ToWeb, "message"),
        new("vault.initialized", IpcDirection.ToWeb, "recoveryKey"),
        new("vault.unlocked", IpcDirection.ToWeb),
        new("workspace.state", IpcDirection.ToWeb, "id", "kind", "message", "mime", "name", "path", "previewUrl", "size", "source"),

        // ---------------------------------------------------------------- web → host
        new("anything.documents.createFolder", IpcDirection.ToHost, "name", "requestId"),
        new("anything.documents.delete", IpcDirection.ToHost, "locations", "requestId"),
        new("anything.documents.duplicates", IpcDirection.ToHost, "files", "requestId"),
        new("anything.documents.embed", IpcDirection.ToHost, "adds", "deletes", "requestId", "slug"),
        new("anything.documents.import", IpcDirection.ToHost, "duplicatePolicy", "files", "folder", "metadata", "requestId", "workspaces"),
        new("anything.documents.importLink", IpcDirection.ToHost, "link", "metadata", "requestId", "workspaces"),
        new("anything.documents.importText", IpcDirection.ToHost, "metadata", "requestId", "text", "title", "workspaces"),
        new("anything.documents.list", IpcDirection.ToHost, "folder", "limit", "offset", "requestId", "search", "sort"),
        new("anything.documents.members", IpcDirection.ToHost, "requestId", "slug"),
        new("anything.documents.move", IpcDirection.ToHost, "folder", "locations", "requestId"),
        new("anything.documents.open", IpcDirection.ToHost, "location", "requestId"),
        new("anything.documents.pick", IpcDirection.ToHost, "requestId"),
        new("anything.embedding.plan", IpcDirection.ToHost, "requestId", "slug"),
        new("anything.embedding.rebuild", IpcDirection.ToHost, "force", "requestId", "slug"),
        new("anything.documents.pin", IpcDirection.ToHost, "docPath", "pinned", "requestId", "slug"),
        new("anything.documents.preview", IpcDirection.ToHost, "location", "requestId"),
        new("anything.documents.removeFolder", IpcDirection.ToHost, "name", "requestId"),
        new("anything.documents.types", IpcDirection.ToHost, "requestId"),
        new("anything.jobs.cancel", IpcDirection.ToHost, "jobId", "requestId"),
        new("anything.jobs.clear", IpcDirection.ToHost, "requestId"),
        new("anything.jobs.list", IpcDirection.ToHost, "requestId"),
        new("anything.jobs.retry", IpcDirection.ToHost, "jobId", "requestId"),
        new("anything.search", IpcDirection.ToHost, "workspace", "query", "requestId"),
        new("anything.restart", IpcDirection.ToHost),
        new("anything.start", IpcDirection.ToHost),
        new("anything.state", IpcDirection.ToHost),
        new("anything.stop", IpcDirection.ToHost),
        new("anything.workspace.create", IpcDirection.ToHost, "name", "requestId"),
        new("anything.workspace.delete", IpcDirection.ToHost, "slug", "requestId"),
        new("anything.workspace.open", IpcDirection.ToHost, "slug", "requestId"),
        new("anything.workspace.update", IpcDirection.ToHost, "slug", "settings", "requestId"),
        new("anything.workspaces", IpcDirection.ToHost, "requestId"),
        new("app.openLicenses", IpcDirection.ToHost),
        new("app.openLogs", IpcDirection.ToHost),
        new("attachment.begin", IpcDirection.ToHost, "id", "name", "mime"),
        new("attachment.cancel", IpcDirection.ToHost, "id"),
        new("attachment.chunk", IpcDirection.ToHost, "id", "data"),
        new("attachment.finish", IpcDirection.ToHost, "id"),
        new("attachment.list", IpcDirection.ToHost),
        new("attachment.remove", IpcDirection.ToHost, "id"),
        new("catalog.sync", IpcDirection.ToHost),
        new("chat.cancel", IpcDirection.ToHost, "requestId"),
        new("chat.compact", IpcDirection.ToHost, "requestId"),
        new("chat.regenerate", IpcDirection.ToHost, "requestId", "mode"),
        new("chat.retry", IpcDirection.ToHost, "requestId", "mode"),
        new("chat.send", IpcDirection.ToHost, "attachmentIds", "mode", "rag", "requestId", "text", "workspace"),
        new("chat.transcript.get", IpcDirection.ToHost, "conversationId"),
        new("client.error", IpcDirection.ToHost, "message"),
        new("conversation.archive", IpcDirection.ToHost, "id", "archived"),
        new("conversation.delete", IpcDirection.ToHost, "id"),
        new("conversation.export", IpcDirection.ToHost),
        new("conversation.new", IpcDirection.ToHost),
        new("conversation.open", IpcDirection.ToHost, "id"),
        new("conversation.rename", IpcDirection.ToHost, "id", "title"),
        new("conversation.search", IpcDirection.ToHost, "requestId", "query", "includeArchived"),
        new("diagnostics.run", IpcDirection.ToHost),
        new("ide.autostart", IpcDirection.ToHost, "enabled"),
        new("ide.back", IpcDirection.ToHost),
        new("ide.browser", IpcDirection.ToHost),
        new("ide.cancel", IpcDirection.ToHost),
        new("ide.import", IpcDirection.ToHost, "path"),
        new("ide.import.reset", IpcDirection.ToHost),
        new("ide.install", IpcDirection.ToHost),
        new("ide.open", IpcDirection.ToHost),
        new("ide.pause", IpcDirection.ToHost),
        new("ide.resume", IpcDirection.ToHost),
        new("ide.state", IpcDirection.ToHost),
        new("ide.stop", IpcDirection.ToHost),
        new("models.discover", IpcDirection.ToHost),
        new("models.refresh", IpcDirection.ToHost),
        new("models.select", IpcDirection.ToHost, "connectionId", "modelId"),
        new("proxy.delay", IpcDirection.ToHost),
        new("proxy.import", IpcDirection.ToHost, "text", "url"),
        new("proxy.log", IpcDirection.ToHost),
        new("proxy.node.delete", IpcDirection.ToHost, "nodeId"),
        new("proxy.restart", IpcDirection.ToHost),
        new("proxy.save", IpcDirection.ToHost, "config", "nodes"),
        new("proxy.select", IpcDirection.ToHost, "nodeId"),
        new("proxy.state", IpcDirection.ToHost),
        new("proxy.toggle", IpcDirection.ToHost, "enabled"),
        new("ready", IpcDirection.ToHost),
        new("settings.chatEngine", IpcDirection.ToHost, "engine"),
        new("settings.delete", IpcDirection.ToHost, "id"),
        new("settings.developer", IpcDirection.ToHost, "enabled"),
        new("settings.embedding", IpcDirection.ToHost, "baseUrl", "batchSize", "clearKey", "dimensions", "key", "model", "provider", "requestId", "similarityThreshold", "topN"),
        new("settings.embedding.test", IpcDirection.ToHost, "requestId"),
        new("settings.open", IpcDirection.ToHost),
        new("settings.preset", IpcDirection.ToHost, "name"),
        new("settings.resources", IpcDirection.ToHost, "requestId", "root"),
        new("settings.resources.open", IpcDirection.ToHost, "requestId"),
        new("settings.save", IpcDirection.ToHost, "provider"),
        new("tool.decision", IpcDirection.ToHost, "id", "decision"),
        new("tool.revoke", IpcDirection.ToHost, "name"),
        new("trajectory.clear", IpcDirection.ToHost, "requestId"),
        new("trajectory.get", IpcDirection.ToHost, "conversationId", "requestId"),
        new("vault.initialize", IpcDirection.ToHost, "password"),
        new("vault.recover", IpcDirection.ToHost, "recoveryKey", "password"),
        new("vault.unlock", IpcDirection.ToHost, "password"),
        new("workspace.delete", IpcDirection.ToHost, "id"),
        new("workspace.open", IpcDirection.ToHost),
        new("workspace.state", IpcDirection.ToHost),

    ];

    public static IpcMessage? Find(string name, IpcDirection direction)
    {
        foreach (var message in All)
        {
            if (message.Direction == direction && message.Name == name)
            {
                return message;
            }
        }

        return null;
    }

    public static bool IsKnown(string name, IpcDirection direction) => Find(name, direction) is not null;

    /// <summary>Every name the host may post to the page, sorted.</summary>
    public static string[] ToWebNames =>
        All.Where(m => m.Direction == IpcDirection.ToWeb).Select(m => m.Name).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Every command the page may post to the host, sorted.</summary>
    public static string[] ToHostNames =>
        All.Where(m => m.Direction == IpcDirection.ToHost).Select(m => m.Name).Order(StringComparer.Ordinal).ToArray();
}
