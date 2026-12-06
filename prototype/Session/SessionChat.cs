namespace NativeAssistantPrototype;

/// <summary>
/// 一条可以直接画到聊天区里的记录。它不是存下来的聊天记录，而是从
/// <c>session.v4.jsonl</c> 推导出来的：谁说了什么、哪一次工具调用、这一条回答首字等了多久。
/// </summary>
internal sealed class ChatEntry
{
    public long Seq { get; set; }
    /// <summary>user | assistant | tool | context</summary>
    public string Role { get; set; } = "user";
    public string Text { get; set; } = string.Empty;
    public string At { get; set; } = string.Empty;
    public string? ToolName { get; set; }
    public bool Ok { get; set; } = true;
    public int DeltaCount { get; set; }
    public long? TtftMs { get; set; }
}

/// <summary>
/// 聊天记录的投影：把会话日志里的消息事件变成界面能画的一串条目。
///
/// 这是"聊天底层换掉"最关键的一步——以前聊天气泡来自 <c>chat.json</c> 里另一份手写的
/// 轮次表，日志只是旁证；现在气泡、轨迹、请求装配共用同一条事件流，哪一份都不会单独漂移。
/// 工具结果也在里面：dsh 的 surface 本来就包含 tool/result，聊天区里看得见"调用了什么、
/// 成没成"，而不是只在轨迹页里翻。
/// </summary>
internal static class SessionChat
{
    public static List<ChatEntry> Transcript(SessionLog log)
    {
        var bySeq = new Dictionary<long, SessionEvent>();
        foreach (var item in log.Events) bySeq[item.Seq] = item;

        var calls = new Dictionary<string, (string Name, long Time)>(StringComparer.Ordinal);
        var entries = new List<ChatEntry>();

        foreach (var seq in SessionSurface.FoldNodes(log.Events))
        {
            var item = bySeq[seq];
            switch (item.Type)
            {
                case SessionEventTypes.SystemMessage:
                case SessionEventTypes.DeveloperMessage:
                    break;

                case SessionEventTypes.UserMessage:
                {
                    var message = item.Data["message"];
                    var source = message?["source"] as System.Text.Json.Nodes.JsonObject;
                    var kind = source?["kind"]?.GetValue<string>() ?? "human";
                    entries.Add(new ChatEntry
                    {
                        Seq = item.Seq,
                        Role = kind == "context" ? "context" : "user",
                        Text = TextOf(item),
                        At = Clock(item.Time)
                    });
                    break;
                }

                case SessionEventTypes.AssistantMessage:
                {
                    var entry = new ChatEntry
                    {
                        Seq = item.Seq,
                        Role = "assistant",
                        Text = TextOf(item),
                        At = Clock(item.Time)
                    };
                    if (item.Data["stream"] is System.Text.Json.Nodes.JsonArray array)
                    {
                        var records = StreamRecord.ListFromJson(array);
                        if (records.Count > 0)
                        {
                            entry.DeltaCount = AssistantStream.Expand(records).Count(chunk =>
                                chunk.Chunk["type"]?.GetValue<string>() is "text-delta" or "reasoning-delta");
                            if (AssistantStream.FirstTokenTime(records) is { } first)
                            {
                                entry.TtftMs = Math.Max(0, first - item.Time);
                            }
                        }
                    }
                    entries.Add(entry);
                    break;
                }

                case SessionEventTypes.ToolCall:
                {
                    var callId = item.Data["callId"]?.GetValue<string>() ?? string.Empty;
                    calls[callId] = (item.Data["name"]?.GetValue<string>() ?? "tool", item.Time);
                    break;
                }

                case SessionEventTypes.ToolResult:
                {
                    var callId = item.Data["message"]?["toolCallId"]?.GetValue<string>() ?? string.Empty;
                    calls.TryGetValue(callId, out var call);
                    var message = item.Data["message"];
                    var error = message?["isError"] is System.Text.Json.Nodes.JsonValue flag
                                && flag.TryGetValue<bool>(out var bad) && bad;
                    entries.Add(new ChatEntry
                    {
                        Seq = item.Seq,
                        Role = "tool",
                        Text = TextOf(item),
                        At = Clock(item.Time),
                        ToolName = call.Name ?? "tool",
                        Ok = !error
                    });
                    break;
                }
            }
        }

        return entries;
    }

    private static string TextOf(SessionEvent item)
    {
        if (item.Data["message"]?["content"] is not System.Text.Json.Nodes.JsonArray content)
        {
            return string.Empty;
        }

        var text = new System.Text.StringBuilder();
        foreach (var block in content)
        {
            if (block is not System.Text.Json.Nodes.JsonObject obj) continue;
            if (obj["type"]?.GetValue<string>() != "text") continue;
            var value = obj["text"]?.GetValue<string>();
            if (string.IsNullOrEmpty(value)) continue;
            if (text.Length > 0) text.Append('\n');
            text.Append(value);
        }
        return text.ToString();
    }

    private static string Clock(long time)
        => DateTimeOffset.FromUnixTimeMilliseconds(time).ToLocalTime().ToString("HH:mm:ss");
}
