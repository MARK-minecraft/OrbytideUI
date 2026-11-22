namespace NativeAssistantPrototype;

/// <summary>
/// One folder holds settings, sessions, knowledge and crash logs. Resolution happens before
/// any window exists (the single-instance check needs a place to put its pid file), so it
/// cannot live inside MainWindow any more.
/// </summary>
internal static class DataRoot
{
    public static string Preferred => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OrbytideUI");

    /// <summary>Sibling root, same user scope: renaming the exe changes nothing.</summary>
    public static string Portable => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OrbytideUI-data");

    public static string Fallback => Path.Combine(AppContext.BaseDirectory, "app-data");

    /// <summary>
    /// Returns the first usable folder and carries settings across when the choice changes.
    /// Cached: three callers ask for it during startup and each probe touches the disk.
    /// </summary>
    public static string Resolve()
    {
        lock (Gate)
        {
            if (resolved is not null)
            {
                return resolved;
            }

            var preferred = Preferred;
            if (IsWritable(preferred))
            {
                // AppData works again: bring back whatever was saved while it was locked.
                if (File.Exists(Path.Combine(Portable, "chat-settings.json")) &&
                    !File.Exists(Path.Combine(preferred, "chat-settings.json")))
                {
                    AdoptLegacyData(Portable, preferred);
                    PrototypeLog.Write("Restored settings from the fallback data root");
                }

                return resolved = preferred;
            }

            var target = IsWritable(Portable) ? Portable : Fallback;
            PrototypeLog.Write($"AppData locked - using fallback data root: {target}");
            AdoptLegacyData(preferred, target);
            return resolved = target;
        }
    }

    private static string? resolved;
    private static readonly object Gate = new();

    /// <summary>
    /// Only the ability to create and write matters. Deleting the probe can fail for reasons
    /// that have nothing to do with permissions (an antivirus holding the freshly created file
    /// for a moment), which once looked like a locked folder.
    /// </summary>
    public static bool IsWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            PrototypeLog.Write($"Data root not usable ({dir}): {ex.GetType().Name} {ex.Message}");
            return false;
        }

        var probe = Path.Combine(dir, $".probe-{Environment.ProcessId}");
        try
        {
            using var stream = new FileStream(probe, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            stream.WriteByte(0);
        }
        catch (Exception ex)
        {
            PrototypeLog.Write($"Data root not writable ({dir}): {ex.GetType().Name} {ex.Message}");
            return false;
        }

        try { File.Delete(probe); } catch { /* leftovers are harmless */ }
        return true;
    }

    /// <summary>
    /// Copies the live payload into another root. Best effort only: a file held open by a hung
    /// predecessor is skipped, never fatal.
    /// </summary>
    public static void AdoptLegacyData(string sourceRoot, string targetRoot)
    {
        if (!Directory.Exists(sourceRoot))
        {
            return;
        }

        void CopyFile(string name)
        {
            try
            {
                var source = Path.Combine(sourceRoot, name);
                var target = Path.Combine(targetRoot, name);
                if (!File.Exists(source) || File.Exists(target))
                {
                    return;
                }

                Directory.CreateDirectory(targetRoot);
                File.Copy(source, target, overwrite: false);
                PrototypeLog.Write($"Adopted {name}");
            }
            catch (Exception ex)
            {
                PrototypeLog.Write($"Adopting {name} failed: {ex.Message}");
            }
        }

        void CopyTree(string name)
        {
            try
            {
                var source = Path.Combine(sourceRoot, name);
                if (!Directory.Exists(source))
                {
                    return;
                }

                var copied = 0;
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    var target = Path.Combine(targetRoot, Path.GetRelativePath(sourceRoot, file));
                    if (File.Exists(target))
                    {
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target, overwrite: false);
                    copied++;
                }

                PrototypeLog.Write($"Adopted {name}/ ({copied} files)");
            }
            catch (Exception ex)
            {
                PrototypeLog.Write($"Adopting {name}/ failed: {ex.Message}");
            }
        }

        CopyFile("chat-settings.json");
        CopyFile("model-catalog.json");
        CopyFile("proxy.json");
        CopyFile("permissions.json");
        CopyTree("profiles");
        CopyTree("history");
        CopyTree("sessions");
    }
}
