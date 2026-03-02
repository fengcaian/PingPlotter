using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using PingPlotter.Models;

namespace PingPlotter.Services;
public sealed class TcpProbeService : IProbeService
{
    // value tuple holds the CancellationTokenSource and the running Task
    private readonly ConcurrentDictionary<string, (CancellationTokenSource Cts, Task Task)> _tasks = new();

    public bool IsRunning(string targetId) => _tasks.ContainsKey(targetId);

    public async Task StopAsync(string targetId)
    {
        if (_tasks.TryRemove(targetId, out var entry))
        {
            try { entry.Cts.Cancel(); } catch { }
            try { await entry.Task.ConfigureAwait(false); } catch { }
            try { entry.Cts.Dispose(); } catch { }
        }
    }

    public Task StartAsync(ProbeTarget target, ChannelWriter<ProbeResult> output, CancellationToken token)
    {
        if (target is null) throw new ArgumentNullException(nameof(target));
        if (output is null) throw new ArgumentNullException(nameof(output));
        if (!target.EnableTcp) return Task.CompletedTask;
        if (IsRunning(target.Id)) return Task.CompletedTask;

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = linkedCts.Token;

        // use a clear name for the background task to avoid confusion with tuple element names
        var runTask = Task.Run(async () =>
        {
            var interval = TimeSpan.FromMilliseconds(Math.Max(0.5, target.IntervalMs));
            var timeoutMs = Math.Max(1000, (int)(interval.TotalMilliseconds * 4));

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        using var tcp = new Socket(SocketType.Stream, ProtocolType.Tcp);
                        var connectTask = tcp.ConnectAsync(target.HostOrIp, target.TcpPort);
                        var completed = await Task.WhenAny(connectTask, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);

                        sw.Stop();
                        bool success = false;
                        string? remoteIp = null;
                        if (completed == connectTask && tcp.Connected)
                        {
                            success = true;
                            try { remoteIp = (tcp.RemoteEndPoint as System.Net.IPEndPoint)?.Address.ToString(); } catch { }
                            try { tcp.Shutdown(SocketShutdown.Both); } catch { }
                            try { tcp.Close(); } catch { }
                        }

                        var result = new ProbeResult
                        {
                            TargetId = target.Id,
                            Timestamp = DateTimeOffset.UtcNow,
                            Protocol = ProbeProtocol.TCP,
                            Success = success,
                            RttMs = success ? (long?)sw.ElapsedMilliseconds : null,
                            RemoteIp = remoteIp,
                            Details = success ? "Connected" : "Timeout/Refused"
                        };

                        try { await output.WriteAsync(result, ct).ConfigureAwait(false); } catch { }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        var err = new ProbeResult
                        {
                            TargetId = target.Id,
                            Timestamp = DateTimeOffset.UtcNow,
                            Protocol = ProbeProtocol.TCP,
                            Success = false,
                            RttMs = null,
                            RemoteIp = null,
                            Details = ex.Message
                        };
                        try { await output.WriteAsync(err, ct).ConfigureAwait(false); } catch { }
                    }

                    try { await Task.Delay(interval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                }
            }
            finally
            {
                // cleanup handled in StopAsync
            }
        }, CancellationToken.None);

        if (!_tasks.TryAdd(target.Id, (linkedCts, runTask)))
        {
            try { linkedCts.Dispose(); } catch { }
            return Task.CompletedTask;
        }

        // when the running task completes remove entry and dispose the CTS
        _ = runTask.ContinueWith(_ =>
        {
            // explicitly capture the removed tuple to avoid "out _" inference issues
            if (_tasks.TryRemove(target.Id, out var removed))
            {
                try { removed.Cts.Dispose(); } catch { }
            }
        }, TaskScheduler.Default);

        return runTask;
    }
}