using System;
using System.Threading.Tasks;
using System.Windows;
using PingPlotter.Services;
using PingPlotter.ViewModels;

namespace PingPlotter;
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly PersistenceService _persistence;
    private readonly CsvExportService _csvExport;
    private readonly ScottPlotChartService _chartService;
    private readonly ConcurrencyService _concurrency;
    private readonly TracerouteService _traceroute;
    private readonly PcapProbeService _pcapService; // 新增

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
    _pcap_service: _pcapService = new PcapProbeService();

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
}