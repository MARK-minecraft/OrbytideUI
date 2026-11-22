namespace NativeAssistantPrototype;

// Minimal stand-in for the real record in OllamaClient.cs, so AgentContext can be linked into
// this probe without dragging the HTTP client along. Keep the shape in sync with the app.
internal sealed record OllamaChatTurn(
    string Role,
    string Content,
    IReadOnlyList<string>? Images = null);
