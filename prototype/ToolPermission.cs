namespace NativeAssistantPrototype;

internal enum ToolDecision
{
    AllowOnce,
    AllowSession,
    AllowAlways,
    Deny
}

/// <summary>
/// Decides whether a side-effecting tool call may run. Reads are always allowed — asking about
/// every <c>list_dir</c> trains the user to click through, which is worse than not asking at all.
/// Writes and terminal commands ask once, then remember per session or permanently.
/// <para>
/// The check lives here rather than in the web layer: a front-end bug must not be able to skip
/// it, and the same rules apply to any future caller.
/// </para>
/// </summary>
internal sealed class ToolPermission
{
    private readonly HashSet<string> session = new(StringComparer.OrdinalIgnoreCase);
    private readonly ChatSettings settings;
    private readonly Action persist;

    /// <param name="persist">Writes the settings file; keeps this class free of DPAPI so it can be tested headless.</param>
    public ToolPermission(ChatSettings settings, Action persist)
    {
        this.settings = settings;
        this.persist = persist;
    }

    /// <summary>True for tools that change the disk or start a process.</summary>
    public static bool RequiresApproval(string name) => AgentTools.RequiresApproval(name);

    /// <summary>
    /// One key per tool, deliberately not per argument: a per-command key would ask again for
    /// every build, and the user's "always" would mean nothing.
    /// </summary>
    public static string Key(string name) => name;

    /// <summary>
    /// True when this tool was already approved for the session or forever. It says nothing about
    /// whether the call *needs* asking — a write inside the workspace or a read-only command does
    /// not, and the caller decides that before consulting this.
    /// </summary>
    public bool HasGrant(string name)
    {
        var key = Key(name);
        return session.Contains(key)
               || settings.ApprovedTools.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    public void Remember(string name, ToolDecision decision)
    {
        var key = Key(name);
        switch (decision)
        {
            case ToolDecision.AllowSession:
                session.Add(key);
                break;
            case ToolDecision.AllowAlways:
                if (settings.ApprovedTools.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    return;
                }
                settings.ApprovedTools.Add(key);
                persist();
                break;
        }
    }

    /// <summary>Shown in Settings so a permanent grant can be taken back.</summary>
    public IReadOnlyList<string> Permanent => settings.ApprovedTools;

    public void Revoke(string name)
    {
        var key = Key(name);
        session.Remove(key);
        if (settings.ApprovedTools.RemoveAll(item => string.Equals(item, key, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            persist();
        }
    }
}
