//using System;
//using System.Collections.Concurrent;
//using System.Collections.Generic;
//using System.Linq;
//using System.Windows.Threading;
//using ScottPlot;
//using ScottPlot.WPF;

//namespace PingPlotter.Services;

//public sealed class ScottPlotChartService1 : IChartService, IDisposable
//{
//    private readonly Dispatcher _uiDispatcher;
//    private readonly ConcurrentDictionary<string, PlotSeriesData> _seriesData = new();
//    private readonly ConcurrentDictionary<string, object> _scatterPlots = new(); // 使用 object 类型存储
//    private readonly object _plotLock = new();
//    private WpfPlot? _plot;

//    // 配置参数
//    private const int MaxPointsPerSeries = 2000;
//    private const double MinUpdateIntervalMs = 100; // 最小更新间隔（毫秒）
//    private DateTime _lastPlotUpdate = DateTime.MinValue;

//    // 预定义颜色序列（使用 ScottPlot 的 Colors）
//    private static readonly Color[] _seriesColors =
//    [
//        Colors.Blue,
//        Colors.Red,
//        Colors.Green,
//        Colors.Orange,
//        Colors.Purple,
//        Colors.Brown,
//        Colors.Magenta,
//        Colors.Cyan,
//        Colors.DarkBlue,
//        Colors.DarkRed
//    ];
//    private int _colorIndex = 0;

//    private class PlotSeriesData
//    {
//        public string TargetId { get; }
//        public List<double> Times { get; } = [];
//        public List<double?> Values { get; } = [];
//        public long BaseUtc { get; set; }
//        public Color Color { get; set; }

//        public PlotSeriesData(string targetId, Color color)
//        {
//            TargetId = targetId;
//            Color = color;
//        }
//    }

//    public ScottPlotChartService1()
//    {
//        _uiDispatcher = Dispatcher.CurrentDispatcher;
//    }

//    public void Initialize(object? hostControl)
//    {
//        if (hostControl is not WpfPlot wp)
//            return;

//        _plot = wp;

//        _uiDispatcher.Invoke(() =>
//        {
//            if (_plot == null) return;

//            var plot = _plot.Plot;

//            // 设置标题和标签
//            plot.Title("实时 RTT (ms)");
//            plot.YLabel("RTT (ms)");
//            plot.XLabel("时间 (s)");

//            // 设置图例
//            plot.Legend.IsVisible = true;
//            plot.Legend.Alignment = Alignment.UpperLeft; // 新方法设置位置
//            plot.Legend.FontSize = 10;

//            // 设置网格
//            plot.Grid.MajorLineColor = Colors.Gray.WithAlpha(0.3);
//            plot.Grid.MinorLineColor = Colors.LightGray.WithAlpha(0.1);
//            // 设置主网格线样式 (Solid 实线)
//            plot.Grid.MajorLineColor = Colors.Black.WithAlpha(0.3); // 黑色，30%透明度
//            plot.Grid.MajorLineWidth = 1;

//            // 设置坐标轴
//            plot.Axes.AutoScale();
//            plot.Axes.Bottom.Label.Text = "时间 (s)";
//            plot.Axes.Left.Label.Text = "RTT (ms)";

//            // 设置图表边距
//            plot.Layout.Frameless();
//            // 单独设置每个坐标轴的边界（留白）
//            plot.Axes.Left.MinimumSize = 80;  // 替代 left: 80
//            plot.Axes.Right.MinimumSize = 20; // 替代 right: 20
//            plot.Axes.Bottom.MinimumSize = 40; // 替代 bottom: 40
//            plot.Axes.Top.MinimumSize = 40;   // 替代 top: 40

//            // 初始刷新
//            _plot.Refresh();
//        });
//    }

//    public void AddPoint(string targetId, double utcMillis, double? rttMs)
//    {
//        if (_plot == null) return;

//        // 获取或创建序列数据（带颜色分配）
//        var series = _seriesData.GetOrAdd(targetId, key =>
//        {
//            var color = _seriesColors[_colorIndex % _seriesColors.Length];
//            _colorIndex++;
//            return new PlotSeriesData(key, color);
//        });

//        // 设置基准时间（第一次到达的时间）
//        if (series.Times.Count == 0)
//        {
//            series.BaseUtc = (long)utcMillis;
//        }

//        // 计算相对于基准的时间（秒）
//        var timeInSeconds = (utcMillis - series.BaseUtc) / 1000.0;

//        // 添加数据点
//        lock (series)
//        {
//            series.Times.Add(timeInSeconds);
//            series.Values.Add(rttMs);

//            // 滚动窗口：移除最旧的数据
//            if (series.Times.Count > MaxPointsPerSeries)
//            {
//                series.Times.RemoveAt(0);
//                series.Values.RemoveAt(0);
//            }
//        }

//        // 限制更新频率（使用时间间隔判断）
//        var now = DateTime.Now;
//        if ((now - _lastPlotUpdate).TotalMilliseconds < MinUpdateIntervalMs)
//        {
//            return; // 跳过太快更新
//        }

//        _lastPlotUpdate = now;

//        // 使用 BeginInvoke 避免阻塞调用线程
//        _uiDispatcher.BeginInvoke(() => UpdatePlot());
//    }

//    private void UpdatePlot()
//    {
//        if (_plot == null) return;

//        try
//        {
//            lock (_plotLock)
//            {
//                var plot = _plot.Plot;
//                bool hasChanges = false;

//                // 更新或创建散点图
//                foreach (var (targetId, series) in _seriesData)
//                {
//                    double[] xs, ys;
//                    lock (series)
//                    {
//                        if (series.Times.Count == 0) continue;

//                        xs = series.Times.ToArray();
//                        ys = new double[series.Values.Count];

//                        // 使用 Span 优化数组填充
//                        for (int i = 0; i < ys.Length; i++)
//                        {
//                            ys[i] = series.Values[i] ?? double.NaN;
//                        }
//                    }

//                    if (_scatterPlots.TryGetValue(targetId, out var plotObject))
//                    {
//                        // 使用动态类型或反射来更新现有绘图数据
//                        // 在 ScottPlot 5.x 中，散点图对象具有 Data 属性
//                        try
//                        {
//                            var scatterType = plotObject.GetType();
//                            var dataProp = scatterType.GetProperty("Data");
//                            if (dataProp != null)
//                            {
//                                var data = dataProp.GetValue(plotObject);
//                                if (data != null)
//                                {
//                                    var xsProp = data.GetType().GetProperty("Xs");
//                                    var ysProp = data.GetType().GetProperty("Ys");
//                                    if (xsProp != null && ysProp != null)
//                                    {
//                                        xsProp.SetValue(data, xs);
//                                        ysProp.SetValue(data, ys);
//                                        hasChanges = true;
//                                    }
//                                }
//                            }
//                        }
//                        catch (Exception ex)
//                        {
//                            System.Diagnostics.Debug.WriteLine($"Failed to update plot data: {ex.Message}");
//                            // 如果更新失败，重新创建绘图
//                            _scatterPlots.TryRemove(targetId, out _);
//                            CreateNewScatterPlot(plot, targetId, series, xs, ys);
//                            hasChanges = true;
//                        }
//                    }
//                    else
//                    {
//                        // 创建新的散点图
//                        CreateNewScatterPlot(plot, targetId, series, xs, ys);
//                        hasChanges = true;
//                    }
//                }

//                // 移除已删除序列的绘图
//                var removedTargets = _scatterPlots.Keys
//                    .Where(k => !_seriesData.ContainsKey(k))
//                    .ToList();

//                foreach (var targetId in removedTargets)
//                {
//                    try
//                    {
//                        var plotToRemove = _scatterPlots[targetId];
//                        // 使用反射调用 Remove 方法
//                        var removeMethod = plot.GetType().GetMethod("Remove");
//                        if (removeMethod != null)
//                        {
//                            removeMethod.Invoke(plot, [plotToRemove]);
//                        }
//                        _scatterPlots.TryRemove(targetId, out _);
//                        hasChanges = true;
//                    }
//                    catch (Exception ex)
//                    {
//                        System.Diagnostics.Debug.WriteLine($"Failed to remove plot: {ex.Message}");
//                    }
//                }

//                // 只有在有变化时才更新
//                if (hasChanges && plot.GetPlottables().Any())
//                {
//                    // 智能自动缩放
//                    var allPlottables = plot.GetPlottables();
//                    if (allPlottables.Any())
//                    {
//                        // 收集所有Y值
//                        var yValues = new List<double>();
//                        foreach (var plottable in allPlottables)
//                        {
//                            try
//                            {
//                                var dataProp = plottable.GetType().GetProperty("Data");
//                                if (dataProp != null)
//                                {
//                                    var data = dataProp.GetValue(plottable);
//                                    if (data != null)
//                                    {
//                                        var ysProp = data.GetType().GetProperty("Ys");
//                                        if (ysProp != null)
//                                        {
//                                            var plotYs = (double[])ysProp.GetValue(data);
//                                            if (plotYs != null)
//                                            {
//                                                foreach (var y in plotYs)
//                                                {
//                                                    if (!double.IsNaN(y))
//                                                    {
//                                                        yValues.Add(y);
//                                                    }
//                                                }
//                                            }
//                                        }
//                                    }
//                                }
//                            }
//                            catch { }
//                        }

//                        if (yValues.Count > 0)
//                        {
//                            double minY = yValues.Min();
//                            double maxY = yValues.Max();
//                            double padding = (maxY - minY) * 0.1; // 10% 的填充

//                            plot.Axes.SetLimitsY(
//                                Math.Max(0, minY - padding), // RTT 不应小于 0
//                                maxY + padding
//                            );
//                        }

//                        // 收集所有X值
//                        var xValues = new List<double>();
//                        foreach (var plottable in allPlottables)
//                        {
//                            try
//                            {
//                                var dataProp = plottable.GetType().GetProperty("Data");
//                                if (dataProp != null)
//                                {
//                                    var data = dataProp.GetValue(plottable);
//                                    if (data != null)
//                                    {
//                                        var xsProp = data.GetType().GetProperty("Xs");
//                                        if (xsProp != null)
//                                        {
//                                            var plotXs = (double[])xsProp.GetValue(data);
//                                            if (plotXs != null)
//                                            {
//                                                foreach (var x in plotXs)
//                                                {
//                                                    if (!double.IsNaN(x))
//                                                    {
//                                                        xValues.Add(x);
//                                                    }
//                                                }
//                                            }
//                                        }
//                                    }
//                                }
//                            }
//                            catch { }
//                        }

//                        if (xValues.Count > 0)
//                        {
//                            double maxX = xValues.Max();
//                            double minX = Math.Max(0, maxX - 60); // 显示最近60秒
//                            plot.Axes.SetLimitsX(minX, maxX);
//                        }
//                    }

//                    // 触发渲染
//                    _plot.Refresh();
//                }
//            }
//        }
//        catch (Exception ex)
//        {
//            // 记录错误但不要崩溃
//            System.Diagnostics.Debug.WriteLine($"UpdatePlot error: {ex.Message}");

//            // 尝试恢复：清除并重新初始化
//            if (_plot != null)
//            {
//                _plot.Plot.Clear();
//                _plot.Refresh();
//                _scatterPlots.Clear();
//            }
//        }
//    }

//    private void CreateNewScatterPlot(Plot plot, string targetId, PlotSeriesData series, double[] xs, double[] ys)
//    {
//        try
//        {
//            // 使用动态调用创建散点图
//            var addMethod = plot.GetType().GetMethod("Add");
//            if (addMethod != null)
//            {
//                // ScottPlot 5.x 中，plot.Add.Scatter(xs, ys) 实际上返回一个散点图对象
//                // 我们可以使用反射调用 Add.Scatter 方法
//                var scatter = plot.Add.Scatter(xs, ys);

//                // 设置属性
//                var labelProp = scatter.GetType().GetProperty("Label");
//                labelProp?.SetValue(scatter, targetId);

//                var colorProp = scatter.GetType().GetProperty("Color");
//                colorProp?.SetValue(scatter, series.Color);

//                var markerSizeProp = scatter.GetType().GetProperty("MarkerSize");
//                markerSizeProp?.SetValue(scatter, 3);

//                var lineWidthProp = scatter.GetType().GetProperty("LineWidth");
//                lineWidthProp?.SetValue(scatter, 1.5f);

//                var markerShapeProp = scatter.GetType().GetProperty("MarkerShape");
//                if (markerShapeProp != null)
//                {
//                    // 获取 MarkerShape.None 枚举值
//                    var markerShapeType = markerShapeProp.PropertyType;
//                    var noneValue = Enum.GetValues(markerShapeType).GetValue(0); // 通常第一个是 None
//                    markerShapeProp.SetValue(scatter, noneValue);
//                }

//                _scatterPlots[targetId] = scatter;
//            }
//        }
//        catch (Exception ex)
//        {
//            System.Diagnostics.Debug.WriteLine($"Failed to create scatter plot: {ex.Message}");
//        }
//    }

//    public void Clear()
//    {
//        lock (_plotLock)
//        {
//            _seriesData.Clear();
//            _scatterPlots.Clear();
//            _colorIndex = 0;
//        }

//        _uiDispatcher.Invoke(() =>
//        {
//            if (_plot != null)
//            {
//                _plot.Plot.Clear();
//                Initialize(_plot); // 重新初始化
//            }
//        });
//    }

//    public void RemoveSeries(string targetId)
//    {
//        if (_seriesData.TryRemove(targetId, out _))
//        {
//            _uiDispatcher.BeginInvoke(() =>
//            {
//                lock (_plotLock)
//                {
//                    if (_plot != null && _scatterPlots.TryRemove(targetId, out var plot))
//                    {
//                        try
//                        {
//                            var removeMethod = _plot.Plot.GetType().GetMethod("Remove");
//                            removeMethod?.Invoke(_plot.Plot, [plot]);

//                            // 如果还有序列，更新图表
//                            if (_scatterPlots.Count > 0)
//                            {
//                                _plot.Refresh();
//                            }
//                            else
//                            {
//                                _plot.Plot.Clear();
//                                _plot.Refresh();
//                            }
//                        }
//                        catch (Exception ex)
//                        {
//                            System.Diagnostics.Debug.WriteLine($"Failed to remove series: {ex.Message}");
//                        }
//                    }
//                }
//            });
//        }
//    }

//    public void SetSeriesVisibility(string targetId, bool isVisible)
//    {
//        _uiDispatcher.BeginInvoke(() =>
//        {
//            if (_scatterPlots.TryGetValue(targetId, out var plot))
//            {
//                try
//                {
//                    var isVisibleProp = plot.GetType().GetProperty("IsVisible");
//                    isVisibleProp?.SetValue(plot, isVisible);
//                    _plot?.Refresh();
//                }
//                catch (Exception ex)
//                {
//                    System.Diagnostics.Debug.WriteLine($"Failed to set visibility: {ex.Message}");
//                }
//            }
//        });
//    }

//    public void SetViewRange(double? xMin = null, double? xMax = null, double? yMin = null, double? yMax = null)
//    {
//        _uiDispatcher.Invoke(() =>
//        {
//            if (_plot == null) return;

//            var plot = _plot.Plot;
//            if (xMin.HasValue || xMax.HasValue || yMin.HasValue || yMax.HasValue)
//            {
//                plot.Axes.SetLimits(
//                    xMin ?? plot.Axes.Bottom.Min,
//                    xMax ?? plot.Axes.Bottom.Max,
//                    yMin ?? plot.Axes.Left.Min,
//                    yMax ?? plot.Axes.Left.Max
//                );
//                _plot.Refresh();
//            }
//        });
//    }

//    public void ResetZoom()
//    {
//        _uiDispatcher.Invoke(() =>
//        {
//            if (_plot != null)
//            {
//                _plot.Plot.Axes.AutoScale();
//                _plot.Refresh();
//            }
//        });
//    }

//    public void Dispose()
//    {
//        Clear();
//        _plot = null;
//    }
//}