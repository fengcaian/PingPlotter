using System;
using System.Collections.Generic;
using SharpPcap;

namespace PingPlotter.Services;
public sealed class NpcapService : INpcapService
{
    public string InstallUrl => "https://nmap.org/npcap/";

    public bool IsAvailable
    {
        get
        {
            try
            {
                var list = CaptureDeviceList.Instance;
                return list != null && list.Count > 0;
            }
            catch
            {
                return false;
            }
        }
    }

    public IEnumerable<string> GetDeviceDescriptions()
    {
        var list = CaptureDeviceList.Instance;
        if (list == null) yield break;
        foreach (var d in list)
        {
            yield return $"{d.Name} - {d.Description}";
        }
    }
}