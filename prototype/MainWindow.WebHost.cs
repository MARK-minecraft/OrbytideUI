using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace NativeAssistantPrototype;

/// <summary>
/// The two WebView2 hosts: which profile they share, what they are allowed to navigate to, and
/// the order the chat page, the IDE and the background services come up in.
/// </summary>
public sealed partial class MainWindow
{
    private const string WebHostName = "orbytide.local";

    private async void MainWindow_Loaded(object sender, RoutedEventArgs args)
    {
        PrototypeLog.Write("MainWindow_Loaded entered");
        try
        {
            // WebView2 profile lives NEXT TO THIS EXE, never in the shared AppData folder.
            // A hung predecessor can hold the old profile's lock; renaming the exe and
            // moving to a fresh folder then gives this instance a clean, unlocked profile.
            // Both WebView2 hosts share it, so cookies / IDE login stay stable on restart.
            var webViewData = Environment.GetEnvironmentVariable("ORBYTIDE_WEBVIEW_PROFILE")
                              ?? Path.Combine(AppContext.BaseDirectory, "webview2-profile");
            Directory.CreateDirectory(webViewData);
            PrototypeLog.Write($"Creating WebView2 env at {webViewData}");
            var webViewEnvironment = await CoreWebView2Environment.CreateAsync(
                null, webViewData, new CoreWebView2EnvironmentOptions());
            PrototypeLog.Write("WebView2 env created");

            PrototypeLog.Write("Ensuring assistant core...");
            await AssistantWebView.EnsureCoreWebView2Async(webViewEnvironment);
            PrototypeLog.Write("Assistant core ready");
            coreWebView = AssistantWebView.CoreWebView2;
            coreWebView.Settings.IsStatusBarEnabled = false;
            coreWebView.Settings.AreDefaultContextMenusEnabled = false;
            coreWebView.Settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
            coreWebView.WebMessageReceived += CoreWebView_WebMessageReceived;
            coreWebView.NavigationStarting += (_, navigationArgs) =>
            {
                if (!IsAllowedUri(navigationArgs.Uri))
                {
                    navigationArgs.Cancel = true;
                }
            };

            // A collapsed WebView2 may not have a HWND yet, so make it visible briefly while
            // the core is created. The chat view sits above it and hides this during startup.
            IdeWebView.Visibility = Visibility.Visible;
            await IdeWebView.EnsureCoreWebView2Async(webViewEnvironment);
            ideCoreWebView = IdeWebView.CoreWebView2;
            ideCoreWebView.Settings.IsStatusBarEnabled = false;
            ideCoreWebView.Settings.AreDefaultContextMenusEnabled = false;
            ideCoreWebView.Settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
            ideCoreWebView.WebMessageReceived += IdeWebView_WebMessageReceived;
            ideCoreWebView.NavigationStarting += (_, navigationArgs) =>
            {
                if (!IsAllowedUri(navigationArgs.Uri))
                {
                    navigationArgs.Cancel = true;
                }
            };
            // The floating ball only belongs to the IDE document. The chat document keeps
            // running underneath and never receives (or needs) the injected overlay.
            await ideCoreWebView.AddScriptToExecuteOnDocumentCreatedAsync(IdeOverlay.Script);
            IdeWebView.Visibility = Visibility.Collapsed;

            var webDirectory = Path.Combine(AppContext.BaseDirectory, "web");
            if (!Directory.Exists(webDirectory))
            {
                throw new DirectoryNotFoundException($"The local Web UI directory was not published: {webDirectory}");
            }

            coreWebView.SetVirtualHostNameToFolderMapping(
                WebHostName,
                webDirectory,
                CoreWebView2HostResourceAccessKind.DenyCors);
            // Attachment previews are served straight from the workspace folder.
            coreWebView.SetVirtualHostNameToFolderMapping(
                WorkspaceStore.PreviewHost,
                workspace.Root,
                CoreWebView2HostResourceAccessKind.DenyCors);
            coreWebView.Navigate($"https://{WebHostName}/index.html");
            PrototypeLog.Write("WebView2 host initialized");
            _ = StartProxyOnLaunchAsync();
            _ = WarmIdeAsync();
            SendAnythingState();
            _ = StartAnythingAsync();
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Initializing WebView2 failed: {exception}");
        }
    }

    /// <summary>
    /// Only the packaged UI, the workspace file host and the loopback IDE are reachable.
    /// Leaving the IDE port open is what makes the "code workspace" view possible.
    /// </summary>
    private bool IsAllowedUri(string uri)
    {
        if (uri.StartsWith($"https://{WebHostName}/", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith($"https://{WorkspaceStore.PreviewHost}/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
               && parsed.Host is "localhost" or "127.0.0.1"
               && parsed.Port >= IdeServer.DefaultPort
               && parsed.Port < IdeServer.DefaultPort + 12;
    }
}
