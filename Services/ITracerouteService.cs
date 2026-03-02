using System.Threading.Channels;
using System.Threading.Tasks;
using PingPlotter.Models;

namespace PingPlotter.Services;
public interface ITracerouteService
{
    Task RunTracerouteAsync(ProbeTarget target, ChannelWriter<ProbeResult> output, CancellationToken token, int maxTtl = 30, int timeoutMs = 3000);
}