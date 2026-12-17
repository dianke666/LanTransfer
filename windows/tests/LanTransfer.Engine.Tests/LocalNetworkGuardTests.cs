using LanTransfer.Domain;
using LanTransfer.Engine.Ports;
using LanTransfer.Testing;
using Xunit;

namespace LanTransfer.Engine.Tests;

/// <summary>入站来源检查（需求 2.9，AU-L14），与 Kotlin 侧 LocalNetworkGuardTest 对应。</summary>
public sealed class LocalNetworkGuardTests
{
    [Fact]
    public void AU_L14_inbound_on_an_address_that_is_not_a_local_interface_is_rejected_even_from_a_lan_source()
    {
        var wlan = Kit.Iface("wlan0", 192, 168, 1, 3);
        var guard = new LocalNetworkGuard(new UnusedTransport(), new FakeNetworkMonitor([wlan]));
        var peer = new SocketAddr(Ipv4.Of(192, 168, 1, 50), 40000);

        // 从局域网接口进来：接受，并记下接口
        Assert.Equal(wlan, guard.AcceptInbound(new Conn(new SocketAddr(wlan.Address, 53318), peer))?.Via);

        // 从 VPN 的虚拟接口（10.8.0.2）进来，来源地址恰好与局域网同段：拒绝
        Assert.Null(guard.AcceptInbound(new Conn(new SocketAddr(Ipv4.Of(10, 8, 0, 2), 53318), peer)));

        // 拿不到本地地址时退回按来源判断
        var unknown = guard.AcceptInbound(new Conn(new SocketAddr(new Ipv4(0), 53318), peer));
        Assert.NotNull(unknown);
        Assert.Null(unknown.Via);
        Assert.Null(guard.AcceptInbound(new Conn(new SocketAddr(new Ipv4(0), 53318), new SocketAddr(Ipv4.Of(192, 168, 2, 50), 40000))));
    }

    private sealed class Conn(SocketAddr local, SocketAddr remote) : ITcpConn
    {
        public SocketAddr Local { get; } = local;

        public SocketAddr Remote { get; } = remote;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => ValueTask.FromResult(-1);

        public ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) => ValueTask.FromResult(false);

        public void Close()
        {
        }
    }

    private sealed class UnusedTransport : ITransport
    {
        public Task<ConnectResult> ConnectAsync(LocalInterface via, Ipv4 ip, int port, TimeSpan timeout, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ITcpListener? Listen(IReadOnlyList<int> candidatePorts) => null;

        public UdpOpenResult OpenUdp(int port) => throw new NotSupportedException();
    }
}
