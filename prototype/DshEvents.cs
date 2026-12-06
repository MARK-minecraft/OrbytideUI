using System.Text.Json;

namespace NativeAssistantPrototype;

internal enum DshEventKind
{
    Ignored,
    Session,
    Status,
    Text,
    Thinking,
    ToolCall,
    ToolResult,
    Final,
    Error
}

/// <summary>
/// dsh <c>--json</c> 的一行事件，翻译成宿主需要的形状。
///
/// 字段保持扁平：这一层的作用是**把线上格式固定下来**，让页面和轨迹不必知道 dsh 的内部结构。
/// 线上格式见 docs/anythingllm-native/DSH_ENGINE.md，那里贴着真实运行的原始行。
/// </summary>
internal sealed class DshEvent
{
    public DshEventKind Kind { get; init; } = DshEventKind.Ignored;
    public string Text { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string Phase { get; init; } = string.Empty;
    public int Turn { get; init; }
    public int Step { get; init; }
    public string Tool { get; init; } = string.Empty;
    public string CallId { get; init; } = string.Empty;
    public string InputJson { get; init; } = string.Empty;
    public bool Ok { get; init; } = true;
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }
    public int CachedTokens { get; init; }
    public string Reason { get; init; } = string.Empty;
    public string Error { get; init; } = string.Empty;
}

/// <summary>
/// 纯函数解析器：一行 JSON 进，一个 <see cref="DshEvent"/> 出。没有进程、没有 IO，
/// 所以探针可以直接喂它真实抓下来的行，也可以喂畸形行。
/// </summary>
internal static class DshEventMapper
{
    public static DshEvent Parse(string line)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return new DshEvent();

        var type = GetString(root, "type");
        switch (type)
        {
            case "session":
                return new DshEvent
                {
                    Kind = DshEventKind.Session,
                    SessionId = GetString(root, "sessionId")
                };

            case "status":
            {
                var phase = GetString(root, "phase");
                var inputTokens = 0;
                var outputTokens = 0;
                var cachedTokens = 0;
                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    inputTokens = GetInt(usage, "inputTokens");
                    outputTokens = GetInt(usage, "outputTokens");
                    cachedTokens = GetInt(usage, "cacheReadTokens");
                }

                return new DshEvent
                {
                    Kind = DshEventKind.Status,
                    Phase = phase,
                    Turn = GetInt(root, "turn"),
                    Step = GetInt(root, "step"),
                    InputTokens = inputTokens,
                    OutputTokens = outputTokens,
                    CachedTokens = cachedTokens,
                    Reason = root.TryGetProperty("reason", out var reason) ? reason.GetRawText() : string.Empty
                };
            }

            case "thinking":
                return new DshEvent { Kind = DshEventKind.Thinking, Text = GetString(root, "text") };

            case "text":
                return new DshEvent { Kind = DshEventKind.Text, Text = GetString(root, "text") };

            case "tool_call":
                return new DshEvent
                {
                    Kind = DshEventKind.ToolCall,
                    CallId = GetString(root, "callId"),
                    Tool = GetString(root, "tool"),
                    InputJson = root.TryGetProperty("input", out var input) ? input.GetRawText() : "{}"
                };

            case "tool_result":
                return new DshEvent
                {
                    Kind = DshEventKind.ToolResult,
                    CallId = GetString(root, "callId"),
                    Text = GetString(root, "result"),
                    Ok = !string.Equals(GetString(root, "status"), "error", StringComparison.OrdinalIgnoreCase),
                    Error = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                        ? GetString(error, "message")
                        : string.Empty
                };

            case "final":
            {
                var reason = root.TryGetProperty("reason", out var reasonNode) ? reasonNode : default;
                var reasonKind = string.Empty;
                var failure = string.Empty;
                if (reason.ValueKind == JsonValueKind.Object)
                {
                    reasonKind = GetString(reason, "kind");
                    if (reason.TryGetProperty("error", out var errorObject) && errorObject.ValueKind == JsonValueKind.Object)
                    {
                        failure = GetString(errorObject, "message");
                    }
                }

                return new DshEvent
                {
                    Kind = DshEventKind.Final,
                    SessionId = GetString(root, "sessionId"),
                    Text = GetString(root, "text"),
                    Reason = reasonKind,
                    Error = failure
                };
            }

            case "error":
                return new DshEvent { Kind = DshEventKind.Error, Text = GetString(root, "message") };

            default:
                // 新版本可能加事件类型。未知类型不是错误：界面对它什么都不做，
                // 但不能因为不认识就断掉整条流。
                return new DshEvent();
        }
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var parsed)
            ? parsed
            : 0;
}
