using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using PacketDotNet;
using SharpPcap;
using SharpPcap.LibPcap;
using PingPlotter.Models;

namespace PingPlotter.Services;
/// <summary>
/// 基于 SharpPcap + PacketDotNet 的被动 pcap RTT 估算实现（兼容 SharpPcap v6.x + PacketDotNet v1.4.x）。
/// 原理：捕获本机发出的 SYN（outgoing）并记录本地源端口与时间；当捕获到来自目标的 SYN+ACK（incoming）时，根据端口匹配计算 RTT 并写入 ChannelWriter。
/// 备注：需要 Npcap 且以管理员权限运行以捕获本地接口数据包。若无设备将把错误信息写入 channel（不会抛异常）。
/// </summary>
public sealed class PcapProbeService : IProbeService
{
    private readonly ConcurrentDictionary<string, (ICaptureDevice Device, CancellationTokenSource Cts, Task Task, ConcurrentDictionary<int, DateTime> SentSyns)> _sessions = new();
    private readonly IReadOnlyCollection<IPAddress> _localAddresses;

    public PcapProbeService()
    {
        _localAddresses = NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a != null)
            .ToList()
            .AsReadOnly();
    }

    public bool IsRunning(string targetId) => _sessions.ContainsKey(targetId);

    public async Task StopAsync(string targetId)
    {
        if (_sessions.TryRemove(targetId, out var s))
        {
            try { s.Cts.Cancel(); } catch { }
            try { s.Device.StopCapture(); } catch { }
            try { s.Device.Close(); } catch { }
            try { await s.Task.ConfigureAwait(false); } catch { }
            try { s.Cts.Dispose(); } catch { }
        }
    }

    public Task StartAsync(ProbeTarget target, ChannelWriter<ProbeResult> output, CancellationToken token)
    {
        if (target is null) throw new ArgumentNullException(nameof(target));
        if (output is null) throw new ArgumentNullException(nameof(output));
        if (IsRunning(target.Id)) return Task.CompletedTask;

        // 获取设备列表（SharpPcap CaptureDeviceList）
        var devices = CaptureDeviceList.Instance;
        if (devices == null || devices.Count == 0)
        {
            var err = new ProbeResult
            {
                TargetId = target.Id,
                Timestamp = DateTimeOffset.UtcNow,
                Protocol = ProbeProtocol.TCP,
                Success = false,
                Details = "Npcap / capture devices not available. Install Npcap and run as Administrator."
            };
            _ = output.WriteAsync(err, token);
            return Task.CompletedTask;
        }

        // 选择首个看起来有 IPv4 地址的设备（best effort）
        ICaptureDevice? device = null;
        foreach (var d in devices)
        {
            try
            {
                // 若此设备具有 Addresses 属性并至少有一个 IPv4 地址，则优先选择
                if (d is LibPcapLiveDevice lib && lib.Addresses?.Any(a => a.Addr?.ipAddress != null && a.Addr.ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) == true)
                {
                    device = d;
                    break;
                }
            }
            catch { /* ignore */ }
        }
        device ??= devices[0];

        var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var sentSyns = new ConcurrentDictionary<int, DateTime>();

        var captureTask = Task.Run(() =>
        {
            try
            {
                // BPF 过滤，限制到目标 host（可以是域名或 IP）
                var filter = $"tcp and host {target.HostOrIp}";
                // Open: 使用 DeviceModes（SharpPcap v6 API），read timeout (ms)
                try
                {
                    // extension method Open is available via SharpPcap.CaptureDeviceExtensions
                    device.Open(DeviceModes.Promiscuous, 1000);
                }
                catch
                {
                    // 尝试使用 Open() 无参或其他重载
                    try { device.Open(); } catch { }
                }

                try { device.Filter = filter; } catch { /* best-effort */ }

                // 事件处理：SharpPcap v6 使用 PacketArrivalEventHandler / PacketCapture 参数
                void Handler(object? sender, PacketCapture e)
                {
                    try
                    {
                        // 获取 RawCapture（PacketCapture.GetPacket）
                        var raw = e.GetPacket();
                        if (raw == null) return;

                        // 用 PacketDotNet 解析
                        var packet = Packet.ParsePacket(raw.LinkLayerType, raw.Data);
                        if (packet == null) return;

                        // 提取 IP 与 TCP
                        var ipPacket = packet.Extract<IPPacket>();
                        if (ipPacket == null) return;

                        var tcp = packet.Extract<TcpPacket>();
                        if (tcp == null) return;

                        var src = ipPacket.SourceAddress;
                        var dst = ipPacket.DestinationAddress;

                        // outgoing SYN from local -> target: SYN && !ACK
                        if (IsLocalAddress(src) && dst.ToString() == target.HostOrIp && tcp.Synchronize && !tcp.Acknowledgment)
                        {
                            var sport = tcp.SourcePort;
                            sentSyns[sport] = raw.Timeval.Date;
                            return;
                        }

                        // incoming SYN+ACK from target -> local: SYN && ACK
                        if (src.ToString() == target.HostOrIp && IsLocalAddress(dst) && tcp.Synchronize && tcp.Acknowledgment)
                        {
                            var dport = tcp.DestinationPort; // local source port
                            if (sentSyns.TryRemove(dport, out var sendTime))
                            {
                                var rtt = (long)(raw.Timeval.Date - sendTime).TotalMilliseconds;
                                var result = new ProbeResult
                                {
                                    TargetId = target.Id,
                                    Timestamp = DateTimeOffset.UtcNow,
                                    Protocol = ProbeProtocol.TCP,
                                    Success = true,
                                    RttMs = rtt,
                                    RemoteIp = src.ToString(),
                                    Details = "SYN+ACK observed via pcap"
                                };
                                _ = output.TryWrite(result);
                            }
                        }
                    }
                    catch
                    {
                        // 忽略单个包解析错误
                    }
                }

                device.OnPacketArrival += Handler;
                device.StartCapture();

                // 保持运行直到取消
                while (!cts.IsCancellationRequested)
                {
                    Thread.Sleep(200);
                }

                try { device.StopCapture(); } catch { }
                device.OnPacketArrival -= Handler;
            }
            catch (Exception ex)
            {
                var err = new ProbeResult
                {
                    TargetId = target.Id,
                    Timestamp = DateTimeOffset.UtcNow,
                    Protocol = ProbeProtocol.TCP,
                    Success = false,
                    Details = $"Pcap capture failed: {ex.Message}"
                };
                _ = output.TryWrite(err);
            }
            finally
            {
                try { device.Close(); } catch { }
            }
        }, CancellationToken.None);

        if (!_sessions.TryAdd(target.Id, (device, cts, captureTask, sentSyns)))
        {
            try { cts.Cancel(); } catch { }
            try { device.Close(); } catch { }
        }

        // 返回快速（捕获在后台运行）
        return Task.CompletedTask;
    }

    private bool IsLocalAddress(IPAddress a)
    {
        if (a == null) return false;
        foreach (var la in _localAddresses)
        {
            if (la.Equals(a)) return true;
        }
        return false;
    }
}