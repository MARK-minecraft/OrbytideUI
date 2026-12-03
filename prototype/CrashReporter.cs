using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NativeAssistantPrototype;

/// <summary>
/// Writes a readable scene of the crash before the process disappears: exception chain, the
/// agent state at the time, the tail of the launch log and the session id. Children are killed
/// through their job objects so a crash never leaves node / code-server running.
/// </summary>
internal static class CrashReporter
{
    private static string? dataRoot;
    public static string Directory { get; private set; } = string.Empty;

    /// <summary>Filled by MainWindow so the report knows what the agent was doing.</summary>
    public static Func<string>? Context { get; set; }

    public static void Configure(string root)
    {
        dataRoot = root;
        // W3-2: crash reports, the daily log and the per-launch log share one folder so the
        // user only has to send one directory when something goes wrong.
        LogCenter.Configure(root);
        Directory = LogCenter.Directory;
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Creating the crash folder failed: {exception.Message}");
        }

        // Bring reports from the old <root>\crash folder into the single log folder. Losing an
        // unseen report would mean the user never learns why the app died last time.
        try
        {
            var legacy = Path.Combine(root, "crash");
            if (System.IO.Directory.Exists(legacy))
            {
                foreach (var file in System.IO.Directory.EnumerateFiles(legacy))
                {
                    var target = Path.Combine(Directory, Path.GetFileName(file));
                    try
                    {
                        if (!File.Exists(target))
                        {
                            File.Move(file, target);
                        }
                    }
                    catch
                    {
                        // A report under lock can be picked up on the next launch.
                    }
                }

                // Leave the old folder in place: Windows can deny its deletion while an
                // antivirus still enumerates it, and the user may have put other files there.
                // As long as no crash report is left behind, the migration did its job.
                try
                {
                    if (System.IO.Directory.EnumerateFileSystemEntries(legacy).Any())
                    {
                        PrototypeLog.Write("Old crash folder kept: it still holds other files.");
                    }
                }
                catch (Exception exception)
                {
                    PrototypeLog.Write($"Inspecting the old crash folder failed: {exception.Message}");
                }
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Migrating old crash reports failed: {exception.Message}");
        }
    }

    /// <summary>Writes the report. Returns the file path, or null when even that failed.</summary>
    public static string? Report(string source, Exception? exception, string note = "", bool fatal = false)
    {
        if (string.IsNullOrEmpty(Directory))
        {
            Configure(dataRoot ?? DataRoot.Resolve());
        }

        var stamp = DateTime.Now;
        var path = Path.Combine(
            Directory,
            $"crash-{stamp:yyyyMMdd-HHmmss}-{Environment.ProcessId}{(fatal ? "-fatal" : string.Empty)}.log");

        var builder = new StringBuilder();
        builder.AppendLine("=== OrbytideUI crash report ===");
        builder.AppendLine($"time       : {stamp:O}");
        builder.AppendLine($"source     : {source}");
        builder.AppendLine($"fatal      : {fatal}");
        builder.AppendLine($"process    : {Environment.ProcessId}  {Environment.ProcessPath}");
        builder.AppendLine($"runtime    : {RuntimeInformation.FrameworkDescription} / {RuntimeInformation.OSDescription}");
        builder.AppendLine($"cwd        : {Environment.CurrentDirectory}");
        builder.AppendLine($"data root  : {dataRoot ?? "(unresolved)"}");
        builder.AppendLine($"flags      : singleInstance={FeatureFlags.Current.SingleInstance} " +
                           $"crashDump={FeatureFlags.Current.CrashDump}");
        if (!string.IsNullOrWhiteSpace(note))
        {
            builder.AppendLine($"note       : {note}");
        }

        try
        {
            var context = Context?.Invoke();
            if (!string.IsNullOrWhiteSpace(context))
            {
                builder.AppendLine("--- context ---");
                builder.AppendLine(context);
            }
        }
        catch (Exception contextFailure)
        {
            builder.AppendLine($"context unavailable: {contextFailure.Message}");
        }

        builder.AppendLine("--- exception ---");
        builder.AppendLine(Describe(exception));

        builder.AppendLine("--- log tail ---");
        builder.AppendLine(TailLog(200));

        try
        {
            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
            PrototypeLog.Write($"Crash report written: {path}");
        }
        catch (Exception writeFailure)
        {
            PrototypeLog.Write($"Writing the crash report failed: {writeFailure.Message}\n{builder}");
            return null;
        }

        if (FeatureFlags.Current.CrashDump)
        {
            TryWriteDump(Path.ChangeExtension(path, ".dmp"));
        }

        // Only a fatal crash ends the process, so only then is killing the child tree correct:
        // a handled UI exception must not take the user's IDE or knowledge base down with it.
        if (fatal)
        {
            try
            {
                ChildProcesses.KillAll("fatal crash");
            }
            catch (Exception killFailure)
            {
                PrototypeLog.Write($"Killing children after a crash failed: {killFailure.Message}");
            }
        }

        return path;
    }

    /// <summary>Newest report written after <paramref name="since"/> (local time).</summary>
    public static string? Newer(DateTime since)
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return null;
            }

            return System.IO.Directory.EnumerateFiles(Directory, "crash-*.log")
                .Select(file => new FileInfo(file))
                .Where(info => info.LastWriteTime > since)
                .OrderByDescending(info => info.LastWriteTime)
                .Select(info => info.FullName)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>A crash report the user has not been told about yet.</summary>
    public static string? Unseen()
    {
        try
        {
            var marker = Path.Combine(Directory, ".last-seen");
            var since = File.Exists(marker) ? File.GetLastWriteTime(marker) : DateTime.MinValue;
            return Newer(since);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Marks everything written so far as seen, so the banner appears once.</summary>
    public static void Acknowledge()
    {
        try
        {
            File.WriteAllText(Path.Combine(Directory, ".last-seen"), DateTime.Now.ToString("O"));
        }
        catch
        {
            // A banner that repeats is annoying, not fatal.
        }
    }

    private static string Describe(Exception? exception)
    {
        if (exception is null)
        {
            return "(none)";
        }

        var builder = new StringBuilder();
        var depth = 0;
        for (var current = exception; current is not null && depth < 8; current = current.InnerException, depth++)
        {
            builder.AppendLine($"[{depth}] {current.GetType().FullName}: {current.Message}");
            builder.AppendLine($"    HResult=0x{current.HResult:X8}  Source={current.Source}");
            if (!string.IsNullOrWhiteSpace(current.StackTrace))
            {
                builder.AppendLine(current.StackTrace);
            }

            if (current is AggregateException aggregate && aggregate.InnerExceptions.Count > 1)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    builder.AppendLine($"  -- aggregated: {inner.GetType().Name}: {inner.Message}");
                }
            }
        }

        return builder.ToString();
    }

    private static string TailLog(int lines) => LogCenter.Tail(lines);

    private static void TryWriteDump(string path)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            // MiniDumpNormal (0) keeps the file small; a full dump needs admin-level tooling.
            var ok = MiniDumpWriteDump(
                process.Handle, (uint)process.Id, stream.SafeFileHandle, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            PrototypeLog.Write(ok
                ? $"Minidump written: {path}"
                : $"Minidump failed (Win32 {Marshal.GetLastWin32Error()})");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Minidump failed: {exception.Message}");
        }
    }

    [DllImport("Dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MiniDumpWriteDump(
        IntPtr process,
        uint processId,
        SafeFileHandle file,
        uint dumpType,
        IntPtr exceptionParam,
        IntPtr userStreamParam,
        IntPtr callbackParam);
}
