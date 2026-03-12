namespace PingPlotter.Services;
public interface IChartService
{
    void Initialize(object? hostControl);
    void AddPoint(string targetId, double utcMillis, double? lossPercent);
    void AddLatencyPoint(string targetId, double utcMillis, double latencyMs);
    void SetDisplayMode(bool showLatency);
    void Clear();
}