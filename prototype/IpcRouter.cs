using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace NativeAssistantPrototype;

/// <summary>
/// The single entry point for every message the web layer sends: one switch, one place to add a command.
/// </summary>
public sealed partial class MainWindow
{
    private async void CoreWebView_WebMessageReceived(
        object? sender,
        CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var message = document.RootElement;
            var type = GetString(message, "type");

            // A core build has no sing-box binary. Answer every proxy command with the real
            // state instead of starting a process that cannot exist or mutating the system proxy.
            if (!ProxyExtensions.Available
                && type.StartsWith("proxy.", StringComparison.Ordinal)
                && type != "proxy.state")
            {
                PrototypeLog.Write($"Proxy command '{type}' ignored: extension not installed");
                Send("proxy.state", ProxyPayload());
                return;
            }

            switch (type)
            {
                case "ready":
                    Send("bootstrap", new
                    {
                        vaultState = historyStore.IsUnlocked
                            ? "unlocked"
                            : historyStore.IsInitialized ? "unlock" : "setup",
                        model = settings.SelectedModelId,
                        connectionId = settings.SelectedConnectionId,
                        catalog = CatalogPayload(),
                        context = ContextPayload(),
                        diagnostics = Diagnostics.Payload(RefreshProbes()),
                        crashLog = startupCrashLog ?? string.Empty,
                        dataRoot
                    });
                    // 重启后先按日志恢复聊天气泡：这是"聊天底层换成事件流"之后，
                    // 用户第一眼能验证的事——历史不是从另一份文件里读出来的。
                    SendChatTranscript(reason: "open");
                    // The banner is a one-shot: acknowledge so a restart stops repeating it.
                    if (startupCrashLog is not null)
                    {
                        CrashReporter.Acknowledge();
                    }
                    await RefreshLocalModelsAsync();
                    SendSettingsState();
                    Send("proxy.state", ProxyPayload());
                    Send("workspace.state", workspace.Payload());
                    Send("ide.state", ide.StatusPayload());
                    if (historyStore.IsUnlocked)
                    {
                        LoadConversations();
                    }
                    SendHistory();
                    AnnounceHistoryState();
                    break;
                case "diagnostics.run":
                    Send("diagnostics.state", Diagnostics.Payload(RefreshProbes()));
                    break;
                case "app.openLogs":
                    // One folder now holds the daily log, the per-launch log and crash reports.
                    OpenFolder(LogCenter.Directory);
                    break;
                case "app.openLicenses":
                    OpenLicenses();
                    break;
                case "chat.retry":
                    await RetryEmptyAsync(
                        GetString(message, "requestId"),
                        NormalizeMode(GetString(message, "mode")));
                    break;
                case "vault.initialize":
                    InitializeVault(GetString(message, "password"));
                    break;
                case "vault.unlock":
                    UnlockVault(GetString(message, "password"));
                    break;
                case "vault.recover":
                    RecoverVault(GetString(message, "recoveryKey"), GetString(message, "password"));
                    break;
                case "models.refresh":
                    await RefreshLocalModelsAsync();
                    SendSettingsState();
                    break;
                case "models.discover":
                    await DiscoverModelsAsync();
                    break;
                case "models.select":
                    SelectModel(GetString(message, "connectionId"), GetString(message, "modelId"));
                    break;
                case "settings.open":
                    SendSettingsState();
                    break;
                case "settings.save":
                    SaveProvider(message);
                    break;
                case "settings.delete":
                    DeleteProvider(GetString(message, "id"));
                    break;
                case "settings.developer":
                    SetDeveloperMode(message.TryGetProperty("enabled", out var flag)
                        && flag.ValueKind == JsonValueKind.True);
                    break;
                case "settings.chatEngine":
                    SetChatEngine(GetString(message, "engine"));
                    break;
                case "settings.preset":
                    AddPreset(GetString(message, "name"));
                    break;
                case "settings.embedding":
                    // 无 provider 字段 = 只是要当前状态；带 provider = 保存。
                    if (!message.TryGetProperty("provider", out _)) SendEmbeddingState(GetString(message, "requestId"));
                    else SaveEmbedding(message);
                    break;
                case "settings.embedding.test":
                    await TestEmbeddingAsync(GetString(message, "requestId"));
                    break;
                case "settings.resources":
                    if (!message.TryGetProperty("root", out _)) SendResourceState();
                    else SaveResourceRoot(GetString(message, "root"));
                    break;
                case "settings.resources.open":
                    OpenResourceRoot();
                    break;
                case "catalog.sync":
                    await SyncCatalogAsync();
                    break;
                case "proxy.state":
                    Send("proxy.state", ProxyPayload());
                    break;
                case "proxy.save":
                    await SaveProxyConfigAsync(message);
                    break;
                case "proxy.toggle":
                    await ToggleProxyAsync(GetBool(message, "enabled"));
                    break;
                case "proxy.restart":
                    await RestartProxyAsync();
                    break;
                case "proxy.select":
                    await SelectProxyNodeAsync(GetString(message, "nodeId"));
                    break;
                case "proxy.delay":
                    await TestProxyDelaysAsync();
                    break;
                case "proxy.log":
                    Send("proxy.log", new { text = singBox.TailLog(80) });
                    break;
                case "proxy.import":
                    await ImportProxyLinksAsync(GetString(message, "text"), GetString(message, "url"));
                    break;
                case "proxy.node.delete":
                    DeleteProxyNode(GetString(message, "nodeId"));
                    break;
                case "attachment.begin":
                    BeginAttachment(message);
                    break;
                case "attachment.chunk":
                    AppendAttachmentChunk(message);
                    break;
                case "attachment.finish":
                    FinishAttachment(GetString(message, "id"));
                    break;
                case "attachment.cancel":
                    workspace.CancelUpload(GetString(message, "id"));
                    break;
                case "attachment.remove":
                case "workspace.delete":
                    RemoveAttachment(GetString(message, "id"));
                    break;
                case "attachment.list":
                case "workspace.state":
                    Send("workspace.state", workspace.Payload());
                    break;
                case "workspace.open":
                    ide.OpenWorkspaceInExplorer();
                    break;
                case "ide.state":
                    Send("ide.state", ide.StatusPayload());
                    break;
                case "anything.state":
                    SendAnythingState();
                    break;
                case "anything.start":
                    await StartAnythingAsync();
                    break;
                case "anything.restart":
                    await RestartAnythingAsync();
                    break;
                case "anything.stop":
                    StopAnythingAsync();
                    break;
                case "anything.workspaces":
                    await ListAnythingWorkspacesAsync(GetString(message, "requestId"));
                    break;
                case "anything.workspace.create":
                    await CreateAnythingWorkspaceAsync(message);
                    break;
                case "anything.workspace.open":
                    await OpenAnythingWorkspaceAsync(message);
                    break;
                case "anything.workspace.update":
                    await UpdateAnythingWorkspaceAsync(message);
                    break;
                case "anything.workspace.delete":
                    await DeleteAnythingWorkspaceAsync(message);
                    break;
                case "anything.search":
                    await SearchAnythingAsync(message);
                    break;
                case "anything.documents.list":
                    await ListAnythingDocumentsAsync(message);
                    break;
                case "anything.documents.members":
                    await ListAnythingWorkspaceMembersAsync(message);
                    break;
                case "anything.documents.duplicates":
                    CheckAnythingDocumentDuplicates(message);
                    break;
                case "anything.documents.preview":
                    PreviewAnythingDocument(message);
                    break;
                case "anything.documents.open":
                    OpenAnythingDocument(message);
                    break;
                case "anything.documents.types":
                    await ListAnythingDocumentTypesAsync(GetString(message, "requestId"));
                    break;
                case "anything.embedding.plan":
                    await SendRebuildStateAsync(GetString(message, "slug"), GetString(message, "requestId"));
                    break;
                case "anything.embedding.rebuild":
                    await RebuildAnythingWorkspaceAsync(message);
                    break;
                case "anything.documents.pick":
                    PickAnythingDocuments(message);
                    break;
                case "anything.documents.import":
                    await ImportAnythingDocumentsAsync(message);
                    break;
                case "anything.documents.importLink":
                    ImportAnythingLink(message);
                    break;
                case "anything.documents.importText":
                    ImportAnythingText(message);
                    break;
                case "anything.documents.createFolder":
                    await CreateAnythingFolderAsync(message);
                    break;
                case "anything.documents.removeFolder":
                    await RemoveAnythingFolderAsync(message);
                    break;
                case "anything.documents.move":
                    await MoveAnythingDocumentsAsync(message);
                    break;
                case "anything.documents.delete":
                    await DeleteAnythingDocumentsAsync(message);
                    break;
                case "anything.documents.embed":
                    await UpdateAnythingEmbeddingsAsync(message);
                    break;
                case "anything.documents.pin":
                    await PinAnythingDocumentAsync(message);
                    break;
                case "anything.jobs.list":
                    ListIngestionJobs(GetString(message, "requestId"));
                    break;
                case "anything.jobs.cancel":
                    CancelIngestionJob(message);
                    break;
                case "anything.jobs.retry":
                    RetryIngestionJob(message);
                    break;
                case "anything.jobs.clear":
                    ClearIngestionJobs(message);
                    break;
                case "ide.open":
                    await OpenIdeAsync();
                    break;
                case "ide.install":
                    await InstallIdeAsync();
                    break;
                case "ide.pause":
                    ide.PauseInstall();
                    Send("ide.state", ide.StatusPayload());
                    break;
                case "ide.resume":
                    _ = InstallIdeAsync();
                    break;
                case "ide.cancel":
                    ide.CancelInstall();
                    Send("ide.state", ide.StatusPayload());
                    break;
                case "ide.stop":
                    ide.Stop();
                    Send("ide.state", ide.StatusPayload());
                    break;
                case "ide.back":
                    NavigateBackToChat();
                    break;
                case "ide.browser":
                    OpenIdeInBrowser();
                    break;
                case "ide.import":
                    ImportIdeFolder(GetString(message, "path"));
                    break;
                case "ide.import.reset":
                    ide.ClearExternalInstallation();
                    Send("ide.state", ide.StatusPayload());
                    break;
                case "ide.autostart":
                    ide.SetAutoStart(GetBool(message, "enabled"));
                    Send("ide.state", ide.StatusPayload());
                    break;
                case "chat.compact":
                    await CompactConversationAsync(GetString(message, "requestId"));
                    break;
                case "trajectory.get":
                    GetTrajectory(message);
                    break;
                case "chat.transcript.get":
                    GetChatTranscript(message);
                    break;
                case "trajectory.clear":
                    ClearTrajectory(message);
                    break;
                case "chat.send":
                    await SendChatAsync(
                        GetString(message, "text"),
                        GetString(message, "requestId"),
                        GetStringArray(message, "attachmentIds"),
                        NormalizeMode(GetString(message, "mode")),
                        regenerating: false,
                        RagPrompt.ParseMode(GetString(message, "rag")),
                        GetString(message, "workspace"));
                    break;
                case "chat.regenerate":
                    await RegenerateAsync(GetString(message, "requestId"), NormalizeMode(GetString(message, "mode")));
                    break;
                case "chat.cancel":
                    // 取消必须总有回音。没有回音，页面那个 requestId 就永远清不掉，
                    // 之后每一次「发送」都变成再发一次取消——按钮看起来彻底失灵。
                    if (generationCancellation is null)
                    {
                        Send("chat.cancelled", new { requestId = GetString(message, "requestId") });
                    }
                    else
                    {
                        // 两个引擎两种停法：原生靠 token，dsh 靠杀整棵进程树。先到先得，
                        // 另一个是空操作。
                        generationCancellation?.Cancel();
                        Dsh.Cancel();
                    }
                    break;
                case "tool.decision":
                    ResolveApproval(GetString(message, "id"), GetString(message, "decision"));
                    break;
                case "tool.revoke":
                    permissions.Revoke(GetString(message, "name"));
                    SendSettingsState();
                    break;
                case "client.error":
                    PrototypeLog.Write($"Web UI error: {GetString(message, "message")}");
                    break;
                case "conversation.new":
                    StartNewConversation();
                    break;
                case "conversation.open":
                    OpenConversation(GetString(message, "id"));
                    break;
                case "conversation.delete":
                    DeleteConversation(GetString(message, "id"));
                    break;
                case "conversation.rename":
                    RenameConversation(GetString(message, "id"), GetString(message, "title"));
                    break;
                case "conversation.archive":
                    ArchiveConversation(GetString(message, "id"), GetBool(message, "archived"));
                    break;
                case "conversation.search":
                    SearchConversations(
                        GetString(message, "requestId"),
                        GetString(message, "query"),
                        GetBool(message, "includeArchived"));
                    break;
                case "conversation.export":
                    await ExportConversationAsync();
                    break;
                default:
                    // Unknown command: answer as a contract violation instead of a generic error,
                    // and echo the type so the page (and the log) can name the offender.
                    PrototypeLog.Write($"Unknown IPC type: {type}");
                    Send("ipc.error", new { type, message = "未知的前端命令。" });
                    break;
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Handling WebView2 message failed: {exception}");
            Send("error", new { message = exception.Message });
        }
    }
}
