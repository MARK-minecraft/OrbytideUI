using NativeAssistantPrototype;

// The shell owns PrototypeLog; probe supplies the seam so ProxyExtensions can be exercised
// against temporary directories without touching an actual installation.
internal static class PrototypeLog
{
    public static void Write(string message) => Console.WriteLine("  [log] " + message);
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
        var root = Path.Combine(Directory.GetCurrentDirectory(), "probe-proxy-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var singbox = Path.Combine(root, "singbox");
            Directory.CreateDirectory(singbox);
            Check("extension absent when the binary is missing", !ProxyExtensions.Detect(root));

            File.WriteAllText(Path.Combine(singbox, "LICENSE.txt"), "text");
            Check("a license file alone is not enough", !ProxyExtensions.Detect(root));

            File.WriteAllText(Path.Combine(singbox, "sing-box.exe"), "stub");
            Check("extension detected when the binary exists", ProxyExtensions.Detect(root));

            Check("binary path follows the base directory",
                ProxyExtensions.BinaryDirectory.EndsWith("singbox", StringComparison.OrdinalIgnoreCase),
                ProxyExtensions.BinaryDirectory);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }

        Console.WriteLine(failures == 0 ? "\nALL PASS" : $"\n{failures} FAILED");
        return failures == 0 ? 0 : 1;
    }
}
