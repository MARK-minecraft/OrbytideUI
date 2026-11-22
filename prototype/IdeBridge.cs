using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace NativeAssistantPrototype;

/// <summary>
/// The embedded code workspace: warming the server, opening it, and routing its messages.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// The IDE is warmed up in the background when it is already installed, so clicking
    /// "code workspace" only needs a navigation instead of a process start.
    /// </summary>
    private async Task WarmIdeAsync()
    {
        try
        {
            if (!ide.AutoStart || !ide.IsInstalled || ide.IsRunning) return;
            await ide.StartAsync(CancellationToken.None);
            Post("ide.state", ide.StatusPayload());
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Pre-starting the IDE failed: {exception}");
        }
    }

    private async Task InstallIdeAsync()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var installed = await ide.EnsureInstalledAsync(cancellation.Token);
        Send("ide.state", ide.StatusPayload());
        if (installed)
        {
            Send("ide.installed", new { message = "VS Code Server 安装完成，可以一键打开代码工作区了。" });
        }
    }

    private async Task OpenIdeAsync()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        Send("ide.opening", new { message = "正在准备代码工作区…" });
        if (!await ide.EnsureInstalledAsync(cancellation.Token))
        {
            Send("ide.state", ide.StatusPayload());
            return;
        }

        var (ok, url) = await ide.StartAsync(cancellation.Token);
        Send("ide.state", ide.StatusPayload());
        if (!ok) return;

        if (ideCoreWebView is null) return;
        if (url != lastIdeUrl)
        {
            IdeWebView.Visibility = Visibility.Visible;
            ideCoreWebView.Navigate(url);
            lastIdeUrl = url;
        }
        // The chat document stays alive underneath; only visibility changes.
        AssistantWebView.Visibility = Visibility.Collapsed;
        IdeWebView.Visibility = Visibility.Visible;
    }

    /// <summary>Messages posted by the injected IDE floating ball.</summary>
    private void IdeWebView_WebMessageReceived(
        object? sender,
        CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            switch (GetString(document.RootElement, "type"))
            {
                case "ide.back":
                    NavigateBackToChat();
                    break;
                case "ide.browser":
                    OpenIdeInBrowser();
                    break;
                case "ide.stop":
                    ide.Stop();
                    NavigateBackToChat();
                    Send("ide.state", ide.StatusPayload());
                    break;
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Handling an IDE overlay message failed: {exception}");
        }
    }

    private void ImportIdeFolder(string path)
    {
        try
        {
            ide.UseExternalInstallation(path);
        }
        catch (Exception exception)
        {
            Send("error", new { message = exception.Message });
        }
        Send("ide.state", ide.StatusPayload());
    }

    private void NavigateBackToChat()
    {
        // Never navigate the chat host again: reloading index.html would discard the
        // unlocked vault and force the user to type the history password a second time.
        AssistantWebView.Visibility = Visibility.Visible;
        IdeWebView.Visibility = Visibility.Collapsed;
    }

    private void OpenIdeInBrowser()
    {
        try
        {
            Process.Start(new ProcessStartInfo($"http://localhost:{ide.Port}/") { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Opening the IDE in a browser failed: {exception.Message}");
        }
    }
}
