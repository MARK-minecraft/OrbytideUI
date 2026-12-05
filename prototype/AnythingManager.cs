using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// Compatibility facade over <see cref="AnythingEngine"/>. The bridge and any older callers
/// keep the same surface (<c>IsReady</c>, <c>StartAsync</c>, <c>UploadAsync</c>, …) while the
/// real lifecycle — state machine, dual processes, secret bootstrap, health — lives in the
/// engine. New code should talk to the engine directly.
/// </summary>
internal sealed class AnythingManager : IDisposable
{
    private readonly AnythingEngine engine;

    public AnythingManager(string dataRoot, string serviceRoot, byte[]? profileKey = null)
    {
        engine = new AnythingEngine(dataRoot, serviceRoot, profileKey);
    }

    /// <summary>The engine's own directory inside the user data root (never the install dir).</summary>
    public string RuntimeDir => engine.RuntimeDir;

    /// <summary>Ready when the server answered ping (degraded still counts as usable).</summary>
    public bool IsReady => engine.Status.State is AnythingState.Ready or AnythingState.Degraded;

    /// <summary>True while child processes are starting or running.</summary>
    public bool IsRunning => engine.Status.State is
        AnythingState.Starting or AnythingState.Ready or AnythingState.Degraded;

    public int Port => engine.Status.ServerPort;
    public string BaseUrl => engine.ServerBaseUrl;
    public bool HasApiKey => !string.IsNullOrEmpty(engine.ApiKey);
    public string ApiKey => engine.ApiKey;

    public AnythingStatus Status => engine.Status;

    /// <summary>Single-flight start with automatic first-run initialisation and retry.</summary>
    public async Task<(bool ok, string message)> StartAsync(CancellationToken cancellationToken)
    {
        var status = await engine.StartAsync(cancellationToken);
        var ok = status.State is AnythingState.Ready or AnythingState.Degraded;
        return (ok, status.Message);
    }

    public void Stop() => engine.Stop();

    public void SetApiKey(string value)
    {
        // The host now owns the key (generated in bootstrap). Keep this as a no-op seam so the
        // legacy IPC command does not regress; it must NOT write a user-supplied key anymore.
        PrototypeLog.Write("Ignoring manual API key: the host manages the knowledge key itself.");
    }

    public async Task<string> ListWorkspacesAsync(CancellationToken cancellationToken)
        => await engine.ListWorkspacesAsync(cancellationToken);

    public async Task<string> VectorSearchAsync(string slug, string query, CancellationToken cancellationToken)
        => await engine.VectorSearchAsync(slug, query, cancellationToken);

    public async Task<string> UploadAsync(string filePath, string workspace, CancellationToken cancellationToken)
        => await engine.UploadAsync(filePath, workspace, cancellationToken);

    public void Dispose() => engine.Dispose();
}
