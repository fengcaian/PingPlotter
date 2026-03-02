namespace PingPlotter.Services;
public interface IChartService
{
    void Initialize(object? hostControl); // hostControl 由平台传入（ScottPlot.WpfPlot）
    void AddPoint(string targetId, double utcMillis, double? rttMs);
    void Clear();
}