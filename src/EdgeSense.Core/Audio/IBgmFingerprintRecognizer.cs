using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;

namespace EdgeSense.Core.Audio;

/// <summary>
/// Acoustic fingerprint recognition provider contract.
/// Returns <see langword="null"/> when the track is unrecognized, or throws
/// <see cref="BgmProviderException"/> on transport, auth, or rate-limit errors.
/// </summary>
public interface IBgmFingerprintRecognizer
{
    string ProviderName { get; }

    Task<BgmTrackResult?> RecognizeAsync(
        BgmAudioClip clip,
        string sourceTrackLabel,
        CancellationToken ct = default);
}

/// <summary>
/// Abstraction over vocal separation so <see cref="BgmRecognitionService"/>
/// can be tested without spawning an <see cref="AiWorkerClient"/> child process.
/// </summary>
public interface IBgmVocalSeparator
{
    Task<(float[] InstrumentalPcm, AudioSeparationResult Metadata)> SeparateVocalsAsync(
        ReadOnlyMemory<float> interleavedPcm,
        int sampleRate,
        int channels,
        OcrDevicePreference devicePreference,
        CancellationToken ct = default);
}

/// <summary>
/// Adapts <see cref="AiWorkerClient"/> to <see cref="IBgmVocalSeparator"/>.
/// </summary>
public sealed class AiWorkerVocalSeparator : IBgmVocalSeparator
{
    private readonly AiWorkerClient _workerClient;

    public AiWorkerVocalSeparator(AiWorkerClient workerClient)
    {
        ArgumentNullException.ThrowIfNull(workerClient);
        _workerClient = workerClient;
    }

    public Task<(float[] InstrumentalPcm, AudioSeparationResult Metadata)> SeparateVocalsAsync(
        ReadOnlyMemory<float> interleavedPcm,
        int sampleRate,
        int channels,
        OcrDevicePreference devicePreference,
        CancellationToken ct = default) =>
        _workerClient.SeparateVocalsAsync(interleavedPcm, sampleRate, channels, devicePreference, ct);
}
