namespace EdgeSense.Core.Paths;

/// <summary>
/// Process-wide single-instance guard scoped by a deterministic mutex name.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private Mutex? _mutex;
    private bool _disposed;

    private SingleInstanceGuard(Mutex mutex)
    {
        _mutex = mutex;
    }

    public static SingleInstanceGuard? TryAcquire(string mutexName) =>
        TryAcquire(mutexName, static name =>
        {
            var mutex = new Mutex(initiallyOwned: true, name, out bool createdNew);
            return (mutex, createdNew);
        });

    internal static SingleInstanceGuard? TryAcquire(
        string mutexName,
        Func<string, (Mutex Mutex, bool CreatedNew)> opener)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mutexName);
        ArgumentNullException.ThrowIfNull(opener);

        try
        {
            var (mutex, createdNew) = opener(mutexName);
            if (!createdNew)
            {
                mutex.Dispose();
                return null;
            }

            return new SingleInstanceGuard(mutex);
        }
        catch (UnauthorizedAccessException)
        {
            // An elevated instance already owns the session mutex; exit cleanly as a duplicate instance.
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex is null)
        {
            return;
        }

        try
        {
            mutex.ReleaseMutex();
        }
        catch
        {
        }

        mutex.Dispose();
    }
}
