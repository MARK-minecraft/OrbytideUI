using NativeAssistantPrototype;

static class PrototypeLog
{
    public static void Write(string message) => Console.WriteLine("[log] " + message);
}

/// <summary>
/// Headless check of the single-instance channel: mutex ownership, pid publication, the named
/// pipe and the "nobody listening" fallback. The window raising itself is the only part this
/// cannot prove, and that needs a real desktop.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0] : "hold";
        var dataRoot = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "orbytide-instance-probe");
        Directory.CreateDirectory(dataRoot);

        switch (mode)
        {
            case "hold":
            {
                var mutex = InstanceChannel.Acquire(multi: false);
                if (mutex is null)
                {
                    Console.WriteLine("RESULT not-first");
                    return 2;
                }

                Console.WriteLine("RESULT first");
                InstanceChannel.PublishPid(dataRoot);
                var activated = 0;
                InstanceChannel.Listen(false, () =>
                {
                    activated++;
                    Console.WriteLine($"ACTIVATED {activated}");
                });
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < deadline && activated == 0)
                {
                    Thread.Sleep(200);
                }

                Console.WriteLine(activated > 0 ? "RESULT activated" : "RESULT timeout");
                return activated > 0 ? 0 : 3;
            }
            case "signal":
            {
                var ok = InstanceChannel.SignalFirst(dataRoot, multi: false);
                Console.WriteLine(ok ? "RESULT signalled" : "RESULT no-target");
                return ok ? 0 : 4;
            }
            case "steal":
            {
                // Mimics a launch that finds a stale pid and a dead owner: it must not hang.
                var mutex = InstanceChannel.Acquire(multi: false);
                Console.WriteLine(mutex is null ? "RESULT blocked" : "RESULT acquired");
                return mutex is null ? 5 : 0;
            }
            default:
                Console.WriteLine("unknown mode");
                return 1;
        }
    }
}
