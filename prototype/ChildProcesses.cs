namespace NativeAssistantPrototype;

/// <summary>
/// Keeps every job object (node, code-server, sing-box) reachable from code that has no
/// reference to the owning manager — the crash handler. Closing a job handle terminates the
/// whole child tree, so one call is enough to leave no zombies behind.
/// </summary>
internal static class ChildProcesses
{
    private static readonly List<ProcessJob> jobs = [];
    private static readonly object Gate = new();

    public static void Register(ProcessJob job)
    {
        if (job is null)
        {
            return;
        }

        lock (Gate)
        {
            jobs.Add(job);
        }
    }

    /// <summary>Creates a job object that is also reachable from the crash handler.</summary>
    public static ProcessJob Create()
    {
        var job = new ProcessJob();
        Register(job);
        return job;
    }

    public static void KillAll(string reason)
    {
        ProcessJob[] snapshot;
        lock (Gate)
        {
            snapshot = jobs.ToArray();
            jobs.Clear();
        }

        foreach (var job in snapshot)
        {
            try
            {
                job.Dispose();
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Killing children ({reason}) failed: {exception.Message}");
            }
        }

        if (snapshot.Length > 0)
        {
            PrototypeLog.Write($"Closed {snapshot.Length} child job object(s): {reason}");
        }
    }
}
