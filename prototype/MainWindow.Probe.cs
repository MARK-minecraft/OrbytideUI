using System.Linq;
using System.Windows;

namespace NativeAssistantPrototype;

/// <summary>
/// <c>--probe-anything</c>：发布自检开关，和 <c>--probe-chat</c> 同一性质的调试入口。
///
/// 它存在的理由很具体：知识库"找不到 Node.js"只会在「干净 PATH 的真窗口启动」里复现——
/// 开发 shell 里 node 永远在 PATH 上，什么测试都绿。所以发布脚本剥离 PATH 后真机启动一次，
/// 由这里直接拉起知识引擎，把结论写进 launch-&lt;pid&gt;.log 并用退出码回报（0=引擎可用），
/// 一条命令自证「随包 node.exe 开箱即用」。
/// </summary>
public sealed partial class MainWindow
{
    private void ConfigureAnythingProbe()
    {
        if (!Environment.GetCommandLineArgs()
                .Any(a => string.Equals(a, "--probe-anything", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        PrototypeLog.Write("Anything probe mode on (--probe-anything)");
        Loaded += async (_, _) => await RunAnythingProbeAsync();
    }

    private async Task RunAnythingProbeAsync()
    {
        try
        {
            // Grab the client BEFORE the engine has a port. This is the exact shape that used to
            // poison the session: the client's base URL snapshot froze at http://127.0.0.1:0 and
            // every later knowledge call died with a socket error. If that ever regresses, the
            // ListWorkspacesAsync below fails and the probe exits non-zero.
            var client = anything.Client;

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var (ok, message) = await anything.StartAsync(cts.Token);
            PrototypeLog.Write($"Anything probe result: ok={ok} message={message}");
            if (!ok)
            {
                Application.Current.Shutdown(1);
                return;
            }

            var workspaces = await client.ListWorkspacesAsync(cts.Token);
            PrototypeLog.Write($"Anything probe API round-trip ok: {workspaces.Count} workspace(s)");
            Application.Current.Shutdown(0);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Anything probe crashed: {exception}");
            Application.Current.Shutdown(2);
        }
    }
}
