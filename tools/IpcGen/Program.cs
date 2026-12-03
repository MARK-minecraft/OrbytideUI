using System.Text;
using IpcGen;
using NativeAssistantPrototype;

// Turns Ipc/Contracts.cs into the two files the page consumes:
//   web/ipc.generated.js  – the name lists plus payload key lists, read at runtime
//   web/ipc.d.ts          – the same information as TypeScript types
//
// Run without arguments to (re)generate. Run with --check to fail when the files on disk are
// stale, which is what tools/IpcProbe does after touching the contract.

var check = args.Any(a => a.Equals("--check", StringComparison.OrdinalIgnoreCase));
var outDir = ReadOption("--out") ?? FindWebDirectory();

if (outDir is null)
{
    Console.Error.WriteLine("ipcgen: cannot locate prototype/web; pass --out <dir>.");
    return 2;
}

var events = IpcContract.All
    .Where(m => m.Direction == IpcDirection.ToWeb)
    .OrderBy(m => m.Name, StringComparer.Ordinal)
    .ToArray();
var commands = IpcContract.All
    .Where(m => m.Direction == IpcDirection.ToHost)
    .OrderBy(m => m.Name, StringComparer.Ordinal)
    .ToArray();

var js = Artifacts.RenderJs(events, commands);
var dts = Artifacts.RenderDts(events, commands);

var jsPath = Path.Combine(outDir, "ipc.generated.js");
var dtsPath = Path.Combine(outDir, "ipc.d.ts");

if (check)
{
    var stale = new List<string>();
    Compare(jsPath, js, stale);
    Compare(dtsPath, dts, stale);
    if (stale.Count > 0)
    {
        foreach (var line in stale)
        {
            Console.Error.WriteLine(line);
        }

        Console.Error.WriteLine($"ipcgen: {stale.Count} file(s) out of date; run `dotnet run --project tools/IpcGen`.");
        return 3;
    }

    Console.WriteLine($"ipcgen: up to date ({events.Length} events, {commands.Length} commands).");
    return 0;
}

Directory.CreateDirectory(outDir);
File.WriteAllText(jsPath, js, new UTF8Encoding(false));
File.WriteAllText(dtsPath, dts, new UTF8Encoding(false));
Console.WriteLine($"ipcgen: {events.Length} events, {commands.Length} commands -> {jsPath}, {dtsPath}");
return 0;

string? ReadOption(string name)
{
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            return args[i + 1];
        }
    }

    return null;
}

// Walk up from the build output until a directory that holds prototype/web shows up.
string? FindWebDirectory()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        var candidate = Path.Combine(dir.FullName, "prototype", "web");
        if (Directory.Exists(candidate))
        {
            return candidate;
        }

        dir = dir.Parent;
    }

    return null;
}

static void Compare(string path, string expected, List<string> problems)
{
    if (!File.Exists(path))
    {
        problems.Add($"missing: {path}");
        return;
    }

    var actual = File.ReadAllText(path).Replace("\r\n", "\n");
    if (actual == expected)
    {
        return;
    }

    var a = actual.Split('\n');
    var b = expected.Split('\n');
    var line = 0;
    while (line < a.Length && line < b.Length && a[line] == b[line])
    {
        line++;
    }

    problems.Add($"stale: {path} (first difference at line {line + 1})");
}
