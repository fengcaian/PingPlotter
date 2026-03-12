using System;
using System.Collections.Concurrent;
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
    private readonly ITracerouteService _tracerouteService;
    private readonly IConcurrencyService _concurrency;
    private readonly IPersistenceService _persistence;
    private readonly ICsvExportService _csvExport;
    private readonly IChartService? _chartService;

    private Channel<ProbeResult>? _channel;
    private Task? _readerTask;

    public ObservableCollection<ProbeTarget> Targets { get; } = new();
    public ObservableCollection<ProbeResult> RecentResults { get; } = new();
    public ObservableCollection<HopInfo> Hops { get; } = new();

    // Store hop statistics for each TTL
    private readonly ConcurrentDictionary<int, HopStatistics> _hopStats = new();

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

    private int _intervalMs = 2500;
    public int IntervalMs
    {
        get => _intervalMs;
        set => SetProperty(ref _intervalMs, value);
    }

    private bool _isLatencyMode = true;
    public bool IsLatencyMode
    {
        get => _isLatencyMode;
        set
        {
            if (SetProperty(ref _isLatencyMode, value))
            {
                OnPropertyChanged(nameof(ChartTitle));
                _chartService?.SetDisplayMode(value);
            }
        }
    }

    public string ChartTitle => IsLatencyMode ? "Latency Over Time" : "Packet Loss Over Time";

    public IRelayCommand StartCommand { get; }
    public IRelayCommand StopCommand { get; }
    public IRelayCommand AddTargetCommand { get; }
    public IRelayCommand ExportCommand { get; }
    public IRelayCommand ShowLatencyCommand { get; }
    public IRelayCommand ShowLossCommand { get; }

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
        _tracerouteService = tracerouteService ?? throw new ArgumentNullException(nameof(tracerouteService));
        _concurrency = concurrency ?? throw new ArgumentNullException(nameof(concurrency));
        _pcapService = pcapService ?? throw new ArgumentNullException(nameof(pcapService));

        StartCommand = new RelayCommand(async () => await StartAllAsync(), () => CancellationSource == null);
        StopCommand = new RelayCommand(async () => await StopAllAsync(), () => CancellationSource != null);
        AddTargetCommand = new RelayCommand(AddTarget);
        ExportCommand = new RelayCommand(async () => await ExportCsvAsync());
        ShowLatencyCommand = new RelayCommand(() => IsLatencyMode = true);
        ShowLossCommand = new RelayCommand(() => IsLatencyMode = false);

        Targets.Add(new ProbeTarget { HostOrIp = "www.baidu.com", IntervalMs = 2500 });
    }

    private void AddTarget()
    {
        if (string.IsNullOrWhiteSpace(NewTargetHost)) return;
        Targets.Add(new ProbeTarget { HostOrIp = NewTargetHost.Trim(), IntervalMs = IntervalMs });
    }

    public async Task StartAllAsync()
    {
        if (CancellationSource != null) return;

        if (!string.IsNullOrWhiteSpace(NewTargetHost) && !Targets.Any(t => string.Equals(t.HostOrIp, NewTargetHost.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            Targets.Add(new ProbeTarget { HostOrIp = NewTargetHost.Trim(), IntervalMs = IntervalMs });
        }

        CancellationSource = new CancellationTokenSource();
        var token = CancellationSource.Token;

        // Clear previous data
        Hops.Clear();
        _hopStats.Clear();
        RecentResults.Clear();
        _chartService?.Clear();

        _channel = Channel.CreateUnbounded<ProbeResult>();

        Dispatcher uiDispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        // Start traceroute to discover path
        var target = Targets.First();
        var traceTarget = new ProbeTarget
        {
            HostOrIp = target.HostOrIp,
            IntervalMs = IntervalMs,
            PerformReverseDns = true
        };

        // Run traceroute to discover hops
        _ = Task.Run(async () =>
        {
            try
            {
                await _tracerouteService.RunTracerouteAsync(traceTarget, _channel.Writer, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Traceroute error: {ex.Message}");
            }
        }, token);

        // Reader task: process probe results
        _readerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var result in _channel.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    try
                    {
                        await _persistence.AppendAsync(result).ConfigureAwait(false);

                        // Update hop info based on probe result
                        if (result.Ttl.HasValue)
                        {
                            await uiDispatcher.InvokeAsync(() => UpdateHopInfo(result));
                        }

                        // Add to recent results
                        await uiDispatcher.InvokeAsync(() =>
                        {
                            RecentResults.Insert(0, result);
                            while (RecentResults.Count > 500) RecentResults.RemoveAt(RecentResults.Count - 1);
                        });

                        System.Diagnostics.Debug.WriteLine($"ProbeResult: Target={result.TargetId}, Ttl={result.Ttl}, IP={result.RemoteIp}, Rtt={result.RttMs}ms, Loss={result.LossPercent}");
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Result handling error: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine("Reader task cancelled.");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Reader task unexpected error: {ex}");
            }
        }, CancellationToken.None);

        // Start continuous probing for each hop
        _ = StartContinuousProbingAsync(traceTarget, token);

        // Update command states
        Application.Current?.Dispatcher.Invoke(() =>
        {
            StartCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
        });
    }

    private async Task StartContinuousProbingAsync(ProbeTarget target, CancellationToken token)
    {
        // Wait for initial traceroute to populate hops
        await Task.Delay(2000, token).ConfigureAwait(false);

        while (!token.IsCancellationRequested && Hops.Count > 0)
        {
            try
            {
                // Ping each hop
                var hopList = Hops.ToList();
                foreach (var hop in hopList)
                {
                    if (token.IsCancellationRequested) break;

                    if (hop.Ip == "*" || string.IsNullOrEmpty(hop.Ip))
                    {
                        // Timeout for unknown hop
                        await UpdateHopFromPingResult(hop.Ttl, null, null, token.IsCancellationRequested);
                        continue;
                    }

                    try
                    {
                        var pingResult = await _pingService.ProbeAsync(hop.Ip, 2000).ConfigureAwait(false);
                        await UpdateHopFromPingResult(hop.Ttl, pingResult.RttMs, pingResult.Success, token.IsCancellationRequested);
                    }
                    catch
                    {
                        await UpdateHopFromPingResult(hop.Ttl, null, false, token.IsCancellationRequested);
                    }
                }

                // Update chart with latest data
                var utcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var hop in Hops)
                {
                    // Skip latency chart for hops without IP (no meaningful data)
                    if (hop.Ip != "*" && !string.IsNullOrEmpty(hop.Ip))
                    {
                        // Send latency data (use CurRtt, or 0 if timeout)
                        double latency = hop.CurRtt > 0 ? hop.CurRtt : 0;
                        _chartService?.AddLatencyPoint($"hop_{hop.Ttl}", utcMs, latency);
                    }

                    // Send loss data (always send, 100% loss is meaningful for diagnosis)
                    _chartService?.AddPoint($"hop_{hop.Ttl}", utcMs, hop.LossPercent);
                }

                // Wait for next interval
                await Task.Delay(IntervalMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Continuous probing error: {ex.Message}");
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }
    }

    private async Task UpdateHopFromPingResult(int ttl, long? rttMs, bool? success, bool isCancelled)
    {
        await Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            var hop = Hops.FirstOrDefault(h => h.Ttl == ttl);
            if (hop == null) return;

            var stats = _hopStats.GetOrAdd(ttl, _ => new HopStatistics());

            // Determine if this probe was successful
            bool isSuccess = success == true && rttMs.HasValue;
            double? rttValue = rttMs.HasValue ? (double)rttMs.Value : null;

            // Add result to sliding window
            stats.AddResult(isSuccess, rttValue);

            if (isSuccess && rttValue.HasValue)
            {
                // Update hop info
                hop.CurRtt = rttValue.Value;
                hop.MinRtt = stats.MinRttValue;
                hop.AvgRtt = stats.AvgRtt;

                // Add to history for sparkline
                hop.RttHistory.Add(rttValue.Value);
                if (hop.RttHistory.Count > 50) hop.RttHistory.RemoveAt(0);
            }
            else
            {
                // Failed probe - could set CurRtt to indicate timeout
                hop.CurRtt = 0;
            }

            // Update loss percent from sliding window
            hop.LossPercent = stats.LossPercent;

            // Add to loss history for chart
            hop.LossHistory.Add(hop.LossPercent);
            if (hop.LossHistory.Count > 100) hop.LossHistory.RemoveAt(0);
        });
    }

    private void UpdateHopInfo(ProbeResult result)
    {
        if (!result.Ttl.HasValue) return;

        var ttl = result.Ttl.Value;
        var existingHop = Hops.FirstOrDefault(h => h.Ttl == ttl);

        if (existingHop == null)
        {
            // Create new hop entry - always create even if no IP
            var newHop = new HopInfo
            {
                Ttl = ttl,
                Ip = result.RemoteIp ?? "*",
                Hostname = result.HopName ?? "",
                CurRtt = result.RttMs ?? 0,
                LossPercent = result.LossPercent ?? 0
            };

            if (result.RttMs.HasValue)
            {
                newHop.AvgRtt = result.RttMs.Value;
                newHop.MinRtt = result.RttMs.Value;
                newHop.RttHistory.Add(result.RttMs.Value);
            }

            // Insert at correct position to maintain order by TTL
            int insertIndex = Hops.Count;
            for (int i = 0; i < Hops.Count; i++)
            {
                if (Hops[i].Ttl > ttl)
                {
                    insertIndex = i;
                    break;
                }
            }
            Hops.Insert(insertIndex, newHop);

            // Initialize stats with first probe result
            var stats = _hopStats.GetOrAdd(ttl, _ => new HopStatistics());
            bool isSuccess = result.Success && result.RttMs.HasValue;
            stats.AddResult(isSuccess, result.RttMs.HasValue ? (double)result.RttMs.Value : null);
        }
        else
        {
            // Update existing hop - only update IP if we got a valid one
            if (!string.IsNullOrEmpty(result.RemoteIp) && result.RemoteIp != "*")
            {
                existingHop.Ip = result.RemoteIp;
            }
            if (!string.IsNullOrEmpty(result.HopName))
            {
                existingHop.Hostname = result.HopName;
            }
            if (result.RttMs.HasValue)
            {
                existingHop.CurRtt = result.RttMs.Value;
                existingHop.RttHistory.Add(result.RttMs.Value);
                if (existingHop.RttHistory.Count > 50) existingHop.RttHistory.RemoveAt(0);
            }
            if (result.LossPercent.HasValue)
            {
                existingHop.LossPercent = result.LossPercent.Value;
            }
        }
    }

    public async Task StopAllAsync()
    {
        if (CancellationSource == null) return;
        try
        {
            CancellationSource.Cancel();

            foreach (var t in Targets.ToList())
            {
                if (_pingService.IsRunning(t.Id)) await _pingService.StopAsync(t.Id).ConfigureAwait(false);
                if (_tcpService.IsRunning(t.Id)) await _tcpService.StopAsync(t.Id).ConfigureAwait(false);
                if (_pcapService.IsRunning(t.Id)) await _pcapService.StopAsync(t.Id).ConfigureAwait(false);
            }

            _channel?.Writer.TryComplete();

            if (_readerTask != null)
            {
                try
                {
                    await _readerTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Awaiting reader task error: {ex}");
                }
            }
        }
        finally
        {
            CancellationSource.Dispose();
            CancellationSource = null;
            _channel = null;
            _readerTask = null;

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

    private class HopStatistics
    {
        // Sliding window for loss calculation (like PingPlotter)
        private readonly Queue<bool> _recentResults = new();
        private const int WindowSize = 100; // Keep last 100 probe results

        public List<double> Rtts { get; } = new();
        public double SumRtt { get; set; }
        public double MinRttValue { get; set; } = double.MaxValue;

        public void AddResult(bool success, double? rttMs)
        {
            // Add to sliding window
            _recentResults.Enqueue(success);
            if (_recentResults.Count > WindowSize)
            {
                _recentResults.Dequeue();
            }

            // Track RTT stats only for successful probes
            if (success && rttMs.HasValue)
            {
                var rtt = rttMs.Value;
                Rtts.Add(rtt);
                SumRtt += rtt;
                MinRttValue = Math.Min(MinRttValue, rtt);

                // Keep only recent RTTs for average calculation
                if (Rtts.Count > WindowSize)
                {
                    SumRtt -= Rtts[0];
                    Rtts.RemoveAt(0);
                }
            }
        }

        public int TotalProbes => _recentResults.Count;

        public int LostProbes => _recentResults.Count(r => !r);

        public double LossPercent => _recentResults.Count > 0
            ? (double)_recentResults.Count(r => !r) / _recentResults.Count * 100
            : 0;

        public double AvgRtt => Rtts.Count > 0 ? SumRtt / Rtts.Count : 0;
    }
}