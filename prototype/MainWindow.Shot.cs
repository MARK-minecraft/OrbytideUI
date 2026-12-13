using System.IO;
using System.Linq;
using Microsoft.Web.WebView2.Core;

namespace NativeAssistantPrototype;

/// <summary>
/// 只有带 <c>--shot-dir=</c> 的调试启动会走到这里：把窗口置顶放大，等页面自检通过后，
/// 用 WebView2 自己的预览接口把画面写成 PNG。窗口被遮挡时那个接口会抛 0x8007139F，
/// 所以要先确保窗口可见且在最上面——这一步正是为了自证“窗口里不是一块黑”。
/// </summary>
public sealed partial class MainWindow
{
    private string? shotDirectory;

    private void ConfigureShots()
    {
        var arg = Environment.GetCommandLineArgs()
            .FirstOrDefault(a => a.StartsWith("--shot-dir=", StringComparison.Ordinal));
        if (arg is null) return;
        shotDirectory = arg["--shot-dir=".Length..].Trim('"');
        Directory.CreateDirectory(shotDirectory);
        PrototypeLog.Write($"Screenshot mode on: {shotDirectory}");
        WindowState = System.Windows.WindowState.Maximized;
        Topmost = true;
    }

    /// <summary>页面自检通过后调用。聊天页一张、轨迹页一张，各留一份真窗口证据。</summary>
    private async Task CaptureShotsAsync()
    {
        if (shotDirectory is null || coreWebView is null) return;
        try
        {
            await Task.Delay(800);
            await SaveShotAsync("01-chat.png");
            // --probe-chat：自检后自动发一条消息，让轨迹落盘的真实调用链跑一遍（诊断用）。
            if (Environment.GetCommandLineArgs().Any(a => a == "--probe-chat"))
            {
                await coreWebView.ExecuteScriptAsync(
                    "window.eval(\"var i=document.getElementById('heroInput');i.value='轨迹自检你好';submit(i)\")");
                await Task.Delay(18000);
                await SaveShotAsync("03-after-chat.png");
            }
            await coreWebView.ExecuteScriptAsync("window.eval(\"setPage('trail')\")");
            await Task.Delay(900);
            await SaveShotAsync("02-trail.png");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Screenshot failed: {exception.Message}");
        }
        finally
        {
            Topmost = false;
        }
    }

    private async Task SaveShotAsync(string name)
    {
        using var stream = new MemoryStream();
        await coreWebView!.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        var path = Path.Combine(shotDirectory!, name);
        await File.WriteAllBytesAsync(path, stream.ToArray());
        PrototypeLog.Write($"Screenshot written: {path} ({stream.Length} bytes)");
    }
}
