using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// Conversations: the encrypted vault, the session index, opening, renaming, deleting and saving.
/// </summary>
public sealed partial class MainWindow
{
    private void InitializeVault(string password)
    {
        try
        {
            var recoveryKey = historyStore.Initialize(password);
            LoadConversations();
            Send("vault.initialized", new { recoveryKey });
            SendHistory();
        }
        catch (Exception exception)
        {
            Send("vault.error", new { message = exception.Message });
        }
    }

    private void UnlockVault(string password)
    {
        try
        {
            historyStore.Unlock(password);
            LoadConversations();
            Send("vault.unlocked", new { });
            SendHistory();
        }
        catch (Exception exception)
        {
            Send("vault.error", new { message = exception.Message });
        }
    }

    private void RecoverVault(string recoveryKey, string password)
    {
        try
        {
            historyStore.RecoverAndUnlock(recoveryKey, password);
            LoadConversations();
            Send("vault.unlocked", new { });
            SendHistory();
        }
        catch (Exception exception)
        {
            Send("vault.error", new { message = exception.Message });
        }
    }

    private void StartNewConversation()
    {
        if (generationCancellation is not null)
        {
            Send("error", new { message = "请先停止当前生成，再新建对话。" });
            return;
        }

        activeConversationId = Guid.NewGuid().ToString("N");
        activeConversationTitle = string.Empty;
        turns.Clear();
        conversationCitations.Clear();
        SwitchWorkspace(activeConversationId, "新对话");
        sessionInputTokens = 0;
        sessionOutputTokens = 0;
        sessionCachedTokens = 0;
        sessionCostUsd = 0;
        var connection = settings.GetSelectedConnection();
        Send("conversation.new", new
        {
            model = settings.SelectedModelId,
            connectionId = connection.Id,
            connectionName = connection.Name,
            maxInputTokens = TokenBudget.ContextFor(
                connection.Models.FirstOrDefault(item =>
                    string.Equals(item.Id, settings.SelectedModelId, StringComparison.OrdinalIgnoreCase))
                    ?.MaxInputTokens ?? 0, out var newEstimated),
            budgetEstimated = newEstimated
        });
    }

    private void OpenConversation(string id)
    {
        AnnounceHistoryState();

        var saved = conversations.FirstOrDefault(item => item.Id == id);
        if (saved is null)
        {
            Send("error", new { message = "这条历史记录已不存在。" });
            return;
        }

        saved.ApplyLegacyProvider();
        activeConversationId = saved.Id;
        activeConversationTitle = saved.Title;
        SwitchWorkspace(saved.Id, saved.Title);
        var connection = settings.FindConnection(saved.ConnectionId);
        if (connection?.Models.Any(item => string.Equals(item.Id, saved.Model, StringComparison.OrdinalIgnoreCase)) == true)
        {
            settings.SelectedConnectionId = connection.Id;
            settings.SelectedModelId = saved.Model;
        }

        turns.Clear();
        turns.AddRange(saved.Turns);
        conversationCitations.Clear();
        conversationCitations.AddRange(saved.Citations);
        sessionInputTokens = saved.InputTokens;
        sessionOutputTokens = saved.OutputTokens;
        sessionCachedTokens = saved.CachedTokens;
        sessionCostUsd = saved.CostUsd;

        var activeModel = connection?.Models.FirstOrDefault(item =>
            string.Equals(item.Id, saved.Model, StringComparison.OrdinalIgnoreCase));
        Send("conversation.opened", new
        {
            id = saved.Id,
            title = saved.Title,
            model = saved.Model,
            connectionId = connection?.Id ?? saved.ConnectionId,
            connectionName = connection?.Name ?? saved.ConnectionName,
            maxInputTokens = TokenBudget.ContextFor(activeModel?.MaxInputTokens ?? 0, out var openEstimated),
            budgetEstimated = openEstimated,
            turns = saved.Turns.Select((turn, index) => new
            {
                role = turn.Role,
                content = turn.Content,
                citations = conversationCitations
                    .Where(set => set.TurnIndex == index)
                    .SelectMany(set => set.Sources)
                    .Select(source => (object)source.Payload())
                    .ToArray()
            }),
            totals = new
            {
                inputTokens = saved.InputTokens,
                outputTokens = saved.OutputTokens,
                cachedTokens = saved.CachedTokens,
                costUsd = saved.CostUsd,
                requests = saved.RequestCount
            }
        });
        SendHistory();
        // 打开一条对话时把日志推导出的气泡一起推过去：界面优先画这一份，
        // conversation.opened 里的 turns 只作为旧数据的兜底。
        SendChatTranscript(reason: "open");
    }

    private void DeleteConversation(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        // Both halves go: the encrypted row (when the vault is unlocked) and the folder holding
        // the transcript plus workspace. The folder waits in .trash for a week, the row does not.
        sessions.Delete(id);
        if (historyStore.IsUnlocked)
        {
            try
            {
                historyStore.Delete(id);
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Deleting conversation '{id}' failed: {exception.Message}");
                Send("error", new { message = "历史记录删除失败，请稍后再试。" });
                return;
            }
        }

        conversations.RemoveAll(item => item.Id == id);
        if (activeConversationId == id)
        {
            activeConversationId = null;
            activeConversationTitle = string.Empty;
            turns.Clear();
            conversationCitations.Clear();
            sessionInputTokens = 0;
            sessionOutputTokens = 0;
            sessionCachedTokens = 0;
            sessionCostUsd = 0;
            Send("conversation.new", new { model = settings.SelectedModelId });
        }

        LoadConversations();
        SendHistory();
    }

    /// <summary>
    /// Renames without moving the folder: an IDE or terminal may be holding a handle inside it,
    /// and a half-moved workspace is worse than a folder whose name is simply older than its title.
    /// </summary>
    private void RenameConversation(string id, string title)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        var clean = title.Trim();
        if (!sessions.Rename(id, clean))
        {
            Send("error", new { message = "这条会话已不存在，无法重命名。" });
            return;
        }

        var saved = conversations.FirstOrDefault(item => item.Id == id);
        if (saved is not null)
        {
            saved.Title = clean;
            if (historyStore.IsUnlocked)
            {
                try
                {
                    historyStore.Save(saved);
                }
                catch (Exception exception)
                {
                    PrototypeLog.Write($"Saving the renamed conversation failed: {exception.Message}");
                }
            }
        }

        if (activeConversationId == id)
        {
            activeConversationTitle = clean;
            Send("conversation.renamed", new { id, title = clean });
        }

        SendHistory();
    }

    private void ArchiveConversation(string id, bool archived)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        if (!sessions.SetArchived(id, archived))
        {
            Send("error", new { message = "这条会话已不存在，无法归档。" });
            return;
        }

        SendHistory();
    }

    /// <summary>
    /// Search runs against the session index first and only reads <c>chat.json</c> for misses.
    /// The caller sends a requestId so a slow response for "你" cannot overwrite results for "你好".
    /// </summary>
    private void SearchConversations(string requestId, string query, bool includeArchived)
    {
        IReadOnlyList<SessionEntry> found;
        try
        {
            // Folders are created the moment a new chat opens, before anything is said. Those
            // empty rows would open onto nothing, so only conversations with turns (or a saved
            // row in the encrypted store) are answerable.
            var known = new HashSet<string>(
                conversations.Select(item => item.Id),
                StringComparer.OrdinalIgnoreCase);
            found = sessions
                .Search(query, includeArchived)
                .Where(item => item.Turns > 0 || known.Contains(item.Id))
                .ToList();
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Session search failed: {exception.Message}");
            Send("history.search", new
            {
                requestId,
                query,
                error = "搜索失败，请稍后再试。",
                items = Array.Empty<object>()
            });
            return;
        }

        Send("history.search", new
        {
            requestId,
            query,
            items = found.Select(item => new
            {
                id = item.Id,
                title = item.Title,
                turns = item.Turns,
                archived = item.Archived,
                updatedAt = item.UpdatedAt
            })
        });
    }

    private void LoadConversations()
    {
        conversations.Clear();
        if (historyStore.IsUnlocked)
        {
            conversations.AddRange(historyStore.GetAll());
        }
    }

    private void SendHistory()
    {
        // Archive flags, turn counts and folder timestamps live in the session index; the
        // encrypted database stays authoritative for the transcript itself.
        var index = sessions.Entries.ToDictionary(entry => entry.Id, StringComparer.OrdinalIgnoreCase);
        Send("history", new
        {
            activeId = activeConversationId,
            items = conversations.Select(item =>
            {
                index.TryGetValue(item.Id, out var entry);
                return new
                {
                    id = item.Id,
                    title = item.Title,
                    model = item.Model,
                    connectionName = item.ConnectionName,
                    updatedAt = entry?.UpdatedAt ?? item.UpdatedAt,
                    turns = entry?.Turns ?? item.Turns.Count,
                    archived = entry?.Archived ?? false,
                    totals = new
                    {
                        inputTokens = item.InputTokens,
                        outputTokens = item.OutputTokens,
                        cachedTokens = item.CachedTokens,
                        costUsd = item.CostUsd,
                        requests = item.RequestCount
                    }
                };
            })
        });
    }

    private void SaveCurrentConversation()
    {
        var connection = settings.GetSelectedConnection();
        var existing = conversations.FirstOrDefault(item => item.Id == activeConversationId);
        var saved = new StoredConversation
        {
            Id = activeConversationId ??= Guid.NewGuid().ToString("N"),
            Title = activeConversationTitle,
            ConnectionId = connection.Id,
            ConnectionName = connection.Name,
            Model = settings.SelectedModelId,
            Turns = [.. turns],
            Citations = [.. conversationCitations],
            UpdatedAt = DateTimeOffset.UtcNow,
            InputTokens = sessionInputTokens,
            OutputTokens = sessionOutputTokens,
            CachedTokens = sessionCachedTokens,
            CostUsd = sessionCostUsd,
            RequestCount = CountAssistantTurns()
        };

        // Mirror the conversation into its timestamped folder so the folder alone is portable.
        sessions.WriteTranscript(
            saved.Id,
            string.IsNullOrWhiteSpace(saved.Title) ? "新对话" : saved.Title,
            saved.Turns.Select(turn => (turn.Role, turn.Content)));

        if (historyStore.IsUnlocked)
        {
            try
            {
                historyStore.Save(saved);
            }
            catch (Exception ex)
            {
                // A locked vault database or a hanging predecessor must never break a reply.
                PrototypeLog.Write($"Saving conversation failed: {ex.Message}");
                Send("history.warning", new { message = "对话未能写入加密历史库，仅保留在当前窗口。" });
            }
        }

        var existingIndex = conversations.FindIndex(item => item.Id == saved.Id);
        if (existingIndex >= 0)
        {
            conversations[existingIndex] = saved;
        }
        else
        {
            conversations.Insert(0, saved);
        }
    }

    /// <summary>
    /// Tells the UI once that encrypted history is not active. Chat keeps working; the
    /// conversations just live in memory until the vault is created or unlocked.
    /// </summary>
    private void AnnounceHistoryState()
    {
        if (historyStore.IsUnlocked || historyNoticeSent)
        {
            return;
        }

        historyNoticeSent = true;
        Send("history.disabled", new
        {
            vaultState = historyStore.IsInitialized ? "unlock" : "setup",
            message = historyStore.IsInitialized
                ? "加密历史未解锁，本次对话只在当前窗口内保留。"
                : "未启用加密历史，本次对话只在当前窗口内保留。"
        });
    }

    private static string CreateConversationTitle(string text)
    {
        var title = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return title.Length <= 42 ? title : title[..42] + "...";
    }
}
