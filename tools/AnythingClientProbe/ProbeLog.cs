using System.Diagnostics;

namespace NativeAssistantPrototype;

// The probe links AnythingClient.cs directly and owns no log folder, so the shared log
// seam becomes a console line here — same shim pattern as AnythingRuntimeProbe.
internal static class PrototypeLog
{
    public static void Write(string message) => Console.WriteLine("  [log] " + message);
}
