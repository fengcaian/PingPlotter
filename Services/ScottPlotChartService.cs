using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using ScottPlot;
using ScottPlot.WPF;

namespace PingPlotter.Services;

public sealed class ScottPlotChartService : IChartService, IDisposable
{
    private readonly Dispatcher _uiDispatcher;
    private readonly ConcurrentDictionary<string, SeriesBuffer> _series = new();
    private readonly object _renderLock = new();
    private WpfPlot? _plot;
    private DateTime _lastRender = DateTime.MinValue;
    private const int MaxPoints = 2000;
    private const int MinRenderIntervalMs = 100; // 限制绘图频率，避免 UI 被刷爆
    // 记录图表的起始时间的字段
    private DateTime _chartStartTime = DateTime.MinValue;
    private const int DefaultVisibleSeconds = 25;  // 默认显示25秒 (与 2.5s * 10Ticks 对齐)
    private int _visibleSeconds = DefaultVisibleSeconds; // 当前可见秒数（可调整为配置项）
    private DateTime _latestDataTime = DateTime.MinValue; // 记录最新数据点的时间
    // 添加刻度管理字段
    private readonly List<(double position, string label)> _timeTicks = new();
    private const int MaxVisibleTicks = 10; // 最多显示的刻度数量
    private DateTime _lastTickTime = DateTime.MinValue;

    // 采样/刻度间隔（秒），根据需求设置为 2.5
    private const double SampleIntervalSeconds = 2.5;

    private sealed class SeriesBuffer
    {
        public List<double> Xs { get; } = new();
        public List<double?> Ys { get; } = new();
    }

    public ScottPlotChartService()
    {
        // 构造时通常在 UI 线程创建，但使用 Application dispatcher 更稳健
        _uiDispatcher = Dispatcher.CurrentDispatcher;
    }

    public void Initialize(object? hostControl)
    {
        if (hostControl is not WpfPlot wp) return;
        _plot = wp;

        _uiDispatcher.Invoke(() =>
        {
            if (_plot == null) return;
            var plt = _plot.Plot;

            string chineseFontName = "Microsoft YaHei UI"; // 设置为微软雅黑，否则中文乱码
            plt.Axes.Title.Label.FontName = chineseFontName;
            plt.Axes.Bottom.Label.FontName = chineseFontName;
            plt.Axes.Left.Label.FontName = chineseFontName;
            plt.Legend.FontName = chineseFontName;

            try
            {
                plt.Clear();
                plt.Title("实时 RTT (ms)");
                plt.YLabel("RTT (ms)");
                plt.XLabel("时间");
                // 初始自动缩放
                try { plt.Axes.AutoScale(); } catch { }
                try
                {
                    // 显示图例 (替代旧版的 plt.Legend())
                    plt.Legend.IsVisible = true;
                }
                catch { }
                _plot.Refresh();
            }
            catch { /* 不抛，初始化尽量稳健 */ }
        });
    }

    public void AddPoint(string targetId, double utcMillis, double? rttMs)
    {
        if (_plot == null) return;

        // 将Unix时间戳转换为本地DateTime
        var pointTime = DateTimeOffset.FromUnixTimeMilliseconds((long)utcMillis).ToLocalTime().DateTime;

        // 更新最新数据时间
        if (pointTime > _latestDataTime)
        {
            _latestDataTime = pointTime;
        }

        // 设置或更新图表起始时间
        if (_chartStartTime == DateTime.MinValue)
        {
            _chartStartTime = pointTime;
        }

        // 计算从起始时间开始的秒数
        double xSeconds = (pointTime - _chartStartTime).TotalSeconds;

        // === 为数据点创建刻度（内部记录，可选） ===
        if (pointTime - _lastTickTime > TimeSpan.FromSeconds(0.5) || _timeTicks.Count == 0)
        {
            double tickPosition = xSeconds;
            string tickLabel = pointTime.ToString("HH:mm:ss");
            _timeTicks.Add((tickPosition, tickLabel));
            _lastTickTime = pointTime;
            if (_timeTicks.Count > MaxVisibleTicks)
            {
                _timeTicks.RemoveAt(0);
            }
        }

        var buf = _series.GetOrAdd(targetId, _ => new SeriesBuffer());

        lock (buf)
        {
            // 移除旧数据（超过保留时间的数据）
            int maxRetainSeconds = _visibleSeconds * 2;
            RemoveOldData(buf, maxRetainSeconds, _chartStartTime);

            // 添加新数据
            buf.Xs.Add(xSeconds);
            buf.Ys.Add(rttMs);

            // 限制最大点数（保持不变）
            if (buf.Xs.Count > MaxPoints)
            {
                buf.Xs.RemoveRange(0, buf.Xs.Count - MaxPoints);
                buf.Ys.RemoveRange(0, buf.Ys.Count - MaxPoints);
            }
        }

        // 限流：避免短时间内频繁重绘
        var now = DateTime.Now;
        if ((now - _lastRender).TotalMilliseconds < MinRenderIntervalMs)
            return;

        _lastRender = now;

        // 在 UI 线程异步触发重绘（BeginInvoke 避免阻塞调用线程）
        _uiDispatcher.BeginInvoke(new Action(() =>
        {
            try { UpdatePlot(); } catch { }
        }));
    }

    // 移除旧数据
    private void RemoveOldData(SeriesBuffer buf, int maxRetainSeconds, DateTime chartStartTime)
    {
        if (buf.Xs.Count == 0) return;

        // 计算保留时间点（最新时间 - 保留秒数）
        double latestX = buf.Xs.Last();
        double cutoffX = latestX - maxRetainSeconds;

        // 移除早于 cutoffX 的数据点
        int removeCount = 0;
        for (int i = 0; i < buf.Xs.Count; i++)
        {
            if (buf.Xs[i] < cutoffX)
            {
                removeCount++;
            }
            else
            {
                break; // 已找到第一个保留的点
            }
        }

        if (removeCount > 0)
        {
            buf.Xs.RemoveRange(0, removeCount);
            buf.Ys.RemoveRange(0, removeCount);
        }
    }

    private void UpdatePlot()
    {
        if (_plot == null) return;

        lock (_renderLock)
        {
            var plt = _plot.Plot;

            try
            {
                plt.Clear();

                // 绘制每个序列
                var orderedSeries = _series.OrderBy(kv => kv.Key);
                System.Diagnostics.Debug.WriteLine($"绘制的序列: {orderedSeries.ToString()}");
                foreach (var kv in orderedSeries)
                {
                    var id = kv.Key;
                    var buf = kv.Value;

                    double[] xs, ys;
                    lock (buf)
                    {
                        if (buf.Xs.Count == 0) continue;
                        xs = buf.Xs.ToArray();
                        ys = buf.Ys.Select(v => v ?? double.NaN).ToArray();
                    }

                    try
                    {
                        // 直接使用 AddScatter，设置 markerSize 让单点可见
                        var scatter = plt.Add.Scatter(xs, ys);
                        //scatter.Label = id;
                        scatter.MarkerSize = 3;
                        scatter.LineWidth = 1;
                    }
                    catch
                    {
                        // 如果 AddScatter 不可用（极少），尝试 AddSignal 或跳过
                        try
                        {
                            var addSignal = plt.GetType().GetMethods()
                                .FirstOrDefault(m => m.Name == "AddSignal" && m.GetParameters().Length >= 1);
                            if (addSignal != null)
                            {
                                // 将 ys 转为 double[]，AddSignal 可接受 y values
                                addSignal.Invoke(plt, new object[] { ys });
                            }
                        }
                        catch { }
                    }
                }


                // ========== 修正：固定间隔刻度（与数据点对齐、右对齐） ==========
                try
                {
                    System.Diagnostics.Debug.WriteLine($"=== UpdatePlot 开始 ===");

                    // 1. 确定当前可见的时间窗口
                    if (_latestDataTime == DateTime.MinValue)
                    {
                        System.Diagnostics.Debug.WriteLine("没有数据，跳过刻度设置");
                        try { plt.Axes.AutoScale(); } catch { }
                        _plot.Refresh();
                        return;
                    }

                    // 计算窗口的开始和结束时间（秒）
                    double windowEndSeconds = (_latestDataTime - _chartStartTime).TotalSeconds;
                    double windowStartSeconds = windowEndSeconds - _visibleSeconds;
                    windowStartSeconds = Math.Max(0, windowStartSeconds);

                    // 2. 设置X轴显示范围（固定窗口大小）
                    plt.Axes.SetLimitsX(windowStartSeconds, windowEndSeconds);
                    System.Diagnostics.Debug.WriteLine($"设置X轴范围: {windowStartSeconds:F2} ~ {windowEndSeconds:F2}");

                    // 3. 生成固定间隔的刻度（以最新点为右端对齐，间隔 = SampleIntervalSeconds）
                    double tickInterval = SampleIntervalSeconds;
                    // 期望刻度数（包含左右端），上限由 MaxVisibleTicks 控制
                    int desiredTicks = Math.Min(MaxVisibleTicks, (int)Math.Ceiling(_visibleSeconds / tickInterval) + 1);
                    var tickPositions = new List<double>();
                    var tickLabels = new List<string>();

                    // 将最后一个刻度对齐到 tickInterval 的倍数（靠近 windowEndSeconds）
                    double lastTick = Math.Round(windowEndSeconds / tickInterval) * tickInterval;
                    // 如果 Round 后大于 windowEndSeconds，向下调整一个间隔，确保最后刻度不超出右端
                    if (lastTick > windowEndSeconds + 1e-6) lastTick -= tickInterval;

                    double firstTick = lastTick - (desiredTicks - 1) * tickInterval;

                    // 生成刻度，并只保留窗口内的刻度
                    for (int i = 0; i < desiredTicks; i++)
                    {
                        double t = firstTick + i * tickInterval;
                        if (t < windowStartSeconds - 1e-6 || t > windowEndSeconds + 1e-6) continue;
                        tickPositions.Add(t);
                        DateTime tickTime = _chartStartTime.AddSeconds(t);
                        tickLabels.Add(tickTime.ToString("HH:mm:ss"));
                    }

                    System.Diagnostics.Debug.WriteLine($"生成刻度: {tickPositions.Count}个 (间隔{tickInterval}秒)");
                    if (tickPositions.Count > 0)
                    {
                        System.Diagnostics.Debug.WriteLine($"刻度范围: {tickPositions.First():F2} ~ {tickPositions.Last():F2}");
                        System.Diagnostics.Debug.WriteLine($"时间范围: {tickLabels.First()} ~ {tickLabels.Last()}");
                    }

                    // 4. 应用刻度
                    if (tickPositions.Count >= 1)
                    {
                        try
                        {
                            var manualTicks = new ScottPlot.TickGenerators.NumericManual(
                                tickPositions.ToArray()!,
                                tickLabels.ToArray()!
                            );
                            plt.Axes.Bottom.TickGenerator = manualTicks;
                            System.Diagnostics.Debug.WriteLine("✓ 应用固定间隔刻度（右对齐）");
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"✗ 手动刻度失败: {ex.Message}");
                            plt.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic();
                        }
                    }
                    else
                    {
                        // 窗口内没有完整刻度时，使用自动刻度
                        plt.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic();
                    }

                    // 5. 设置刻度线样式
                    plt.Axes.Bottom.MajorTickStyle.Color = Colors.Black;
                    plt.Axes.Bottom.MajorTickStyle.Width = 1;
                    plt.Axes.Bottom.MajorTickStyle.Length = 6;

                    // 6. 设置刻度标签样式
                    plt.Axes.Bottom.TickLabelStyle.FontSize = 10;
                    plt.Axes.Bottom.TickLabelStyle.Bold = false;
                    plt.Axes.Bottom.TickLabelStyle.FontName = "Microsoft YaHei";
                    plt.Axes.Bottom.TickLabelStyle.IsVisible = true;

                    // 7. 确保Y轴自动缩放
                    plt.Axes.AutoScaleY();

                    // 8. 添加网格线
                    plt.Grid.MajorLineColor = Colors.Gray.WithAlpha(0.2);
                    plt.Grid.MinorLineColor = Colors.LightGray.WithAlpha(0.1);

                    System.Diagnostics.Debug.WriteLine($"=== UpdatePlot 结束 ===");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"设置刻度失败: {ex.Message}");
                    try { plt.Axes.AutoScale(); } catch { }
                }
                // ========== 修正结束 ==========



                // 强制刷新控件
                try { _plot.Refresh(); } catch { _plot.InvalidateVisual(); }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ScottPlotChartService.UpdatePlot error: {ex.GetType().Name} {ex.Message}");
            }
        }
    }

    public void Clear()
    {
        _series.Clear();
        _chartStartTime = DateTime.MinValue;
        _timeTicks.Clear(); // 新增：清除所有刻度
        _lastTickTime = DateTime.MinValue;

        _uiDispatcher.Invoke(() =>
        {
            if (_plot == null) return;
            _plot.Plot.Clear();
            try { _plot.Plot.Axes.AutoScale(); } catch { }
            _plot.Refresh();
        });
    }

    public void Dispose()
    {
        Clear();
        _plot = null;
    }
}