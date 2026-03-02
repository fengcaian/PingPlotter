using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PingPlotter.Models;
using PingPlotter.Services;

namespace PingPlotter.ViewModels;
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly PingProbeService _pingService = new();
    private readonly TcpProbeService _tcpService = new();
    private readonly PcapProbeService _pcapService;
    private readonly ITracerouteService _traceroute_service;
    private readonly IConcurrencyService _concurrency;
    private readonly IPersistenceService _persistence;
    private readonly ICsvExportService _csvExport;
    private readonly IChartService? _chartService;

    private Channel<ProbeResult>? _channel;
    private Task? _readerTask;

    public ObservableCollection<ProbeTarget> Targets { get; } = new();
    public ObservableCollection<ProbeResult> RecentResults { get; } = new();

    private CancellationTokenSource? _cts;
    public CancellationTokenSource? CancellationSource
    {
        get => _cts;
        private set => SetProperty(ref _cts, value);
    }

    public int MaxConcurrency
    {
        get => _concurrency.MaxConcurrency;
        set { }
    }

    private string _newTargetHost = "www.baidu.com";
    public string NewTargetHost
    {
        get => _newTargetHost;
        set => SetProperty(ref _newTargetHost, value);
    }

    public IRelayCommand StartCommand { get; }
    public IRelayCommand StopCommand { get; }
    public IRelayCommand AddTargetCommand { get; }
    public IRelayCommand ExportCommand { get; }

    public MainViewModel(IPersistenceService persistence,
                         ICsvExportService csvExport,
                         IChartService? chartService,
                         ITracerouteService tracerouteService,
                         IConcurrencyService concurrency,
                         PcapProbeService pcapService)
    {
        _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
        _csvExport = csvExport ?? throw new ArgumentNullException(nameof(csvExport));
        _chartService = chartService;
        _traceroute_service = tracerouteService ?? throw new ArgumentNullException(nameof(tracerouteService));
        _concurrency = concurrency ?? throw new ArgumentNullException(nameof(concurrency));
    _pcap_service: _pcapService = pcapService ?? throw new ArgumentNullException(nameof(pcapService));

        StartCommand = new RelayCommand(async () => await StartAllAsync(), () => CancellationSource == null);
        StopCommand = new RelayCommand(async () => await StopAllAsync(), () => CancellationSource != null);
        AddTargetCommand = new RelayCommand(AddTarget);
        ExportCommand = new RelayCommand(async () => await ExportCsvAsync());

        Targets.Add(new ProbeTarget { HostOrIp = "www.baidu.com", IntervalMs = 2500 });
    }

    private void AddTarget()
    {
        if (string.IsNullOrWhiteSpace(NewTargetHost)) return;
        Targets.Add(new ProbeTarget { HostOrIp = NewTargetHost.Trim() });
    }

    public async Task StartAllAsync()
    {
        if (CancellationSource != null) return;

        if (!string.IsNullOrWhiteSpace(NewTargetHost) && !Targets.Any(t => string.Equals(t.HostOrIp, NewTargetHost.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            Targets.Add(new ProbeTarget { HostOrIp = NewTargetHost.Trim() });
        }

        CancellationSource = new CancellationTokenSource();

        _channel = Channel.CreateUnbounded<ProbeResult>();
        var token = CancellationSource.Token;

        Dispatcher uiDispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        // reader: 捕获并处理 OperationCanceledException，避免未处理异常传播
        _readerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var result in _channel.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    try
                    {
                        await _persistence.AppendAsync(result).ConfigureAwait(false);

                        var utcMs = result.Timestamp.ToUnixTimeMilliseconds();

                        // 新：如果是 traceroute/hop 结果（带 Ttl），为每个 hop 创建独立 series
                        if (result.Ttl.HasValue)
                        {
                            var hopSeriesId = $"{result.TargetId}_hop{result.Ttl.Value}";
                            _chartService?.AddPoint(hopSeriesId, utcMs, result.RttMs);
                        }
                        else
                        {
                            // 非跳（普通 ping/tcp）仍按 TargetId 绘制
                            _chartService?.AddPoint(result.TargetId, utcMs, result.RttMs);
                        }

                        // 一律使用 UI Dispatcher 更新集合
                        await uiDispatcher.InvokeAsync(() =>
                        {
                            RecentResults.Insert(0, result);
                            while (RecentResults.Count > 500) RecentResults.RemoveAt(RecentResults.Count - 1);
                        });
                        // 在 reader 循环中处理 result 后，添加一行调试输出（放在 var utcMs = ... 之后）
                        System.Diagnostics.Debug.WriteLine($"ProbeResult debug: Target={result.TargetId}, Ttl={result.Ttl}, Loss={result.LossPercent?.ToString("F1") ?? "<null>"}, HopName={result.HopName ?? "<null>"}, Rtt={result.RttMs}");
                    }
                    catch (Exception ex)
                    {
                        // 单条处理出错，记录或忽略，不影响循环
                        System.Diagnostics.Debug.WriteLine($"Result handling error: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 取消是预期行为，安全退出
                System.Diagnostics.Debug.WriteLine("Reader task cancelled.");
            }
            catch (Exception ex)
            {
                // 记录其它未预期异常，避免进程崩溃
                System.Diagnostics.Debug.WriteLine($"Reader task unexpected error: {ex}");
            }
        }, CancellationToken.None); // 使用 None 以避免 Task.Run 被外部 token 直接取消导致未处理异常

        foreach (var t in Targets.ToList())
        {
            try { await _concurrency.AcquireAsync(token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }

            var targetTasks = new System.Collections.Generic.List<Task>();

            if (t.EnableIcmp) targetTasks.Add(_pingService.StartAsync(t, _channel.Writer, token));
            if (t.EnableTcp) targetTasks.Add(_tcpService.StartAsync(t, _channel.Writer, token));
            if (t.EnablePcap) targetTasks.Add(_pcapService.StartAsync(t, _channel.Writer, token));

            _ = Task.WhenAll(targetTasks).ContinueWith(_ => _concurrency.Release(), TaskScheduler.Default);
        }

        // 在 UI 线程刷新命令可执行状态
        Application.Current?.Dispatcher.Invoke(() =>
        {
            StartCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
        });
    }

    public async Task StopAllAsync()
    {
        if (CancellationSource == null) return;
        try
        {
            // 请求停止
            CancellationSource.Cancel();

            foreach (var t in Targets.ToList())
            {
                if (_pingService.IsRunning(t.Id)) await _pingService.StopAsync(t.Id).ConfigureAwait(false);
                if (_tcpService.IsRunning(t.Id)) await _tcpService.StopAsync(t.Id).ConfigureAwait(false);
                if (_pcapService.IsRunning(t.Id)) await _pcapService.StopAsync(t.Id).ConfigureAwait(false);
            }

            // 完成写入，通知读取完毕
            _channel?.Writer.TryComplete();

            // 等待 reader 任务完成，但吞掉取消异常以免冒泡到 UI
            if (_readerTask != null)
            {
                try
                {
                    await _readerTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 忽略：正常的取消信号
                    System.Diagnostics.Debug.WriteLine("Awaiting reader task was canceled.");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Awaiting reader task unexpected error: {ex}");
                }
            }
        }
        finally
        {
            CancellationSource.Dispose();
            CancellationSource = null;
            _channel = null;
            _readerTask = null;

            // 确保在 UI 线程上通知命令状态变化，避免跨线程异常
            Application.Current?.Dispatcher.Invoke(() =>
            {
                StartCommand.NotifyCanExecuteChanged();
                StopCommand.NotifyCanExecuteChanged();
            });
        }
    }

    public async Task ExportCsvAsync()
    {
        var now = DateTime.Now;
        var file = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, $"export_{now:yyyyMMdd_HHmmss}.csv");
        var snapshot = RecentResults.ToList();
        await _csvExport.ExportAsync(file, snapshot).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _persistence?.Dispose();
        if (_concurrency is IDisposable d) d.Dispose();
    }
}