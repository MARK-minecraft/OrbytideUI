namespace NativeAssistantPrototype;

/// <summary>
/// Every log a user might be asked to send lives in one folder: &lt;dataRoot&gt;\logs.
///
/// There are two kinds of file. <c>app-yyyyMMdd.log</c> is the running record; the per-process
/// <c>launch-&lt;pid&gt;.log</c> survives a hung predecessor holding the main log open, which is
/// why the old code wrote a second copy next to the exe. Crash reports land here too, so one
/// zip of this folder contains the whole scene.
///
/// Logging must never throw: every disk operation is guarded, and the lock is only held for the
/// few writes that cannot be reordered without scrambling lines.
/// </summary>
internal static class LogCenter
{
    private static readonly object Gate = new();

    // Before Configure() runs (the very first startup messages), keep using the old default
    // location. Deliberately do NOT call DataRoot.Resolve() here: Resolve() logs, which would
    // recurse straight back into this property.
    private static string directory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OrbytideUI",
        "logs");

    private static string activeDay = string.Empty;
    private static DateTime lastPrune = DateTime.MinValue;

    public static string Directory
    {
        get { lock (Gate) { return directory; } }
    }

    /// <summary>Points every log at the resolved data root and prunes old files once.</summary>
    public static void Configure(string dataRoot)
    {
        lock (Gate)
        {
            directory = Path.Combine(dataRoot, "logs");
            activeDay = string.Empty;
            Ensure();
            PruneLocked();
        }
    }

    public static void Write(string message)
    {
        var line = $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}";
        lock (Gate)
        {
            if (!Ensure())
            {
                return;
            }

            var today = DateTime.Now.ToString("yyyyMMdd");
            if (!string.Equals(today, activeDay, StringComparison.Ordinal))
            {
                activeDay = today;
                PruneLocked();
            }

            Append(Path.Combine(directory, $"app-{today}.log"), line);
            Append(Path.Combine(directory, $"launch-{Environment.ProcessId}.log"), line);
        }
    }

    /// <summary>Tail of this process's log; used by the crash report.</summary>
    public static string Tail(int lines)
    {
        try
        {
            var log = Path.Combine(Directory, $"launch-{Environment.ProcessId}.log");
            if (!File.Exists(log))
            {
                return "(no per-launch log)";
            }

            return string.Join(Environment.NewLine, File.ReadLines(log).TakeLast(lines));
        }
        catch (Exception exception)
        {
            return $"(log unavailable: {exception.Message})";
        }
    }

    /// <summary>Deletes log and crash files older than <paramref name="days"/> days.</summary>
    public static void Prune(int days = 7)
    {
        lock (Gate)
        {
            // An explicit call (probe, settings, installer) always scans. The once-per-day
            // shortcut applies only to the automatic prune inside Write().
            PruneLocked(days, force: true);
        }
    }

    private static bool Ensure()
    {
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void Append(string path, string line)
    {
        try
        {
            File.AppendAllText(path, line);
        }
        catch
        {
            // Logging must never take down the app.
        }
    }

    private static void PruneLocked(int days = 7, bool force = false)
    {
        // One automatic scan per day per process is plenty; every Write() would be wasteful.
        var now = DateTime.Now;
        if (!force && lastPrune.Date == now.Date && days == 7)
        {
            return;
        }

        lastPrune = now;
        var cutoff = now.AddDays(-days);
        try
        {
            if (!System.IO.Directory.Exists(directory))
            {
                return;
            }

            string[] patterns = ["app-*.log", "launch-*.log", "crash-*.log", "crash-*.dmp"];
            foreach (var pattern in patterns)
            {
                foreach (var file in System.IO.Directory.EnumerateFiles(directory, pattern))
                {
                    try
                    {
                        if (File.GetLastWriteTime(file) < cutoff)
                        {
                            File.Delete(file);
                        }
                    }
                    catch
                    {
                        // An antivirus may hold a file briefly; leave it for the next run.
                    }
                }
            }
        }
        catch
        {
            // Pruning is housekeeping, never a reason to fail a write.
        }
    }
}
