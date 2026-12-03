using System.Text;
using NativeAssistantPrototype;

// The shell owns the real PrototypeLog and ChildProcesses; the probe only exercises the parts
// that touch the disk, so it supplies the same two seams a headless test needs.
internal static class PrototypeLog
{
    public static void Write(string message) => Console.WriteLine("  [log] " + message);
}

internal static class ChildProcesses
{
    public static void KillAll(string reason) { }
}

internal static class Program
{
    private static int failures;

    private static void Check(string label, bool condition, string detail = "")
    {
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {label}{(condition ? "" : "  -> " + detail)}");
        if (!condition)
        {
            failures++;
        }
    }

    private static int Main()
    {
        var root = Path.Combine(
            Directory.GetCurrentDirectory(),
            "probe-logs-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            OneFolder(root);
            Rotation(root);
            CrashReports(root);
            LegacyMigration(root);
        }
        catch (Exception exception)
        {
            Console.WriteLine("FAIL  probe threw: " + exception);
            failures++;
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }

        Console.WriteLine(failures == 0 ? "\nALL PASS" : $"\n{failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    private static void OneFolder(string root)
    {
        Console.WriteLine("\n[1] one folder for everything");
        LogCenter.Configure(root);

        var logs = LogCenter.Directory;
        Check("directory is <dataRoot>\\logs", logs == Path.Combine(root, "logs"), logs);
        Check("directory exists", Directory.Exists(logs));

        LogCenter.Write("W3-2 probe marker");
        var daily = Path.Combine(logs, $"app-{DateTime.Now:yyyyMMdd}.log");
        var launch = Path.Combine(logs, $"launch-{Environment.ProcessId}.log");
        Check("daily log written", File.Exists(daily), daily);
        Check("per-launch log written", File.Exists(launch), launch);
        Check("marker is in both files",
            File.ReadAllText(daily).Contains("W3-2 probe marker")
            && File.ReadAllText(launch).Contains("W3-2 probe marker"));
        Check("tail returns the marker", LogCenter.Tail(20).Contains("W3-2 probe marker"));

        var outside = Directory.GetFiles(root, "*.log", SearchOption.TopDirectoryOnly);
        Check("nothing written to the data root itself", outside.Length == 0, string.Join(", ", outside));

        var second = Path.Combine(root, "moved-" + Guid.NewGuid().ToString("N")[..6]);
        LogCenter.Configure(second);
        LogCenter.Write("after reconfigure");
        Check("reconfigure moves subsequent writes",
            File.Exists(Path.Combine(second, "logs", $"app-{DateTime.Now:yyyyMMdd}.log"))
            && !File.ReadAllText(daily).Contains("after reconfigure"));
        LogCenter.Configure(root);
    }

    private static void Rotation(string root)
    {
        Console.WriteLine("\n[2] seven-day rotation");
        var logs = LogCenter.Directory;
        var old = new[]
        {
            $"app-{DateTime.Now.AddDays(-8):yyyyMMdd}.log",
            $"launch-{DateTime.Now.AddDays(-8):yyyyMMdd}-old.log",
            "crash-20200101-000000-1.log",
            "crash-20200101-000000-1.dmp"
        };
        foreach (var name in old)
        {
            var path = Path.Combine(logs, name);
            File.WriteAllText(path, "old", Encoding.UTF8);
            File.SetLastWriteTime(path, DateTime.Now.AddDays(-8));
        }

        var recent = Path.Combine(logs, $"app-{DateTime.Now:yyyyMMdd}.log");
        File.SetLastWriteTime(recent, DateTime.Now);
        var recentCrash = Path.Combine(logs, "crash-recent.log");
        File.WriteAllText(recentCrash, "keep");
        File.SetLastWriteTime(recentCrash, DateTime.Now.AddDays(-1));

        LogCenter.Prune(7);

        var survivors = Directory.GetFiles(logs).Select(Path.GetFileName).ToArray();
        Check("old files deleted", old.All(name => !survivors.Contains(name)), string.Join(", ", survivors));
        Check("recent daily log kept", survivors.Contains(Path.GetFileName(recent)));
        Check("recent crash kept", survivors.Contains(Path.GetFileName(recentCrash)));
        Check("marker file is not treated as a log", survivors.Contains(".last-seen") || !File.Exists(Path.Combine(logs, ".last-seen")));
    }

    private static void CrashReports(string root)
    {
        Console.WriteLine("\n[3] crash reports live beside the logs");
        CrashReporter.Configure(root);
        Check("reporter points at the log folder", CrashReporter.Directory == LogCenter.Directory,
            CrashReporter.Directory);

        var path = CrashReporter.Report("probe", new InvalidOperationException("boom"),
            "W3-2 marker", fatal: false);
        Check("report written", path is not null && File.Exists(path), path ?? "(null)");
        Check("report inside the log folder",
            path is not null && Path.GetDirectoryName(path) == LogCenter.Directory, path ?? "(null)");
        if (path is not null)
        {
            var text = File.ReadAllText(path);
            Check("report contains marker and exception",
                text.Contains("W3-2 marker") && text.Contains("boom"));
            Check("report includes the launch log tail", text.Contains("--- log tail ---"));
        }

        Check("unseen report detected", CrashReporter.Unseen() is not null);
        CrashReporter.Acknowledge();
        Check("acknowledge clears the banner", CrashReporter.Unseen() is null);
        Check("acknowledgement marker stays in the log folder",
            File.Exists(Path.Combine(LogCenter.Directory, ".last-seen")));
    }

    private static void LegacyMigration(string root)
    {
        Console.WriteLine("\n[4] old crash folder migration");
        var legacy = Path.Combine(root, "crash");
        Directory.CreateDirectory(legacy);
        var oldReport = Path.Combine(legacy, "crash-20201122-100000-42.log");
        File.WriteAllText(oldReport, "legacy report");
        File.SetLastWriteTime(oldReport, DateTime.Now.AddDays(-1));
        var locked = Path.Combine(legacy, "crash-20201122-100001-42.log");
        File.WriteAllText(locked, "legacy locked");

        CrashReporter.Configure(root);
        Check("old report moved into logs",
            File.Exists(Path.Combine(LogCenter.Directory, Path.GetFileName(oldReport))));
        var left = Directory.Exists(legacy) ? Directory.GetFiles(legacy) : [];
        Check("no crash report left in the legacy folder", left.Length == 0, string.Join(", ", left));
    }
}
