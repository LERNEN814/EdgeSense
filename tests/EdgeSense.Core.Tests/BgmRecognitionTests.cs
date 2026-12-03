using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EdgeSense.Core.Audio;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Paths;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class BgmRecognitionTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private (EdgeSensePaths Paths, EdgeSenseConfig Config, ConfigStore Store) CreateTestEnv(
        Action<EdgeSenseConfig, ConfigStore>? configure = null)
    {
        var root = Path.Combine(@"E:\Project\temp-builds", "bgm-test-" + Guid.NewGuid().ToString("N"));
        _tempRoots.Add(root);
        var paths = new EdgeSensePaths(root);
        var store = new ConfigStore(paths);
        var config = new EdgeSenseConfig();
        configure?.Invoke(config, store);
        return (paths, config, store);
    }

    public void Dispose()
    {
        foreach (var root in _tempRoots)
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void AudioResampler_DownmixesStereo_ResamplesWithFrequencyPreservation_AndDetectsSilence()
    {
        // 1. Stereo -> Mono averaging and channel == 1 passthrough
        float[] stereo = [0.5f, -0.5f, 0.8f, 0.2f, -0.6f, -0.2f];
        var monoFromReturn = AudioResampler.DownmixStereoToMono(stereo, channels: 2);
        Assert.Equal(3, monoFromReturn.Length);
        Assert.Equal(0.0f, monoFromReturn[0], 4);
        Assert.Equal(0.5f, monoFromReturn[1], 4);
        Assert.Equal(-0.4f, monoFromReturn[2], 4);

        var dest = new float[3];
        var written = AudioResampler.DownmixStereoToMono(stereo, dest);
        Assert.Equal(3, written);
        Assert.Equal(monoFromReturn, dest);

        float[] singleChannel = [0.25f, -0.75f];
        var monoPassthrough = AudioResampler.DownmixStereoToMono(singleChannel, channels: 1);
        Assert.Equal(singleChannel, monoPassthrough);

        // 2. ResampleLinear: 48000 -> 44100 and 44100 -> 16000 preserve duration and 440 Hz tone
        const int durationSeconds = 2;
        const int sourceRate = 48000;
        var tone48k = GenerateSineWave(440.0, sourceRate, durationSeconds, amplitude: 0.5f);

        var tone44k = AudioResampler.ResampleLinear(tone48k, sourceRate, 44100);
        Assert.Equal(44100 * durationSeconds, tone44k.Length);

        var tone16k = AudioResampler.ResampleLinear(tone44k, 44100, 16000);
        Assert.Equal(16000 * durationSeconds, tone16k.Length);

        var powerAt440 = ComputeSingleFrequencyMagnitude(tone16k, 16000, 440.0);
        var powerAt880 = ComputeSingleFrequencyMagnitude(tone16k, 16000, 880.0);
        Assert.True(powerAt440 > powerAt880 * 10.0, $"Expected 440 Hz tone to dominate, got 440={powerAt440}, 880={powerAt880}");

        // 3. Silence detection & RMS dBFS
        var zeros = new float[1600];
        Assert.Equal(-120f, AudioResampler.ComputeRmsDbfs(zeros), 2);
        Assert.True(AudioResampler.IsSilent(zeros));
        Assert.True(AudioResampler.IsSilent(ReadOnlySpan<float>.Empty));

        // -70 dBFS amplitude (~0.000316 peak sine -> RMS ~ 0.000223 -> ~ -73 dBFS)
        var quiet = GenerateSineWave(440.0, 16000, 1, amplitude: 0.000316f);
        Assert.True(AudioResampler.ComputeRmsDbfs(quiet) < -65f);
        Assert.True(AudioResampler.IsSilent(quiet));

        // -20 dBFS sine (~0.1414 peak -> RMS = 0.1 -> -20 dBFS)
        var audible = GenerateSineWave(440.0, 16000, 1, amplitude: 0.141421f);
        var audibleDb = AudioResampler.ComputeRmsDbfs(audible);
        Assert.InRange(audibleDb, -20.5f, -19.5f);
        Assert.False(AudioResampler.IsSilent(audible));
    }

    [Fact]
    public void AudioResampler_EncodeWav16BitPcm_ProducesValidRiffWaveHeaderAndSamples()
    {
        float[] mono = [0.0f, 1.0f, -1.0f, 0.5f];
        var wav = AudioResampler.EncodeWav16BitPcm(mono, sampleRate: 16000);

        Assert.Equal(44 + mono.Length * 2, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal((uint)(36 + mono.Length * 2), BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(4, 4)));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(wav, 12, 4));
        Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(16, 4)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(20, 2)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2)));
        Assert.Equal(16000u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4)));
        Assert.Equal(32000u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(28, 4)));
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(32, 2)));
        Assert.Equal((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(34, 2)));
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal((uint)(mono.Length * 2), BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40, 4)));

        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44, 2)));
        Assert.Equal(short.MaxValue, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(46, 2)));
        Assert.True(BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(48, 2)) <= -32767);
    }

    [Fact]
    public void ShazamSignatureGenerator_IsDeterministic_AndEmitsValidHeaderMagicAndCrc32()
    {
        const int sampleRate = 48000;
        const int seconds = 4;
        var mono = new float[sampleRate * seconds];
        for (var i = 0; i < mono.Length; i++)
        {
            var t = (double)i / sampleRate;
            // Rich multi-band chord across Shazam bands (380 Hz, 920 Hz, 2100 Hz, 4200 Hz) with AM envelope
            var env = 0.5 + 0.5 * Math.Sin(2.0 * Math.PI * 1.5 * t);
            mono[i] = (float)(env * (
                0.30 * Math.Sin(2.0 * Math.PI * 380.0 * t) +
                0.25 * Math.Sin(2.0 * Math.PI * 920.0 * t) +
                0.25 * Math.Sin(2.0 * Math.PI * 2100.0 * t) +
                0.20 * Math.Sin(2.0 * Math.PI * 4200.0 * t)));
        }

        // Convert to stereo interleaved to verify downmix + resample + signature pipeline
        var stereo = new float[mono.Length * 2];
        for (var i = 0; i < mono.Length; i++)
        {
            stereo[i * 2] = mono[i];
            stereo[i * 2 + 1] = mono[i];
        }

        var sig1 = ShazamSignatureGenerator.Generate(stereo, sampleRate, channels: 2);
        var sig2 = ShazamSignatureGenerator.Generate(stereo, sampleRate, channels: 2);

        Assert.Equal(sig1.Uri, sig2.Uri);
        Assert.Equal(sig1.RawBytes, sig2.RawBytes);
        Assert.Equal(sig1.PeakCount, sig2.PeakCount);
        Assert.StartsWith("data:audio/vnd.shazam.sig;base64,", sig1.Uri, StringComparison.Ordinal);
        Assert.InRange(sig1.SampleMs, 3950, 4050);
        Assert.True(sig1.PeakCount > 0, "Expected non-zero constellation peaks for multi-band chord.");
        Assert.True(sig1.RawBytes.Length > 56);

        var decoded = Convert.FromBase64String(sig1.Uri["data:audio/vnd.shazam.sig;base64,".Length..]);
        Assert.Equal(sig1.RawBytes, decoded);

        // Verify 48-byte RawSignatureHeader fields
        Assert.Equal(0xCAFE2580u, BinaryPrimitives.ReadUInt32LittleEndian(sig1.RawBytes.AsSpan(0, 4)));
        var headerCrc32 = BinaryPrimitives.ReadUInt32LittleEndian(sig1.RawBytes.AsSpan(4, 4));
        var computedCrc32 = ComputeIeeeCrc32(sig1.RawBytes.AsSpan(8));
        Assert.Equal(computedCrc32, headerCrc32);

        var sizeMinusHeader = BinaryPrimitives.ReadUInt32LittleEndian(sig1.RawBytes.AsSpan(8, 4));
        Assert.Equal((uint)(sig1.RawBytes.Length - 48), sizeMinusHeader);
        Assert.Equal(0x94119C00u, BinaryPrimitives.ReadUInt32LittleEndian(sig1.RawBytes.AsSpan(12, 4)));
        Assert.Equal((uint)(3 << 27), BinaryPrimitives.ReadUInt32LittleEndian(sig1.RawBytes.AsSpan(28, 4)));
        Assert.Equal(0x40000000u, BinaryPrimitives.ReadUInt32LittleEndian(sig1.RawBytes.AsSpan(48, 4)));
    }

    [Fact]
    public void ShazamSignatureGenerator_BroadbandNoise_CapsPeaksAndStaysUnderPayloadLimit()
    {
        const int sampleRate = 44100;
        const int seconds = 8;
        var rng = new Random(42);
        var noiseStereo = new float[sampleRate * seconds * 2];
        for (var i = 0; i < noiseStereo.Length; i++)
        {
            noiseStereo[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.25);
        }

        var sig = ShazamSignatureGenerator.Generate(noiseStereo, sampleRate, channels: 2);
        Assert.InRange(sig.PeakCount, 1, 2000);
        Assert.True(sig.RawBytes.Length <= 12_000, $"Expected compact Shazam payload <= 12 KB, got {sig.RawBytes.Length} bytes.");
        var headerCrc32 = BinaryPrimitives.ReadUInt32LittleEndian(sig.RawBytes.AsSpan(4, 4));
        Assert.Equal(ComputeIeeeCrc32(sig.RawBytes.AsSpan(8)), headerCrc32);
    }

    [Fact]
    public async Task ShazamRecognizer_ParsesMatch_HandlesEmptyMatches_AndThrowsTransientOnRateLimit()
    {
        var clip = CreateTestStereoClip();

        // 1. Successful track match
        Uri? capturedUri = null;
        string? capturedBody = null;
        string? capturedUserAgent = null;
        var matchJson = """
        {
          "matches": [{ "id": "123", "offset": 12.5 }],
          "track": {
            "title": "夜に駆ける",
            "subtitle": "YOASOBI",
            "url": "https://www.shazam.com/track/555/yoasobi",
            "images": {
              "coverart": "https://cdn.example.com/cover.jpg",
              "coverarthq": "https://cdn.example.com/cover-hq.jpg"
            },
            "share": {
              "href": "https://www.shazam.com/track/555/share"
            },
            "sections": [
              {
                "type": "SONG",
                "metadata": [
                  { "title": "Album", "text": "THE BOOK" }
                ]
              }
            ]
          }
        }
        """;

        var matchHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedUserAgent = req.Headers.UserAgent.ToString();
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(matchJson, Encoding.UTF8, "application/json")
            };
        });

        using var matchClient = new HttpClient(matchHandler);
        var recognizer = new ShazamRecognizer(matchClient);
        var track = await recognizer.RecognizeAsync(clip, "纯伴奏轨");

        Assert.NotNull(track);
        Assert.Equal("夜に駆ける", track!.Title);
        Assert.Equal("YOASOBI", track.Artist);
        Assert.Equal("THE BOOK", track.Album);
        Assert.Equal("https://cdn.example.com/cover-hq.jpg", track.CoverArtUrl);
        Assert.Equal("Shazam", track.ProviderLabel);
        Assert.Equal("纯伴奏轨", track.SourceTrackLabel);
        Assert.Equal("https://www.shazam.com/track/555/share", track.ExternalUrl);

        Assert.NotNull(capturedUri);
        Assert.Contains("amp.shazam.com/discovery/v5/en/US/iphone/-/tag/", capturedUri!.AbsoluteUri);
        Assert.Contains("sync=true", capturedUri.Query);
        Assert.Contains("Dalvik/2.1.0", capturedUserAgent);

        using (var reqDoc = JsonDocument.Parse(capturedBody!))
        {
            var sig = reqDoc.RootElement.GetProperty("signature");
            Assert.StartsWith("data:audio/vnd.shazam.sig;base64,", sig.GetProperty("uri").GetString());
            Assert.True(sig.GetProperty("samplems").GetInt32() > 0);
            Assert.True(reqDoc.RootElement.TryGetProperty("timestamp", out _));
            Assert.True(reqDoc.RootElement.TryGetProperty("timezone", out _));
            Assert.True(reqDoc.RootElement.TryGetProperty("geolocation", out _));
        }

        // 2. Empty matches -> null (not exception)
        using var emptyClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"matches":[]}""", Encoding.UTF8, "application/json")
            })));
        var emptyRecognizer = new ShazamRecognizer(emptyClient);
        Assert.Null(await emptyRecognizer.RecognizeAsync(clip, "原始混音轨"));

        // 3. HTTP 429 / 500 -> BgmProviderException(IsTransientOrRateLimited = true)
        foreach (var status in new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError })
        {
            using var errorClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent("rate limited")
                })));
            var errRecognizer = new ShazamRecognizer(errorClient);
            var ex = await Assert.ThrowsAsync<BgmProviderException>(
                () => errRecognizer.RecognizeAsync(clip, "原始混音轨"));
            Assert.Equal("Shazam", ex.ProviderName);
            Assert.True(ex.IsTransientOrRateLimited);
        }
    }

    [Fact]
    public async Task AudDRecognizer_ReadsDpapiSecret_ParsesResult_AndRedactsTokenOnError()
    {
        const string secretToken = "audd-live-secret-token-xyz789";
        var (_, config, store) = CreateTestEnv((cfg, st) =>
        {
            cfg.BgmFallbackProvider = BgmFallbackProvider.AudD;
            cfg.EncryptedBgmApiKey = st.ProtectSecret(secretToken);
        });

        var clip = CreateTestStereoClip();

        // 1. Success match
        string? capturedMultipartText = null;
        var successJson = """
        {
          "status": "success",
          "result": {
            "artist": "米津玄師",
            "title": "Lemon",
            "album": "STRAY SHEEP",
            "song_link": "https://lis.tn/Lemon",
            "spotify": {
              "album": {
                "images": [{ "url": "https://i.scdn.co/image/lemon.jpg" }]
              }
            }
          }
        }
        """;

        using var okClient = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            var rawBytes = await req.Content!.ReadAsByteArrayAsync(ct);
            capturedMultipartText = Encoding.UTF8.GetString(rawBytes);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(successJson, Encoding.UTF8, "application/json")
            };
        }));

        var recognizer = new AudDRecognizer(() => config, store, okClient);
        var result = await recognizer.RecognizeAsync(clip, "原始混音轨");

        Assert.NotNull(result);
        Assert.Equal("Lemon", result!.Title);
        Assert.Equal("米津玄師", result.Artist);
        Assert.Equal("STRAY SHEEP", result.Album);
        Assert.Equal("https://i.scdn.co/image/lemon.jpg", result.CoverArtUrl);
        Assert.Equal("https://lis.tn/Lemon", result.ExternalUrl);
        Assert.Equal("AudD", result.ProviderLabel);
        Assert.Contains(secretToken, capturedMultipartText);
        Assert.Contains("RIFF", capturedMultipartText);

        // 2. Error response echoing token -> strictly redacted
        using var errClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"status\":\"error\",\"error\":{\"error_code\":901,\"error_message\":\"Invalid api_token " + secretToken + "\"}}",
                    Encoding.UTF8,
                    "application/json")
            })));

        var errRecognizer = new AudDRecognizer(() => config, store, errClient);
        var ex = await Assert.ThrowsAsync<BgmProviderException>(
            () => errRecognizer.RecognizeAsync(clip, "原始混音轨"));
        Assert.Equal("AudD", ex.ProviderName);
        Assert.DoesNotContain(secretToken, ex.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcrCloudRecognizer_ComputesHmacSignature_ParsesMatchAnd1001_AndRedactsSecrets()
    {
        const string accessKey = "acr-access-key-001";
        const string accessSecret = "acr-super-secret-hmac-key-999";
        const long fixedTimestamp = 1700001234L;

        var (_, config, store) = CreateTestEnv((cfg, st) =>
        {
            cfg.BgmFallbackProvider = BgmFallbackProvider.AcrCloud;
            cfg.BgmAcrHost = "identify-cn-north-1.acrcloud.com";
            cfg.BgmAcrAccessKey = accessKey;
            cfg.EncryptedBgmApiKey = st.ProtectSecret(accessSecret);
        });

        var clip = CreateTestStereoClip();

        // Compute expected HMAC-SHA1 signature
        var stringToSign = $"POST\n/v1/identify\n{accessKey}\naudio\n1\n{fixedTimestamp}";
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(accessSecret));
        var expectedSignature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign)));

        // 1. Match (status.code == 0)
        Uri? capturedUri = null;
        string? capturedBodyText = null;
        var matchJson = """
        {
          "status": { "code": 0, "msg": "Success" },
          "metadata": {
            "music": [
              {
                "title": "晴天",
                "artists": [{ "name": "周杰伦" }],
                "album": { "name": "叶惠美" },
                "external_metadata": {
                  "spotify": { "track": { "id": "track123" } }
                }
              }
            ]
          }
        }
        """;

        using var okClient = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedBodyText = Encoding.UTF8.GetString(await req.Content!.ReadAsByteArrayAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(matchJson, Encoding.UTF8, "application/json")
            };
        }));

        var recognizer = new AcrCloudRecognizer(() => config, store, okClient, () => fixedTimestamp);
        var result = await recognizer.RecognizeAsync(clip, "纯伴奏轨");

        Assert.NotNull(result);
        Assert.Equal("晴天", result!.Title);
        Assert.Equal("周杰伦", result.Artist);
        Assert.Equal("叶惠美", result.Album);
        Assert.Equal("ACRCloud", result.ProviderLabel);
        Assert.Equal("https://open.spotify.com/track/track123", result.ExternalUrl);
        Assert.Equal("https://identify-cn-north-1.acrcloud.com/v1/identify", capturedUri!.AbsoluteUri);
        Assert.Contains(expectedSignature, capturedBodyText);
        Assert.Contains(accessKey, capturedBodyText);

        // 2. status.code == 1001 -> No result (null)
        using var noMatchClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":{"code":1001,"msg":"No result"}}""", Encoding.UTF8, "application/json")
            })));
        var noMatchRecognizer = new AcrCloudRecognizer(() => config, store, noMatchClient, () => fixedTimestamp);
        Assert.Null(await noMatchRecognizer.RecognizeAsync(clip, "原始混音轨"));

        // 3. Error echoing accessKey & accessSecret -> strictly redacted
        using var errClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent($"Auth failed for access_key={accessKey} secret={accessSecret}")
            })));
        var errRecognizer = new AcrCloudRecognizer(() => config, store, errClient, () => fixedTimestamp);
        var ex = await Assert.ThrowsAsync<BgmProviderException>(
            () => errRecognizer.RecognizeAsync(clip, "原始混音轨"));
        Assert.DoesNotContain(accessKey, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(accessSecret, ex.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", ex.Message, StringComparison.Ordinal);

        // 4. Reject unsafe host scheme
        config.BgmAcrHost = "file:///C:/Windows/System32";
        await Assert.ThrowsAsync<BgmProviderException>(
            () => recognizer.RecognizeAsync(clip, "原始混音轨"));
    }

    [Fact]
    public async Task BgmRecognitionService_SilentAudio_ShortCircuitsWithoutSeparationOrNetwork()
    {
        var (paths, config, store) = CreateTestEnv();
        var modelManager = new BgmModelManager(paths);
        var separator = new FakeVocalSeparator();
        var primary = new FakeRecognizer("Shazam");
        var audd = new FakeRecognizer("AudD");

        var service = new BgmRecognitionService(modelManager, separator, () => config, store, primary, audd);

        var silentClip = new BgmAudioClip(new float[48000 * 2], 48000, 2);
        var outcome = await service.RecognizeAsync(silentClip);

        Assert.False(outcome.IsMatch);
        Assert.Null(outcome.Track);
        Assert.False(outcome.NeedsFallbackKeyConfiguration);
        Assert.Contains("静音", outcome.StatusMessage);
        Assert.Equal(0, separator.CallCount);
        Assert.Equal(0, primary.CallCount);
        Assert.Equal(0, audd.CallCount);
    }

    [Fact]
    public async Task BgmRecognitionService_InstrumentalMiss_RetriesOriginalMix_AndMatches()
    {
        var (paths, config, store) = CreateTestEnv(static (cfg, _) =>
        {
            cfg.BgmVocalSeparationEnabled = true;
        });
        CreateDummyReadyModel(paths);

        var modelManager = new BgmModelManager(paths);
        var separator = new FakeVocalSeparator();
        var primary = new FakeRecognizer("Shazam", (_, label) =>
        {
            if (label == "原始混音轨")
            {
                return new BgmTrackResult("晴天", "周杰伦", "叶惠美", null, "Shazam", label, null);
            }

            return null;
        });

        var stages = new List<BgmRecognitionStage>();
        var progress = new SyncProgress<BgmRecognitionProgress>(p => stages.Add(p.Stage));
        var service = new BgmRecognitionService(modelManager, separator, () => config, store, primary);

        var clip = CreateTestStereoClip(sampleRate: 48000, seconds: 2);
        var outcome = await service.RecognizeAsync(clip, progress);

        Assert.True(outcome.IsMatch);
        Assert.NotNull(outcome.Track);
        Assert.Equal("原始混音轨", outcome.Track!.SourceTrackLabel);
        Assert.Equal(1, separator.CallCount);
        Assert.Equal(44100, separator.LastSampleRate);
        Assert.Equal(2, primary.CallCount);
        Assert.Equal(["纯伴奏轨", "原始混音轨"], primary.SeenLabels);
        Assert.Equal(
            [BgmRecognitionStage.SeparatingVocals, BgmRecognitionStage.QueryingPrimary, BgmRecognitionStage.RetryingOriginalMix],
            stages);
    }

    [Fact]
    public async Task BgmRecognitionService_PrimaryFailure_SkipsSecondPrimaryCall_AndFallsBackOrRequestsKey()
    {
        // 1. Primary throws BgmProviderException -> fallback unconfigured -> NeedsFallbackKeyConfiguration = true
        var (paths1, config1, store1) = CreateTestEnv(static (cfg, _) =>
        {
            cfg.BgmVocalSeparationEnabled = true;
            cfg.BgmFallbackProvider = BgmFallbackProvider.None;
        });
        CreateDummyReadyModel(paths1);

        var primaryErr = new FakeRecognizer("Shazam", (_, _) =>
            throw new BgmProviderException("Shazam", isTransientOrRateLimited: true, "HTTP 429 rate limited"));
        var separator1 = new FakeVocalSeparator();
        var service1 = new BgmRecognitionService(new BgmModelManager(paths1), separator1, () => config1, store1, primaryErr);

        var outcome1 = await service1.RecognizeAsync(CreateTestStereoClip());
        Assert.False(outcome1.IsMatch);
        Assert.True(outcome1.NeedsFallbackKeyConfiguration);
        Assert.Contains("AudD", outcome1.StatusMessage);
        Assert.Contains("ACRCloud", outcome1.StatusMessage);
        Assert.Equal(1, primaryErr.CallCount); // Skipped redundant second Shazam call on rawClip!

        // 2. Primary throws -> AudD configured -> falls back and succeeds, redacting any secret in errors
        const string secretKey = "audd-secret-for-service-test";
        var (paths2, config2, store2) = CreateTestEnv((cfg, st) =>
        {
            cfg.BgmVocalSeparationEnabled = false;
            cfg.BgmFallbackProvider = BgmFallbackProvider.AudD;
            cfg.EncryptedBgmApiKey = st.ProtectSecret(secretKey);
        });

        var primaryErrWithSecret = new FakeRecognizer("Shazam", (_, _) =>
            throw new BgmProviderException("Shazam", isTransientOrRateLimited: true, $"Leaked {secretKey} from proxy"));
        var auddOk = new FakeRecognizer("AudD", (_, label) =>
            new BgmTrackResult("Flower Dance", "DJ Okawari", "A Cup of Coffee", null, "AudD", label, null));

        var service2 = new BgmRecognitionService(
            new BgmModelManager(paths2),
            new FakeVocalSeparator(),
            () => config2,
            store2,
            primaryErrWithSecret,
            auddRecognizer: auddOk);

        var outcome2 = await service2.RecognizeAsync(CreateTestStereoClip());
        Assert.True(outcome2.IsMatch);
        Assert.Equal("AudD", outcome2.Track!.ProviderLabel);
        Assert.Equal(1, primaryErrWithSecret.CallCount);
        Assert.Equal(1, auddOk.CallCount);
        Assert.All(outcome2.Attempts, a => Assert.DoesNotContain(secretKey, a, StringComparison.Ordinal));
        Assert.DoesNotContain(secretKey, outcome2.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BgmRecognitionService_MissingSeparationModel_SkipsWorkerAndRecognizesOriginalMix()
    {
        var (paths, config, store) = CreateTestEnv(static (cfg, _) =>
        {
            cfg.BgmVocalSeparationEnabled = true;
        });
        // Intentionally do NOT create model file on disk

        var separator = new FakeVocalSeparator();
        var primary = new FakeRecognizer("Shazam", (_, label) =>
            new BgmTrackResult("Blue Bird", "Ikimonogakari", null, null, "Shazam", label, null));

        var service = new BgmRecognitionService(new BgmModelManager(paths), separator, () => config, store, primary);
        var outcome = await service.RecognizeAsync(CreateTestStereoClip());

        Assert.True(outcome.IsMatch);
        Assert.Equal(0, separator.CallCount);
        Assert.Equal(["原始混音轨"], primary.SeenLabels);
    }

    [Fact]
    public async Task BgmRecognitionService_SeparationError_DegradesGracefullyToOriginalMix_AndPropagatesCancellation()
    {
        var (paths, config, store) = CreateTestEnv(static (cfg, st) =>
        {
            cfg.BgmVocalSeparationEnabled = true;
            cfg.BgmFallbackProvider = BgmFallbackProvider.AcrCloud;
            cfg.BgmAcrHost = "identify-cn-north-1.acrcloud.com";
            cfg.BgmAcrAccessKey = "acr-key";
            cfg.EncryptedBgmApiKey = st.ProtectSecret("acr-secret");
        });
        CreateDummyReadyModel(paths);

        // 1. Non-cancellation exception in separator -> continues on raw mix -> primary misses -> ACRCloud succeeds
        var failingSeparator = new ThrowingVocalSeparator(new InvalidOperationException("DirectML device reset"));
        var primaryMiss = new FakeRecognizer("Shazam", (_, _) => null);
        var acrMatch = new FakeRecognizer("ACRCloud", (_, label) =>
            new BgmTrackResult("告白气球", "周杰伦", "周杰伦的床边故事", null, "ACRCloud", label, null));

        var service = new BgmRecognitionService(
            new BgmModelManager(paths),
            failingSeparator,
            () => config,
            store,
            primaryMiss,
            acrCloudRecognizer: acrMatch);

        var outcome = await service.RecognizeAsync(CreateTestStereoClip());
        Assert.True(outcome.IsMatch);
        Assert.Equal("ACRCloud", outcome.Track!.ProviderLabel);
        Assert.Equal(["原始混音轨"], primaryMiss.SeenLabels);
        Assert.Equal(["原始混音轨"], acrMatch.SeenLabels);
        Assert.Contains(outcome.Attempts, a => a.Contains("人声分离异常", StringComparison.Ordinal));

        // 2. Cancellation propagates immediately
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelSeparator = new ThrowingVocalSeparator(new OperationCanceledException(cts.Token));
        var cancelService = new BgmRecognitionService(
            new BgmModelManager(paths),
            cancelSeparator,
            () => config,
            store,
            primaryMiss);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelService.RecognizeAsync(CreateTestStereoClip(), ct: cts.Token));
    }

    private static void CreateDummyReadyModel(EdgeSensePaths paths)
    {
        var artifact = BgmModelManager.DefaultCatalog[0];
        Directory.CreateDirectory(paths.AudioModelsDir);
        var modelPath = Path.Combine(paths.AudioModelsDir, artifact.FileName);
        using var fs = new FileStream(modelPath, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.SetLength(artifact.ExpectedMinBytes);
    }

    private static BgmAudioClip CreateTestStereoClip(int sampleRate = 44100, int seconds = 2)
    {
        var mono = GenerateSineWave(440.0, sampleRate, seconds, amplitude: 0.4f);
        var stereo = new float[mono.Length * 2];
        for (var i = 0; i < mono.Length; i++)
        {
            stereo[i * 2] = mono[i];
            stereo[i * 2 + 1] = mono[i];
        }

        return new BgmAudioClip(stereo, sampleRate, 2);
    }

    private static float[] GenerateSineWave(double frequencyHz, int sampleRate, int seconds, float amplitude)
    {
        var samples = new float[sampleRate * seconds];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * frequencyHz * i / sampleRate));
        }

        return samples;
    }

    private static double ComputeSingleFrequencyMagnitude(float[] samples, int sampleRate, double targetHz)
    {
        double re = 0;
        double im = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var angle = 2.0 * Math.PI * targetHz * i / sampleRate;
            re += samples[i] * Math.Cos(angle);
            im -= samples[i] * Math.Sin(angle);
        }

        return Math.Sqrt(re * re + im * im) / samples.Length;
    }

    private static uint ComputeIeeeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        return ~crc;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class FakeVocalSeparator : IBgmVocalSeparator
    {
        public int CallCount { get; private set; }
        public int LastSampleRate { get; private set; }

        public Task<(float[] InstrumentalPcm, AudioSeparationResult Metadata)> SeparateVocalsAsync(
            ReadOnlyMemory<float> interleavedPcm,
            int sampleRate,
            int channels,
            OcrDevicePreference devicePreference,
            CancellationToken ct = default)
        {
            CallCount++;
            LastSampleRate = sampleRate;
            var output = interleavedPcm.ToArray();
            var meta = new AudioSeparationResult(sampleRate, channels, output.Length / channels, (long)output.Length * sizeof(float), "DirectML[0]", 42.0);
            return Task.FromResult((output, meta));
        }
    }

    private sealed class FakeRecognizer(
        string providerName,
        Func<BgmAudioClip, string, BgmTrackResult?>? handler = null) : IBgmFingerprintRecognizer
    {
        public string ProviderName => providerName;
        public int CallCount { get; private set; }
        public List<string> SeenLabels { get; } = [];

        public Task<BgmTrackResult?> RecognizeAsync(
            BgmAudioClip clip,
            string sourceTrackLabel,
            CancellationToken ct = default)
        {
            CallCount++;
            SeenLabels.Add(sourceTrackLabel);
            return Task.FromResult(handler?.Invoke(clip, sourceTrackLabel));
        }
    }

    private sealed class ThrowingVocalSeparator(Exception toThrow) : IBgmVocalSeparator
    {
        public Task<(float[] InstrumentalPcm, AudioSeparationResult Metadata)> SeparateVocalsAsync(
            ReadOnlyMemory<float> interleavedPcm,
            int sampleRate,
            int channels,
            OcrDevicePreference devicePreference,
            CancellationToken ct = default) => Task.FromException<(float[], AudioSeparationResult)>(toThrow);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
