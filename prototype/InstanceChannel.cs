using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace NativeAssistantPrototype;

/// <summary>
/// One window per user session. A second launch does not start a second copy: it hands its
/// intent ("show yourself") to the running instance over a named pipe and exits.
/// <para>
/// The mutex lives in the <c>Local\</c> namespace on purpose. <c>Global\</c> needs
/// SeCreateGlobalPrivilege, which a standard user on a locked-down machine does not have, so it
/// would throw UnauthorizedAccessException before the window ever appears.
/// </para>
/// </summary>
internal static class InstanceChannel
{
    private const string BaseMutexName = @"Local\OrbytideUI.Instance";
    private const string BasePipeName = "orbytide-activate";
    private static Mutex? owned;
    private static CancellationTokenSource? listenerCancellation;

    /// <summary>Returns the mutex when this process is the first one, null when it is not.</summary>
    public static Mutex? Acquire(bool multi)
    {
        // --multi opens a parallel instance for debugging; it must not fight over the mutex.
        var name = multi ? $"{BaseMutexName}-{Environment.ProcessId}" : BaseMutexName;
        Mutex mutex;
        try
        {
            mutex = new Mutex(false, name);
        }
        catch (Exception exception)
        {
            // A locked-down machine can refuse even a Local\ mutex. Starting is better than
            // refusing to run, so fall through to the normal path.
            PrototypeLog.Write($"Creating the instance mutex failed: {exception.Message}");
            return null;
        }

        try
        {
            if (mutex.WaitOne(0))
            {
                return owned = mutex;
            }
        }
        catch (AbandonedMutexException)
        {
            // A predecessor was killed instead of closing. The mutex is ours now.
            PrototypeLog.Write("Took over an abandoned instance mutex");
            return owned = mutex;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Waiting on the instance mutex failed: {exception.Message}");
        }

        mutex.Dispose();
        return null;
    }

    private static string PipeName(bool multi) =>
        multi ? $"{BasePipeName}-{Environment.ProcessId}" : BasePipeName;

    private static string PidPath(string dataRoot) => Path.Combine(dataRoot, "instance.pid");

    /// <summary>Publishes the pid so a later launch knows who to wake. Best effort.</summary>
    public static void PublishPid(string dataRoot)
    {
        try
        {
            Directory.CreateDirectory(dataRoot);
            File.WriteAllText(PidPath(dataRoot), Environment.ProcessId.ToString());
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Publishing instance.pid failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Asks the running instance to come to the front. Returns false when there is nobody to
    /// ask (stale pid, dead process, pipe unavailable) — the caller should then start normally
    /// rather than sitting in a dead loop.
    /// </summary>
    public static bool SignalFirst(string dataRoot, bool multi)
    {
        var pid = 0;
        try
        {
            if (int.TryParse(File.ReadAllText(PidPath(dataRoot)).Trim(), out var parsed))
            {
                pid = parsed;
            }
        }
        catch
        {
            return false;
        }

        if (pid <= 0 || pid == Environment.ProcessId)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        // Without this the foreground lock keeps Windows from honouring SetForegroundWindow
        // in the other process; the taskbar just flashes instead of raising the window.
        try { AllowSetForegroundWindow(pid); }
        catch { /* best effort */ }

        try
        {
            using var client = new NamedPipeClientStream(".", PipeName(multi), PipeDirection.Out);
            client.Connect(800);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine("activate");
            PrototypeLog.Write($"Signalled the running instance ({pid})");
            return true;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Signalling the running instance failed: {exception.Message}");
            return false;
        }
    }

    /// <summary>Removes the pid file on a clean exit. Stale pids are handled anyway.</summary>
    public static void ClearPid(string dataRoot)
    {
        try
        {
            var path = PidPath(dataRoot);
            if (File.Exists(path) && File.ReadAllText(path).Trim() == Environment.ProcessId.ToString())
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A leftover pid only costs one failed signal on the next launch.
        }
    }

    /// <summary>Starts the pipe loop that raises the window when a second launch arrives.</summary>
    public static void Listen(bool multi, Action onActivate)
    {
        listenerCancellation = new CancellationTokenSource();
        var token = listenerCancellation.Token;
        var pipeName = PipeName(multi);
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using var reader = new StreamReader(server);
                    var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        onActivate();
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception exception)
                {
                    PrototypeLog.Write($"Instance pipe loop failed: {exception.Message}");
                    // Back off instead of spinning on a broken pipe name.
                    try { await Task.Delay(500, token).ConfigureAwait(false); }
                    catch { return; }
                }
            }
        }, token);
    }

    public static void StopListening()
    {
        try
        {
            listenerCancellation?.Cancel();
            listenerCancellation?.Dispose();
        }
        catch
        {
            // ignored
        }

        listenerCancellation = null;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
