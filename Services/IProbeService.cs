using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using PingPlotter.Models;

namespace PingPlotter.Services
{
    public interface IProbeService
    {
        Task StartAsync(ProbeTarget target, ChannelWriter<ProbeResult> output, CancellationToken token);
        Task StopAsync(string targetId);
        bool IsRunning(string targetId);
    }
}