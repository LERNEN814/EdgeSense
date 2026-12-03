using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using EdgeSense.Core.Audio;
using NAudio.Wave;

namespace EdgeSense.Shell.Audio;

/// <summary>
/// Captures default multimedia render endpoint audio via WASAPI loopback
/// into an interleaved stereo float32 <see cref="BgmAudioClip"/> with early-stop support.
/// </summary>
public sealed class WasapiLoopbackRecorder
{
    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly TimeSpan UiTickInterval = TimeSpan.FromMilliseconds(55);

    private readonly object _syncLock = new();
    private CancellationTokenSource? _earlyStopCts;
    private int _isCapturing;

    public async Task<BgmAudioClip> CaptureAsync(
        TimeSpan maxDuration,
        Action<double, float>? onLevel,
        CancellationToken ct)
    {
        if (maxDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDuration), "Capture duration must be positive.");
        }

        if (Interlocked.CompareExchange(ref _isCapturing, 1, 0) != 0)
        {
            throw new InvalidOperationException("系统音频内录正在进行中。");
        }

        var earlyStopCts = new CancellationTokenSource();
        lock (_syncLock)
        {
            _earlyStopCts = earlyStopCts;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, earlyStopCts.Token);

        WasapiLoopbackCapture? capture = null;
        var sampleLock = new object();
        var stereoSamples = new List<float>();
        var stoppedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? recordingError = null;
        float latestRmsNormalized = 0f;
        long lastAudioTick = 0;
        bool recordingStarted = false;

        int sampleRate = 48000;
        int sourceChannels = 2;
        AudioSampleEncoding sampleEncoding = AudioSampleEncoding.Float32;

        EventHandler<WaveInEventArgs>? dataHandler = null;
        EventHandler<StoppedEventArgs>? stoppedHandler = null;

        try
        {
            try
            {
                capture = new WasapiLoopbackCapture();
            }
            catch (COMException ex)
            {
                throw new InvalidOperationException(
                    $"未检测到可用的系统音频输出设备，无法进行内录识曲 (0x{ex.HResult:X8})。",
                    ex);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
            {
                throw new InvalidOperationException($"无法访问系统音频输出设备：{ex.Message}", ex);
            }

            var format = capture.WaveFormat;
            sampleRate = format.SampleRate > 0 ? format.SampleRate : 48000;
            sourceChannels = Math.Max(1, format.Channels);
            sampleEncoding = ResolveSampleEncoding(format);

            long maxStereoSamples = (long)Math.Ceiling(maxDuration.TotalSeconds * sampleRate) * 2L;
            var startTimestamp = Stopwatch.GetTimestamp();

            dataHandler = (_, args) =>
            {
                if (args.BytesRecorded <= 0)
                {
                    return;
                }

                float[] converted = ConvertBufferToInterleavedStereo(
                    args.Buffer.AsSpan(0, args.BytesRecorded),
                    sourceChannels,
                    sampleEncoding);

                if (converted.Length == 0)
                {
                    return;
                }

                float chunkRmsNorm = ComputeNormalizedLevel(converted);
                Volatile.Write(ref latestRmsNormalized, chunkRmsNorm);
                Volatile.Write(ref lastAudioTick, Stopwatch.GetTimestamp());

                bool reachedLimit;
                lock (sampleLock)
                {
                    long remaining = maxStereoSamples - stereoSamples.Count;
                    if (remaining > 0)
                    {
                        if (converted.Length <= remaining)
                        {
                            stereoSamples.AddRange(converted);
                        }
                        else
                        {
                            stereoSamples.AddRange(converted.AsSpan(0, (int)remaining));
                        }
                    }

                    reachedLimit = stereoSamples.Count >= maxStereoSamples;
                }

                if (reachedLimit)
                {
                    RequestCancelSafe(earlyStopCts);
                }
            };

            stoppedHandler = (_, args) =>
            {
                if (args.Exception is not null)
                {
                    Volatile.Write(ref recordingError, args.Exception);
                }

                stoppedTcs.TrySetResult();
            };

            capture.DataAvailable += dataHandler;
            capture.RecordingStopped += stoppedHandler;

            try
            {
                capture.StartRecording();
                recordingStarted = true;
            }
            catch (COMException ex)
            {
                throw new InvalidOperationException(
                    $"启动系统音频内录失败，请确认音频输出设备正常工作 (0x{ex.HResult:X8})。",
                    ex);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
            {
                throw new InvalidOperationException($"启动系统音频内录失败：{ex.Message}", ex);
            }

            onLevel?.Invoke(0.0, 0f);

            using var timer = new PeriodicTimer(UiTickInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(linkedCts.Token).ConfigureAwait(false))
                {
                    var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
                    if (stoppedTcs.Task.IsCompleted)
                    {
                        break;
                    }

                    long audioTick = Volatile.Read(ref lastAudioTick);
                    float level = audioTick != 0 && Stopwatch.GetElapsedTime(audioTick).TotalMilliseconds < 180.0
                        ? Volatile.Read(ref latestRmsNormalized)
                        : 0f;

                    onLevel?.Invoke(Math.Min(elapsed.TotalSeconds, maxDuration.TotalSeconds), level);

                    if (elapsed >= maxDuration)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && earlyStopCts.IsCancellationRequested)
            {
                // Completed cleanly via StopEarly() or reached sample cap.
            }

            ct.ThrowIfCancellationRequested();

            if (recordingStarted)
            {
                try
                {
                    capture.StopRecording();
                    await stoppedTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(350), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Best-effort flush on stop.
                }
            }

            var capturedErr = Volatile.Read(ref recordingError);
            if (capturedErr is not null && !ct.IsCancellationRequested)
            {
                if (capturedErr is COMException comEx)
                {
                    throw new InvalidOperationException(
                        $"系统音频内录中断，音频设备可能已切换或断开 (0x{comEx.HResult:X8})。",
                        comEx);
                }

                throw new InvalidOperationException($"系统音频内录中断：{capturedErr.Message}", capturedErr);
            }

            float[] finalSamples;
            lock (sampleLock)
            {
                finalSamples = stereoSamples.Count > 0
                    ? stereoSamples.ToArray()
                    : new float[Math.Max(2, (sampleRate / 10) * 2)];
            }

            return new BgmAudioClip(finalSamples, sampleRate, Channels: 2);
        }
        finally
        {
            if (capture is not null)
            {
                if (recordingStarted)
                {
                    try
                    {
                        capture.StopRecording();
                    }
                    catch
                    {
                        // Ignore cleanup stop failures.
                    }
                }

                if (dataHandler is not null)
                {
                    capture.DataAvailable -= dataHandler;
                }

                if (stoppedHandler is not null)
                {
                    capture.RecordingStopped -= stoppedHandler;
                }

                capture.Dispose();
            }

            lock (_syncLock)
            {
                if (ReferenceEquals(_earlyStopCts, earlyStopCts))
                {
                    _earlyStopCts = null;
                }
            }

            earlyStopCts.Dispose();
            Interlocked.Exchange(ref _isCapturing, 0);
        }
    }

    public void StopEarly()
    {
        CancellationTokenSource? cts;
        lock (_syncLock)
        {
            cts = _earlyStopCts;
        }

        RequestCancelSafe(cts);
    }

    private static void RequestCancelSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Capture already completed.
        }
    }

    private static AudioSampleEncoding ResolveSampleEncoding(WaveFormat format)
    {
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (format is WaveFormatExtensible extFloat && extFloat.SubFormat == IeeeFloatSubFormat);
        if (isFloat)
        {
            return format.BitsPerSample switch
            {
                32 => AudioSampleEncoding.Float32,
                64 => AudioSampleEncoding.Float64,
                _ => throw new NotSupportedException($"不支持的浮点音频位深：{format.BitsPerSample}-bit。")
            };
        }

        bool isPcm = format.Encoding == WaveFormatEncoding.Pcm ||
                     (format is WaveFormatExtensible extPcm && extPcm.SubFormat == PcmSubFormat);
        if (isPcm)
        {
            return format.BitsPerSample switch
            {
                16 => AudioSampleEncoding.Pcm16,
                24 => AudioSampleEncoding.Pcm24,
                32 => AudioSampleEncoding.Pcm32,
                _ => throw new NotSupportedException($"不支持的 PCM 音频位深：{format.BitsPerSample}-bit。")
            };
        }

        throw new NotSupportedException($"不支持的 WASAPI 音频编码格式：{format.Encoding} ({format.BitsPerSample}-bit)。");
    }

    private static float[] ConvertBufferToInterleavedStereo(
        ReadOnlySpan<byte> buffer,
        int sourceChannels,
        AudioSampleEncoding encoding)
    {
        int bytesPerSample = encoding switch
        {
            AudioSampleEncoding.Pcm16 => 2,
            AudioSampleEncoding.Pcm24 => 3,
            AudioSampleEncoding.Pcm32 => 4,
            AudioSampleEncoding.Float32 => 4,
            AudioSampleEncoding.Float64 => 8,
            _ => 4
        };

        int bytesPerFrame = bytesPerSample * sourceChannels;
        if (bytesPerFrame <= 0 || buffer.Length < bytesPerFrame)
        {
            return [];
        }

        int frameCount = buffer.Length / bytesPerFrame;
        var stereo = new float[frameCount * 2];

        for (int f = 0; f < frameCount; f++)
        {
            int frameOffset = f * bytesPerFrame;
            float left;
            float right;

            if (sourceChannels == 1)
            {
                float mono = ReadSample(buffer, frameOffset, encoding);
                left = mono;
                right = mono;
            }
            else if (sourceChannels == 2)
            {
                left = ReadSample(buffer, frameOffset, encoding);
                right = ReadSample(buffer, frameOffset + bytesPerSample, encoding);
            }
            else
            {
                left = ReadSample(buffer, frameOffset, encoding);
                right = ReadSample(buffer, frameOffset + bytesPerSample, encoding);

                if (sourceChannels == 4)
                {
                    left = 0.5f * (left + ReadSample(buffer, frameOffset + 2 * bytesPerSample, encoding));
                    right = 0.5f * (right + ReadSample(buffer, frameOffset + 3 * bytesPerSample, encoding));
                }
                else
                {
                    float center = ReadSample(buffer, frameOffset + 2 * bytesPerSample, encoding);
                    left += 0.707f * center;
                    right += 0.707f * center;

                    if (sourceChannels >= 6)
                    {
                        left += 0.5f * ReadSample(buffer, frameOffset + 4 * bytesPerSample, encoding);
                        right += 0.5f * ReadSample(buffer, frameOffset + 5 * bytesPerSample, encoding);
                    }

                    if (sourceChannels >= 8)
                    {
                        left += 0.5f * ReadSample(buffer, frameOffset + 6 * bytesPerSample, encoding);
                        right += 0.5f * ReadSample(buffer, frameOffset + 7 * bytesPerSample, encoding);
                    }
                }
            }

            stereo[f * 2] = Math.Clamp(left, -1.0f, 1.0f);
            stereo[f * 2 + 1] = Math.Clamp(right, -1.0f, 1.0f);
        }

        return stereo;
    }

    private static float ReadSample(ReadOnlySpan<byte> buffer, int offset, AudioSampleEncoding encoding)
    {
        switch (encoding)
        {
            case AudioSampleEncoding.Float32:
            {
                float val = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(offset, 4)));
                return float.IsFinite(val) ? val : 0f;
            }
            case AudioSampleEncoding.Float64:
            {
                double val = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(offset, 8)));
                return double.IsFinite(val) ? (float)val : 0f;
            }
            case AudioSampleEncoding.Pcm16:
                return BinaryPrimitives.ReadInt16LittleEndian(buffer.Slice(offset, 2)) / 32768.0f;
            case AudioSampleEncoding.Pcm24:
            {
                int b0 = buffer[offset];
                int b1 = buffer[offset + 1];
                int b2 = (sbyte)buffer[offset + 2];
                int raw = b0 | (b1 << 8) | (b2 << 16);
                return raw / 8388608.0f;
            }
            case AudioSampleEncoding.Pcm32:
                return (float)(BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(offset, 4)) / 2147483648.0);
            default:
                return 0f;
        }
    }

    private static float ComputeNormalizedLevel(ReadOnlySpan<float> stereoSamples)
    {
        if (stereoSamples.IsEmpty)
        {
            return 0f;
        }

        double sumSq = 0.0;
        for (int i = 0; i < stereoSamples.Length; i++)
        {
            double s = stereoSamples[i];
            sumSq += s * s;
        }

        double rms = Math.Sqrt(sumSq / stereoSamples.Length);
        if (rms <= 1e-6)
        {
            return 0f;
        }

        double dbfs = 20.0 * Math.Log10(rms);
        return (float)Math.Clamp((dbfs + 60.0) / 54.0, 0.0, 1.0);
    }

    private enum AudioSampleEncoding
    {
        Float32,
        Float64,
        Pcm16,
        Pcm24,
        Pcm32
    }
}
