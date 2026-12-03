using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NativeAssistantPrototype;

/// <summary>
/// Points the per-user Windows proxy at the bundled core while it runs and restores the previous
/// values afterwards. Only HKCU\...\Internet Settings is touched, and the old values are captured
/// before the first change so a normal stop always puts the machine back the way it was.
/// </summary>
internal static class SystemProxy
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionRefresh = 37;
    private const int InternetOptionSettingsChanged = 39;

    private static Previous? previous;

    public static bool IsApplied { get; private set; }

    public static string? AppliedEndpoint { get; private set; }

    private sealed record Previous(int Enable, string? Server, string? Override);

    public static void Apply(int port)
    {
        if (port is <= 0 or > 65535)
        {
            return;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
            if (key is null)
            {
                return;
            }

            var endpoint = $"127.0.0.1:{port}";
            if (IsApplied && string.Equals(AppliedEndpoint, endpoint, StringComparison.Ordinal))
            {
                return;
            }

            previous ??= Capture(key);
            key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
            key.SetValue("ProxyServer", endpoint, RegistryValueKind.String);
            key.SetValue("ProxyOverride", "<local>;127.0.0.1;localhost;*.local", RegistryValueKind.String);
            AppliedEndpoint = endpoint;
            IsApplied = true;
            Notify();
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Applying the system proxy failed: {exception.Message}");
        }
    }

    public static void Restore()
    {
        if (!IsApplied)
        {
            return;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
            if (key is null)
            {
                return;
            }

            if (previous is { } saved)
            {
                key.SetValue("ProxyEnable", saved.Enable, RegistryValueKind.DWord);
                if (saved.Server is null)
                {
                    key.DeleteValue("ProxyServer", throwOnMissingValue: false);
                }
                else
                {
                    key.SetValue("ProxyServer", saved.Server, RegistryValueKind.String);
                }

                if (saved.Override is null)
                {
                    key.DeleteValue("ProxyOverride", throwOnMissingValue: false);
                }
                else
                {
                    key.SetValue("ProxyOverride", saved.Override, RegistryValueKind.String);
                }
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Restoring the system proxy failed: {exception.Message}");
        }
        finally
        {
            IsApplied = false;
            AppliedEndpoint = null;
            previous = null;
            Notify();
        }
    }

    /// <summary>
    /// Clears a leftover "127.0.0.1:port" proxy that nobody is listening on any more. Without this
    /// a hard kill (or a crash) would leave the machine without internet until the user notices.
    /// </summary>
    public static bool HealStale()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
            if (key?.GetValue("ProxyEnable") is not int enable || enable == 0)
            {
                return false;
            }

            if (key.GetValue("ProxyServer") is not string server
                || !server.StartsWith("127.0.0.1:", StringComparison.Ordinal))
            {
                return false;
            }

            if (!int.TryParse(server["127.0.0.1:".Length..], out var port) || IsListening(port))
            {
                return false;
            }

            key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            Notify();
            PrototypeLog.Write($"Cleared a stale system proxy pointing at 127.0.0.1:{port} (nothing listening).");
            return true;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Checking for a stale system proxy failed: {exception.Message}");
            return false;
        }
    }

    private static Previous Capture(RegistryKey key)
    {
        var enable = key.GetValue("ProxyEnable") is int value ? value : 0;
        var server = key.GetValue("ProxyServer") as string;
        var overrides = key.GetValue("ProxyOverride") as string;
        return new Previous(enable, server, overrides);
    }

    private static bool IsListening(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(endpoint => endpoint.Port == port);
        }
        catch
        {
            // Cannot tell - assume the port is usable and leave the setting alone.
            return true;
        }
    }

    private static void Notify()
    {
        try
        {
            InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
        }
        catch
        {
            // Best effort: the registry values are already correct.
        }
    }

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);
}
