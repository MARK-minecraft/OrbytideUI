using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

/// <summary>
/// 宿主与页面之间的线上格式。
///
/// 这里必须是 camelCase：页面读的是 <c>payload.turns[i].steps</c>，
/// 而 C# 侧的类型属性是 <c>Turns</c> / <c>Steps</c>。不统一策略时，
/// 序列化出来的键是 PascalCase，页面读到的是 undefined——
/// 表现就是"轨迹有轮次、正文是空的"，或者"聊天气泡只剩一个空框"，
/// 两种症状都看不出是命名策略的问题。
///
/// 中文不转义：线上多几十个字节换来的是日志里能直接读。
/// </summary>
internal static class WireJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
