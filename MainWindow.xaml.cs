using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PingPlotter.Models;
using PingPlotter.Services;
using PingPlotter.ViewModels;
using ScottPlot;
using ScottPlot.WPF;

namespace PingPlotter;
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly PersistenceService _persistence;
    private readonly CsvExportService _csvExport;
    private readonly ScottPlotChartService _chartService;
    private readonly ConcurrencyService _concurrency;
    private readonly TracerouteService _traceroute;
    private readonly PcapProbeService _pcapService;

    // Store sparkline plots for each hop
    private readonly Dictionary<int, WpfPlot> _sparklinePlots = new();

    public MainWindow()
    {
        InitializeComponent();

        // 异步触发诊断，避免阻塞 UI 线程
        Task.Run(() =>
        {
            try { SharpPcapDiagnostics.Dump(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"SharpPcapDiagnostics failed: {ex.Message}"); }
        });

        _persistence = new PersistenceService();
        _csvExport = new CsvExportService(_persistence);
        _chartService = new ScottPlotChartService();
        _concurrency = new ConcurrencyService(5);
        _traceroute = new TracerouteService();
        _pcapService = new PcapProbeService();

        _vm = new MainViewModel(_persistence, _csvExport, _chartService, _traceroute, _concurrency, _pcapService);
        DataContext = _vm;

        try
        {
            // 在 UI 线程上初始化图表控件
            _chartService.Initialize(WpfPlot);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Chart initialization failed: {ex.Message}");
        }
    }

    protected override void OnClosed(System.EventArgs e)
    {
        base.OnClosed(e);

        try
        {
            // 尝试优雅停止正在运行的探测任务（fire-and-forget）
            _ = Task.Run(async () =>
            {
                try { await _vm.StopAllAsync().ConfigureAwait(false); } catch { }
                try { _vm.Dispose(); } catch { }
            });
        }
        catch
        {
            try { _vm.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Initialize sparkline plot for each hop row
    /// </summary>
    private void HopSparkline_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfPlot wpfPlot || wpfPlot.Tag is not HopInfo hopInfo)
            return;

        var plt = wpfPlot.Plot;
        plt.Clear();

        // Set fixed Y range for latency (0-200ms typical)
        plt.Axes.SetLimitsY(0, 200);

        // Subscribe to HopInfo changes for updates
        hopInfo.PropertyChanged += (s, args) =>
        {
            if (args.PropertyName == nameof(HopInfo.CurRtt))
            {
                Dispatcher.Invoke(() => UpdateSparkline(wpfPlot, hopInfo));
            }
        };

        // Initial render
        UpdateSparkline(wpfPlot, hopInfo);
    }

    private void UpdateSparkline(WpfPlot wpfPlot, HopInfo hopInfo)
    {
        try
        {
            var plt = wpfPlot.Plot;
            plt.Clear();

            if (hopInfo.RttHistory.Count > 0)
            {
                double[] xs = new double[hopInfo.RttHistory.Count];
                double[] ys = new double[hopInfo.RttHistory.Count];

                for (int i = 0; i < hopInfo.RttHistory.Count; i++)
                {
                    xs[i] = i;
                    ys[i] = hopInfo.RttHistory[i];
                }

                var scatter = plt.Add.Scatter(xs, ys);
                scatter.LineWidth = 1;
                scatter.MarkerSize = 0;
                scatter.Color = ScottPlot.Color.FromHex("#1E88E5");

                // Dynamic Y axis based on data
                double maxY = Math.Max(10, hopInfo.RttHistory.Max() * 1.2);
                plt.Axes.SetLimitsY(0, maxY);
            }

            wpfPlot.Refresh();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Sparkline update error: {ex.Message}");
        }
    }
}