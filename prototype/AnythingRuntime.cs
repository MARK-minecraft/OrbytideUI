using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// The coarse lifecycle of the AnythingLLM knowledge engine as the host sees it. The UI shows
/// this directly, so the names are stable and user-readable.
/// </summary>
public enum AnythingState
{
    /// <summary>The engine cannot run yet: missing Node, missing bundled files, or never asked.</summary>
    Unavailable,

    /// <summary>First-run setup is in progress (directories, secrets, Prisma migration).</summary>
    Initializing,

    /// <summary>Prisma migrations are being applied.</summary>
    Migrating,

    /// <summary>One or both child processes are launching, health not yet confirmed.</summary>
    Starting,

    /// <summary>Server answered /api/ping and the collector answered /accepts.</summary>
    Ready,

    /// <summary>Server is healthy but the collector is not; retrieval still works, uploads fail.</summary>
    Degraded,

    /// <summary>The engine stopped after too many retries or an unrecoverable error.</summary>
    Failed,

    /// <summary>Shutdown is in progress.</summary>
    Stopping
}

/// <summary>
/// A snapshot of the runtime, shipped to the page as <c>anything.state</c>. It deliberately
/// carries no secret: the API key never appears here or anywhere else on the IPC channel.
/// </summary>
public sealed record AnythingStatus(
    AnythingState State,
    string Message,
    int ServerPort,
    int CollectorPort,
    bool ServerHealthy,
    bool CollectorHealthy,
    int Attempts,
    string? LogDirectory,
    DateTimeOffset UpdatedAt)
{
    public string StateName => State.ToString();

    /// <summary>Serialisable projection for the IPC payload.</summary>
    public object ToPayload() => new
    {
        state = StateName,
        message = Message,
        serverPort = ServerPort,
        collectorPort = CollectorPort,
        serverHealthy = ServerHealthy,
        collectorHealthy = CollectorHealthy,
        attempts = Attempts,
        logDirectory = LogDirectory,
        // Kept for the existing panel until 04 rewires it: ready/running mean "usable now".
        ready = State is AnythingState.Ready or AnythingState.Degraded,
        running = State is AnythingState.Starting or AnythingState.Ready or AnythingState.Degraded,
        hasKey = true // the host owns the key; the page never touches it
    };

    public static AnythingStatus Initial(string logDirectory) => new(
        AnythingState.Unavailable, "知识引擎尚未启动", 0, 0, false, false, 0, logDirectory,
        DateTimeOffset.Now);
}

/// <summary>Deserialised bootstrap handoff from the one-shot initialisation child.</summary>
internal sealed record BootstrapResult(string ApiKey);
