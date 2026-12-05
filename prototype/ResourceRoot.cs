using System.Text;
using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// One folder for the big, downloadable pieces: the IDE bundle and the embedding model.
///
/// Both used to live wherever their component happened to put them — the IDE under
/// <c>&lt;dataRoot&gt;/ide</c>, the model under <c>&lt;dataRoot&gt;/knowledge/anythingllm/storage/models</c>.
/// That made a test run re-download a 23 MB model into every throw-away data root, and it made
/// "where did my 100 MB go" unanswerable for the user. They now share one root that is visible
/// and changeable from the settings page, and can be pointed at an existing checkout with
/// <c>ORBYTIDE_RESOURCE_ROOT</c> so a test run downloads nothing.
///
/// Resolution order (first existing/usable wins):
///   1. <c>ORBYTIDE_RESOURCE_ROOT</c> — how automation points at a prepared folder;
///   2. <c>resources.root</c> in chat-settings.json — what the settings page writes;
///   3. <c>&lt;dataRoot&gt;/resources</c> — the default.
/// The env var deliberately outranks the setting: a test run must not be redirected by a
/// stale value somebody saved while clicking around.
/// </summary>
internal static class ResourceRoot
{
    public const string EnvName = "ORBYTIDE_RESOURCE_ROOT";

    public static string Resolve(string dataRoot)
    {
        var fromEnv = Environment.GetEnvironmentVariable(EnvName);
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            try { return Path.GetFullPath(fromEnv.Trim().Trim('"')); } catch { /* fall through */ }
        }

        var fromSettings = ReadSetting(dataRoot);
        if (!string.IsNullOrWhiteSpace(fromSettings))
        {
            try { return Path.GetFullPath(fromSettings); } catch { /* fall through */ }
        }

        return Path.GetFullPath(Path.Combine(dataRoot, "resources"));
    }

    public static string IdeDir(string dataRoot) => Path.Combine(Resolve(dataRoot), "ide");

    /// <summary>The extracted code-server / openvscode-server bundle.</summary>
    public static string IdeBundle(string dataRoot) => Path.Combine(IdeDir(dataRoot), "code-server");

    public static string Models(string dataRoot) => Path.Combine(Resolve(dataRoot), "models");

    /// <summary>Human-readable source of the current choice, for the settings page and logs.</summary>
    public static string Origin(string dataRoot)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvName))) return "环境变量";
        if (!string.IsNullOrWhiteSpace(ReadSetting(dataRoot))) return "设置";
        return "默认";
    }

    /// <summary>
    /// Moves a bundle/model that an older build wrote to its own location into the shared root.
    /// Only runs when the destination is empty, so a prepared resource folder is never touched.
    /// </summary>
    public static void Adopt(string oldRoot, string newRoot, string label)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(oldRoot) || string.IsNullOrWhiteSpace(newRoot)) return;
            if (!Directory.Exists(oldRoot)) return;
            var source = new DirectoryInfo(oldRoot);
            if (!source.EnumerateFileSystemInfos().Any()) return;
            if (Directory.Exists(newRoot) && new DirectoryInfo(newRoot).EnumerateFileSystemInfos().Any()) return;

            Directory.CreateDirectory(Path.GetDirectoryName(newRoot)!);
            Directory.Move(oldRoot, newRoot);
            PrototypeLog.Write($"Adopted {label} into the shared resource root: {oldRoot} -> {newRoot}");
        }
        catch (Exception exception)
        {
            // A locked or cross-volume folder is not fatal: the component falls back to its
            // own location and the settings page shows which one is in use.
            PrototypeLog.Write($"Adopting {label} failed: {exception.Message}");
        }
    }

    private static string? ReadSetting(string dataRoot)
    {
        try
        {
            var path = Path.Combine(dataRoot, "resources.json");
            if (!File.Exists(path)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!document.RootElement.TryGetProperty("root", out var root)
                || root.ValueKind != JsonValueKind.String) return null;
            var text = root.GetString();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Stores the user's choice. An empty value removes the override and falls back to the
    /// default folder, which is what "恢复默认" does in the settings page.
    /// </summary>
    public static string Save(string dataRoot, string? root)
    {
        var path = Path.Combine(dataRoot, "resources.json");
        var value = root?.Trim().Trim('"') ?? string.Empty;
        if (value.Length == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return Resolve(dataRoot);
        }

        var full = Path.GetFullPath(value);
        Directory.CreateDirectory(full);
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(new { root = full }, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        return full;
    }
}
