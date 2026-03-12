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
    private readonly ConcurrentDictionary<int, SeriesBuffer> _lossSeries = new();
    private readonly ConcurrentDictionary<int, SeriesBuffer> _latencySeries = new();
    private readonly object _renderLock = new();
    private WpfPlot? _plot;
    private DateTime _lastRender = DateTime.MinValue;
    private const int MaxPoints = 500;
    private const int MinRenderIntervalMs = 100;

    private const int DefaultVisibleSeconds = 300;
    private int _visibleSeconds = DefaultVisibleSeconds;
    private DateTime _latestDataTime = DateTime.MinValue;

    // Display mode: true = latency, false = loss
    private bool _showLatency = true;

    // Tooltip elements
    private ScottPlot.Plottables.Marker? _tooltipMarker;
    private ScottPlot.Plottables.Text? _tooltipText;
    private bool _tooltipInitialized = false;

    // Flag to prevent recursive axis limit enforcement
    private bool _enforcingAxisLimits = false;

    private sealed class SeriesBuffer
    {
        public List<double> Xs { get; } = new();
        public List<double?> Ys { get; } = new();
        public int HopNumber { get; set; }
    }

    private static readonly ScottPlot.Color[] HopColors = new[]
    {
        ScottPlot.Color.FromHex("#1E88E5"),
        ScottPlot.Color.FromHex("#43A047"),
        ScottPlot.Color.FromHex("#FB8C00"),
        ScottPlot.Color.FromHex("#E53935"),
        ScottPlot.Color.FromHex("#8E24AA"),
        ScottPlot.Color.FromHex("#00ACC1"),
        ScottPlot.Color.FromHex("#FFB300"),
        ScottPlot.Color.FromHex("#6D4C41"),
        ScottPlot.Color.FromHex("#546E7A"),
        ScottPlot.Color.FromHex("#D81B60"),
    };

    public ScottPlotChartService()
    {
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

            string chineseFontName = "Microsoft YaHei UI";
            plt.Axes.Title.Label.FontName = chineseFontName;
            plt.Axes.Bottom.Label.FontName = chineseFontName;
            plt.Axes.Left.Label.FontName = chineseFontName;
            plt.Legend.FontName = chineseFontName;

            try
            {
                plt.Clear();
                UpdateChartLabels(plt);
                SetInitialTimeAxis(plt, DateTime.Now);
                try { plt.Legend.IsVisible = true; } catch { }
                SetupTooltipHandler();

                // Set initial Y-axis minimum to 0
                plt.Axes.SetLimitsY(0, 10);

                _plot.Refresh();
            }
            catch { }
        });
    }

    public void SetDisplayMode(bool showLatency)
    {
        _showLatency = showLatency;
        _uiDispatcher.BeginInvoke(new Action(() =>
        {
            try { UpdatePlot(); } catch { }
        }));
    }

    private void UpdateChartLabels(Plot plt)
    {
        if (_showLatency)
        {
            plt.Title("Latency Over Time");
            plt.YLabel("Latency (ms)");
        }
        else
        {
            plt.Title("Packet Loss Over Time");
            plt.YLabel("Loss (%)");
        }
    }

    private void SetupTooltipHandler()
    {
        if (_plot == null) return;

        var plt = _plot.Plot;
        _tooltipMarker = plt.Add.Marker(0, 0);
        _tooltipMarker.IsVisible = false;
        _tooltipMarker.Size = 10;
        _tooltipMarker.Shape = MarkerShape.OpenCircle;
        _tooltipMarker.Color = ScottPlot.Color.FromHex("#E53935");

        _tooltipText = plt.Add.Text("", 0, 0);
        _tooltipText.IsVisible = false;
        _tooltipText.LabelFontSize = 11;
        _tooltipText.LabelFontName = "Microsoft YaHei";
        _tooltipText.LabelBold = true;
        _tooltipText.LabelAlignment = Alignment.LowerCenter;

        _tooltipInitialized = true;

        _plot.MouseMove += OnPlotMouseMove;
        _plot.MouseLeave += OnPlotMouseLeave;
        _plot.MouseUp += OnPlotMouseUp;
    }

    private void OnPlotMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_plot == null || !_tooltipInitialized) return;

        try
        {
            var position = e.GetPosition(_plot);
            Pixel pixel = new((float)position.X, (float)position.Y);
            Coordinates coords = _plot.Plot.GetCoordinates(pixel);
            double mousePosX = coords.X;
            double mousePosY = coords.Y;

            var series = _showLatency ? _latencySeries : _lossSeries;
            double minDistance = double.MaxValue;
            int nearestHop = -1;
            double nearestX = 0;
            double nearestY = 0;

            foreach (var kv in series)
            {
                var buf = kv.Value;
                double[] xs, ys;
                lock (buf)
                {
                    if (buf.Xs.Count == 0) continue;
                    xs = buf.Xs.ToArray();
                    ys = buf.Ys.Select(v => v ?? 0).ToArray();
                }

                for (int i = 0; i < xs.Length; i++)
                {
                    // Calculate 2D distance (X scaled for time axis, Y for value)
                    double dx = (xs[i] - mousePosX) * 86400; // Convert OADate difference to seconds
                    double dy = ys[i] - mousePosY;
                    double distance = Math.Sqrt(dx * dx + dy * dy);

                    if (distance < minDistance)
                    {
                        minDistance = distance;
                        nearestHop = buf.HopNumber;
                        nearestX = xs[i];
                        nearestY = ys[i];
                    }
                }
            }

            // Use a reasonable threshold (in combined units: seconds and ms)
            if (nearestHop >= 0 && minDistance < 50)
            {
                DateTime pointTime = DateTime.FromOADate(nearestX);

                // Get color for this hop (same logic as in UpdatePlot)
                var orderedHops = series.Keys.OrderBy(k => k).ToList();
                int colorIndex = orderedHops.IndexOf(nearestHop);
                if (colorIndex < 0) colorIndex = 0;
                var hopColor = HopColors[colorIndex % HopColors.Length];

                _tooltipMarker!.X = nearestX;
                _tooltipMarker.Y = nearestY;
                _tooltipMarker.IsVisible = true;
                _tooltipMarker.Color = hopColor;

                string timeStr = pointTime.ToString("HH:mm:ss");
                string tooltipContent = _showLatency
                    ? $"Hop {nearestHop}\n{timeStr}\nLatency: {nearestY:F1}ms"
                    : $"Hop {nearestHop}\n{timeStr}\nLoss: {nearestY:F1}%";

                _tooltipText!.LabelText = tooltipContent;
                _tooltipText.LabelFontColor = hopColor;

                // Adjust tooltip position based on point location
                var yAxis = _plot.Plot.Axes.Left;
                double yRange = yAxis.Max - yAxis.Min;
                double topThreshold = yAxis.Max - yRange * 0.2;    // Top 20%
                double bottomThreshold = yAxis.Min + yRange * 0.2; // Bottom 20%

                double tooltipY;
                if (nearestY >= topThreshold)
                {
                    // Point near top: show tooltip below
                    tooltipY = nearestY - yRange * 0.12;
                    _tooltipText.LabelAlignment = Alignment.UpperCenter;
                }
                else if (nearestY <= bottomThreshold)
                {
                    // Point near bottom: show tooltip above
                    tooltipY = nearestY + yRange * 0.12;
                    _tooltipText.LabelAlignment = Alignment.LowerCenter;
                }
                else
                {
                    // Middle area: show tooltip above (default)
                    tooltipY = nearestY + yRange * 0.08;
                    _tooltipText.LabelAlignment = Alignment.LowerCenter;
                }

                _tooltipText.Location = new Coordinates(nearestX, tooltipY);
                _tooltipText.IsVisible = true;

                _plot.Refresh();
            }
            else
            {
                HideTooltip();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Tooltip error: {ex.Message}");
        }
    }

    private void OnPlotMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        HideTooltip();
    }

    private void OnPlotMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        EnforceYAxisMinimum();
    }

    private void EnforceYAxisMinimum()
    {
        if (_plot == null || _enforcingAxisLimits) return;

        try
        {
            _enforcingAxisLimits = true;
            var leftAxis = _plot.Plot.Axes.Left;

            // If Y-axis minimum is below 0, force it to 0
            if (leftAxis.Min < 0)
            {
                double range = leftAxis.Max - leftAxis.Min;
                double newMax = Math.Max(range, leftAxis.Max);
                _plot.Plot.Axes.SetLimitsY(0, newMax);
                _plot.Refresh();
            }
        }
        finally
        {
            _enforcingAxisLimits = false;
        }
    }

    private void HideTooltip()
    {
        if (_plot == null || !_tooltipInitialized) return;
        if (_tooltipMarker != null) _tooltipMarker.IsVisible = false;
        if (_tooltipText != null) _tooltipText.IsVisible = false;
        _plot.Refresh();
    }

    private void EnforceYAxisMinimum(object? sender, EventArgs e)
    {
        if (_plot == null || _enforcingAxisLimits) return;

        try
        {
            _enforcingAxisLimits = true;
            var leftAxis = _plot.Plot.Axes.Left;

            // If Y-axis minimum is below 0, force it to 0
            if (leftAxis.Min < 0)
            {
                double range = leftAxis.Max - leftAxis.Min;
                leftAxis.Min = 0;
                leftAxis.Max = Math.Max(range, leftAxis.Max);
                _plot.Refresh();
            }
        }
        finally
        {
            _enforcingAxisLimits = false;
        }
    }

    private void SetInitialTimeAxis(Plot plt, DateTime rightTime)
    {
        DateTime leftTime = rightTime.AddSeconds(-_visibleSeconds);
        double xMin = leftTime.ToOADate();
        double xMax = rightTime.ToOADate();
        plt.Axes.SetLimitsX(xMin, xMax);
        GenerateTimeTicksByTime(plt, leftTime, rightTime);
    }

    public void AddLatencyPoint(string seriesId, double utcMillis, double latencyMs)
    {
        if (_plot == null) return;

        int hopNumber = 0;
        if (seriesId.StartsWith("hop_") && int.TryParse(seriesId.Substring(4), out int parsed))
            hopNumber = parsed;

        var pointTime = DateTimeOffset.FromUnixTimeMilliseconds((long)utcMillis).ToLocalTime().DateTime;
        if (pointTime > _latestDataTime) _latestDataTime = pointTime;

        double xOADate = pointTime.ToOADate();
        var buf = _latencySeries.GetOrAdd(hopNumber, _ => new SeriesBuffer { HopNumber = hopNumber });

        lock (buf)
        {
            RemoveOldData(buf);
            buf.Xs.Add(xOADate);
            buf.Ys.Add(latencyMs);
            if (buf.Xs.Count > MaxPoints)
            {
                buf.Xs.RemoveRange(0, buf.Xs.Count - MaxPoints);
                buf.Ys.RemoveRange(0, buf.Ys.Count - MaxPoints);
            }
        }

        var now = DateTime.Now;
        if ((now - _lastRender).TotalMilliseconds < MinRenderIntervalMs) return;
        _lastRender = now;

        _uiDispatcher.BeginInvoke(new Action(() => { try { UpdatePlot(); } catch { } }));
    }

    public void AddPoint(string seriesId, double utcMillis, double? lossPercent)
    {
        if (_plot == null) return;

        int hopNumber = 0;
        if (seriesId.StartsWith("hop_") && int.TryParse(seriesId.Substring(4), out int parsed))
            hopNumber = parsed;

        var pointTime = DateTimeOffset.FromUnixTimeMilliseconds((long)utcMillis).ToLocalTime().DateTime;
        if (pointTime > _latestDataTime) _latestDataTime = pointTime;

        double xOADate = pointTime.ToOADate();
        var buf = _lossSeries.GetOrAdd(hopNumber, _ => new SeriesBuffer { HopNumber = hopNumber });

        lock (buf)
        {
            RemoveOldData(buf);
            buf.Xs.Add(xOADate);
            buf.Ys.Add(lossPercent);
            if (buf.Xs.Count > MaxPoints)
            {
                buf.Xs.RemoveRange(0, buf.Xs.Count - MaxPoints);
                buf.Ys.RemoveRange(0, buf.Ys.Count - MaxPoints);
            }
        }
    }

    private void RemoveOldData(SeriesBuffer buf)
    {
        if (buf.Xs.Count == 0) return;
        DateTime cutoffTime = DateTime.Now.AddSeconds(-_visibleSeconds * 2);
        double cutoffOADate = cutoffTime.ToOADate();

        int removeCount = 0;
        for (int i = 0; i < buf.Xs.Count; i++)
        {
            if (buf.Xs[i] < cutoffOADate) removeCount++;
            else break;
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
                UpdateChartLabels(plt);

                var series = _showLatency ? _latencySeries : _lossSeries;

                // Calculate Y axis range
                double maxY = _showLatency ? 10 : 5;
                foreach (var kv in series)
                {
                    lock (kv.Value)
                    {
                        var max = kv.Value.Ys.Where(v => v.HasValue).Select(v => v!.Value).DefaultIfEmpty(0).Max();
                        if (max > maxY) maxY = max;
                    }
                }
                maxY = Math.Max(_showLatency ? 10 : 5, maxY * 1.2);
                if (!_showLatency && maxY > 100) maxY = 100;

                plt.Axes.SetLimitsY(0, maxY);

                // Plot series
                var orderedHops = series.Keys.OrderBy(k => k).ToList();
                int colorIndex = 0;

                foreach (var hopNumber in orderedHops)
                {
                    if (!series.TryGetValue(hopNumber, out var buf)) continue;

                    double[] xs, ys;
                    lock (buf)
                    {
                        if (buf.Xs.Count == 0) continue;
                        xs = buf.Xs.ToArray();
                        ys = buf.Ys.Select(v => v ?? 0).ToArray();
                    }

                    var scatter = plt.Add.Scatter(xs, ys);
                    scatter.LegendText = $"Hop {hopNumber}";
                    scatter.MarkerSize = 2;
                    scatter.LineWidth = 1.5f;
                    scatter.Color = HopColors[colorIndex % HopColors.Length];
                    colorIndex++;
                }

                // Set X axis limits
                DateTime rightTime = _latestDataTime > DateTime.MinValue ? _latestDataTime : DateTime.Now;
                DateTime leftTime = rightTime.AddSeconds(-_visibleSeconds);
                plt.Axes.SetLimitsX(leftTime.ToOADate(), rightTime.ToOADate());
                GenerateTimeTicksByTime(plt, leftTime, rightTime);

                try { plt.Legend.IsVisible = true; } catch { }
                try { plt.Legend.Alignment = Alignment.UpperRight; } catch { }

                plt.Grid.MajorLineColor = Colors.Gray.WithAlpha(0.2);
                plt.Grid.MinorLineColor = Colors.LightGray.WithAlpha(0.1);

                // Re-add tooltip
                if (_tooltipInitialized)
                {
                    _tooltipMarker = plt.Add.Marker(0, 0);
                    _tooltipMarker.IsVisible = false;
                    _tooltipMarker.Size = 10;
                    _tooltipMarker.Shape = MarkerShape.OpenCircle;
                    _tooltipMarker.Color = ScottPlot.Color.FromHex("#E53935");

                    _tooltipText = plt.Add.Text("", 0, 0);
                    _tooltipText.IsVisible = false;
                    _tooltipText.LabelFontSize = 11;
                    _tooltipText.LabelFontName = "Microsoft YaHei";
                    _tooltipText.LabelBold = true;
                    _tooltipText.LabelAlignment = Alignment.LowerCenter;
                }

                _plot.Refresh();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"UpdatePlot error: {ex.Message}");
            }
        }
    }

    private void GenerateTimeTicksByTime(Plot plt, DateTime leftTime, DateTime rightTime)
    {
        try
        {
            var tickPositions = new List<double>();
            var tickLabels = new List<string>();

            DateTime firstTick = leftTime.Date.AddHours(leftTime.Hour).AddMinutes(leftTime.Minute);
            if (firstTick < leftTime) firstTick = firstTick.AddMinutes(1);

            DateTime tickTime = firstTick;
            while (tickTime <= rightTime)
            {
                if (tickTime >= leftTime)
                {
                    tickPositions.Add(tickTime.ToOADate());
                    tickLabels.Add(tickTime.ToString("HH:mm"));
                }
                tickTime = tickTime.AddMinutes(1);
            }

            if (tickPositions.Count > 0)
            {
                var manualTicks = new ScottPlot.TickGenerators.NumericManual(
                    tickPositions.ToArray(),
                    tickLabels.ToArray()
                );
                plt.Axes.Bottom.TickGenerator = manualTicks;
                plt.Axes.Bottom.TickLabelStyle.FontSize = 10;
                plt.Axes.Bottom.TickLabelStyle.FontName = "Microsoft YaHei";
            }
        }
        catch { }
    }

    public void Clear()
    {
        _lossSeries.Clear();
        _latencySeries.Clear();
        _latestDataTime = DateTime.MinValue;

        _uiDispatcher.Invoke(() =>
        {
            if (_plot == null) return;
            var plt = _plot.Plot;
            plt.Clear();
            UpdateChartLabels(plt);
            try { plt.Axes.SetLimitsY(0, 10); } catch { }
            SetInitialTimeAxis(plt, DateTime.Now);
            SetupTooltipHandler();
            _plot.Refresh();
        });
    }

    public void Dispose()
    {
        if (_plot != null)
        {
            _plot.MouseMove -= OnPlotMouseMove;
            _plot.MouseLeave -= OnPlotMouseLeave;
            _plot.MouseUp -= OnPlotMouseUp;
        }
        Clear();
        _plot = null;
    }
}