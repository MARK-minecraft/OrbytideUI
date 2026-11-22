using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace NativeAssistantPrototype;

internal static class PrototypeLog
{
    private static readonly string logPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OrbytideUI",
        "startup.log"
    );
    // Per-launch log next to this exe. The shared AppData log can stay locked by a hung
    // predecessor, which hides every startup message. This one is unique per process.
    private static readonly string launchLog = Path.Combine(
        AppContext.BaseDirectory,
        $"launch-{Environment.ProcessId}.log");

    public static void Write(string message)
    {
        var line = $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, line);
        }
        catch (Exception)
        {
            // A hung previous instance may still hold the shared log open.
        }
        try { File.AppendAllText(launchLog, line); }
        catch { /* logging must never take down the app */ }
    }
}

public partial class App : Application
{
    private Window? window;
    private string dataRoot = string.Empty;
    private DateTime lastUiFailure = DateTime.MinValue;
    private int uiFailureCount;

    static App()
    {
        var perMonitorV2 = new IntPtr(-4);
        if (!SetProcessDpiAwarenessContext(perMonitorV2))
        {
            PrototypeLog.Write(
                $"Process DPI mode was already set (Win32 error {Marshal.GetLastWin32Error()}); setting the UI thread to Per-Monitor V2."
            );
        }

        if (!AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), perMonitorV2)
            && SetThreadDpiAwarenessContext(perMonitorV2) == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            PrototypeLog.Write($"Could not enable Per-Monitor V2 DPI awareness (Win32 error {error}).");
            throw new Win32Exception(error, "Could not enable Per-Monitor V2 DPI awareness for the UI thread.");
        }

        if (!AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), perMonitorV2))
        {
            throw new InvalidOperationException("The UI thread is not running with Per-Monitor V2 DPI awareness.");
        }

        PrototypeLog.Write("Per-Monitor V2 DPI awareness enabled");
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AreDpiAwarenessContextsEqual(IntPtr dpiContextA, IntPtr dpiContextB);

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var exception = args.ExceptionObject as Exception;
            PrototypeLog.Write($"Unhandled exception: {args.ExceptionObject}");
            CrashReporter.Report("appdomain", exception, $"isTerminating={args.IsTerminating}", fatal: true);
            ChildProcesses.KillAll("appdomain exception");
        };
        // Async tasks that nobody awaited used to disappear silently. Report them, then mark
        // them observed so the finalizer does not escalate to a process crash.
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            PrototypeLog.Write($"Unobserved task exception: {args.Exception.GetBaseException().Message}");
            CrashReporter.Report("task", args.Exception, "unobserved task exception");
            args.SetObserved();
        };
        PrototypeLog.Write("App constructor started");
        InitializeComponent();
        PrototypeLog.Write("App XAML initialized");
    }

    /// <summary>
    /// A UI-thread exception leaves the window in an unknown state, but killing the app on the
    /// first hiccup is worse than the hiccup. Report it, keep running, and only treat a burst of
    /// failures as fatal.
    /// </summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        PrototypeLog.Write($"XAML exception: {args.Exception.Message}\n{args.Exception}");

        var now = DateTime.UtcNow;
        uiFailureCount = (now - lastUiFailure).TotalSeconds > 60 ? 1 : uiFailureCount + 1;
        lastUiFailure = now;

        var fatal = FeatureFlags.Current.CrashFatal || uiFailureCount >= 3;
        var path = CrashReporter.Report("dispatcher", args.Exception, $"burst={uiFailureCount}", fatal);

        if (fatal)
        {
            args.Handled = true;
            ChildProcesses.KillAll("fatal UI exception");
            Shutdown(1);
            return;
        }

        args.Handled = true;
        (window as MainWindow)?.NotifyInternalError(path);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        PrototypeLog.Write("Launch started");

        dataRoot = DataRoot.Resolve();
        var features = FeatureFlags.Load(dataRoot);
        CrashReporter.Configure(dataRoot);
        PrototypeLog.Write($"Data root: {dataRoot}");

        var multi = e.Args.Any(arg => string.Equals(arg, "--multi", StringComparison.OrdinalIgnoreCase));
        if (features.SingleInstance)
        {
            var mutex = InstanceChannel.Acquire(multi);
            if (mutex is null)
            {
                // Somebody already owns the mutex. Ask it to show itself. A predecessor that is
                // still starting up has not opened its pipe yet, so retry briefly before
                // deciding it is dead — otherwise a fast double-click yields two windows.
                var signalled = false;
                for (var attempt = 0; attempt < 4 && !signalled; attempt++)
                {
                    signalled = InstanceChannel.SignalFirst(dataRoot, multi);
                    if (!signalled)
                    {
                        Thread.Sleep(250);
                    }
                }

                if (signalled)
                {
                    PrototypeLog.Write("Another instance is running; activation requested");
                    Shutdown();
                    return;
                }

                PrototypeLog.Write("Instance mutex held but nobody answered; starting anyway");
            }
            else
            {
                // Listen before the window exists: a second launch that arrives during startup
                // must still find an open pipe.
                InstanceChannel.Listen(multi, OnActivateRequested);
                InstanceChannel.PublishPid(dataRoot);
            }
        }
        else
        {
            PrototypeLog.Write("Single instance disabled by feature flag");
        }

        PrototypeLog.Write("Creating MainWindow");
        var main = new MainWindow();
        window = main;
        PrototypeLog.Write("MainWindow created");

        main.Show();
        main.EnsureOnScreen();
        if (activationPending)
        {
            activationPending = false;
            main.ActivateFromOtherInstance();
        }

        PrototypeLog.Write("MainWindow activated");
    }

    private bool activationPending;

    private void OnActivateRequested()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (window is MainWindow main)
            {
                main.ActivateFromOtherInstance();
                return;
            }

            // The window is still being built; show it as soon as it exists.
            activationPending = true;
        }));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        InstanceChannel.ClearPid(dataRoot);
        InstanceChannel.StopListening();
        base.OnExit(e);
    }
}
