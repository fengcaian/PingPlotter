using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using PacketDotNet;
using SharpPcap;
using SharpPcap.LibPcap;
using PingPlotter.Models;

namespace PingPlotter.Services;

public sealed class TracerouteProbeService : IProbeService
{
    private readonly Dictionary<string, CancellationTokenSource> _running = new();
    // pending probes keyed by source port -> TCS that completes when a response is captured
    private readonly ConcurrentDictionary<int, TaskCompletionSource<CaptureResponse>> _pendingProbes = new();

    public bool IsRunning(string targetId) => _running.ContainsKey(targetId);

    public Task StopAsync(string targetId)
    {
        if (_running.TryGetValue(targetId, out var cts))
        {
            try { cts.Cancel(); } catch { }
            _running.Remove(targetId);
        }
        return Task.CompletedTask;
    }

    public Task StartAsync(ProbeTarget target, ChannelWriter<ProbeResult> output, CancellationToken token)
    {
        if (target == null) throw new ArgumentNullException(nameof(target));
        if (output == null) throw new ArgumentNullException(nameof(output));
        if (IsRunning(target.Id)) return Task.CompletedTask;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _running[target.Id] = cts;

        _ = Task.Run(async () =>
        {
            ICaptureDevice? device = null;
            try
            {
                // 选择捕获设备（与 PcapProbeService 同类策略）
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
                    _ = output.TryWrite(err);
                    return;
                }

                foreach (var d in devices)
                {
                    try
                    {
                        if (d is LibPcapLiveDevice lib && lib.Addresses?.Any(a => a.Addr?.ipAddress != null &&
                            a.Addr.ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) == true)
                        {
                            device = d;
                            break;
                        }
                    }
                    catch { }
                }
                device ??= devices[0];

                // 打开设备并设置 BPF 过滤（捕获 ICMP 与与目标相关的 TCP）
                try { device.Open(DeviceModes.Promiscuous, 1000); } catch { device.Open(); }
                try { device.Filter = $"icmp or tcp and host {target.HostOrIp}"; } catch { }

                // 捕获处理
                void Handler(object? sender, PacketCapture e)
                {
                    try
                    {
                        var raw = e.GetPacket();
                        if (raw == null) return;
                        var p = Packet.ParsePacket(raw.LinkLayerType, raw.Data);
                        var ip = p.Extract<IPv4Packet>();
                        if (ip == null) return;

                        // 1) TCP responses from remote (SYN+ACK or RST) — 目标到本地，直接匹配目的端口(本地源端口)
                        var tcp = p.Extract<TcpPacket>();
                        if (tcp != null)
                        {
                            int dstPort = tcp.DestinationPort;
                            if (_pendingProbes.TryRemove(dstPort, out var tcs))
                            {
                                var resp = new CaptureResponse
                                {
                                    Responder = ip.SourceAddress,
                                    Timestamp = raw.Timeval.Date,
                                    // 判断 final 响应：SYN+ACK 或 RST（使用兼容性函数判断 RST）
                                    IsFinal = (tcp.Synchronize && tcp.Acknowledgment) || IsTcpReset(tcp)
                                };
                                _ = tcs.TrySetResult(resp);
                            }
                            return;
                        }

                        // 2) ICMP Time Exceeded (type 11) — 从中解析内层 IP/TCP 以匹配原始源端口
                        var icmp = p.Extract<IcmpV4Packet>();
                        if (icmp != null)
                        {
                            int icmpType = GetIcmpV4Type(icmp);
                            if (icmpType == 11) // Time Exceeded
                            {
                                var inner = icmp.PayloadPacket?.Extract<IPv4Packet>();
                                if (inner != null)
                                {
                                    var innerTcp = inner.Extract<TcpPacket>();
                                    if (innerTcp != null)
                                    {
                                        int originalSrcPort = innerTcp.SourcePort;
                                        if (_pendingProbes.TryRemove(originalSrcPort, out var tcs))
                                        {
                                            var resp = new CaptureResponse
                                            {
                                                Responder = ip.SourceAddress, // router that sent ICMP
                                                Timestamp = raw.Timeval.Date,
                                                IsFinal = false
                                            };
                                            _ = tcs.TrySetResult(resp);
                                        }
                                    }
                                }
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

                // 本实现尝试使用单一固定源端口（Paris 风格）以减少 ECMP 导致的路径变化
                var rand = new Random();
                int sourcePort = rand.Next(33434, 61000);

                // 获取本机用于发向目标的本地 IPv4 地址（选择第一个非环回地址）
                IPAddress localIp = GetLocalIpv4ForTarget(device, target.HostOrIp) ?? IPAddress.Any;

                const int maxHops = 30;
                int probesPerHop = 3;
                int timeoutMs = 2000;
                int interProbeDelayMs = 150;

                while (!cts.Token.IsCancellationRequested)
                {
                    for (int ttl = 1; ttl <= maxHops && !cts.Token.IsCancellationRequested; ttl++)
                    {
                        var rtts = new List<long>();
                        var responders = new List<string>();
                        int timeouts = 0;

                        for (int p = 0; p < probesPerHop && !cts.Token.IsCancellationRequested; p++)
                        {
                            // 为每次探测创建 TCS
                            var tcsProbe = new TaskCompletionSource<CaptureResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

                            // 尝试把 tcs 加入 pending 映射，若冲突换端口并重试几次
                            int attempts = 0;
                            while (attempts < 5)
                            {
                                if (_pendingProbes.TryAdd(sourcePort, tcsProbe)) break;
                                sourcePort = rand.Next(33434, 61000);
                                attempts++;
                            }
                            if (attempts >= 5)
                            {
                                // 极少发生：无法找到空闲端口，计为超时
                                timeouts++;
                                continue;
                            }

                            DateTime sendTime = DateTime.UtcNow;
                            try
                            {
                                // 创建 socket，绑定到固定 sourcePort（Paris）
                                using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
                                {
                                    NoDelay = true
                                };
                                try
                                {
                                    sock.Bind(new IPEndPoint(localIp, sourcePort));
                                }
                                catch
                                {
                                    // 绑定失败（端口被占），移除 pending 并跳过本次探测
                                    _pendingProbes.TryRemove(sourcePort, out var _);
                                    timeouts++;
                                    continue;
                                }

                                // 设置 TTL
                                try { sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.IpTimeToLive, ttl); } catch { }

                                sock.Blocking = false;

                                var connectTask = sock.ConnectAsync(target.HostOrIp, target.TcpPort);

                                // 三路竞态：connectTask、pcap 捕获任务、超时
                                var whenAny = await Task.WhenAny(connectTask, tcsProbe.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);

                                if (whenAny == tcsProbe.Task)
                                {
                                    // 捕获器先到
                                    CaptureResponse resp;
                                    try { resp = await tcsProbe.Task.ConfigureAwait(false); }
                                    catch
                                    {
                                        timeouts++;
                                        continue;
                                    }
                                    var rtt = (long)(resp.Timestamp - sendTime).TotalMilliseconds;
                                    rtts.Add(rtt);
                                    responders.Add(resp.Responder.ToString());
                                }
                                else if (whenAny == connectTask)
                                {
                                    // connectTask 先到，检查是否成功连接
                                    try
                                    {
                                        await connectTask.ConfigureAwait(false);
                                        if (sock.Connected)
                                        {
                                            DateTime recv = DateTime.UtcNow;
                                            var rtt = (long)(recv - sendTime).TotalMilliseconds;
                                            rtts.Add(rtt);
                                            responders.Add(target.HostOrIp);
                                        }
                                        else
                                        {
                                            timeouts++;
                                        }
                                    }
                                    catch
                                    {
                                        timeouts++;
                                    }
                                }
                                else
                                {
                                    // 超时
                                    timeouts++;
                                }

                                try { sock.Close(); } catch { }
                            }
                            catch
                            {
                                // 发送失败计为超时
                                timeouts++;
                            }
                            finally
                            {
                                // 确保 pending 被移除以避免泄漏
                                _pendingProbes.TryRemove(sourcePort, out var _);
                            }

                            // 小间隔
                            try { await Task.Delay(interProbeDelayMs, cts.Token).ConfigureAwait(false); } catch { }
                        } // probes per hop

                        // 统计并准备结果
                        int total = probesPerHop;
                        int success = total - timeouts;
                        double lossPercent = total == 0 ? 100.0 : (timeouts * 100.0 / (double)total);

                        long? rttStatistic = null;
                        if (rtts.Count > 0)
                        {
                            var sorted = rtts.OrderBy(x => x).ToArray();
                            rttStatistic = sorted[sorted.Length / 2];
                        }

                        string hopIp = responders.GroupBy(x => x).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? "";

                        var details = $"loss={lossPercent:F1}%, probes={total}, success={success}, rtts=[{string.Join(',', rtts)}]";

                        // 可选：反向 DNS（如果 ProbeTarget.PerformReverseDns 为 true）
                        string? hopName = null;
                        if (target.PerformReverseDns && !string.IsNullOrEmpty(hopIp))
                        {
                            try
                            {
                                var entry = await Dns.GetHostEntryAsync(hopIp).ConfigureAwait(false);
                                if (!string.IsNullOrEmpty(entry.HostName))
                                    hopName = entry.HostName;
                            }
                            catch { /* ignore DNS failures */ }
                        }

                        var result = new ProbeResult
                        {
                            TargetId = target.Id,
                            Timestamp = DateTimeOffset.UtcNow,
                            Protocol = ProbeProtocol.TCP,
                            Success = success > 0,
                            Ttl = ttl,
                            RttMs = rttStatistic,
                            RemoteIp = hopIp,
                            Details = details,
                            // 填充新增字段
                            LossPercent = lossPercent,
                            RttSamples = rtts.Count > 0 ? rtts.ToArray() : null,
                            HopName = hopName
                        };

                        _ = output.TryWrite(result);

                        // 如果到达目标则停止本轮 traceroute
                        if (!string.IsNullOrEmpty(hopIp) && string.Equals(hopIp, target.HostOrIp, StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }
                    } // ttl loop

                    // 等待下一轮（使用 target.IntervalMs 或默认 2500ms）
                    int waitMs = (int)Math.Max(100, target.IntervalMs > 0 ? target.IntervalMs : 2500);
                    try { await Task.Delay(waitMs, cts.Token).ConfigureAwait(false); } catch { }
                } // while running
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                var err = new ProbeResult
                {
                    TargetId = target.Id,
                    Timestamp = DateTimeOffset.UtcNow,
                    Protocol = ProbeProtocol.TCP,
                    Success = false,
                    Details = $"TCP traceroute failed: {ex.Message}"
                };
                _ = output.TryWrite(err);
            }
            finally
            {
                try
                {
                    if (device != null)
                    {
                        try { device.StopCapture(); } catch { }
                        try { device.Close(); } catch { }
                    }
                }
                catch { }
                _running.Remove(target.Id);
                // 清理 pending probes
                foreach (var kv in _pendingProbes)
                {
                    kv.Value.TrySetCanceled();
                }
                _pendingProbes.Clear();
            }
        }, CancellationToken.None);

        return Task.CompletedTask;
    }

    // 获取用于对目标发包的本地 IPv4 地址（best-effort：从设备地址中挑选）
    private static IPAddress? GetLocalIpv4ForTarget(ICaptureDevice device, string targetHostOrIp)
    {
        try
        {
            if (device is LibPcapLiveDevice lib)
            {
                var addr = lib.Addresses?
                    .Select(a => a.Addr?.ipAddress)
                    .FirstOrDefault(ip => ip != null && ip.AddressFamily == AddressFamily.InterNetwork);
                return addr;
            }
        }
        catch { }
        // 回退：查找第一个非回环 IPv4 地址
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    return ua.Address;
            }
        }
        return null;
    }

    // 兼容地获取 IcmpV4Packet 的 Type（不同 PacketDotNet 版本字段名可能不同）
    private static int GetIcmpV4Type(IcmpV4Packet icmp)
    {
        if (icmp == null) return -1;
        try
        {
            var t = icmp.GetType();
            // 常见属性名尝试顺序
            var prop = t.GetProperty("Type");
            if (prop != null)
            {
                var v = prop.GetValue(icmp);
                if (v is Enum) return Convert.ToInt32(v);
                return Convert.ToInt32(v);
            }
            prop = t.GetProperty("TypeCode");
            if (prop != null)
            {
                var v = prop.GetValue(icmp);
                if (v is Enum) return Convert.ToInt32(v);
                return Convert.ToInt32(v);
            }
            prop = t.GetProperty("IcmpType");
            if (prop != null)
            {
                var v = prop.GetValue(icmp);
                if (v != null) return Convert.ToInt32(v);
            }

            // 回退到读取前几个字节（若可用）
            prop = t.GetProperty("Bytes") ?? t.GetProperty("RawData") ?? t.GetProperty("Header");
            if (prop != null)
            {
                var b = prop.GetValue(icmp);
                if (b is byte[] arr && arr.Length > 0) return arr[0];
                if (b is Array arr2 && arr2.Length > 0) return Convert.ToInt32(arr2.GetValue(0));
            }
        }
        catch { }
        return -1;
    }

    // 判断 TcpPacket 是否包含 RST（兼容不同 PacketDotNet 版本）
    private static bool IsTcpReset(TcpPacket tcp)
    {
        if (tcp == null) return false;
        try
        {
            var type = tcp.GetType();

            // 常见直接属性名：Rst / Reset
            var prop = type.GetProperty("Rst");
            if (prop != null && prop.PropertyType == typeof(bool))
                return (bool)prop.GetValue(tcp)!;

            prop = type.GetProperty("Reset");
            if (prop != null && prop.PropertyType == typeof(bool))
                return (bool)prop.GetValue(tcp)!;

            // 常见 Flags 属性（枚举或数值），RST 位通常是 0x04
            prop = type.GetProperty("Flags");
            if (prop != null)
            {
                var flags = prop.GetValue(tcp);
                if (flags != null)
                {
                    try
                    {
                        long numeric = Convert.ToInt64(flags);
                        if ((numeric & 0x04) != 0) return true;
                    }
                    catch
                    {
                        var s = flags.ToString() ?? "";
                        if (s.IndexOf("RST", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            s.IndexOf("Reset", StringComparison.OrdinalIgnoreCase) >= 0)
                            return true;
                    }
                }
            }

            prop = type.GetProperty("ControlBits");
            if (prop != null)
            {
                try
                {
                    var cb = prop.GetValue(tcp);
                    long numeric = Convert.ToInt64(cb);
                    if ((numeric & 0x04) != 0) return true;
                }
                catch { }
            }
        }
        catch { /* 安全回退 */ }

        return false;
    }

    // capture handler -> probe response container
    private sealed class CaptureResponse
    {
        public IPAddress Responder { get; set; } = IPAddress.Any;
        public DateTime Timestamp { get; set; }
        public bool IsFinal { get; set; }
    }
}