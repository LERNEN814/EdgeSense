namespace EdgeSense.Core.Ai;

/// <summary>
/// Thrown when the local <c>llama-server.exe</c> runtime or effective GGUF model is not ready.
/// </summary>
public sealed class LocalLlmNotReadyException : InvalidOperationException
{
    public LocalLlmNotReadyException()
        : base("本地模型或 llama-server 运行时未就绪，请前往设置下载模型。")
    {
    }

    public LocalLlmNotReadyException(string message)
        : base(message)
    {
    }

    public LocalLlmNotReadyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
