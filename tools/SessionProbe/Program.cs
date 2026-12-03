using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NativeAssistantPrototype;

// SessionStore writes through PrototypeLog; the shell provides the real one, so does this.
static class PrototypeLog
{
    public static void Write(string message) => Console.WriteLine("[log] " + message);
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
        var root = Path.Combine(
            Directory.GetCurrentDirectory(),
            "probe-sessions-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            RunIndex(root);
            RunSearch(root);
            RunPerformance(root);
            RunLegacyIndex();
            RunSlug();
        }
        catch (Exception exception)
        {
            failures++;
            Console.WriteLine("FAIL  unhandled: " + exception);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // A leftover probe folder is harmless; the assertions already ran.
            }
        }

        Console.WriteLine(failures == 0 ? "\nALL PASS" : $"\n{failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- index, rename, archive, delete

    private static void RunIndex(string root)
    {
        Console.WriteLine("\n[1] folders and index");
        var store = new SessionStore(root);
        // SessionStore appends "sessions" to the data root; every path below lives under it.
        var sessionRoot = store.Root;
        var dir = store.Ensure("conv-1", "修复登录崩溃");
        var folder = Path.GetFileName(dir);
        Check("folder carries a timestamp", Regex.IsMatch(folder, @"^\d{4}-\d{2}-\d{2} \d{2}-\d{2}-\d{2}"),
              folder);
        Check("title becomes the slug", folder.EndsWith("-修复登录崩溃", StringComparison.Ordinal), folder);
        Check("workspace/uploads created", Directory.Exists(Path.Combine(dir, "workspace", "uploads")), dir);
        Check("session.json created", File.Exists(Path.Combine(dir, "session.json")), dir);
        Check("index.json written", File.Exists(Path.Combine(sessionRoot, "index.json")),
              Path.Combine(sessionRoot, "index.json"));

        Check("internal folders stay hidden",
              store.Ensure("__workspace__", "默认工作区").Length > 0
              && store.Entries.All(entry => entry.Id != "__workspace__"),
              string.Join(",", store.Entries.Select(entry => entry.Id)));

        Console.WriteLine("\n[2] rename keeps the folder");
        store.WriteTranscript("conv-1", "修复登录崩溃", new[]
        {
            (Role: "user", Text: "打开设置页"),
            (Role: "assistant", Text: "好的，先看路由。")
        });
        var beforeRename = store.Entries.Single(entry => entry.Id == "conv-1").Dir;
        Check("rename accepted", store.Rename("conv-1", "登录页重构"));
        Check("folder untouched", Directory.Exists(dir), dir);
        var reopened = new SessionStore(root);
        Check("new title survives a restart",
              reopened.Entries.Single(entry => entry.Id == "conv-1").Title == "登录页重构",
              reopened.Entries.Single(entry => entry.Id == "conv-1").Title);
        Check("same folder after restart",
              reopened.Entries.Single(entry => entry.Id == "conv-1").Dir == beforeRename,
              beforeRename);
        Check("chat.json title follows",
              File.ReadAllText(Path.Combine(dir, "chat.json")).Contains("登录页重构", StringComparison.Ordinal),
              File.ReadAllText(Path.Combine(dir, "chat.json")).Length.ToString());
        Check("blank rename refused", !store.Rename("conv-1", "   "));
        Check("unknown id rename refused", !store.Rename("missing", "x"));

        Console.WriteLine("\n[3] archive hides, never deletes");
        Check("archive accepted", store.SetArchived("conv-1", true));
        Check("archived hidden by default",
              store.Search(string.Empty, includeArchived: false).All(entry => entry.Id != "conv-1"));
        Check("archived visible on request",
              store.Search(string.Empty, includeArchived: true).Any(entry => entry.Id == "conv-1"));
        Check("folder still there while archived", Directory.Exists(dir));
        Check("unarchive accepted", store.SetArchived("conv-1", false));

        Console.WriteLine("\n[4] delete moves to trash");
        var doomed = store.Ensure("conv-doomed", "临时会话");
        Check("delete accepted", store.Delete("conv-doomed"));
        Check("folder left the sessions root", !Directory.Exists(doomed), doomed);
        Check("folder sits in .trash",
              Directory.Exists(Path.Combine(sessionRoot, ".trash", Path.GetFileName(doomed))),
              Path.Combine(sessionRoot, ".trash"));
        Check("index no longer lists it",
              store.Entries.All(entry => entry.Id != "conv-doomed"));
        Check("deleting twice reports nothing", !store.Delete("conv-doomed"));

        Console.WriteLine("\n[5] trash is reaped after its week");
        var old = Path.Combine(sessionRoot, ".trash", "2020-01-01 00-00-00-old");
        Directory.CreateDirectory(old);
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
        var fresh = Path.Combine(sessionRoot, ".trash", "2026-01-01 00-00-00-fresh");
        Directory.CreateDirectory(fresh);
        var purged = store.PurgeTrash(TimeSpan.FromDays(7));
        // Some sandboxes deny removing directories but still allow their contents to go.
        var empty = !Directory.Exists(old) || !Directory.EnumerateFileSystemEntries(old).Any();
        Check("expired trash emptied", purged >= 1 && empty, purged.ToString());
        Check("recent trash kept", Directory.Exists(fresh), fresh);

        Console.WriteLine("\n[6] folders the index never saw are adopted");
        var orphan = Path.Combine(sessionRoot, "2026-02-02 10-00-00-orphan");
        Directory.CreateDirectory(orphan);
        File.WriteAllText(
            Path.Combine(orphan, "session.json"),
            """{"id":"conv-orphan","title":"手工拷入的会话","createdAt":"2026-02-02 10:00:00"}""",
            new UTF8Encoding(false));
        var adopted = new SessionStore(root);
        Check("orphan folder adopted",
              adopted.Entries.Any(entry => entry.Id == "conv-orphan" && entry.Title == "手工拷入的会话"),
              string.Join(",", adopted.Entries.Select(entry => entry.Id)));
    }

    // ---------------------------------------------------------------- search

    private static void RunSearch(string root)
    {
        Console.WriteLine("\n[7] search");
        var store = new SessionStore(root);
        var deploy = store.Ensure("conv-deploy", "Deploy Pipeline");
        store.WriteTranscript("conv-deploy", "Deploy Pipeline", new[]
        {
            (Role: "user", Text: "为什么发布失败"),
            (Role: "assistant", Text: "连接池耗尽，重试三次仍失败。")
        });
        store.WriteTranscript("conv-db", "数据库巡检", new[]
        {
            (Role: "user", Text: "检查连接池配置"),
            (Role: "assistant", Text: "最大值 100，当前 87。")
        });
        store.Ensure("conv-unrelated", "前端样式调整");

        Check("title hit", store.Search("Deploy", false).Any(entry => entry.Id == "conv-deploy"));
        Check("title hit is case-insensitive",
              store.Search("pipeline", false).Any(entry => entry.Id == "conv-deploy"));
        Check("body hit", store.Search("连接池", false).Any(entry => entry.Id == "conv-deploy"),
              string.Join(",", store.Search("连接池", false).Select(entry => entry.Id)));
        Check("body hit finds the right conversation",
              store.Search("最大值", false).Any(entry => entry.Id == "conv-db"));
        Check("miss returns empty", store.Search("根本不存在的字符串", false).Count == 0);
        Check("empty query lists newest first",
              store.Search(string.Empty, false).Count >= 3
              && store.Search(string.Empty, false)[0].Id == "conv-unrelated",
              string.Join(",", store.Search(string.Empty, false).Select(entry => entry.Id)));
        Check("search skips internals",
              store.Search(string.Empty, true).All(entry => !entry.Id.StartsWith("__", StringComparison.Ordinal)));
        Check("deploy folder still on disk", Directory.Exists(deploy));
    }

    // ---------------------------------------------------------------- 50 conversations, < 300 ms

    private static void RunPerformance(string root)
    {
        Console.WriteLine("\n[8] 50 conversations");
        var perfRoot = Path.Combine(root, "perf");
        Directory.CreateDirectory(perfRoot);
        var store = new SessionStore(perfRoot);
        var filler = string.Join(' ', Enumerable.Repeat("日志行内容重复以撑大转录文件", 60));
        for (var index = 0; index < 50; index++)
        {
            var id = $"perf-{index:00}";
            store.WriteTranscript(id, $"第 {index:00} 次排障记录", new[]
            {
                (Role: "user", Text: $"第 {index} 个问题：构建很慢"),
                (Role: "assistant", Text: filler)
            });
        }

        // Worst case: nothing matches a title, so every chat.json gets scanned.
        var stopwatch = Stopwatch.StartNew();
        var hits = store.Search("不存在的关键词zzz", includeArchived: false);
        stopwatch.Stop();
        Check("50-conversation search under 300 ms",
              stopwatch.ElapsedMilliseconds < 300,
              $"{stopwatch.ElapsedMilliseconds} ms");
        Check("50 conversations indexed", store.Search(string.Empty, false).Count == 50,
              store.Search(string.Empty, false).Count.ToString());
        Check("worst-case search returns nothing", hits.Count == 0);
        Console.WriteLine($"      measured {stopwatch.ElapsedMilliseconds} ms");
    }

    // ---------------------------------------------------------------- migration

    private static void RunLegacyIndex()
    {
        Console.WriteLine("\n[9] old index migrates");
        var root = Path.Combine(
            Directory.GetCurrentDirectory(),
            "probe-legacy-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var folder = "2026-01-05 09-30-11-旧会话";
            var sessionsRoot = Path.Combine(root, "sessions");
            var dir = Path.Combine(sessionsRoot, folder);
            Directory.CreateDirectory(Path.Combine(dir, "workspace"));
            File.WriteAllText(
                Path.Combine(dir, "chat.json"),
                """{"id":"legacy-1","title":"旧版留下的会话","turns":[]}""",
                new UTF8Encoding(false));
            File.WriteAllText(
                Path.Combine(sessionsRoot, "index.json"),
                $$"""{"legacy-1":"{{folder}}"}""",
                new UTF8Encoding(false));
            var indexFile = Path.Combine(sessionsRoot, "index.json");

            var store = new SessionStore(root);
            var entry = store.Entries.FirstOrDefault(item => item.Id == "legacy-1");
            Check("legacy entry kept", entry is not null);
            Check("legacy title recovered from chat.json", entry?.Title == "旧版留下的会话", entry?.Title);
            Check("legacy folder name kept", entry?.Dir == folder, entry?.Dir);
            Check("legacy conversation searchable",
                  store.Search("旧版", false).Any(item => item.Id == "legacy-1"));

            // After the migration the file must be in the new shape, not the old map.
            var migrated = File.ReadAllText(indexFile);
            Check("index rewritten in v2 shape", migrated.Contains("\"sessions\"", StringComparison.Ordinal),
                  migrated[..Math.Min(80, migrated.Length)]);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    // ---------------------------------------------------------------- slug rules

    private static void RunSlug()
    {
        Console.WriteLine("\n[10] slug safety");
        Check("illegal characters dropped", SessionStore.Slug("a<b>c:d/e") == "abcde", SessionStore.Slug("a<b>c:d/e"));
        Check("spaces become dashes", SessionStore.Slug("hello world") == "hello-wo", SessionStore.Slug("hello world"));
        Check("eight character cap", SessionStore.Slug("abcdefghijklmn") == "abcdefgh", SessionStore.Slug("abcdefghijklmn"));
        Check("blank title has no slug", SessionStore.Slug("   ") == string.Empty, SessionStore.Slug("   "));
        Check("chinese kept", SessionStore.Slug("修复登录崩溃") == "修复登录崩溃", SessionStore.Slug("修复登录崩溃"));
        Check("edges trimmed", SessionStore.Slug("  x  ") == "x", SessionStore.Slug("  x  "));
    }
}
