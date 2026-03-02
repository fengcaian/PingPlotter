using System;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using PingPlotter.Models;

namespace PingPlotter.Services;
public sealed class TracerouteService : ITracerouteService
{
    public async Task RunTracerouteAsync(ProbeTarget target, ChannelWriter<ProbeResult> output, CancellationToken token, int maxTtl = 30, int timeoutMs = 3000)
    {
        if (target is null) throw new ArgumentNullException(nameof(target));
        if (output is null) throw new ArgumentNullException(nameof(output));

        using var ping = new Ping();

        for (int ttl = 1; ttl <= maxTtl && !token.IsCancellationRequested; ttl++)
        {
            var options = new PingOptions(ttl, true);
            var sw = Stopwatch.StartNew();
            try
            {
                var reply = await ping.SendPingAsync(target.HostOrIp, timeoutMs, new byte[32], options).ConfigureAwait(false);
                sw.Stop();

                var result = new ProbeResult
                {
                    TargetId = target.Id,
                    Timestamp = DateTimeOffset.UtcNow,
                    Protocol = ProbeProtocol.ICMP,
                    Ttl = ttl,
                    Success = reply.Status == IPStatus.Success,
                    RttMs = reply.Status == IPStatus.Success ? (long?)reply.RoundtripTime : (long?)sw.ElapsedMilliseconds,
                    RemoteIp = reply.Address?.ToString(),
                    Details = reply.Status.ToString()
                };

                await output.WriteAsync(result, token).ConfigureAwait(false);

                if (reply.Status == IPStatus.Success)
                    break; // reached destination
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                var err = new ProbeResult
                {
                    TargetId = target.Id,
                    Timestamp = DateTimeOffset.UtcNow,
                    Protocol = ProbeProtocol.ICMP,
                    Ttl = ttl,
                    Success = false,
                    RttMs = null,
                    RemoteIp = null,
                    Details = ex.Message
                };
                try { await output.WriteAsync(err, token).ConfigureAwait(false); } catch { }
            }
        }
    }
}