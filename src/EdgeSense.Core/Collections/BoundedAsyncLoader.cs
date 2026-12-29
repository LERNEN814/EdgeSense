namespace EdgeSense.Core.Collections;

/// <summary>
/// Concurrency-bounded async resource loader backed by <see cref="BoundedLruCache{TKey, TValue}"/>.
/// Limits parallel background decodes so large lists cannot saturate the ThreadPool or thrash the LRU cache.
/// </summary>
public sealed class BoundedAsyncLoader<TKey, TValue> where TKey : notnull
{
    private readonly BoundedLruCache<TKey, TValue> _cache;
    private readonly SemaphoreSlim _gate;

    public BoundedAsyncLoader(
        int capacity,
        int maxConcurrency = 4,
        IEqualityComparer<TKey>? comparer = null)
    {
        if (maxConcurrency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
        }

        _cache = new BoundedLruCache<TKey, TValue>(capacity, comparer);
        _gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    }

    public bool TryGet(TKey key, out TValue value) => _cache.TryGet(key, out value);

    public async Task<TValue?> LoadAsync(TKey key, Func<TKey, CancellationToken, TValue?> loader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(loader);

        if (_cache.TryGet(key, out var cached))
        {
            return cached;
        }

        if (ct.IsCancellationRequested)
        {
            return default;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ct.IsCancellationRequested)
            {
                return default;
            }

            if (_cache.TryGet(key, out cached))
            {
                return cached;
            }

            var value = await Task.Run(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    return default;
                }

                return loader(key, ct);
            }, ct).ConfigureAwait(false);

            if (value is not null && !ct.IsCancellationRequested)
            {
                _cache.Set(key, value);
            }

            return value;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Clear() => _cache.Clear();
}
