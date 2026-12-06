using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NativeAssistantPrototype;

/// <summary>
/// Behaviour of the window itself, independent of any browser: coming to the front when a
/// second copy is launched, staying on a monitor that still exists, and opening folders.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// A second launch hands over an "activate" line on the named pipe. Arriving here means the
    /// user double-clicked the icon and expects the window in front of them, not behind a
    /// full-screen app and not on a monitor that is no longer connected.
    /// </summary>
    public void ActivateFromOtherInstance()
    {
        try
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            Show();
            EnsureOnScreen();
            Activate();
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetForegroundWindow(hwnd);
                if (!IsActive)
                {
                    // SetForegroundWindow is refused while the user is typing in another
                    // window; a momentary topmost flip is the documented way around it.
                    Topmost = true;
                    Topmost = false;
                    Activate();
                }
            }

            PrototypeLog.Write("Window activated by a second launch");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Activation from a second launch failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Keeps the window on a monitor that still exists. A remembered position on a
    /// disconnected display opens the window off-screen, which looks exactly like a crash.
    /// </summary>
    public void EnsureOnScreen()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && MonitorFromWindow(hwnd, MonitorDefaultToNull) != IntPtr.Zero)
            {
                return;
            }

            var area = SystemParameters.WorkArea;
            var width = ActualWidth > 0 ? ActualWidth : Width;
            var height = ActualHeight > 0 ? ActualHeight : Height;
            Left = area.Left + Math.Max(0, (area.Width - width) / 2);
            Top = area.Top + Math.Max(0, (area.Height - height) / 2);
            PrototypeLog.Write("Window re-centred on the primary work area");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Placing the window failed: {exception.Message}");
        }
    }

    /// <summary>Reports a handled UI exception without ending the session.</summary>
    public void NotifyInternalError(string? logPath)
    {
        Post("app.error", new
        {
            message = "界面出现异常，已写入崩溃日志；可以继续使用。若反复出现，请把日志目录发给我。",
            path = logPath ?? string.Empty
        });
    }

    private void OpenFolder(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Opening {path} failed: {exception.Message}");
            Post("app.error", new { message = $"打开目录失败：{exception.Message}", path = string.Empty });
        }
    }

    /// <summary>Licence texts ship beside the exe, not inside the data root: they belong to the build.</summary>
    private static string LicensesDirectory => Path.Combine(AppContext.BaseDirectory, "licenses");

    private void OpenLicenses()
    {
        // OpenFolder would silently create an empty directory, which would look like the build
        // shipped no licences at all. Say so instead.
        if (!Directory.Exists(LicensesDirectory))
        {
            Post("app.error", new { message = "这个构建没有附带 licenses 目录。", path = string.Empty });
            return;
        }

        OpenFolder(LicensesDirectory);
    }

    private const int MonitorDefaultToNull = 0;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
}
