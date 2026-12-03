namespace EdgeSense.Core.Ai;

/// <summary>
/// Represents a single message turn sent to an AI chat provider, optionally carrying a PNG screenshot.
/// </summary>
public sealed record AiChatMessage(string Role, string Text, byte[]? ImagePngBytes = null);

/// <summary>
/// Represents a streaming chat completion request.
/// </summary>
public sealed record AiChatRequest(
    IReadOnlyList<AiChatMessage> Messages,
    string? SystemPrompt = null,
    double Temperature = 0.3);

/// <summary>
/// Abstraction for streaming chat completion providers (cloud OpenAI-compatible or local runtime).
/// </summary>
public interface IAiChatProvider
{
    IAsyncEnumerable<string> StreamChatAsync(AiChatRequest request, CancellationToken ct = default);
}
