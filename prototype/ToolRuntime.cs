using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// The approval gate in front of every side-effecting tool call: who needs to be asked, how the
/// answer comes back from the UI, and how a call is described to the person deciding.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// Runs before every side-effecting tool call. A grant is remembered per tool, so "always"
    /// covers the next command too. Nothing here blocks the UI thread: the click comes back
    /// through <c>tool.decision</c> and completes the waiter.
    /// </summary>
    private async Task<string?> AuthorizeToolAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        if (!FeatureFlags.Current.PermissionConfirm
            || !NeedsConfirmation(call)
            || permissions.HasGrant(call.Name))
        {
            return null;
        }

        var id = Guid.NewGuid().ToString("N")[..8];
        var waiter = new TaskCompletionSource<ToolDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        approvals[id] = waiter;

        var argsJson = JsonSerializer.Serialize(call.Args);
        Send("tool.confirm", new
        {
            id,
            name = call.Name,
            title = ToolTitle(call.Name),
            detail = ToolDetail(call.Name, call.Args),
            args = argsJson.Length > 1200 ? argsJson[..1200] + "…" : argsJson
        });

        // Two minutes is long enough to read the command, short enough that a walked-away user
        // does not leave the agent frozen. Timeout is a denial, not an error.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        await using var registration = linked.Token.Register(() => waiter.TrySetResult(ToolDecision.Deny));

        var decision = await waiter.Task;
        approvals.Remove(id);

        if (decision == ToolDecision.Deny)
        {
            Send("tool.confirm.closed", new { id, decision = "deny" });
            return "【系统提示：用户拒绝了这个操作。不要重发同一调用；先说明为什么需要它，或改用不需要它的办法】\n";
        }

        permissions.Remember(call.Name, decision);
        Send("tool.confirm.closed", new { id, decision = decision.ToString().ToLowerInvariant() });
        return null;
    }

    /// <summary>
    /// Only the cases the plan calls out: writes outside the workspace, and terminal commands
    /// that are not read-only. Writing the workspace and running "dir"/"dotnet build" are the
    /// normal loop and must stay silent, or the dialog becomes noise people click through.
    /// </summary>
    private bool NeedsConfirmation(AgentToolCall call)
    {
        string Arg(params string[] names)
        {
            foreach (var name in names)
            {
                if (call.Args.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
            return string.Empty;
        }

        return call.Name switch
        {
            "write_file" or "create_file" => !workspaceFiles.IsInsideRoot(Arg("path", "file")),
            "run_terminal_command" => !AgentTools.IsSafeCommand(Arg("command", "cmd")),
            _ => false
        };
    }

    private void ResolveApproval(string id, string decision)
    {
        if (string.IsNullOrEmpty(id) || !approvals.TryGetValue(id, out var waiter))
        {
            return;
        }

        var parsed = decision?.Trim().ToLowerInvariant() switch
        {
            "session" => ToolDecision.AllowSession,
            "always" => ToolDecision.AllowAlways,
            "deny" => ToolDecision.Deny,
            _ => ToolDecision.AllowOnce
        };
        waiter.TrySetResult(parsed);
    }

    private void DenyPendingApprovals()
    {
        foreach (var waiter in approvals.Values.ToArray())
        {
            waiter.TrySetResult(ToolDecision.Deny);
        }
        approvals.Clear();
    }

    private static string ToolTitle(string name) => name switch
    {
        "write_file" => "修改文件",
        "create_file" => "新建文件",
        "run_terminal_command" => "执行终端命令",
        _ => "执行工具"
    };

    private static string ToolDetail(string name, IReadOnlyDictionary<string, string> args)
    {
        string Get(params string[] keys)
        {
            foreach (var key in keys)
            {
                if (args.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
            return string.Empty;
        }

        return name switch
        {
            "run_terminal_command" => Get("command", "cmd"),
            _ => Get("path", "file")
        };
    }
}
