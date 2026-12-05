namespace NativeAssistantPrototype;

/// <summary>
/// The probe's own log sink. The real <c>PrototypeLog</c> writes into the app's log folder,
/// which the probe does not have; the messages are kept in memory so a failure can show
/// what was logged.
/// </summary>
internal static class PrototypeLog
{
    public static List<string> Messages { get; } = [];

    public static void Write(string message) => Messages.Add(message);
}
