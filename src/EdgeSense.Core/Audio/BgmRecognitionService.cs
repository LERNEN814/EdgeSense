using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;

namespace EdgeSense.Core.Audio;

/// <summary>
/// Orchestrates silence detection, optional MDX-Net vocal separation,
/// Shazam primary recognition (instrumental -> original mix retry),
/// and AudD / ACRCloud fallback recognition with strict secret redaction.
/// </summary>
public sealed class BgmRecognitionService
{
    public const string InstrumentalTrackLabel = "纯伴奏轨";
    public const string OriginalMixTrackLabel = "原始混音轨";

    private readonly BgmModelManager _modelManager;
    private readonly IBgmVocalSeparator _vocalSeparator;
    private readonly Func<EdgeSenseConfig> _getConfig;
    private readonly ConfigStore _configStore;
    private readonly IBgmFingerprintRecognizer _primaryRecognizer;
    private readonly IBgmFingerprintRecognizer _auddRecognizer;
    private readonly IBgmFingerprintRecognizer _acrCloudRecognizer;

    public BgmRecognitionService(
        BgmModelManager modelManager,
        AiWorkerClient workerClient,
        Func<EdgeSenseConfig> getConfig,
        ConfigStore configStore,
        IBgmFingerprintRecognizer? primaryRecognizer = null,
        IBgmFingerprintRecognizer? auddRecognizer = null,
        IBgmFingerprintRecognizer? acrCloudRecognizer = null)
        : this(
            modelManager,
            new AiWorkerVocalSeparator(workerClient),
            getConfig,
            configStore,
            primaryRecognizer,
            auddRecognizer,
            acrCloudRecognizer)
    {
    }

    public BgmRecognitionService(
        BgmModelManager modelManager,
        IBgmVocalSeparator vocalSeparator,
        Func<EdgeSenseConfig> getConfig,
        ConfigStore configStore,
        IBgmFingerprintRecognizer? primaryRecognizer = null,
        IBgmFingerprintRecognizer? auddRecognizer = null,
        IBgmFingerprintRecognizer? acrCloudRecognizer = null)
    {
        ArgumentNullException.ThrowIfNull(modelManager);
        ArgumentNullException.ThrowIfNull(vocalSeparator);
        ArgumentNullException.ThrowIfNull(getConfig);
        ArgumentNullException.ThrowIfNull(configStore);

        _modelManager = modelManager;
        _vocalSeparator = vocalSeparator;
        _getConfig = getConfig;
        _configStore = configStore;
        _primaryRecognizer = primaryRecognizer ?? new ShazamRecognizer();
        _auddRecognizer = auddRecognizer ?? new AudDRecognizer(getConfig, configStore);
        _acrCloudRecognizer = acrCloudRecognizer ?? new AcrCloudRecognizer(getConfig, configStore);
    }

    public async Task<BgmRecognitionOutcome> RecognizeAsync(
        BgmAudioClip clip,
        IProgress<BgmRecognitionProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (clip.InterleavedSamples is null || clip.InterleavedSamples.Length == 0)
        {
            throw new ArgumentException("Audio clip samples cannot be empty.", nameof(clip));
        }

        if (clip.SampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(clip), "SampleRate must be positive.");
        }

        if (clip.Channels < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(clip), "Channels must be at least 1.");
        }

        var config = _getConfig() ?? new EdgeSenseConfig();
        var rawBgmSecret = _configStore.UnprotectSecret(config.EncryptedBgmApiKey).Trim();
        var acrAccessKey = config.BgmAcrAccessKey?.Trim() ?? string.Empty;
        string?[] secrets = [rawBgmSecret, acrAccessKey];

        var attempts = new List<string>();

        // 1. Silence short-circuit before worker spawn or network I/O
        var mono = AudioResampler.DownmixStereoToMono(clip.InterleavedSamples, clip.Channels);
        if (AudioResampler.IsSilent(mono))
        {
            AddAttempt(attempts, "静音检测: 当前输入音量低于 -65 dBFS，跳过识曲。", secrets);
            return new BgmRecognitionOutcome(
                IsMatch: false,
                Track: null,
                StatusMessage: "当前未检测到系统音频输出，请确认播放未静音或音量过低",
                NeedsFallbackKeyConfiguration: false,
                Attempts: attempts);
        }

        // 2. Optional MDX-Net vocal separation
        var instrumentalClip = await TrySeparateVocalsAsync(
            clip,
            mono,
            config,
            progress,
            attempts,
            secrets,
            ct).ConfigureAwait(false);

        // 3. Primary recognition (Shazam): instrumental first -> original mix retry (skip retry if errored)
        var (primaryMatch, primaryFailed) = await TryRecognizerWithDualTrackAsync(
            _primaryRecognizer,
            instrumentalClip,
            clip,
            isPrimary: true,
            progress,
            attempts,
            secrets,
            ct).ConfigureAwait(false);

        if (primaryMatch is not null)
        {
            return new BgmRecognitionOutcome(
                IsMatch: true,
                Track: primaryMatch,
                StatusMessage: BgmHttpHelpers.Redact($"识别成功: {primaryMatch.Title} - {primaryMatch.Artist}", secrets),
                NeedsFallbackKeyConfiguration: false,
                Attempts: attempts);
        }

        // 4. Fallback recognition when primary missed or errored
        if (config.BgmFallbackProvider == BgmFallbackProvider.None ||
            !HasFallbackCredentials(config, rawBgmSecret))
        {
            if (primaryFailed)
            {
                return new BgmRecognitionOutcome(
                    IsMatch: false,
                    Track: null,
                    StatusMessage: "主识曲接口暂不可用，请在设置中配置免费 AudD 或 ACRCloud 回退 API Key",
                    NeedsFallbackKeyConfiguration: true,
                    Attempts: attempts);
            }

            return new BgmRecognitionOutcome(
                IsMatch: false,
                Track: null,
                StatusMessage: "未识别出当前播放的曲目",
                NeedsFallbackKeyConfiguration: false,
                Attempts: attempts);
        }

        var fallbackRecognizer = config.BgmFallbackProvider == BgmFallbackProvider.AcrCloud
            ? _acrCloudRecognizer
            : _auddRecognizer;

        progress?.Report(new BgmRecognitionProgress(
            BgmRecognitionStage.QueryingFallback,
            $"正在通过 {fallbackRecognizer.ProviderName} 回退识别..."));

        var (fallbackMatch, fallbackFailed) = await TryRecognizerWithDualTrackAsync(
            fallbackRecognizer,
            instrumentalClip,
            clip,
            isPrimary: false,
            progress: null,
            attempts,
            secrets,
            ct).ConfigureAwait(false);

        if (fallbackMatch is not null)
        {
            return new BgmRecognitionOutcome(
                IsMatch: true,
                Track: fallbackMatch,
                StatusMessage: BgmHttpHelpers.Redact($"识别成功: {fallbackMatch.Title} - {fallbackMatch.Artist}", secrets),
                NeedsFallbackKeyConfiguration: false,
                Attempts: attempts);
        }

        var finalMessage = fallbackFailed && primaryFailed
            ? "主识曲与回退识曲接口均暂不可用，请稍后重试或检查回退配置"
            : "未识别出当前播放的曲目";

        return new BgmRecognitionOutcome(
            IsMatch: false,
            Track: null,
            StatusMessage: BgmHttpHelpers.Redact(finalMessage, secrets),
            NeedsFallbackKeyConfiguration: false,
            Attempts: attempts);
    }

    private async Task<BgmAudioClip?> TrySeparateVocalsAsync(
        BgmAudioClip rawClip,
        float[] monoSamples,
        EdgeSenseConfig config,
        IProgress<BgmRecognitionProgress>? progress,
        List<string> attempts,
        string?[] secrets,
        CancellationToken ct)
    {
        if (!config.BgmVocalSeparationEnabled)
        {
            AddAttempt(attempts, "人声分离已禁用，直接使用原始混音轨。", secrets);
            return null;
        }

        if (!_modelManager.AreAllModelsPresent())
        {
            AddAttempt(attempts, "未检测到人声分离模型，跳过人声分离并直接使用原始混音轨。", secrets);
            return null;
        }

        progress?.Report(new BgmRecognitionProgress(
            BgmRecognitionStage.SeparatingVocals,
            "正在本地分离人声与伴奏..."));

        try
        {
            var stereoInput = EnsureStereo44100(rawClip, monoSamples);
            var (instrumentalPcm, meta) = await _vocalSeparator.SeparateVocalsAsync(
                stereoInput,
                BgmModelManager.DefaultSampleRate,
                channels: 2,
                config.BgmDevicePreference,
                ct).ConfigureAwait(false);

            AddAttempt(
                attempts,
                $"人声分离完成 ({meta.DeviceLabel}, {meta.ElapsedMs:F0} ms)",
                secrets);
            return new BgmAudioClip(instrumentalPcm, meta.SampleRate, meta.Channels);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AddAttempt(
                attempts,
                $"人声分离异常（已回退至原始混音轨）: {ex.Message}",
                secrets);
            return null;
        }
    }

    private static async Task<(BgmTrackResult? Track, bool Failed)> TryRecognizerWithDualTrackAsync(
        IBgmFingerprintRecognizer recognizer,
        BgmAudioClip? instrumentalClip,
        BgmAudioClip rawClip,
        bool isPrimary,
        IProgress<BgmRecognitionProgress>? progress,
        List<string> attempts,
        string?[] secrets,
        CancellationToken ct)
    {
        if (instrumentalClip is not null)
        {
            if (isPrimary)
            {
                progress?.Report(new BgmRecognitionProgress(
                    BgmRecognitionStage.QueryingPrimary,
                    $"正在使用 {recognizer.ProviderName} 识别纯伴奏轨..."));
            }

            var (instTrack, instFailed) = await InvokeRecognizerAsync(
                recognizer,
                instrumentalClip,
                InstrumentalTrackLabel,
                attempts,
                secrets,
                ct).ConfigureAwait(false);

            if (instTrack is not null)
            {
                return (instTrack, false);
            }

            if (instFailed)
            {
                return (null, true);
            }

            if (isPrimary)
            {
                progress?.Report(new BgmRecognitionProgress(
                    BgmRecognitionStage.RetryingOriginalMix,
                    $"纯伴奏未命中，正在使用 {recognizer.ProviderName} 重试原始混音轨..."));
            }
        }
        else if (isPrimary)
        {
            progress?.Report(new BgmRecognitionProgress(
                BgmRecognitionStage.QueryingPrimary,
                $"正在使用 {recognizer.ProviderName} 识别原始混音轨..."));
        }

        return await InvokeRecognizerAsync(
            recognizer,
            rawClip,
            OriginalMixTrackLabel,
            attempts,
            secrets,
            ct).ConfigureAwait(false);
    }

    private static async Task<(BgmTrackResult? Track, bool Failed)> InvokeRecognizerAsync(
        IBgmFingerprintRecognizer recognizer,
        BgmAudioClip clip,
        string trackLabel,
        List<string> attempts,
        string?[] secrets,
        CancellationToken ct)
    {
        try
        {
            var result = await recognizer.RecognizeAsync(clip, trackLabel, ct).ConfigureAwait(false);
            if (result is not null)
            {
                AddAttempt(
                    attempts,
                    $"{recognizer.ProviderName} ({trackLabel}): 命中《{result.Title}》- {result.Artist}",
                    secrets);
                return (result, false);
            }

            AddAttempt(attempts, $"{recognizer.ProviderName} ({trackLabel}): 未命中", secrets);
            return (null, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AddAttempt(
                attempts,
                $"{recognizer.ProviderName} ({trackLabel}) 失败: {ex.Message}",
                secrets);
            return (null, true);
        }
    }

    private static float[] EnsureStereo44100(BgmAudioClip clip, float[] monoSamples)
    {
        float[] stereoSamples;
        if (clip.Channels == 2)
        {
            stereoSamples = clip.InterleavedSamples;
        }
        else
        {
            stereoSamples = new float[monoSamples.Length * 2];
            for (var i = 0; i < monoSamples.Length; i++)
            {
                stereoSamples[i * 2] = monoSamples[i];
                stereoSamples[i * 2 + 1] = monoSamples[i];
            }
        }

        if (clip.SampleRate == BgmModelManager.DefaultSampleRate)
        {
            return stereoSamples;
        }

        return AudioResampler.ResampleInterleavedLinear(
            stereoSamples,
            clip.SampleRate,
            BgmModelManager.DefaultSampleRate,
            channels: 2);
    }

    private static bool HasFallbackCredentials(EdgeSenseConfig config, string rawBgmSecret) =>
        config.BgmFallbackProvider switch
        {
            BgmFallbackProvider.AudD => !string.IsNullOrWhiteSpace(rawBgmSecret),
            BgmFallbackProvider.AcrCloud =>
                !string.IsNullOrWhiteSpace(config.BgmAcrHost) &&
                !string.IsNullOrWhiteSpace(config.BgmAcrAccessKey) &&
                !string.IsNullOrWhiteSpace(rawBgmSecret),
            _ => false
        };

    private static void AddAttempt(List<string> attempts, string message, string?[] secrets) =>
        attempts.Add(BgmHttpHelpers.Redact(message, secrets));
}
