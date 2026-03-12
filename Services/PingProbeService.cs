using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using PingPlotter.Models;

namespace PingPlotter.Services;
public sealed class PingProbeService : IProbeService
{
    private readonly ConcurrentDictionary<string, (CancellationTokenSource Cts, Task Task)> _tasks = new();

    public bool IsRunning(string targetId) => _tasks.ContainsKey(targetId);

    public async Task StopAsync(string targetId)
    {
        if (_tasks.TryRemove(targetId, out var t))
        {
            try { t.Cts.Cancel(); } catch { }
            try { await t.Task.ConfigureAwait(false); } catch { }
            t.Cts.Dispose();
        }
    }

    /// <summary>
    /// Single ping probe - returns RTT and success status
    /// </summary>
    public async Task<(long? RttMs, bool Success)> ProbeAsync(string hostOrIp, int timeoutMs = 2000)
    {
        using var ping = new Ping();
        try
        {
            var reply = await ping.SendPingAsync(hostOrIp, timeoutMs).ConfigureAwait(false);
            if (reply.Status == IPStatus.Success)
            {
                return (reply.RoundtripTime, true);
            }
            return (null, false);
        }
        catch
        {
            return (null, false);
        }
    }

    public Task StartAsync(ProbeTarget target, ChannelWriter<ProbeResult> output, CancellationToken token)
    {
        if (target is null) throw new ArgumentNullException(nameof(target));
        if (output is null) throw new ArgumentNullException(nameof(output));
        if (IsRunning(target.Id)) return Task.CompletedTask;

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = linkedCts.Token;

        var task = Task.Run(async () =>
        {
            using var ping = new Ping();
            int timeoutMs = (int)Math.Max(1000, target.IntervalMs * 4);
            var interval = TimeSpan.FromMilliseconds(Math.Max(0.5, target.IntervalMs));

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        var reply = await ping.SendPingAsync(target.HostOrIp, timeoutMs).ConfigureAwait(false);
                        sw.Stop();

                        var result = new ProbeResult
                        {
                            TargetId = target.Id,
                            Timestamp = DateTimeOffset.UtcNow,
                            Protocol = ProbeProtocol.ICMP,
                            Success = reply.Status == IPStatus.Success,
                            RttMs = reply.Status == IPStatus.Success ? (long?)reply.RoundtripTime : null,
                            RemoteIp = reply.Address?.ToString(),
                            Details = reply.Status.ToString()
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
                            Protocol = ProbeProtocol.ICMP,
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
                // nothing to do here; StopAsync handles removal
            }
        }, CancellationToken.None);

        if (!_tasks.TryAdd(target.Id, (linkedCts, task)))
        {
            linkedCts.Dispose();
            return Task.CompletedTask;
        }

        // When task completes, remove and dispose
        _ = task.ContinueWith(t =>
        {
            _tasks.TryRemove(target.Id, out _);
            try { linkedCts.Dispose(); } catch { }
        }, TaskScheduler.Default);

        return task;
    }
}