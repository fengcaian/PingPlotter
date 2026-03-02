using System.Collections.Generic;

namespace PingPlotter.Services;
public interface INpcapService
{
    bool IsAvailable { get; }
    string InstallUrl { get; }
    IEnumerable<string> GetDeviceDescriptions();
}