namespace NativeAssistantPrototype;

internal sealed record ProbeResult(string Label, string Path, bool Writable, string Error);

/// <summary>
/// Startup self-check: a folder the app cannot write is the root cause of most reported bugs
/// (locked AppData, ACL-restricted Desktop, a redirected Documents folder). Probed once at
/// startup and on demand from the settings page.
/// </summary>
internal static class Diagnostics
{
    public static ProbeResult Probe(string label, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new ProbeResult(label, "(未设置)", false, "路径为空");
        }

        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception exception)
        {
            return new ProbeResult(label, path, false, Explain(exception));
        }

        var probe = Path.Combine(path, $".orbytide-probe-{Environment.ProcessId}");
        try
        {
            using (var stream = new FileStream(probe, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                stream.WriteByte(0);
            }
        }
        catch (Exception exception)
        {
            return new ProbeResult(label, path, false, Explain(exception));
        }

        // Deletion is best effort: an antivirus holding the file for a moment is not a
        // permission problem, and treating it as one produces false alarms.
        try { File.Delete(probe); } catch { /* harmless leftover */ }
        return new ProbeResult(label, path, true, string.Empty);
    }

    public static IReadOnlyList<ProbeResult> Run(string dataRoot, string? workspaceRoot)
    {
        var results = new List<ProbeResult>(4)
        {
            Probe("数据目录", dataRoot),
            Probe("桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            Probe("文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))
        };

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            results.Add(Probe("当前工作区", workspaceRoot));
        }

        foreach (var result in results.Where(item => !item.Writable))
        {
            PrototypeLog.Write($"PROBE FAIL {result.Label} {result.Path} {result.Error}");
        }

        return results;
    }

    public static object Payload(IReadOnlyList<ProbeResult> results) => new
    {
        at = DateTime.Now.ToString("HH:mm:ss"),
        items = results.Select(item => new
        {
            label = item.Label,
            path = item.Path,
            writable = item.Writable,
            error = item.Error
        }).ToArray(),
        ok = results.All(item => item.Writable)
    };

    private static string Explain(Exception exception) => exception switch
    {
        UnauthorizedAccessException => "拒绝访问（文件夹只读或权限不足）",
        DirectoryNotFoundException => "目录不存在且无法创建",
        PathTooLongException => "路径过长",
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => "文件被占用",
        IOException => $"磁盘或占用问题：{exception.Message}",
        _ => $"{exception.GetType().Name}：{exception.Message}"
    };
}
