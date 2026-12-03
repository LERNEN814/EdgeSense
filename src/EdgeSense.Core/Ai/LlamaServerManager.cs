using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EdgeSense.Core.Config;
using EdgeSense.Core.Paths;

namespace EdgeSense.Core.Ai;

internal interface ILlamaServerProcess : IAsyncDisposable
{
    int ProcessId { get; }
    bool HasExited { get; }
    Task KillAsync();
    string ReadStderr();
}

internal sealed record LlamaLaunchSpec(
    string ExePath,
    string ModelPath,
    string? MmprojPath,
    int ContextSize,
    LocalLlmBackend Backend,
    string? VulkanDevice,
    int Port,
    string ApiKey,
    string WorkingDirectory,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> EnvironmentVariables);

internal sealed record LlamaLaunchFingerprint(
    string ExePath,
    string ModelPath,
    string? MmprojPath,
    int ContextSize,
    LocalLlmBackend Backend);

/// <summary>
/// Represents an active request lease against the managed <c>llama-server</c> instance.
/// Disposing the lease decrements the active lease count and resets the idle watchdog deadline.
/// </summary>
public sealed class LlamaServerLease : IAsyncDisposable, IDisposable
{
    private readonly Action _onRelease;
    private int _disposed;

    internal LlamaServerLease(
        Uri baseUri,
        string apiKey,
        bool hasVisionProjector,
        string modelPath,
        Action onRelease)
    {
        BaseUri = baseUri;
        ApiKey = apiKey;
        HasVisionProjector = hasVisionProjector;
        ModelPath = modelPath;
        _onRelease = onRelease;
    }

    public Uri BaseUri { get; }
    public string ApiKey { get; }
    public bool HasVisionProjector { get; }
    public string ModelPath { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _onRelease();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Manages on-demand lifecycle, Win32 Job Object containment, health readiness, config-fingerprint restarts,
/// and idle shutdown of the local <c>llama-server.exe</c> process.
/// </summary>
public sealed partial class LlamaServerManager : IAsyncDisposable
{
    private static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan HealthPollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan HealthAttemptTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WatchdogTickInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan VulkanProbeTimeout = TimeSpan.FromSeconds(10);

    private readonly EdgeSensePaths _paths;
    private readonly LocalLlmAssetManager _assetManager;
    private readonly Func<EdgeSenseConfig> _getConfig;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<int>? _idleTimeoutSecondsOverride;
    private readonly Func<LlamaLaunchSpec, CancellationToken, ILlamaServerProcess> _processFactory;
    private readonly Func<string, CancellationToken, Task<string?>> _vulkanDeviceResolver;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _waiterSync = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _watchdogTask;

    private ILlamaServerProcess? _process;
    private LlamaLaunchFingerprint? _fingerprint;
    private Uri? _baseUri;
    private string? _apiKey;
    private string? _modelPath;
    private bool _hasVisionProjector;

    private int _activeLeases;
    private long _lastActivityTimestamp;
    private TaskCompletionSource<bool>? _leaseDrainWaiter;
    private int _disposed;

    public LlamaServerManager(
        EdgeSensePaths paths,
        LocalLlmAssetManager assetManager,
        Func<EdgeSenseConfig> getConfig)
        : this(paths, assetManager, getConfig, httpClient: null, null, null, null)
    {
    }

    public LlamaServerManager(
        EdgeSensePaths paths,
        LocalLlmAssetManager assetManager,
        Func<EdgeSenseConfig> getConfig,
        HttpClient? httpClient)
        : this(paths, assetManager, getConfig, httpClient, null, null, null)
    {
    }

    internal LlamaServerManager(
        EdgeSensePaths paths,
        LocalLlmAssetManager assetManager,
        Func<EdgeSenseConfig> getConfig,
        HttpClient? httpClient = null,
        Func<int>? idleTimeoutSecondsOverride = null,
        Func<LlamaLaunchSpec, CancellationToken, ILlamaServerProcess>? processFactory = null,
        Func<string, CancellationToken, Task<string?>>? vulkanDeviceResolver = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(assetManager);
        ArgumentNullException.ThrowIfNull(getConfig);

        _paths = paths;
        _assetManager = assetManager;
        _getConfig = getConfig;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _idleTimeoutSecondsOverride = idleTimeoutSecondsOverride;
        _processFactory = processFactory ?? DefaultProcessFactory;
        _vulkanDeviceResolver = vulkanDeviceResolver ?? DefaultResolveVulkanDeviceAsync;
        _lastActivityTimestamp = Stopwatch.GetTimestamp();
        _watchdogTask = Task.Run(() => RunIdleWatchdogAsync(_disposeCts.Token));
    }

    internal int ActiveLeaseCount => Volatile.Read(ref _activeLeases);

    /// <summary>
    /// Ensures a healthy <c>llama-server</c> matching the current config fingerprint is running and returns an active lease.
    /// </summary>
    public async Task<LlamaServerLease> AcquireLeaseAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var config = _getConfig() ?? throw new InvalidOperationException("无法读取 EdgeSense 配置。");
        var exePath = _assetManager.ResolveLlamaServerExePath();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new LocalLlmNotReadyException("未检测到本地 llama-server.exe 运行时，请前往设置下载模型与运行时。");
        }

        var modelPath = _assetManager.ResolveEffectiveModelPath(config);
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            throw new LocalLlmNotReadyException("未检测到有效的本地 .gguf 模型文件，请前往设置下载或选择模型。");
        }

        var mmprojPath = _assetManager.ResolveEffectiveMmprojPath(config);
        var contextSize = Math.Clamp(config.LocalLlmContextSize, 2048, 16384);
        var backend = Enum.IsDefined(config.LocalLlmBackend) ? config.LocalLlmBackend : LocalLlmBackend.Auto;

        var requestedFingerprint = new LlamaLaunchFingerprint(
            Path.GetFullPath(exePath),
            Path.GetFullPath(modelPath),
            string.IsNullOrWhiteSpace(mmprojPath) ? null : Path.GetFullPath(mmprojPath),
            contextSize,
            backend);

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_process is not null && !_process.HasExited && _fingerprint == requestedFingerprint)
            {
                return IssueLeaseLocked();
            }

            if (_process is not null)
            {
                if (!_process.HasExited)
                {
                    await WaitForActiveLeasesDrainAsync(ct).ConfigureAwait(false);
                }

                await StopCurrentServerLockedAsync().ConfigureAwait(false);
            }

            string? vulkanDevice = null;
            if (backend == LocalLlmBackend.Vulkan)
            {
                vulkanDevice = await _vulkanDeviceResolver(requestedFingerprint.ExePath, ct).ConfigureAwait(false);
            }

            _paths.EnsureCreated();
            var port = AllocateLoopbackPort();
            var apiKey = GenerateEphemeralApiKey();
            var workingDir = Path.GetDirectoryName(requestedFingerprint.ExePath) ?? _paths.LlamaRuntimeDir;

            var arguments = BuildLaunchArguments(
                requestedFingerprint.ModelPath,
                requestedFingerprint.MmprojPath,
                requestedFingerprint.ContextSize,
                requestedFingerprint.Backend,
                port,
                apiKey,
                vulkanDevice);

            var envVars = BuildChildEnvironment(_paths.CacheDir);
            var spec = new LlamaLaunchSpec(
                requestedFingerprint.ExePath,
                requestedFingerprint.ModelPath,
                requestedFingerprint.MmprojPath,
                requestedFingerprint.ContextSize,
                requestedFingerprint.Backend,
                vulkanDevice,
                port,
                apiKey,
                workingDir,
                arguments,
                envVars);

            var baseUri = new Uri($"http://127.0.0.1:{port}", UriKind.Absolute);
            var spawned = _processFactory(spec, ct);

            try
            {
                await WaitForHealthReadyAsync(spawned, baseUri, apiKey, DefaultStartupTimeout, ct)
                    .ConfigureAwait(false);
            }
            catch
            {
                await SafeTerminateProcessAsync(spawned).ConfigureAwait(false);
                throw;
            }

            _process = spawned;
            _fingerprint = requestedFingerprint;
            _baseUri = baseUri;
            _apiKey = apiKey;
            _modelPath = requestedFingerprint.ModelPath;
            _hasVisionProjector = requestedFingerprint.MmprojPath is not null;

            return IssueLeaseLocked();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// Stops the currently running <c>llama-server</c> instance if one is active.
    /// </summary>
    public async Task StopIfRunningAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopCurrentServerLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
        CancelDrainWaiter();

        try
        {
            await _watchdogTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        catch
        {
            // Best-effort watchdog join.
        }

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCurrentServerLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }

        _lifecycleLock.Dispose();
        _disposeCts.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    internal static IReadOnlyList<string> BuildLaunchArguments(
        string modelPath,
        string? mmprojPath,
        int contextSize,
        LocalLlmBackend backend,
        int port,
        string apiKey,
        string? vulkanDevice = null)
    {
        var clampedContext = Math.Clamp(contextSize, 2048, 16384);
        var args = new List<string>
        {
            "-m", modelPath
        };

        if (!string.IsNullOrWhiteSpace(mmprojPath))
        {
            args.Add("--mmproj");
            args.Add(mmprojPath);
        }

        args.AddRange([
            "--load-mode", "none",
            "-c", clampedContext.ToString(CultureInfo.InvariantCulture),
            "-np", "1",
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--api-key", apiKey,
            "--reasoning-budget", "0"
        ]);

        switch (backend)
        {
            case LocalLlmBackend.Cpu:
                args.AddRange(["-ngl", "0"]);
                break;

            case LocalLlmBackend.Vulkan:
                args.AddRange(["-ngl", "999", "-fa", "on", "-ctk", "q8_0", "-ctv", "q8_0"]);
                if (!string.IsNullOrWhiteSpace(vulkanDevice))
                {
                    args.AddRange(["--device", vulkanDevice.Trim()]);
                }

                break;

            case LocalLlmBackend.Auto:
            case LocalLlmBackend.Cuda:
            default:
                args.AddRange(["-ngl", "999", "-fa", "on", "-ctk", "q8_0", "-ctv", "q8_0"]);
                break;
        }

        return args;
    }

    internal static string? ParsePreferredVulkanDevice(string? listDevicesOutput)
    {
        if (string.IsNullOrWhiteSpace(listDevicesOutput))
        {
            return null;
        }

        foreach (Match match in VulkanDeviceLineRegex().Matches(listDevicesOutput))
        {
            var deviceId = match.Groups[1].Value.Trim();
            var description = match.Groups[2].Value;
            if (description.Contains("nvidia", StringComparison.OrdinalIgnoreCase))
            {
                return deviceId;
            }
        }

        return null;
    }

    private static Dictionary<string, string> BuildChildEnvironment(string cacheDir) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["TEMP"] = cacheDir,
        ["TMP"] = cacheDir,
        ["CUDA_CACHE_PATH"] = cacheDir,
        ["XDG_CACHE_HOME"] = cacheDir
    };

    private static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string GenerateEphemeralApiKey() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    private LlamaServerLease IssueLeaseLocked()
    {
        Volatile.Write(ref _lastActivityTimestamp, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _activeLeases);
        return new LlamaServerLease(
            _baseUri!,
            _apiKey!,
            _hasVisionProjector,
            _modelPath!,
            ReleaseLease);
    }

    private void ReleaseLease()
    {
        Volatile.Write(ref _lastActivityTimestamp, Stopwatch.GetTimestamp());
        var remaining = Interlocked.Decrement(ref _activeLeases);
        if (remaining <= 0)
        {
            if (remaining < 0)
            {
                Interlocked.Exchange(ref _activeLeases, 0);
            }

            TaskCompletionSource<bool>? waiter;
            lock (_waiterSync)
            {
                waiter = _leaseDrainWaiter;
                _leaseDrainWaiter = null;
            }

            waiter?.TrySetResult(true);
        }
    }

    private void CancelDrainWaiter()
    {
        TaskCompletionSource<bool>? waiter;
        lock (_waiterSync)
        {
            waiter = _leaseDrainWaiter;
            _leaseDrainWaiter = null;
        }

        waiter?.TrySetCanceled();
    }

    private async Task WaitForActiveLeasesDrainAsync(CancellationToken ct)
    {
        while (Volatile.Read(ref _activeLeases) > 0)
        {
            TaskCompletionSource<bool> waiter;
            lock (_waiterSync)
            {
                if (Volatile.Read(ref _activeLeases) <= 0)
                {
                    break;
                }

                waiter = _leaseDrainWaiter ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            await waiter.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
    }

    private async Task WaitForHealthReadyAsync(
        ILlamaServerProcess process,
        Uri baseUri,
        string apiKey,
        TimeSpan startupTimeout,
        CancellationToken ct)
    {
        var healthUri = new Uri(baseUri, "/health");
        var deadline = Stopwatch.GetTimestamp() + (long)(startupTimeout.TotalSeconds * Stopwatch.Frequency);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (process.HasExited)
            {
                var stderr = OpenAiCompatibleClient.RedactSecrets(process.ReadStderr(), apiKey);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(stderr)
                        ? "llama-server 启动失败并提前退出。"
                        : $"llama-server 启动失败并提前退出: {stderr}");
            }

            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(HealthAttemptTimeout);

                using var req = new HttpRequestMessage(HttpMethod.Get, healthUri);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

                using var resp = await _httpClient.SendAsync(req, attemptCts.Token).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.OK)
                {
                    var body = await resp.Content.ReadAsStringAsync(attemptCts.Token).ConfigureAwait(false);
                    if (IsHealthBodyReady(body))
                    {
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Server socket may not be listening yet; keep polling until deadline or process exit.
            }

            if (process.HasExited)
            {
                var stderr = OpenAiCompatibleClient.RedactSecrets(process.ReadStderr(), apiKey);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(stderr)
                        ? "llama-server 启动失败并提前退出。"
                        : $"llama-server 启动失败并提前退出: {stderr}");
            }

            if (Stopwatch.GetTimestamp() >= deadline)
            {
                var stderr = OpenAiCompatibleClient.RedactSecrets(process.ReadStderr(), apiKey);
                var suffix = string.IsNullOrWhiteSpace(stderr) ? string.Empty : $" stderr: {stderr}";
                throw new InvalidOperationException(
                    $"llama-server 在 {(int)startupTimeout.TotalSeconds}s 内未就绪。{suffix}");
            }

            await Task.Delay(HealthPollInterval, ct).ConfigureAwait(false);
        }
    }

    private static bool IsHealthBodyReady(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return true;
        }

        var trimmed = body.Trim();
        if (string.Equals(trimmed, "ok", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("status", out var statusProp) &&
                statusProp.ValueKind == JsonValueKind.String)
            {
                return string.Equals(statusProp.GetString(), "ok", StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task RunIdleWatchdogAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(WatchdogTickInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (_process is null || Volatile.Read(ref _activeLeases) > 0)
                {
                    continue;
                }

                var timeoutSeconds = ResolveIdleTimeoutSeconds();
                if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastActivityTimestamp)) < TimeSpan.FromSeconds(timeoutSeconds))
                {
                    continue;
                }

                await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_process is not null &&
                        Volatile.Read(ref _activeLeases) == 0 &&
                        Stopwatch.GetElapsedTime(Volatile.Read(ref _lastActivityTimestamp)) >= TimeSpan.FromSeconds(timeoutSeconds))
                    {
                        await StopCurrentServerLockedAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    _lifecycleLock.Release();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal disposal.
        }
    }

    private int ResolveIdleTimeoutSeconds()
    {
        if (_idleTimeoutSecondsOverride is not null)
        {
            return Math.Max(1, _idleTimeoutSecondsOverride());
        }

        var cfg = _getConfig();
        return cfg is null ? 90 : Math.Clamp(cfg.AiWorkerIdleTimeoutSeconds, 15, 3600);
    }

    private async Task StopCurrentServerLockedAsync()
    {
        var proc = _process;
        _process = null;
        _fingerprint = null;
        _baseUri = null;
        _apiKey = null;
        _modelPath = null;
        _hasVisionProjector = false;

        if (proc is not null)
        {
            await SafeTerminateProcessAsync(proc).ConfigureAwait(false);
        }
    }

    private static async Task SafeTerminateProcessAsync(ILlamaServerProcess process)
    {
        try
        {
            await process.KillAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best-effort termination.
        }
        finally
        {
            try
            {
                await process.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort disposal.
            }
        }
    }

    private async Task<string?> DefaultResolveVulkanDeviceAsync(string exePath, CancellationToken ct)
    {
        _paths.EnsureCreated();

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? _paths.LlamaRuntimeDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("--list-devices");
        foreach (var kv in BuildChildEnvironment(_paths.CacheDir))
        {
            psi.Environment[kv.Key] = kv.Value;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(VulkanProbeTimeout);

        using var job = new Win32JobObject();
        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            return null;
        }

        job.AssignProcess(process);

        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var output = $"{await stdoutTask.ConfigureAwait(false)}\n{await stderrTask.ConfigureAwait(false)}";
            return ParsePreferredVulkanDevice(output);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
    }

    private static ILlamaServerProcess DefaultProcessFactory(LlamaLaunchSpec spec, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo
        {
            FileName = spec.ExePath,
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var arg in spec.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        foreach (var kv in spec.EnvironmentVariables)
        {
            psi.Environment[kv.Key] = kv.Value;
        }

        return RealLlamaServerProcess.Start(psi);
    }

    [GeneratedRegex(@"\b(Vulkan\d+)\s*:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex VulkanDeviceLineRegex();

    private sealed class RealLlamaServerProcess : ILlamaServerProcess
    {
        private const int MaxStderrLines = 200;
        private const int MaxStderrChars = 16_384;

        private readonly Process _process;
        private readonly Win32JobObject _jobObject;
        private readonly object _stderrLock = new();
        private readonly Queue<string> _stderrLines = new();
        private int _stderrChars;
        private int _disposed;

        private RealLlamaServerProcess(Process process, Win32JobObject jobObject)
        {
            _process = process;
            _jobObject = jobObject;
        }

        public int ProcessId => _process.Id;

        public bool HasExited
        {
            get
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return true;
                }

                try
                {
                    return _process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            }
        }

        public static RealLlamaServerProcess Start(ProcessStartInfo psi)
        {
            var job = new Win32JobObject();
            var process = new Process { StartInfo = psi };

            try
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException($"无法启动 llama-server 进程: '{psi.FileName}'。");
                }

                job.AssignProcess(process);
                var wrapper = new RealLlamaServerProcess(process, job);
                process.OutputDataReceived += static (_, _) => { /* Drain stdout to prevent pipe deadlock. */ };
                process.ErrorDataReceived += wrapper.OnStderrDataReceived;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                return wrapper;
            }
            catch
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Best-effort cleanup.
                }

                job.Dispose();
                process.Dispose();
                throw;
            }
        }

        public async Task KillAsync()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _jobObject.Dispose();

            try
            {
                if (!HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }

                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort process termination.
            }
        }

        public string ReadStderr()
        {
            lock (_stderrLock)
            {
                return _stderrLines.Count == 0 ? string.Empty : string.Join(Environment.NewLine, _stderrLines);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _jobObject.Dispose();

                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
            finally
            {
                _process.Dispose();
            }
        }

        private void OnStderrDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is null)
            {
                return;
            }

            lock (_stderrLock)
            {
                _stderrLines.Enqueue(e.Data);
                _stderrChars += e.Data.Length;
                while (_stderrLines.Count > MaxStderrLines || _stderrChars > MaxStderrChars)
                {
                    var removed = _stderrLines.Dequeue();
                    _stderrChars -= removed.Length;
                }
            }
        }
    }
}
