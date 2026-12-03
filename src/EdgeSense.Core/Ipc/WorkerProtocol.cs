using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ocr;

namespace EdgeSense.Core.Ipc;

public enum WorkerCommand
{
    Ping,
    RunOcr,
    Shutdown,
    SeparateVocals,
    ComputeEmbeddings
}

/// <summary>
/// Lightweight metadata describing a raw <c>BGRA32</c> frame stored in a named shared-memory mapping.
/// </summary>
public sealed record OcrFrameTransport(
    string SharedMemoryName,
    int WidthPx,
    int HeightPx,
    int StrideBytes,
    string PixelFormat,
    long ByteLength,
    OcrDevicePreference DevicePreference);

/// <summary>
/// Lightweight metadata describing stereo float32 PCM input/output buffers stored in caller-owned named shared-memory mappings.
/// </summary>
public sealed record AudioSeparationTransport(
    string InputSharedMemoryName,
    string OutputSharedMemoryName,
    int SampleRate,
    int Channels,
    int SampleCountPerChannel,
    long ByteLength,
    OcrDevicePreference DevicePreference);

/// <summary>
/// Execution metadata returned by <see cref="WorkerCommand.SeparateVocals"/>.
/// </summary>
public sealed record AudioSeparationResult(
    int SampleRate,
    int Channels,
    int SampleCountPerChannel,
    long ByteLength,
    string DeviceLabel,
    double ElapsedMs);

/// <summary>
/// Batch embedding request payload processed by the AI worker OpenVINO NPU/iGPU/CPU engine.
/// </summary>
public sealed record EmbeddingBatchRequest(
    IReadOnlyList<string> Texts,
    EmbeddingDevicePreference DevicePreference,
    bool IsQuery = false);

/// <summary>
/// L2-normalized embedding vectors and telemetry returned by <see cref="WorkerCommand.ComputeEmbeddings"/>.
/// </summary>
public sealed record EmbeddingBatchResult(
    string ModelId,
    int Dimensions,
    string DeviceLabel,
    double ElapsedMs,
    IReadOnlyList<float[]> Vectors);

/// <summary>
/// JSON IPC request envelope sent from the Shell host to the AI Worker over Named Pipes.
/// </summary>
public sealed record WorkerRequest(
    string RequestId,
    WorkerCommand Command,
    OcrFrameTransport? OcrFrame = null,
    AudioSeparationTransport? AudioSeparation = null,
    EmbeddingBatchRequest? EmbeddingRequest = null);

/// <summary>
/// JSON IPC response envelope returned from the AI Worker to the Shell host.
/// </summary>
public sealed record WorkerResponse(
    string RequestId,
    bool Success,
    OcrDocumentResult? OcrResult = null,
    string? Error = null,
    AudioSeparationResult? AudioSeparationResult = null,
    EmbeddingBatchResult? EmbeddingResult = null);

/// <summary>
/// Shared serialization options and length-prefixed framing helpers for Worker IPC.
/// </summary>
public static class WorkerProtocol
{
    public const string PixelFormatBgra32 = "BGRA32";
    public const int MaxRequestBytes = 1024 * 1024;
    public const int MaxMessageBytes = 16 * 1024 * 1024;
    public const long MaxAudioBytes = 64L * 1024 * 1024;
    public const int MaxEmbeddingBatchSize = 64;

    public static JsonSerializerOptions WorkerJsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string SerializeRequest(WorkerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.Serialize(request, WorkerJsonOptions);
    }

    public static byte[] SerializeRequestToUtf8Bytes(WorkerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.SerializeToUtf8Bytes(request, WorkerJsonOptions);
    }

    public static WorkerRequest? DeserializeRequest(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<WorkerRequest>(json, WorkerJsonOptions);
    }

    public static WorkerRequest? DeserializeRequest(ReadOnlySpan<byte> utf8Json) =>
        JsonSerializer.Deserialize<WorkerRequest>(utf8Json, WorkerJsonOptions);

    public static string SerializeResponse(WorkerResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.Serialize(response, WorkerJsonOptions);
    }

    public static byte[] SerializeResponseToUtf8Bytes(WorkerResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.SerializeToUtf8Bytes(response, WorkerJsonOptions);
    }

    public static WorkerResponse? DeserializeResponse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<WorkerResponse>(json, WorkerJsonOptions);
    }

    public static WorkerResponse? DeserializeResponse(ReadOnlySpan<byte> utf8Json) =>
        JsonSerializer.Deserialize<WorkerResponse>(utf8Json, WorkerJsonOptions);

    /// <summary>
    /// Writes a 4-byte little-endian length-prefixed UTF-8 payload to <paramref name="stream"/>.
    /// </summary>
    public static async Task WriteMessageAsync(
        Stream stream,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (payload.Length <= 0 || payload.Length > MaxMessageBytes)
        {
            throw new InvalidDataException(
                $"IPC message size {payload.Length} bytes is outside allowed range (1..{MaxMessageBytes}).");
        }

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a 4-byte little-endian length-prefixed payload from <paramref name="stream"/>.
    /// Returns <see langword="null"/> on clean end-of-stream before the header begins.
    /// </summary>
    public static Task<byte[]?> ReadMessageAsync(Stream stream, CancellationToken ct = default) =>
        ReadMessageAsync(stream, MaxMessageBytes, ct);

    /// <summary>
    /// Reads a 4-byte little-endian length-prefixed payload from <paramref name="stream"/>
    /// enforcing an explicit <paramref name="maxMessageBytes"/> upper bound.
    /// Returns <see langword="null"/> on clean end-of-stream before the header begins.
    /// </summary>
    public static async Task<byte[]?> ReadMessageAsync(
        Stream stream,
        int maxMessageBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxMessageBytes is < 1 or > MaxMessageBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxMessageBytes),
                $"maxMessageBytes {maxMessageBytes} must be between 1 and {MaxMessageBytes}.");
        }

        var header = new byte[4];
        var headerRead = await ReadAtMostAsync(stream, header, ct).ConfigureAwait(false);
        if (headerRead == 0)
        {
            return null;
        }

        if (headerRead < 4)
        {
            throw new EndOfStreamException("Unexpected end of IPC stream while reading message length.");
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maxMessageBytes)
        {
            throw new InvalidDataException(
                $"IPC message length {length} bytes is outside allowed range (1..{maxMessageBytes}).");
        }

        var buffer = new byte[length];
        await stream.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
        return buffer;
    }

    private static async Task<int> ReadAtMostAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
