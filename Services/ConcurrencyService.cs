using System.Threading;

namespace PingPlotter.Services;
public sealed class ConcurrencyService : IConcurrencyService, IDisposable
{
    private readonly SemaphoreSlim _sem;
    public int MaxConcurrency { get; }

    public ConcurrencyService(int maxConcurrency = 5)
    {
        MaxConcurrency = maxConcurrency;
        _sem = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    }

    public Task AcquireAsync(CancellationToken token) => _sem.WaitAsync(token);

    public void Release() => _sem.Release();

    public void Dispose() => _sem.Dispose();
}