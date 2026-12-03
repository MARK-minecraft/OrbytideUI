namespace NativeAssistantPrototype;

/// <summary>
/// Whether the optional proxy extension is actually present in this installation.
///
/// The C# types stay compiled (HTTP clients use ProxyHttp even without sing-box), but the
/// sing-box binary is a separate, ~92 MB payload. A core package can omit it; in that case the
/// host must never try to start it, and the page must not offer proxy controls that do nothing.
/// </summary>
internal static class ProxyExtensions
{
    private static readonly Lazy<bool> Detected = new(Detect, LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool Available => Detected.Value;

    public static string BinaryDirectory => Path.Combine(AppContext.BaseDirectory, "singbox");

    private static bool Detect() => Detect(AppContext.BaseDirectory);

    /// <summary>Testable seam: checks a directory the caller controls instead of the exe folder.</summary>
    internal static bool Detect(string baseDirectory)
    {
        try
        {
            var binary = Path.Combine(baseDirectory, "singbox", "sing-box.exe");
            if (!File.Exists(binary))
            {
                PrototypeLog.Write("Proxy extension not installed (singbox/sing-box.exe missing); proxy UI disabled.");
                return false;
            }

            return true;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Checking the proxy extension failed: {exception.Message}");
            return false;
        }
    }
}
