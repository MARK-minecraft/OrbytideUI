using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// Behaviour switches, stored as a plain <c>features</c> node inside chat-settings.json so a
/// broken build can be disabled by editing one file. They are read straight from JSON rather
/// than through ChatSettingsStore: the single-instance check runs before any window exists and
/// must not depend on DPAPI being usable.
/// </summary>
internal sealed class FeatureFlags
{
    public bool SingleInstance { get; set; } = true;
    public bool CrashDump { get; set; }
    public bool CrashFatal { get; set; }
    public bool LegacyContext { get; set; }
    public bool PermissionConfirm { get; set; } = true;

    /// <summary>
    /// Which engine answers Agent / Search turns: <c>native</c> (the streaming client in this
    /// process) or <c>dsh</c> (a DeepSeek Harness child process). Plain chat always stays on the
    /// native path — dsh reports text at commit points, so it cannot stream a conversation.
    /// </summary>
    public string ChatEngine { get; set; } = "native";

    /// <summary>
    /// Shows the numbers that prove the machine works — token rates, token counts, model host,
    /// retrieval scores, the injection preview. Off by default: a normal user asked for an
    /// answer, not for the instrumentation that produced it.
    /// </summary>
    public bool DeveloperMode { get; set; }

    private static FeatureFlags current = new();

    /// <summary>Applies a live edit without a restart (the settings page writes immediately).</summary>
    public static void Apply(FeatureFlags flags)
    {
        current = flags;
    }

    public static FeatureFlags Current => current;

    public static FeatureFlags Load(string dataRoot)
    {
        try
        {
            var path = Path.Combine(dataRoot, "chat-settings.json");
            if (!File.Exists(path))
            {
                return current = new FeatureFlags();
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            if (!document.RootElement.TryGetProperty("features", out var node)
                || node.ValueKind != JsonValueKind.Object)
            {
                return current = new FeatureFlags();
            }

            bool Flag(string name, bool fallback)
            {
                foreach (var property in node.EnumerateObject())
                {
                    if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    return property.Value.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.String => !bool.TryParse(property.Value.GetString(), out var parsed) || parsed,
                        _ => fallback
                    };
                }

                return fallback;
            }

            string Text(string name, string fallback)
            {
                foreach (var property in node.EnumerateObject())
                {
                    if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    return property.Value.ValueKind == JsonValueKind.String
                           && !string.IsNullOrWhiteSpace(property.Value.GetString())
                        ? property.Value.GetString()!.Trim()
                        : fallback;
                }

                return fallback;
            }

            return current = new FeatureFlags
            {
                SingleInstance = Flag("singleInstance", true),
                CrashDump = Flag("crashDump", false),
                CrashFatal = Flag("crashFatal", false),
                LegacyContext = Flag("legacyContext", false),
                PermissionConfirm = Flag("permissionConfirm", true),
                ChatEngine = Text("chatEngine", "native")
            };
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading feature flags failed: {exception.Message}");
            return current = new FeatureFlags();
        }
    }
}
