namespace PingPlotter.Services;
public interface IConcurrencyService
{
    int MaxConcurrency { get; }
    Task AcquireAsync(CancellationToken token);
    void Release();
}