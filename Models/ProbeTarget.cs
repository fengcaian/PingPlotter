using System;

namespace PingPlotter.Models
{
    public sealed class ProbeTarget
    {
        public string Id { get; init; } = Guid.NewGuid().ToString();
        public string HostOrIp { get; set; } = string.Empty; // 域名或 IP
        public int TcpPort { get; set; } = 80;
        public bool EnableIcmp { get; set; } = true;
        public bool EnableTcp { get; set; } = false;
        public bool EnablePcap { get; set; } = false; // 新增：是否启用 pcap 被动捕获
        public double IntervalMs { get; set; } = 2500; // 默认 2.5 ms
        public bool PerformReverseDns { get; set; } = true;
    }
}