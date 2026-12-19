using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.PeerCli;

// 地址映射传输（interop-tests/README.md），与 JVM peer-cli 的 MappedNetwork.kt 相同：同一台电脑上的两个对端各自报告一个
// 虚拟局域网接口 192.168.77.N/24，实际套接字使用回环地址 127.0.77.N。出站连接绑定本机的回环地址后连接对方的回环地址，
// 入站连接的本地 / 来源地址映射回虚拟地址，因此引擎的 AddressRules 与 LocalNetworkGuard 按生产规则检查。
// 发现（UDP）同样映射：广播 / 组播改为发给其他各端的单播（见 MappedUdpEndpoint）。

/// <summary>虚拟地址 192.168.77.N 与回环地址 127.0.77.N 的一一映射。</summary>
internal static class AddressMap
{
    public const int PrefixLength = 24;
    private const uint VirtualNet = (192u << 24) | (168u << 16) | (77u << 8);
    private const uint LoopbackNet = (127u << 24) | (77u << 8);

    /// <summary>广播 / 组播映射为单播时的对端范围：127.0.77.1–MaxPeers。</summary>
    public const int MaxPeers = 8;

    /// <summary>
    /// UDP 端口的映射：协议端口 + 1000（发现端口 42581 → 43581）。本机运行着正式客户端时，它独占 0.0.0.0:42581，
    /// 测试对端无法绑定同一端口，也不应与它互相收发公告。
    /// </summary>
    public static int UdpPort(int port) => port + 1000;

    /// <summary>除 <paramref name="self"/> 以外各端的回环地址。</summary>
    public static IReadOnlyList<IPAddress> Others(Ipv4 self) =>
        [.. Enumerable.Range(1, MaxPeers).Where(n => n != (int)(self.Bits & 0xFF)).Select(n => new IPAddress([127, 0, 77, (byte)n]))];

    public static bool IsVirtual(Ipv4 ip) => (ip.Bits & 0xFFFFFF00u) == VirtualNet && (ip.Bits & 0xFF) is >= 1 and <= 254;

    public static IPAddress? ToLoopback(Ipv4 ip) => IsVirtual(ip) ? new IPAddress([127, 0, 77, (byte)(ip.Bits & 0xFF)]) : null;

    /// <summary>127.0.77.N 映射回 192.168.77.N；其他地址原样返回（不属于虚拟子网，会被引擎拒绝）。</summary>
    public static Ipv4 ToVirtual(IPAddress? a)
    {
        if (a is null || a.AddressFamily != AddressFamily.InterNetwork)
        {
            return new Ipv4(0);
        }

        var b = a.GetAddressBytes();
        var bits = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        return (bits & 0xFFFFFF00u) == LoopbackNet ? new Ipv4(VirtualNet | (bits & 0xFF)) : new Ipv4(bits);
    }
}

/// <summary>只报告一个虚拟以太网接口；接口集合固定不变。</summary>
internal sealed class VirtualNetworkMonitor(Ipv4 address) : INetworkMonitor
{
    private readonly ObservableState<ValueList<LocalInterface>> _interfaces =
        new(new ValueList<LocalInterface>([new LocalInterface("interop0", IfaceKind.Ethernet, address, AddressMap.PrefixLength)]));

    public IObservableState<ValueList<LocalInterface>> Interfaces => _interfaces;

    public void SetFastPolling(bool enabled)
    {
    }
}

/// <summary>场景脚本对传输层的控制：限速（模拟慢速网络）、断开全部连接、字节计数。</summary>
internal sealed class NetControl
{
    private readonly ConcurrentDictionary<MappedTcpConn, byte> _live = new();
    private long _bytesPerSec;
    private long _bytesRead;
    private long _bytesWritten;

    /// <summary>每个连接写出的限速（字节/秒），0 表示不限速。</summary>
    public long BytesPerSec
    {
        get => Interlocked.Read(ref _bytesPerSec);
        set => Interlocked.Exchange(ref _bytesPerSec, value);
    }

    public long BytesRead => Interlocked.Read(ref _bytesRead);

    public long BytesWritten => Interlocked.Read(ref _bytesWritten);

    public void AddRead(long n) => Interlocked.Add(ref _bytesRead, n);

    public void AddWritten(long n) => Interlocked.Add(ref _bytesWritten, n);

    public void ResetCounters()
    {
        Interlocked.Exchange(ref _bytesRead, 0);
        Interlocked.Exchange(ref _bytesWritten, 0);
    }

    public void Register(MappedTcpConn c) => _live[c] = 0;

    public void Unregister(MappedTcpConn c) => _live.TryRemove(c, out _);

    /// <summary>立即关闭全部 TCP 连接（模拟网络中断）；返回关闭的数量。</summary>
    public int DropAll()
    {
        var all = _live.Keys.ToList();
        foreach (var c in all)
        {
            c.Close();
        }

        return all.Count;
    }
}

internal sealed class MappedTransport(Ipv4 self, NetControl control, INetworkMonitor network) : ITransport
{
    public async Task<ConnectResult> ConnectAsync(LocalInterface via, Ipv4 ip, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        var localAddr = AddressMap.ToLoopback(via.Address);
        var remoteAddr = AddressMap.ToLoopback(ip);
        if (localAddr is null)
        {
            return new ConnectResult.BindFailed(VpnSuspected: false);
        }

        if (remoteAddr is null)
        {
            return new ConnectResult.Unreachable();
        }

        var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            sock.Bind(new IPEndPoint(localAddr, 0));
        }
        catch (SocketException)
        {
            sock.Dispose();
            return new ConnectResult.BindFailed(VpnSuspected: false);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await sock.ConnectAsync(new IPEndPoint(remoteAddr, port), timeoutCts.Token).ConfigureAwait(false);
            return new ConnectResult.Ok(new MappedTcpConn(sock, control));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sock.Dispose();
            return new ConnectResult.Timeout();
        }
        catch (SocketException ex)
        {
            sock.Dispose();
            return ex.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => new ConnectResult.Refused(),
                SocketError.TimedOut => new ConnectResult.Timeout(),
                _ => new ConnectResult.Unreachable(),
            };
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            sock.Dispose();
            return new ConnectResult.Unreachable();
        }
    }

    public ITcpListener? Listen(IReadOnlyList<int> candidatePorts)
    {
        var addr = AddressMap.ToLoopback(self);
        if (addr is null)
        {
            return null;
        }

        foreach (var port in candidatePorts)
        {
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                sock.ExclusiveAddressUse = true;
                sock.Bind(new IPEndPoint(addr, port));
                sock.Listen(64);
                return new MappedTcpListener(sock, control);
            }
            catch (SocketException)
            {
                sock.Dispose();
            }
        }

        return null;
    }

    public UdpOpenResult OpenUdp(int port)
    {
        var addr = AddressMap.ToLoopback(self);
        if (addr is null)
        {
            return new UdpOpenResult.Failed($"no loopback address for {self}");
        }

        var recv = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var send = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            recv.ExclusiveAddressUse = true;
            MappedUdpEndpoint.DisableConnReset(recv);
            MappedUdpEndpoint.DisableConnReset(send);
            recv.Bind(new IPEndPoint(addr, AddressMap.UdpPort(port)));
            // 发送用单独的套接字：发往没有对端监听的回环地址时，ICMP 端口不可达不影响接收套接字
            send.Bind(new IPEndPoint(addr, 0));
            return new UdpOpenResult.Ok(new MappedUdpEndpoint(recv, send, network.Interfaces.Value[0]));
        }
        catch (SocketException e)
        {
            recv.Dispose();
            send.Dispose();
            return new UdpOpenResult.Failed(e.Message);
        }
    }
}

/// <summary>
/// UDP 发现的映射：定向广播（192.168.77.255）与组播组映射为发给 127.0.77.1–<see cref="AddressMap.MaxPeers"/> 中其他各端的单播，
/// 虚拟单播地址映射为对应的回环地址。来源地址映射回虚拟地址；接收接口与 Windows 一致报告为本端的虚拟接口。
/// </summary>
internal sealed class MappedUdpEndpoint(Socket recv, Socket send, LocalInterface iface) : IUdpEndpoint
{
    private const int SioUdpConnReset = -1744830452;
    private static readonly Ipv4 Multicast = AddressRules.ParseIpv4(ProtocolConstants.MulticastGroup)!.Value;
    private readonly byte[] _buffer = new byte[65_535];

    public static void DisableConnReset(Socket s)
    {
        try
        {
            s.IOControl(SioUdpConnReset, [0], null);
        }
        catch (SocketException)
        {
        }
    }

    public async ValueTask<Datagram?> ReceiveAsync(CancellationToken ct = default)
    {
        while (true)
        {
            SocketReceiveFromResult r;
            try
            {
                r = await recv.ReceiveFromAsync(_buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted or SocketError.NotSocket)
            {
                return null;
            }
            catch (SocketException)
            {
                continue;
            }

            var from = (IPEndPoint)r.RemoteEndPoint;
            return new Datagram(Bytes.Of(_buffer.AsSpan(0, r.ReceivedBytes)), AddressMap.ToVirtual(from.Address), from.Port, iface);
        }
    }

    public async ValueTask<bool> SendAsync(LocalInterface via, Ipv4 dst, int port, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        IReadOnlyList<IPAddress> targets = dst == via.Broadcast || dst == Multicast
            ? AddressMap.Others(via.Address)
            : AddressMap.ToLoopback(dst) is { } one ? [one] : [];
        var ok = false;
        foreach (var t in targets)
        {
            try
            {
                await send.SendToAsync(data, SocketFlags.None, new IPEndPoint(t, AddressMap.UdpPort(port)), ct).ConfigureAwait(false);
                ok = true;
            }
            catch (SocketException)
            {
                // 对方未监听等：与真实网络一样只是丢包
            }
        }

        return ok;
    }

    public void Close()
    {
        recv.Dispose();
        send.Dispose();
    }
}

internal sealed class MappedTcpConn : ITcpConn
{
    private const int ThrottleSlice = 16 * 1024;
    private const long ThrottleMinSleepMs = 20;
    private readonly Socket _sock;
    private readonly NetControl _control;
    private int _closed;

    /// <summary>限速时下一次可以写出的时刻（Stopwatch 时间戳）；写出由引擎单线程进行，不需要同步。</summary>
    private long _nextFree;

    public MappedTcpConn(Socket sock, NetControl control)
    {
        _sock = sock;
        _control = control;
        _sock.NoDelay = true;
        var l = (IPEndPoint)sock.LocalEndPoint!;
        var r = (IPEndPoint)sock.RemoteEndPoint!;
        Local = new SocketAddr(AddressMap.ToVirtual(l.Address), l.Port);
        Remote = new SocketAddr(AddressMap.ToVirtual(r.Address), r.Port);
        control.Register(this);
    }

    public SocketAddr Local { get; }

    public SocketAddr Remote { get; }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return -1;
        }

        try
        {
            var n = await _sock.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return -1;
            }

            _control.AddRead(n);
            return n;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    public async ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return false;
        }

        try
        {
            var sent = 0;
            while (sent < data.Length)
            {
                var rate = _control.BytesPerSec;
                var slice = rate > 0 ? Math.Min(ThrottleSlice, data.Length - sent) : data.Length - sent;
                var end = sent + slice;
                while (sent < end)
                {
                    var n = await _sock.SendAsync(data[sent..end], SocketFlags.None, ct).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        return false;
                    }

                    sent += n;
                    _control.AddWritten(n);
                }

                if (rate > 0)
                {
                    // 按累计的“欠账”睡眠：Windows 计时器精度约 15 ms，每块都睡会让实际速率远低于设定值
                    var now = Stopwatch.GetTimestamp();
                    _nextFree = Math.Max(_nextFree, now) + (slice * Stopwatch.Frequency / rate);
                    var debtMs = (_nextFree - now) * 1000 / Stopwatch.Frequency;
                    if (debtMs >= ThrottleMinSleepMs)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(debtMs), ct).ConfigureAwait(false);
                    }
                }
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _control.Unregister(this);
            try
            {
                _sock.Shutdown(SocketShutdown.Both);
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }

            _sock.Dispose();
        }
    }
}

internal sealed class MappedTcpListener(Socket sock, NetControl control) : ITcpListener
{
    private int _closed;

    public int Port { get; } = ((IPEndPoint)sock.LocalEndPoint!).Port;

    public async ValueTask<ITcpConn?> AcceptAsync(CancellationToken ct = default)
    {
        while (Volatile.Read(ref _closed) == 0)
        {
            Socket client;
            try
            {
                client = await sock.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                if (Volatile.Read(ref _closed) != 0)
                {
                    return null;
                }

                await Task.Delay(100, ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                return new MappedTcpConn(client, control);
            }
            catch (Exception)
            {
                client.Dispose();
            }
        }

        return null;
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            sock.Dispose();
        }
    }
}
