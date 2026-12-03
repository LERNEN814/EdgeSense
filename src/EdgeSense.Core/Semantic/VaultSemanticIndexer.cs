using System.Collections.Concurrent;
using System.Threading.Channels;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Vault;

namespace EdgeSense.Core.Semantic;

public interface IEmbeddingCalculator
{
    Task<EmbeddingBatchResult> ComputeEmbeddingsAsync(
        IReadOnlyList<string> texts,
        EmbeddingDevicePreference devicePreference,
        bool isQuery = false,
        CancellationToken ct = default);
}

public sealed class AiWorkerEmbeddingCalculator : IEmbeddingCalculator
{
    private readonly AiWorkerClient _client;

    public AiWorkerEmbeddingCalculator(AiWorkerClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    public Task<EmbeddingBatchResult> ComputeEmbeddingsAsync(
        IReadOnlyList<string> texts,
        EmbeddingDevicePreference devicePreference,
        bool isQuery = false,
        CancellationToken ct = default) =>
        _client.ComputeEmbeddingsAsync(texts, devicePreference, isQuery, ct);
}

public sealed class VaultIndexProgressEventArgs : EventArgs
{
    public VaultIndexProgressEventArgs(EmbeddingIndexStats stats, string lastDeviceLabel, bool isIndexing)
    {
        Stats = stats;
        LastDeviceLabel = lastDeviceLabel;
        IsIndexing = isIndexing;
    }

    public EmbeddingIndexStats Stats { get; }
    public string LastDeviceLabel { get; }
    public bool IsIndexing { get; }
}

/// <summary>
/// Low-priority background NPU/iGPU semantic indexing queue over <see cref="Channel{T}"/>.
/// Never starts or invokes the AI worker unless semantic indexing is enabled AND model files are present.
/// </summary>
public sealed class VaultSemanticIndexer : IAsyncDisposable
{
    private const int MaxBatchSize = 8;
    private static readonly TimeSpan DisposeWaitTimeout = TimeSpan.FromSeconds(3);

    private readonly VaultService _vaultService;
    private readonly VaultTextExtractor _textExtractor;
    private readonly VaultEmbeddingStore _embeddingStore;
    private readonly EmbeddingModelManager _modelManager;
    private readonly Func<EdgeSenseConfig> _getConfig;
    private readonly IEmbeddingCalculator _embeddingCalculator;

    private readonly Channel<long> _channel = Channel.CreateUnbounded<long>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly ConcurrentDictionary<long, byte> _pendingIds = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lifecycleLock = new();

    private Task? _workerTask;
    private int _disposed;
    private int _isIndexing;
    private string _lastDeviceLabel = "尚未运行";

    public VaultSemanticIndexer(
        VaultService vaultService,
        VaultTextExtractor textExtractor,
        VaultEmbeddingStore embeddingStore,
        EmbeddingModelManager modelManager,
        Func<EdgeSenseConfig> getConfig,
        IEmbeddingCalculator embeddingCalculator)
    {
        ArgumentNullException.ThrowIfNull(vaultService);
        ArgumentNullException.ThrowIfNull(textExtractor);
        ArgumentNullException.ThrowIfNull(embeddingStore);
        ArgumentNullException.ThrowIfNull(modelManager);
        ArgumentNullException.ThrowIfNull(getConfig);
        ArgumentNullException.ThrowIfNull(embeddingCalculator);

        _vaultService = vaultService;
        _textExtractor = textExtractor;
        _embeddingStore = embeddingStore;
        _modelManager = modelManager;
        _getConfig = getConfig;
        _embeddingCalculator = embeddingCalculator;
    }

    public string LastDeviceLabel => Volatile.Read(ref _lastDeviceLabel);

    public bool IsIndexing => Volatile.Read(ref _isIndexing) != 0;

    public event EventHandler<VaultIndexProgressEventArgs>? ProgressChanged;

    public void Start()
    {
        if (IsDisposed)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (IsDisposed || (_workerTask is not null && !_workerTask.IsCompleted))
            {
                return;
            }

            _workerTask = Task.Run(() => RunWorkerLoopAsync(_cts.Token));
        }
    }

    public void EnqueueItem(long vaultItemId)
    {
        if (IsDisposed || vaultItemId <= 0 || !CanRunInference())
        {
            return;
        }

        Start();
        if (_pendingIds.TryAdd(vaultItemId, 0))
        {
            if (!_channel.Writer.TryWrite(vaultItemId))
            {
                _pendingIds.TryRemove(vaultItemId, out _);
            }
        }
    }

    public async Task EnqueueAllPendingAsync(CancellationToken ct = default)
    {
        if (IsDisposed || !CanRunInference())
        {
            return;
        }

        var pendingIds = await _embeddingStore
            .GetPendingVaultItemIdsAsync(EmbeddingModelManager.ModelId, ct)
            .ConfigureAwait(false);

        foreach (var id in pendingIds)
        {
            ct.ThrowIfCancellationRequested();
            EnqueueItem(id);
        }
    }

    public async Task RebuildAllAsync(CancellationToken ct = default)
    {
        if (IsDisposed || !CanRunInference())
        {
            return;
        }

        await _embeddingStore.ClearAllEmbeddingsAsync(ct).ConfigureAwait(false);
        var allIds = await _vaultService.GetAllIdsAsync(ct).ConfigureAwait(false);
        foreach (var id in allIds)
        {
            ct.ThrowIfCancellationRequested();
            EnqueueItem(id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Task? workerTask;
        lock (_lifecycleLock)
        {
            workerTask = _workerTask;
        }

        _channel.Writer.TryComplete();
        _cts.Cancel();

        if (workerTask is not null)
        {
            try
            {
                await workerTask.WaitAsync(DisposeWaitTimeout).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (TimeoutException)
            {
            }
        }

        _cts.Dispose();
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private bool CanRunInference()
    {
        var config = _getConfig();
        return config.SemanticIndexingEnabled && _modelManager.AreAllModelsPresent();
    }

    private async Task RunWorkerLoopAsync(CancellationToken ct)
    {
        var batchIds = new List<long>(MaxBatchSize);

        try
        {
            while (await _channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                batchIds.Clear();
                while (batchIds.Count < MaxBatchSize && _channel.Reader.TryRead(out var id))
                {
                    _pendingIds.TryRemove(id, out _);
                    batchIds.Add(id);
                }

                if (batchIds.Count == 0)
                {
                    continue;
                }

                var config = _getConfig();
                if (!config.SemanticIndexingEnabled || !_modelManager.AreAllModelsPresent())
                {
                    Volatile.Write(ref _isIndexing, 0);
                    continue;
                }

                try
                {
                    Volatile.Write(ref _isIndexing, 1);
                    await ProcessBatchAsync(batchIds, config, ct).ConfigureAwait(false);

                    var morePending = !_pendingIds.IsEmpty;
                    Volatile.Write(ref _isIndexing, morePending ? 1 : 0);

                    var stats = await _embeddingStore
                        .GetStatsAsync(EmbeddingModelManager.ModelId, ct)
                        .ConfigureAwait(false);
                    ProgressChanged?.Invoke(
                        this,
                        new VaultIndexProgressEventArgs(stats, LastDeviceLabel, morePending));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    Volatile.Write(ref _isIndexing, 0);
                    try
                    {
                        await Task.Delay(500, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            Volatile.Write(ref _isIndexing, 0);
        }
    }

    private async Task ProcessBatchAsync(
        IReadOnlyList<long> batchIds,
        EdgeSenseConfig config,
        CancellationToken ct)
    {
        var items = await _vaultService.GetByIdsAsync(batchIds, ct).ConfigureAwait(false);
        if (items.Count == 0)
        {
            return;
        }

        var itemsById = items.ToDictionary(static item => item.Id);
        var toEmbed = new List<(VaultItem Item, VaultExtractedText Extracted)>(items.Count);

        foreach (var id in batchIds)
        {
            ct.ThrowIfCancellationRequested();
            if (!itemsById.TryGetValue(id, out var item))
            {
                continue;
            }

            VaultExtractedText extracted;
            try
            {
                extracted = await _textExtractor
                    .ExtractAsync(item, EmbeddingModelManager.ModelId, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                await MarkFailedSafeAsync(item.Id, "extract-error", null, ct).ConfigureAwait(false);
                continue;
            }

            var existingHash = await _embeddingStore
                .TryGetSourceHashAsync(item.Id, EmbeddingModelManager.ModelId, ct)
                .ConfigureAwait(false);
            if (string.Equals(existingHash, extracted.SourceHash, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(extracted.NormalizedText))
            {
                await MarkFailedSafeAsync(item.Id, extracted.SourceHash, null, ct).ConfigureAwait(false);
                continue;
            }

            toEmbed.Add((item, extracted));
        }

        if (toEmbed.Count == 0)
        {
            return;
        }

        var latestConfig = _getConfig();
        if (!latestConfig.SemanticIndexingEnabled || !_modelManager.AreAllModelsPresent())
        {
            return;
        }

        EmbeddingBatchResult? result;
        try
        {
            var texts = toEmbed.Select(static pair => pair.Extracted.NormalizedText).ToList();
            result = await _embeddingCalculator
                .ComputeEmbeddingsAsync(texts, latestConfig.EmbeddingDevicePreference, isQuery: false, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsTransientFailure(ex, ct))
        {
            // Transient IPC/timeout error: leave items pending so they can be retried later.
            return;
        }
        catch
        {
            if (toEmbed.Count > 1)
            {
                await SplitAndRetryIndividuallyAsync(toEmbed, ct).ConfigureAwait(false);
                return;
            }

            await MarkFailedSafeAsync(
                toEmbed[0].Item.Id,
                toEmbed[0].Extracted.SourceHash,
                toEmbed[0].Extracted.NormalizedText,
                ct).ConfigureAwait(false);
            return;
        }

        if (result?.Vectors is null || result.Vectors.Count != toEmbed.Count)
        {
            if (toEmbed.Count > 1)
            {
                await SplitAndRetryIndividuallyAsync(toEmbed, ct).ConfigureAwait(false);
                return;
            }

            await MarkFailedSafeAsync(
                toEmbed[0].Item.Id,
                toEmbed[0].Extracted.SourceHash,
                toEmbed[0].Extracted.NormalizedText,
                ct).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(result.DeviceLabel))
        {
            Volatile.Write(ref _lastDeviceLabel, result.DeviceLabel);
        }

        for (var i = 0; i < toEmbed.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (item, extracted) = toEmbed[i];
            var vector = result.Vectors[i];
            if (vector is null || vector.Length != EmbeddingModelManager.EmbeddingDimension)
            {
                await MarkFailedSafeAsync(item.Id, extracted.SourceHash, extracted.NormalizedText, ct)
                    .ConfigureAwait(false);
                continue;
            }

            await UpsertWithFallbackAsync(item.Id, vector, extracted, ct).ConfigureAwait(false);
        }
    }

    private async Task SplitAndRetryIndividuallyAsync(
        IReadOnlyList<(VaultItem Item, VaultExtractedText Extracted)> toEmbed,
        CancellationToken ct)
    {
        foreach (var (item, extracted) in toEmbed)
        {
            ct.ThrowIfCancellationRequested();

            var latestConfig = _getConfig();
            if (!latestConfig.SemanticIndexingEnabled || !_modelManager.AreAllModelsPresent())
            {
                return;
            }

            EmbeddingBatchResult? singleResult;
            try
            {
                singleResult = await _embeddingCalculator
                    .ComputeEmbeddingsAsync(
                        new[] { extracted.NormalizedText },
                        latestConfig.EmbeddingDevicePreference,
                        isQuery: false,
                        ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsTransientFailure(ex, ct))
            {
                // Transient IPC/timeout error: leave remaining items pending.
                return;
            }
            catch
            {
                await MarkFailedSafeAsync(item.Id, extracted.SourceHash, extracted.NormalizedText, ct)
                    .ConfigureAwait(false);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(singleResult?.DeviceLabel))
            {
                Volatile.Write(ref _lastDeviceLabel, singleResult.DeviceLabel);
            }

            var vector = singleResult?.Vectors is { Count: 1 } ? singleResult.Vectors[0] : null;
            if (vector is null || vector.Length != EmbeddingModelManager.EmbeddingDimension)
            {
                await MarkFailedSafeAsync(item.Id, extracted.SourceHash, extracted.NormalizedText, ct)
                    .ConfigureAwait(false);
                continue;
            }

            await UpsertWithFallbackAsync(item.Id, vector, extracted, ct).ConfigureAwait(false);
        }
    }

    private async Task UpsertWithFallbackAsync(
        long vaultItemId,
        float[] vector,
        VaultExtractedText extracted,
        CancellationToken ct)
    {
        try
        {
            await _embeddingStore.UpsertEmbeddingAsync(
                vaultItemId,
                EmbeddingModelManager.ModelId,
                vector,
                extracted.SourceHash,
                extracted.NormalizedText,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException)
        {
            await MarkFailedSafeAsync(vaultItemId, extracted.SourceHash, extracted.NormalizedText, ct)
                .ConfigureAwait(false);
        }
    }

    private static bool IsTransientFailure(Exception ex, CancellationToken loopCt) =>
        ex is IOException or TimeoutException ||
        (ex is OperationCanceledException && !loopCt.IsCancellationRequested);

    private async Task MarkFailedSafeAsync(
        long vaultItemId,
        string sourceHash,
        string? extractedText,
        CancellationToken ct)
    {
        try
        {
            await _embeddingStore.MarkFailedAsync(
                vaultItemId,
                EmbeddingModelManager.ModelId,
                sourceHash,
                extractedText,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }
    }
}
