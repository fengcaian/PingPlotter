using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PingPlotter.Models
{
    public sealed class ProbeResult
    {
        public string TargetId { get; init; } = string.Empty;
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public ProbeProtocol Protocol { get; init; }
        public int? Ttl { get; init; } // traceroute 时的跳数
        public bool Success { get; init; }
        public long? RttMs { get; init; } // 毫秒
        public string? RemoteIp { get; init; }
        public string? Details { get; init; } // 错误或附加信息

        // 新增：每跳的丢包率（0..100）
        public double? LossPercent { get; init; }

        // 新增：采样的 RTT 列表（毫秒），用于 UI 做进一步统计或展示
        public long[]? RttSamples { get; init; }

        // 新增：反向 DNS 解析得到的主机名（若开启）
        public string? HopName { get; init; }
    }
    public enum ProbeProtocol { ICMP, TCP }
}
