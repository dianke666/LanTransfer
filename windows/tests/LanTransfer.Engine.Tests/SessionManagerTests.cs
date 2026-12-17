using LanTransfer.Domain;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;
using LanTransfer.Testing;
using Xunit;

namespace LanTransfer.Engine.Tests;

/// <summary>SessionManager 的单元测试（任务 15.8，与 Kotlin 侧 SessionManagerTest 对应）：建立 Session、E1 每一种 OpenFailure、预算阈值、端口回退、断开检测。</summary>
public sealed class SessionManagerTests
{
    private static readonly LocalInterface IfA = Kit.Iface("wlan0", 192, 168, 1, 2);
    private static readonly LocalInterface IfB = Kit.Iface("wlan0", 192, 168, 1, 3);

    private static TextAck AckOf(int n) => new(new MessageId(Bytes16.Of(Enumerable.Repeat((byte)n, 16).ToArray())));

    /// <summary>两台设备 A（ID 较小）与 B，B 已在监听。</summary>
    private sealed class Pair2
    {
        public Pair2(SessionTimings? timings = null, ProtocolVersion? bVersion = null)
        {
            Net = new InMemoryNetwork(Clock.Time);
            A = new TestDevice("A", 1, IfA, Net, Clock, timings: timings);
            B = new TestDevice("B", 2, IfB, Net, Clock, timings: timings, version: bVersion);
            B.Listen();
        }

        public FakeClock Clock { get; } = new();

        public InMemoryNetwork Net { get; }

        public TestDevice A { get; }

        public TestDevice B { get; }

        public void MutualTrust()
        {
            A.Trusts(B);
            B.Trusts(A);
        }
    }

    private static async Task<Session> OpenOk(TestDevice from, Target target) =>
        Assert.IsType<OpenResult.Ok>(await Kit.Within(from.Manager.OpenAsync(target))).Session;

    // ---- 建立 Session ----

    [Fact]
    public async Task Mutual_trust_registers_same_connection_on_both_sides_and_messages_flow()
    {
        var p = new Pair2();
        p.MutualTrust();
        var s = await OpenOk(p.A, new Target.Device(p.B.Id));
        await Kit.WaitUntilAsync(() => p.B.Manager.GetSession(p.A.Id) is not null, "B registers");
        var sb = p.B.Manager.GetSession(p.A.Id)!;
        Assert.Equal(new PeerIdentity(p.B.Id, "B", p.B.Type, p.B.PublicKey), s.Peer);
        Assert.Equal(p.A.Id, sb.Peer.DeviceId);
        Assert.Equal(s.Connection.Local, sb.Connection.Remote);
        Assert.Equal(p.A.Id, s.Initiator);
        Assert.Equal(p.A.Id, sb.Initiator);
        Assert.True(s.Send(AckOf(1)));
        Assert.Equal(AckOf(1), await sb.Incoming.ReadAsync(Kit.Ct));
        Assert.True(sb.Send(AckOf(2), Priority.Text));
        Assert.Equal(AckOf(2), await s.Incoming.ReadAsync(Kit.Ct));
        Assert.Equal(new[] { p.B.Id }, p.A.Manager.Sessions.Value.Keys);
        Assert.Equal(IfB.Address, p.A.Trust.Get(p.B.Id)!.LastAddress);
        Assert.Equal(42580, p.A.Trust.Get(p.B.Id)!.LastPort);
        Assert.True(p.A.Transport.Monitor.FastPolling);
        Assert.Same(s, Assert.IsType<OpenResult.Ok>(await p.A.Manager.OpenAsync(new Target.Device(p.B.Id))).Session);
        Assert.Single(p.Net.Connections);
    }

    [Fact]
    public async Task Device_open_right_after_the_connection_closed_does_not_return_the_closed_session()
    {
        var p = new Pair2();
        p.MutualTrust();
        var s = await OpenOk(p.A, new Target.Device(p.B.Id));
        await Kit.WaitUntilAsync(() => p.B.Manager.GetSession(p.A.Id) is not null, "B registers");

        // 连接状态刚变为 Closed 时（Closed 任务尚未完成，注销它的关闭回调还没排上）发起 open：
        // 不能把表中这个已关闭的 Session 当作可用的返回，而是重新建立连接
        Task<OpenResult>? inWindow = null;
        var stillRegistered = false;
        using (s.Connection.State.Subscribe(st =>
        {
            if (st is ConnState.Closed && inWindow is null)
            {
                stillRegistered = ReferenceEquals(p.A.Manager.GetSession(p.B.Id), s);
                inWindow = p.A.Manager.OpenAsync(new Target.Device(p.B.Id));
            }
        }))
        {
            s.Connection.Close(new CloseReason.PeerClosed(null));
        }

        Assert.True(stillRegistered);
        var again = Assert.IsType<OpenResult.Ok>(await Kit.Within(inWindow!)).Session;
        Assert.NotSame(s, again);
        Assert.True(again.IsOpen);
        await Kit.WaitUntilAsync(() => ReferenceEquals(p.A.Manager.GetSession(p.B.Id), again), "new session stays registered");
    }

    [Fact]
    public async Task Trusted_name_is_updated_after_authentication_and_close_unregisters_both_sides()
    {
        var p = new Pair2();
        p.A.Trusts(p.B, displayName: "旧名称");
        p.B.Trusts(p.A);
        await OpenOk(p.A, new Target.Device(p.B.Id));
        Assert.Equal("B", p.A.Trust.Get(p.B.Id)!.DisplayName);
        await Kit.WaitUntilAsync(() => p.B.Manager.GetSession(p.A.Id) is not null, "B registers");
        var sb = p.B.Manager.GetSession(p.A.Id)!;
        await p.A.Manager.CloseAsync(p.B.Id, SessionCloseReason.Normal).WaitAsync(TimeSpan.FromSeconds(10), Kit.Ct);
        Assert.Equal(new CloseReason.PeerClosed(SessionCloseReason.Normal), await Kit.Within(sb.Closed));
        await Kit.WaitUntilAsync(() => p.A.Manager.Sessions.Value.Count == 0 && p.B.Manager.Sessions.Value.Count == 0, "unregistered");
        await Kit.WaitUntilAsync(() => !p.A.Transport.Monitor.FastPolling, "slow polling");
    }

    [Fact]
    public async Task Untrusted_peer_yields_pending_pair_connections_that_promote_to_sessions_after_pair_complete()
    {
        var p = new Pair2();
        var mine = Assert.IsType<OpenResult.Pairing>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Address(IfB.Address, p.B.Port)))).Connection;
        Assert.Equal(Intent.Pair, mine.Intent);
        Assert.Equal(Role.Initiator, mine.Role);
        var theirs = await p.B.Manager.PendingInbound.ReadAsync(Kit.Ct);
        Assert.Equal(Intent.Pair, theirs.Intent);
        Assert.Equal(p.A.Id, theirs.Peer.DeviceId);
        var req = new PairRequest(Bytes.Of(Enumerable.Repeat((byte)1, 32).ToArray()));
        mine.Send(req);
        Assert.Equal(req, await theirs.Incoming.ReadAsync(Kit.Ct));
        Assert.Empty(p.A.Manager.Sessions.Value);
        theirs.ExpectComplete();
        mine.Send(PairComplete.Instance);
        Assert.Equal(PairComplete.Instance, await theirs.Incoming.ReadAsync(Kit.Ct));
        var sb = theirs.Promote()!;
        var sa = mine.Promote()!;
        Assert.Equal(p.A.Id, sa.Initiator);
        Assert.Equal(p.A.Id, sb.Initiator);
        sa.Send(AckOf(3));
        Assert.Equal(AckOf(3), await sb.Incoming.ReadAsync(Kit.Ct));
        Assert.Null(p.A.Trust.Get(p.B.Id)); // 信任由 PairingService 写入，SessionManager 不写
    }

    [Fact]
    public async Task Pending_violation_gets_not_trusted_and_pairing_consumer_never_sees_it()
    {
        var p = new Pair2();
        var mine = Assert.IsType<OpenResult.Pairing>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Address(IfB.Address, p.B.Port)))).Connection;
        var theirs = await p.B.Manager.PendingInbound.ReadAsync(Kit.Ct);
        mine.Send(AckOf(9));
        Assert.Equal(new SessionResult(SessionResultCode.NotTrusted), await mine.Incoming.ReadAsync(Kit.Ct));
        Assert.Equal(new CloseReason.PendingViolation(), await Kit.Within(theirs.Closed));
        Assert.False(await theirs.Incoming.WaitToReadAsync(Kit.Ct));
        Assert.Equal(new CloseReason.PeerClosed(null), await Kit.Within(mine.Closed));
    }

    [Fact]
    public async Task Unpaired_peer_sending_pair_complete_does_not_activate_the_pending_connection()
    {
        var p = new Pair2();
        var mine = Assert.IsType<OpenResult.Pairing>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Address(IfB.Address, p.B.Port)))).Connection;
        var theirs = await p.B.Manager.PendingInbound.ReadAsync(Kit.Ct);
        var req = new PairRequest(Bytes.Of(Enumerable.Repeat((byte)1, 32).ToArray()));
        mine.Send(req);
        mine.Send(PairComplete.Instance);
        mine.Send(AckOf(5));

        // 接收方的配对状态机没有在等待 PAIR_COMPLETE：按协议错误关闭（D3），之后的帧不再交付
        Assert.Equal(new CloseReason.ProtocolError("unexpected PAIR_COMPLETE"), await Kit.Within(theirs.Closed));
        Assert.Equal(req, await theirs.Incoming.ReadAsync(Kit.Ct));
        Assert.False(await theirs.Incoming.WaitToReadAsync(Kit.Ct));
        Assert.False(await mine.Incoming.WaitToReadAsync(Kit.Ct));
    }

    // ---- 入站握手 ----

    /// <summary>以 <paramref name="ip"/> 为地址的“原始”主机连到 B 的监听端口。</summary>
    private static async Task<ITcpConn> RawConnectAsync(Pair2 p, string name, byte ip)
    {
        var iface = Kit.Iface("wlan0", 192, 168, 1, ip);
        var raw = p.Net.Host(name, [iface]);
        return Assert.IsType<ConnectResult.Ok>(await raw.ConnectAsync(iface, IfB.Address, p.B.Port, TimeSpan.FromSeconds(1), Kit.Ct)).Conn;
    }

    /// <summary>读到对方关闭为止，返回读到的全部字节。</summary>
    private static async Task<byte[]> ReadToEndAsync(ITcpConn c)
    {
        var all = new List<byte>();
        var buf = new byte[1024];
        int n;
        while ((n = await c.ReadAsync(buf, Kit.Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Kit.Ct)) >= 0)
        {
            all.AddRange(buf.AsSpan(0, n));
        }

        return [.. all];
    }

    private static async Task<byte[]> ReadExactlyAsync(ITcpConn c, int count)
    {
        var all = new List<byte>();
        var buf = new byte[count];
        while (all.Count < count)
        {
            var n = await c.ReadAsync(buf.AsMemory(0, count - all.Count), Kit.Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Kit.Ct);
            Assert.True(n >= 0, "peer closed early");
            all.AddRange(buf.AsSpan(0, n));
        }

        return [.. all];
    }

    [Fact]
    public async Task Low_order_ephemeral_key_in_msg1_fails_handshake_closes_socket_and_is_reported()
    {
        var p = new Pair2();
        var shown = p.B.Manager.InboundFailures.FirstAsync(Kit.Ct);
        var c = await RawConnectAsync(p, "raw", 9);

        // msg1 的临时公钥是 32 个 0（低阶点）：接收方写 msg2 时 ee 的 DH 结果无效
        await c.WriteAsync((byte[])[.. PreambleCodec.Encode(ProtocolVersion.Current), 0, 32, .. new byte[32]], Kit.Ct);
        Assert.Equal(PreambleCodec.Encode(ProtocolVersion.Current), await ReadToEndAsync(c)); // 只收到前导，随后被关闭
        var failure = await Kit.Within(shown);
        Assert.Equal(new OpenFailure.HandshakeAuthFailed(), failure.Failure);
        Assert.Null(failure.Peer);
    }

    [Fact]
    public async Task R1_concurrent_inbound_handshakes_are_capped_and_slots_are_released_when_they_time_out()
    {
        var p = new Pair2();
        var preamble = PreambleCodec.Encode(ProtocolVersion.Current);
        var pending = new List<ITcpConn>();
        for (var i = 0; i < SessionManager.MaxPreTrustInbound; i++)
        {
            var c = await RawConnectAsync(p, $"raw{i}", (byte)(10 + i));
            Assert.Equal(preamble, await ReadExactlyAsync(c, PreambleCodec.Size)); // 握手已开始，等待对方的前导
            pending.Add(c);
        }

        // 超过上限：直接关闭，不写前导
        var over = await RawConnectAsync(p, "over", 200);
        Assert.Empty(await ReadToEndAsync(over));

        // 进行中的握手超时结束后，名额释放
        await Kit.WaitUntilAsync(() => p.Clock.PendingTimers >= SessionManager.MaxPreTrustInbound, "handshake timers");
        p.Clock.AdvanceBy(10_000);
        foreach (var c in pending)
        {
            Assert.Empty(await ReadToEndAsync(c));
        }

        await Kit.WaitUntilAsync(() => p.B.Manager.PreTrustCount == 0, "handshakes ended");
        var again = await RawConnectAsync(p, "again", 201);
        Assert.Equal(preamble, await ReadExactlyAsync(again, PreambleCodec.Size));
    }

    [Fact]
    public async Task AU_L17_trusted_device_tries_the_last_successful_address_first_and_falls_back_to_the_other()
    {
        var p = new Pair2();
        p.MutualTrust();
        var nobody = new SocketAddr(Ipv4.Of(192, 168, 1, 77), p.B.Port);

        // 公告地址错误（无人应答），最近成功地址正确：连接成功
        p.A.AddressBook[p.B.Id] = nobody;
        p.A.Trust.RecordAddress(p.B.Id, p.B.Address.Ip, p.B.Address.Port);
        Assert.IsType<OpenResult.Ok>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id))));
        await Kit.Within(p.A.Manager.CloseAsync(p.B.Id, SessionCloseReason.Normal).ContinueWith(_ => 0, TaskScheduler.Default));
        await Kit.WaitUntilAsync(() => p.A.Manager.Sessions.Value.Count == 0, "closed");

        // 最近成功地址失效，公告地址正确：回退到公告地址，连接成功
        p.A.AddressBook[p.B.Id] = p.B.Address;
        p.A.Trust.RecordAddress(p.B.Id, nobody.Ip, nobody.Port);
        Assert.IsType<OpenResult.Ok>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id))));
    }

    [Fact]
    public async Task RV_D7_after_the_first_address_authenticates_the_peer_waiting_for_session_result_uses_the_whole_budget()
    {
        var p = new Pair2();
        p.MutualTrust();

        // 最近地址上是 B（另一块网卡），回复 SESSION_RESULT 用了 6 s；公告地址无人应答
        var nic2 = p.Net.Host("B-nic2", [Kit.Iface("e12", 192, 168, 1, 12)]);
        var l = nic2.Listen([p.B.Port])!;
        var authenticated = new TaskCompletionSource<RawPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () => authenticated.SetResult(await HandshakeAsResponderAsync((await l.AcceptAsync(Kit.Ct))!, p.B.Identity)), Kit.Ct);
        p.A.AddressBook[p.B.Id] = new SocketAddr(Ipv4.Of(192, 168, 1, 77), p.B.Port);
        p.A.Trust.RecordAddress(p.B.Id, Ipv4.Of(192, 168, 1, 12), p.B.Port);
        var t0 = p.Clock.MonotonicMs();
        var open = p.A.Manager.OpenAsync(new Target.Device(p.B.Id));
        var raw = await Kit.Within(authenticated.Task);
        await TextKit.StepToAsync(p.Clock, t0 + 6_000);
        await raw.SendAsync(new SessionResult(SessionResultCode.Accepted));
        Assert.IsType<OpenResult.Ok>(await Kit.Within(open));
    }

    /// <summary>以 <paramref name="identity"/> 完成握手、尚未回复 SESSION_RESULT 的“接收方”（RV-D7）；返回之后连接保持打开。</summary>
    private static async Task<RawPeer> HandshakeAsResponderAsync(ITcpConn conn, DeviceIdentity identity)
    {
        var reader = new ConnReader(conn);
        var mine = PreambleCodec.Encode(ProtocolVersion.Current);
        await conn.WriteAsync(mine, Kit.Ct);
        var theirs = (await reader.ReadExactlyAsync(PreambleCodec.Size, Kit.Ct))!;
        var noise = new NoiseXX(Role.Responder, identity.KeyPair, NoiseXX.Prologue(theirs, mine), EphemeralKeySource.Secure);
        async Task<byte[]> ReadMsgAsync()
        {
            var len = (await reader.ReadExactlyAsync(2, Kit.Ct))!;
            return (await reader.ReadExactlyAsync((len[0] << 8) | len[1], Kit.Ct))!;
        }

        noise.ReadMessage(await ReadMsgAsync());
        var msg2 = noise.WriteMessage(HandshakeIdentityCodec.Encode(new HandshakeIdentity(identity.DeviceId, identity.DisplayName, DeviceType.Android)));
        await conn.WriteAsync((byte[])[(byte)(msg2.Length >> 8), (byte)msg2.Length, .. msg2], Kit.Ct);
        noise.ReadMessage(await ReadMsgAsync());
        var (send, recv) = noise.Split();
        return new RawPeer(conn, send, recv);
    }

    [Fact]
    public async Task RV_D6_falls_back_to_the_announced_address_when_the_remembered_one_is_this_device_or_another_service()
    {
        var p = new Pair2();
        p.MutualTrust();

        // DHCP 重新分配后，本机拿到了对方原来的地址
        p.A.AddressBook[p.B.Id] = p.B.Address;
        p.A.Trust.RecordAddress(p.B.Id, IfA.Address, p.B.Port);
        Assert.IsType<OpenResult.Ok>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id))));
        await Kit.Within(p.A.Manager.CloseAsync(p.B.Id, SessionCloseReason.Normal).ContinueWith(_ => 0, TaskScheduler.Default));
        await Kit.WaitUntilAsync(() => p.A.Manager.Sessions.Value.Count == 0, "closed");

        // 最近地址上现在是另一个服务（不是本协议）
        var other = p.Net.Host("other", [Kit.Iface("e11", 192, 168, 1, 11)]);
        var l = other.Listen([p.B.Port])!;
        _ = Task.Run(async () => await (await l.AcceptAsync(Kit.Ct))!.WriteAsync("XXXX\u0001\u0000"u8.ToArray(), Kit.Ct), Kit.Ct);
        p.A.Trust.RecordAddress(p.B.Id, Ipv4.Of(192, 168, 1, 11), p.B.Port);
        Assert.IsType<OpenResult.Ok>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id))));
    }

    [Fact]
    public async Task AU_D16_shutdown_closes_handshakes_in_progress_and_no_session_is_registered_afterwards()
    {
        var p = new Pair2();
        p.MutualTrust();
        var silent = new List<ITcpConn>();
        for (byte i = 0; i < 3; i++)
        {
            silent.Add(await RawConnectAsync(p, $"s{i}", (byte)(210 + i)));
        }

        await Kit.WaitUntilAsync(() => p.B.Manager.PreTrustCount == 3, "handshakes in progress");
        await Kit.Within(p.B.Manager.ShutdownAsync(SessionCloseReason.Background).ContinueWith(_ => 0, TaskScheduler.Default));

        // 不等 10 s 握手到期：停止时立即关闭（读到的只有前导或什么都没有，随后是 EOF）
        foreach (var c in silent)
        {
            await ReadToEndAsync(c);
        }

        await Kit.WaitUntilAsync(() => p.B.Manager.PreTrustCount == 0, "slots released");
        Assert.IsType<OpenResult.Failed>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id))));
        Assert.Empty(p.B.Manager.Sessions.Value);

        // 重新开始监听后照常建立
        p.B.Listen();
        p.A.Knows(p.B);
        Assert.IsType<OpenResult.Ok>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id))));
    }

    [Fact]
    public async Task Address_attempt_failing_after_msg2_leaves_no_stale_attempt_for_the_peer()
    {
        var clock = new FakeClock();
        var net = new InMemoryNetwork(clock.Time);
        var a = new TestDevice("A", 1, IfA, net, clock);
        var b = new DeviceIdentity(Kit.DeviceIdOf(2), Kit.KeyPairOf(2), "B");

        // A 信任 B，但没有 B 的地址：之后的 Device 目标在没有残留尝试时立即报 Unreachable
        a.Trust.Upsert(new TrustedDevice(b.DeviceId, "B", DeviceType.Android, b.KeyPair.PublicKey, AutoAccept: false, PairedAtUtcMs: 1));
        var raw = net.Host("raw", [IfB]);
        var l = raw.Listen([42580])!;
        _ = Task.Run(
            async () =>
            {
                // 以 B 的身份完成 msg1 / msg2，然后立即关闭：A 写 msg3 失败
                var c = (await l.AcceptAsync(Kit.Ct))!;
                var mine = PreambleCodec.Encode(ProtocolVersion.Current);
                await c.WriteAsync(mine, Kit.Ct);
                var theirs = await ReadExactlyAsync(c, PreambleCodec.Size);
                var len = await ReadExactlyAsync(c, 2);
                var msg1 = await ReadExactlyAsync(c, (len[0] << 8) | len[1]);
                var noise = new NoiseXX(Role.Responder, b.KeyPair, NoiseXX.Prologue(theirs, mine), EphemeralKeySource.Secure);
                noise.ReadMessage(msg1);
                var msg2 = noise.WriteMessage(HandshakeIdentityCodec.Encode(new HandshakeIdentity(b.DeviceId, "B", DeviceType.Android)));
                await c.WriteAsync((byte[])[(byte)(msg2.Length >> 8), (byte)msg2.Length, .. msg2], Kit.Ct);
                c.Close();
            },
            Kit.Ct);
        Assert.IsType<OpenResult.Failed>(await Kit.Within(a.Manager.OpenAsync(new Target.Address(IfB.Address, 42580))));
        Assert.Equal(new OpenFailure.Unreachable(), Failure(await Kit.Within(a.Manager.OpenAsync(new Target.Device(b.DeviceId)))));
    }

    // ---- E1：每一种 OpenFailure ----

    private static OpenFailure Failure(OpenResult r) => Assert.IsType<OpenResult.Failed>(r).Failure;

    [Fact]
    public async Task NotLocal_fails_immediately_without_any_connect_attempt()
    {
        var p = new Pair2();
        Assert.Equal(new OpenFailure.NotLocal(), Failure(await p.A.Manager.OpenAsync(new Target.Address(Ipv4.Of(8, 8, 8, 8), 42580))));
        Assert.Equal(new OpenFailure.NotLocal(), Failure(await p.A.Manager.OpenAsync(new Target.Address(Ipv4.Of(10, 0, 0, 9), 42580))));
        Assert.Empty(p.A.Transport.ConnectAttempts);
        Assert.Equal(0, p.Clock.MonotonicMs());
    }

    [Fact]
    public async Task SelfConnection_by_own_address_and_by_device_id_in_msg2()
    {
        var p = new Pair2();
        Assert.Equal(new OpenFailure.SelfConnection(), Failure(await p.A.Manager.OpenAsync(new Target.Address(IfA.Address, 42580))));
        Assert.Empty(p.A.Transport.ConnectAttempts);
        var twin = new TestDevice("A2", 1, Kit.Iface("wlan0", 192, 168, 1, 4), p.Net, p.Clock, identityOverride: p.A.Identity);
        twin.Listen();
        Assert.Equal(new OpenFailure.SelfConnection(), Failure(await Kit.Within(p.A.Manager.OpenAsync(new Target.Address(twin.Iface.Address, twin.Port)))));
        await Kit.Settle();
        Assert.Empty(twin.Manager.Sessions.Value);
    }

    [Fact]
    public async Task BindFailed_Refused_Unreachable()
    {
        var p = new Pair2();
        p.A.Transport.ConnectBehavior = t => t.Port == 1 ? new ConnectBehavior.BindFail(VpnSuspected: true) : null;
        Assert.Equal(new OpenFailure.BindFailed(true), Failure(await p.A.Manager.OpenAsync(new Target.Address(IfB.Address, 1))));
        Assert.Equal(new OpenFailure.Refused(), Failure(await p.A.Manager.OpenAsync(new Target.Address(IfB.Address, 9))));
        Assert.Equal(new OpenFailure.Unreachable(), Failure(await p.A.Manager.OpenAsync(new Target.Address(Ipv4.Of(192, 168, 1, 77), 42580))));
        Assert.Equal(new OpenFailure.Unreachable(), Failure(await p.A.Manager.OpenAsync(new Target.Device(Kit.DeviceIdOf(55))))); // 没有已知地址
    }

    [Fact]
    public async Task Timeout_budget_is_still_pending_at_9999ms_and_fails_exactly_at_10000ms()
    {
        var p = new Pair2();
        p.A.Trusts(p.B);
        p.A.Transport.ConnectBehavior = _ => new ConnectBehavior.Hang();
        var r = p.A.Manager.OpenAsync(new Target.Device(p.B.Id));
        await Kit.WaitUntilAsync(() => p.Clock.PendingTimers > 0, "connect timer");
        p.Clock.AdvanceBy(9_999);
        await Kit.Settle();
        Assert.False(r.IsCompleted);
        p.Clock.AdvanceBy(1);
        Assert.Equal(new OpenFailure.Timeout(), Failure(await Kit.Within(r)));
        Assert.Equal(10_000, p.Clock.MonotonicMs());
    }

    [Fact]
    public async Task NoVersionResponse_when_no_preamble_and_Timeout_when_preamble_but_no_handshake()
    {
        var clock = new FakeClock();
        var net = new InMemoryNetwork(clock.Time);
        var a = new TestDevice("A", 1, IfA, net, clock);
        var raw = net.Host("raw", [IfB]);
        var l = raw.Listen([42580])!;
        var accepted = l.AcceptAsync(Kit.Ct).AsTask(); // 接受后什么也不发
        var r = a.Manager.OpenAsync(new Target.Address(IfB.Address, 42580));
        await accepted;
        await Kit.WaitUntilAsync(() => clock.PendingTimers > 0, "preamble timer");
        clock.AdvanceBy(9_999);
        await Kit.Settle();
        Assert.False(r.IsCompleted);
        clock.AdvanceBy(1);
        Assert.Equal(new OpenFailure.NoVersionResponse(), Failure(await Kit.Within(r)));

        var accepted2 = l.AcceptAsync(Kit.Ct).AsTask();
        var r2 = a.Manager.OpenAsync(new Target.Address(IfB.Address, 42580));
        var c2 = (await accepted2)!;
        await c2.WriteAsync(PreambleCodec.Encode(ProtocolVersion.Current), Kit.Ct);
        var got = 0;
        var buf = new byte[256];
        while (got < PreambleCodec.Size + 2 + 32)
        {
            got += await c2.ReadAsync(buf, Kit.Ct); // 等发起方写出前导与 msg1，此时它已在等 msg2
        }

        await Kit.WaitUntilAsync(() => clock.PendingTimers > 0, "handshake timer");
        clock.AdvanceBy(10_000);
        Assert.Equal(new OpenFailure.Timeout(), Failure(await Kit.Within(r2)));
    }

    /// <summary>只完成前导与 msg2 的“接收方”：以 <paramref name="identity"/> 出示身份，写出 msg2 后立即关闭连接，使发起方写 msg3 失败（S4）。</summary>
    private static async Task RespondThenCloseAsync(ITcpConn conn, DeviceIdentity identity)
    {
        var reader = new ConnReader(conn);
        var mine = PreambleCodec.Encode(ProtocolVersion.Current);
        await conn.WriteAsync(mine, Kit.Ct);
        var theirs = (await reader.ReadExactlyAsync(PreambleCodec.Size, Kit.Ct))!;
        var noise = new NoiseXX(Role.Responder, identity.KeyPair, NoiseXX.Prologue(theirs, mine), EphemeralKeySource.Secure);
        var len = (await reader.ReadExactlyAsync(2, Kit.Ct))!;
        noise.ReadMessage((await reader.ReadExactlyAsync((len[0] << 8) | len[1], Kit.Ct))!);
        var msg2 = noise.WriteMessage(HandshakeIdentityCodec.Encode(new HandshakeIdentity(identity.DeviceId, identity.DisplayName, DeviceType.Android)));
        await conn.WriteAsync((byte[])[(byte)(msg2.Length >> 8), (byte)msg2.Length, .. msg2], Kit.Ct);
        conn.Close();
    }

    [Fact]
    public async Task S4_address_connect_failing_after_msg2_unregisters_the_attempt_so_device_open_does_not_hang()
    {
        var clock = new FakeClock();
        var net = new InMemoryNetwork(clock.Time);
        var a = new TestDevice("A", 1, IfA, net, clock);
        var bIdentity = new DeviceIdentity(Kit.DeviceIdOf(2), Kit.KeyPairOf(2), "B");
        a.Trust.Upsert(new TrustedDevice(bIdentity.DeviceId, "B", DeviceType.Android, bIdentity.KeyPair.PublicKey, AutoAccept: false, PairedAtUtcMs: 1));
        a.AddressBook[bIdentity.DeviceId] = new SocketAddr(IfB.Address, 42580);
        var raw = net.Host("raw", [IfB]);
        var l = raw.Listen([42580])!;
        var responder = Task.Run(async () => await RespondThenCloseAsync((await l.AcceptAsync(Kit.Ct))!, bIdentity), Kit.Ct);
        Assert.Equal(new OpenFailure.ProtocolError(), Failure(await Kit.Within(a.Manager.OpenAsync(new Target.Address(IfB.Address, 42580)))));
        await responder.WaitAsync(TimeSpan.FromSeconds(10), Kit.Ct);

        // 第二次按设备 ID 打开：新的尝试（对方不再应答前导），在 10 s 预算内失败，而不是等待已失败的旧尝试
        var accepted = l.AcceptAsync(Kit.Ct).AsTask();
        var r = a.Manager.OpenAsync(new Target.Device(bIdentity.DeviceId));
        await Kit.Within(accepted);
        await Kit.WaitUntilAsync(() => clock.PendingTimers > 0, "preamble timer");
        clock.AdvanceBy(10_000);
        Assert.Equal(new OpenFailure.NoVersionResponse(), Failure(await Kit.Within(r)));
    }

    [Fact]
    public async Task S4_device_open_joining_an_address_connect_gets_its_result()
    {
        var p = new Pair2();
        p.MutualTrust();
        var viaAddress = p.A.Manager.OpenAsync(new Target.Address(IfB.Address, p.B.Port));
        await Kit.WaitUntilAsync(() => p.B.Manager.GetSession(p.A.Id) is not null, "B registers");
        var viaDevice = p.A.Manager.OpenAsync(new Target.Device(p.B.Id));
        var s = Assert.IsType<OpenResult.Ok>(await Kit.Within(viaAddress)).Session;
        Assert.Equal(new OpenResult.Ok(s), await Kit.Within(viaDevice));
        Assert.Single(p.Net.Connections);
    }

    [Fact]
    public async Task VersionIncompatible_on_both_sides()
    {
        var p = new Pair2(bVersion: new ProtocolVersion(2, 0));
        var shown = p.B.Manager.InboundFailures.FirstAsync(Kit.Ct);
        Assert.Equal(
            new OpenFailure.VersionIncompatible(ProtocolVersion.V1_0, new ProtocolVersion(2, 0)),
            Failure(await Kit.Within(p.A.Manager.OpenAsync(new Target.Address(IfB.Address, p.B.Port)))));
        Assert.Equal(new OpenFailure.VersionIncompatible(new ProtocolVersion(2, 0), ProtocolVersion.V1_0), (await Kit.Within(shown)).Failure);
    }

    [Fact]
    public async Task ProtocolError_on_bad_preamble_magic_and_zero_length_handshake_message()
    {
        var clock = new FakeClock();
        var net = new InMemoryNetwork(clock.Time);
        var a = new TestDevice("A", 1, IfA, net, clock);
        var raw = net.Host("raw", [IfB]);
        var l = raw.Listen([42580])!;
        _ = Task.Run(async () => await (await l.AcceptAsync(Kit.Ct))!.WriteAsync("XXXX\u0001\u0000"u8.ToArray(), Kit.Ct), Kit.Ct);
        Assert.Equal(new OpenFailure.ProtocolError(), Failure(await Kit.Within(a.Manager.OpenAsync(new Target.Address(IfB.Address, 42580)))));
        byte[] zeroLength = [.. PreambleCodec.Encode(ProtocolVersion.Current), 0, 0];
        _ = Task.Run(async () => await (await l.AcceptAsync(Kit.Ct))!.WriteAsync(zeroLength, Kit.Ct), Kit.Ct);
        Assert.Equal(new OpenFailure.ProtocolError(), Failure(await Kit.Within(a.Manager.OpenAsync(new Target.Address(IfB.Address, 42580)))));
    }

    [Fact]
    public async Task HandshakeAuthFailed_when_msg2_cannot_be_decrypted()
    {
        var clock = new FakeClock();
        var net = new InMemoryNetwork(clock.Time);
        var a = new TestDevice("A", 1, IfA, net, clock);
        var raw = net.Host("raw", [IfB]);
        var l = raw.Listen([42580])!;
        byte[] garbage = [.. PreambleCodec.Encode(ProtocolVersion.Current), 0, 100, .. Enumerable.Repeat((byte)3, 100)];
        _ = Task.Run(async () => await (await l.AcceptAsync(Kit.Ct))!.WriteAsync(garbage, Kit.Ct), Kit.Ct);
        Assert.Equal(new OpenFailure.HandshakeAuthFailed(), Failure(await Kit.Within(a.Manager.OpenAsync(new Target.Address(IfB.Address, 42580)))));
    }

    [Fact]
    public async Task KeyMismatch_does_not_send_msg3_and_keeps_saved_key()
    {
        var p = new Pair2();
        var wrong = Kit.KeyPairOf(99).PublicKey;
        p.A.Trusts(p.B, key: wrong);
        p.B.Trusts(p.A);
        Assert.Equal(new OpenFailure.KeyMismatch("B"), Failure(await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id)))));
        await Kit.Settle();
        Assert.Equal(wrong, p.A.Trust.Get(p.B.Id)!.PublicKey);
        Assert.Empty(p.B.Manager.Sessions.Value);
        Assert.Empty(p.A.Manager.Sessions.Value);
    }

    [Fact]
    public async Task FingerprintMismatch_on_qr_target()
    {
        var p = new Pair2();
        var qr = new QrPayload(p.B.Id, "B", new ValueList<uint>([IfB.Address.Bits]), (ushort)p.B.Port, Bytes.Of(new byte[32]), Bytes16.Of(Enumerable.Repeat((byte)5, 16).ToArray()));
        Assert.Equal(new OpenFailure.FingerprintMismatch(), Failure(await Kit.Within(p.A.Manager.OpenAsync(new Target.Qr(qr)))));
    }

    [Fact]
    public async Task NotTrusted_keeps_local_trust()
    {
        var p = new Pair2();
        p.A.Trusts(p.B);
        Assert.Equal(new OpenFailure.NotTrusted(), Failure(await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id)))));
        Assert.NotNull(p.A.Trust.Get(p.B.Id));
        await Kit.Settle();
        Assert.Empty(p.B.Manager.Sessions.Value);
    }

    [Fact]
    public async Task PeerKeyMismatch_and_responder_reports_KeyMismatch()
    {
        var p = new Pair2();
        p.A.Trusts(p.B);
        p.B.Trusts(p.A, key: Kit.KeyPairOf(98).PublicKey);
        var shown = p.B.Manager.InboundFailures.FirstAsync(Kit.Ct);
        Assert.Equal(new OpenFailure.PeerKeyMismatch("B"), Failure(await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id)))));
        Assert.Equal(new OpenFailure.KeyMismatch("A"), (await Kit.Within(shown)).Failure);
    }

    [Fact]
    public async Task AU_L16_inbound_pairing_from_a_trusted_id_with_another_key_is_closed_reported_and_keeps_the_key()
    {
        var p = new Pair2();
        var oldKey = Kit.KeyPairOf(98).PublicKey;
        p.B.Trusts(p.A, key: oldKey);
        var shown = p.B.Manager.InboundFailures.FirstAsync(Kit.Ct);
        var mine = Assert.IsType<OpenResult.Pairing>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Address(IfB.Address, p.B.Port), Intent.Pair))).Connection;
        Assert.Equal(new OpenFailure.KeyMismatch("A"), (await Kit.Within(shown)).Failure);
        await Kit.Within(mine.Closed);
        Assert.False(p.B.Manager.PendingInbound.TryRead(out _));
        Assert.Equal(oldKey, p.B.Trust.Get(p.A.Id)!.PublicKey);
    }

    // ---- 扫码目标 ----

    [Fact]
    public async Task Qr_skips_non_local_candidates_and_gives_each_candidate_5s()
    {
        var p = new Pair2();
        var fp = Bytes.Of(Fingerprint.Of(p.B.PublicKey.Span));
        var ips = new ValueList<uint>([Ipv4.Of(8, 8, 8, 8).Bits, IfB.Address.Bits, Ipv4.Of(192, 168, 1, 9).Bits]);
        var qr = new QrPayload(p.B.Id, "B", ips, (ushort)p.B.Port, fp, Bytes16.Of(new byte[16]));
        p.A.Transport.ConnectBehavior = _ => new ConnectBehavior.Hang();
        var r = p.A.Manager.OpenAsync(new Target.Qr(qr));
        await Kit.WaitUntilAsync(() => p.Clock.PendingTimers > 0, "first candidate");
        p.Clock.AdvanceBy(4_999);
        await Kit.Settle();
        Assert.Single(p.A.Transport.ConnectAttempts);
        p.Clock.AdvanceBy(1);
        await Kit.WaitUntilAsync(() => p.A.Transport.ConnectAttempts.Count == 2 && p.Clock.PendingTimers > 0, "second candidate");
        p.Clock.AdvanceBy(5_000);
        Assert.Equal(new OpenFailure.Timeout(), Failure(await Kit.Within(r)));
        Assert.Equal(new[] { IfB.Address, Ipv4.Of(192, 168, 1, 9) }, p.A.Transport.ConnectAttempts.Select(x => x.Target.Ip));

        p.A.Transport.ConnectBehavior = _ => null;
        var ok = Assert.IsType<OpenResult.Pairing>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Qr(qr))));
        Assert.Equal(Intent.QrPair, ok.Connection.Intent);
        Assert.Equal(Intent.QrPair, (await p.B.Manager.PendingInbound.ReadAsync(Kit.Ct)).Intent);
    }

    [Fact]
    public async Task Qr_with_only_non_local_candidates_is_NotLocal()
    {
        var p = new Pair2();
        var qr = new QrPayload(p.B.Id, "B", new ValueList<uint>([Ipv4.Of(8, 8, 8, 8).Bits]), (ushort)p.B.Port, Bytes.Of(new byte[32]), Bytes16.Of(new byte[16]));
        Assert.Equal(new OpenFailure.NotLocal(), Failure(await p.A.Manager.OpenAsync(new Target.Qr(qr))));
        Assert.Empty(p.A.Transport.ConnectAttempts);
    }

    // ---- 监听端口 ----

    [Fact]
    public void Listen_falls_back_42580_then_42590_42599_then_system_port_then_fails()
    {
        var clock = new FakeClock();
        var net = new InMemoryNetwork(clock.Time);
        var d1 = new TestDevice("D1", 1, IfA, net, clock);
        d1.Transport.BlockedTcpPorts.Add(42580);
        Assert.Equal(new ListenResult.Ok(42590), d1.Manager.StartListening());
        var d2 = new TestDevice("D2", 2, IfB, net, clock);
        d2.Transport.BlockedTcpPorts.UnionWith([42580, .. Enumerable.Range(42590, 10)]);
        Assert.True(Assert.IsType<ListenResult.Ok>(d2.Manager.StartListening()).Port >= 50_000);
        var d3 = new TestDevice("D3", 3, Kit.Iface("wlan0", 192, 168, 1, 4), net, clock);
        d3.Transport.BlockedTcpPorts.UnionWith([42580, .. Enumerable.Range(42590, 10), .. Enumerable.Range(50_000, 11)]);
        Assert.Equal(new ListenResult.Failed(), d3.Manager.StartListening());
    }

    // ---- 断开检测（18.8） ----

    [Fact]
    public async Task Reset_is_detected_as_peer_closed_on_both_sides()
    {
        var p = new Pair2();
        p.MutualTrust();
        var s = await OpenOk(p.A, new Target.Device(p.B.Id));
        await Kit.WaitUntilAsync(() => p.B.Manager.GetSession(p.A.Id) is not null, "B registers");
        var sb = p.B.Manager.GetSession(p.A.Id)!;
        Assert.Single(p.Net.Connections).Reset();
        Assert.Equal(new CloseReason.PeerClosed(null), await Kit.Within(s.Closed));
        Assert.Equal(new CloseReason.PeerClosed(null), await Kit.Within(sb.Closed));
        Assert.Equal(0, p.Clock.MonotonicMs());
        await Kit.WaitUntilAsync(() => p.A.Manager.Sessions.Value.Count == 0, "unregistered");
    }

    [Fact]
    public async Task Local_interface_loss_closes_with_LocalNetworkLost_and_peer_sees_eof()
    {
        var p = new Pair2();
        p.MutualTrust();
        var s = await OpenOk(p.A, new Target.Device(p.B.Id));
        await Kit.WaitUntilAsync(() => p.B.Manager.GetSession(p.A.Id) is not null, "B registers");
        var sb = p.B.Manager.GetSession(p.A.Id)!;
        p.A.Transport.Monitor.Set([]);
        Assert.Equal(new CloseReason.LocalNetworkLost(), await Kit.Within(s.Closed));
        Assert.Equal(new CloseReason.PeerClosed(null), await Kit.Within(sb.Closed));
        Assert.Equal(0, p.Clock.MonotonicMs());
    }

    // ---- R1：未建立信任的入站连接名额 ----

    /// <summary>对方是否在 <paramref name="timeoutMs"/> 内关闭了 <paramref name="c"/>（读到 EOF）；读到的数据丢弃。</summary>
    private static async Task<bool> ClosedByPeerAsync(ITcpConn c, int timeoutMs = 2_000)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Kit.Ct);
        cts.CancelAfter(timeoutMs);
        var buf = new byte[256];
        try
        {
            while (await c.ReadAsync(buf, cts.Token) >= 0)
            {
            }

            return true;
        }
        catch (OperationCanceledException) when (!Kit.Ct.IsCancellationRequested)
        {
            return false;
        }
    }

    [Fact]
    public async Task R1_inbound_handshakes_are_limited_per_source_ip_and_in_total_and_slots_are_released()
    {
        var p = new Pair2();
        var ifs = Enumerable.Range(11, 5).Select(i => Kit.Iface($"e{i}", 192, 168, 1, (byte)i)).ToArray();
        var c = p.Net.Host("C", ifs);
        async Task<ITcpConn> Raw(int via) =>
            Assert.IsType<ConnectResult.Ok>(await c.ConnectAsync(ifs[via], IfB.Address, p.B.Port, TimeSpan.FromSeconds(1), Kit.Ct)).Conn;

        var first = new List<ITcpConn>();
        for (var i = 0; i < 5; i++)
        {
            first.Add(await Raw(0));
        }

        // 先等名额统计到位，再检查哪条被关闭（真实时间下的等待留足余量，避免机器负载高时误判）
        await Kit.WaitUntilAsync(() => p.B.Manager.PreTrustCount == SessionManager.MaxPreTrustInboundPerIp, "per-IP slots held");
        var closed = await Task.WhenAll(first.Select(x => ClosedByPeerAsync(x)));
        Assert.Equal(1, closed.Count(x => x));
        Assert.Equal(SessionManager.MaxPreTrustInboundPerIp, p.B.Manager.PreTrustCount);
        first.First(x => !closed[first.IndexOf(x)]).Close();
        await Kit.WaitUntilAsync(() => p.B.Manager.PreTrustCount == SessionManager.MaxPreTrustInboundPerIp - 1, "slot released");
        var again = await Raw(0);
        await Kit.WaitUntilAsync(() => p.B.Manager.PreTrustCount == SessionManager.MaxPreTrustInboundPerIp, "released slot reused");
        Assert.False(await ClosedByPeerAsync(again, 300));
        var others = new List<ITcpConn>();
        for (var v = 1; v <= 4; v++)
        {
            for (var i = 0; i < 4; i++)
            {
                others.Add(await Raw(v));
            }
        }

        await Kit.WaitUntilAsync(() => p.B.Manager.PreTrustCount == SessionManager.MaxPreTrustInbound, "total slots held");
        var closedOthers = await Task.WhenAll(others.Select(x => ClosedByPeerAsync(x)));
        Assert.Equal(4, closedOthers.Count(x => x));
        Assert.Equal(SessionManager.MaxPreTrustInbound, p.B.Manager.PreTrustCount);
        foreach (var x in first.Concat(others).Append(again))
        {
            x.Close();
        }

        await Kit.WaitUntilAsync(() => p.B.Manager.PreTrustCount == 0, "all slots released");
    }

    [Fact]
    public async Task R1_slot_is_released_on_session_registration_promotion_and_pending_close()
    {
        var p = new Pair2();
        p.MutualTrust();
        await OpenOk(p.A, new Target.Device(p.B.Id));
        await Kit.WaitUntilAsync(() => p.B.Manager.GetSession(p.A.Id) is not null, "B registers");
        Assert.Equal(0, p.B.Manager.PreTrustCount);
        await p.A.Manager.CloseAsync(p.B.Id, SessionCloseReason.Normal).WaitAsync(TimeSpan.FromSeconds(10), Kit.Ct);
        await Kit.WaitUntilAsync(() => p.B.Manager.Sessions.Value.Count == 0, "B unregisters");
        p.A.Trust.Delete(p.B.Id);
        p.B.Trust.Delete(p.A.Id);
        var mine = Assert.IsType<OpenResult.Pairing>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Address(IfB.Address, p.B.Port)))).Connection;
        var theirs = await p.B.Manager.PendingInbound.ReadAsync(Kit.Ct);
        Assert.Equal(1, p.B.Manager.PreTrustCount);
        theirs.ExpectComplete();
        mine.Send(PairComplete.Instance);
        Assert.Equal(PairComplete.Instance, await theirs.Incoming.ReadAsync(Kit.Ct));
        Assert.NotNull(theirs.Promote());
        Assert.Equal(0, p.B.Manager.PreTrustCount);
        var mine2 = Assert.IsType<OpenResult.Pairing>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Address(IfB.Address, p.B.Port), Intent.Pair))).Connection;
        var theirs2 = await p.B.Manager.PendingInbound.ReadAsync(Kit.Ct);
        Assert.Equal(Intent.Pair, theirs2.Intent);
        Assert.Equal(1, p.B.Manager.PreTrustCount);
        mine2.Close();
        await Kit.WaitUntilAsync(() => p.B.Manager.PreTrustCount == 0, "pending slot released");
    }

    // ---- R2：注册时重新检查信任 ----

    [Fact]
    public async Task R2_initiator_trust_deleted_between_msg2_and_accepted_does_not_register_and_closes_with_unpaired()
    {
        var p = new Pair2();
        p.MutualTrust();
        var armed = 1;
        var reads = 0;
        // Decide() 读取信任之后立即删除，模拟并发的解除配对。第 1 次读取是 OpenDeviceAsync 取最近成功地址（AU-L17），第 2 次在 Decide() 中
        p.A.Trust.AfterGet = id =>
        {
            if (id == p.B.Id && Interlocked.Increment(ref reads) == 2 && Interlocked.Exchange(ref armed, 0) == 1)
            {
                p.A.Trust.Delete(id);
            }
        };
        var closedOnB = new TaskCompletionSource<CloseReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = p.B.Manager.Events.Subscribe(e =>
        {
            if (e is SessionEvent.Closed c)
            {
                closedOnB.TrySetResult(c.Reason);
            }
        });
        var r = await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id)));
        Assert.Equal(new OpenFailure.Unreachable(), Assert.IsType<OpenResult.Failed>(r).Failure);
        Assert.Equal(0, Volatile.Read(ref armed));
        Assert.Null(p.A.Manager.GetSession(p.B.Id));
        Assert.Empty(p.A.Manager.Sessions.Value);
        Assert.Equal(new CloseReason.PeerClosed(SessionCloseReason.Unpaired), await Kit.Within(closedOnB.Task));
        await Kit.WaitUntilAsync(() => p.B.Manager.Sessions.Value.Count == 0, "B unregisters");
    }

    [Fact]
    public async Task R2_receiver_unpaired_while_reading_trust_does_not_use_the_stale_record_and_refuses()
    {
        var p = new Pair2();
        p.MutualTrust();
        var armed = 1;
        // AcceptSession 在锁外读到信任之后、进入注册临界区之前，解除配对完成：先删信任，再按对端关闭（此时还没有 Session）
        p.B.Trust.AfterGet = id =>
        {
            if (id == p.A.Id && Interlocked.Exchange(ref armed, 0) == 1)
            {
                p.B.Trust.Delete(id);
                Assert.True(p.B.Manager.CloseAsync(id, SessionCloseReason.Unpaired).IsCompleted);
            }
        };
        var r = await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id)));
        Assert.Equal(new OpenFailure.NotTrusted(), Assert.IsType<OpenResult.Failed>(r).Failure);
        Assert.Equal(0, Volatile.Read(ref armed));
        Assert.Null(p.B.Manager.GetSession(p.A.Id));
        Assert.Empty(p.B.Manager.Sessions.Value);
        Assert.Empty(p.A.Manager.Sessions.Value);
    }

    [Fact]
    public async Task Opening_a_session_reads_the_trust_store_without_holding_the_session_lock_on_either_side()
    {
        var p = new Pair2();
        p.MutualTrust();
        var readsA = 0;
        var readsB = 0;
        var heldDuringRead = 0;

        // 另起线程查询 Session：读信任时若持有锁，该线程会阻塞到超时
        static bool LockHeld(SessionManager m, DeviceId id)
        {
            var t = new Thread(() => m.GetSession(id)) { IsBackground = true };
            t.Start();
            return !t.Join(TimeSpan.FromSeconds(2));
        }

        p.A.Trust.AfterGet = id =>
        {
            Interlocked.Increment(ref readsA);
            if (LockHeld(p.A.Manager, id))
            {
                Volatile.Write(ref heldDuringRead, 1);
            }
        };
        p.B.Trust.AfterGet = id =>
        {
            Interlocked.Increment(ref readsB);
            if (LockHeld(p.B.Manager, id))
            {
                Volatile.Write(ref heldDuringRead, 1);
            }
        };
        Assert.IsType<OpenResult.Ok>(await Kit.Within(p.A.Manager.OpenAsync(new Target.Device(p.B.Id))));
        await Kit.WaitUntilAsync(() => p.B.Manager.GetSession(p.A.Id) is not null, "B registers");
        Assert.Equal(0, Volatile.Read(ref heldDuringRead));
        Assert.True(Volatile.Read(ref readsA) >= 2, "decide and the pre-register check both read trust"); // decide 与注册前各一次
        Assert.True(Volatile.Read(ref readsB) >= 1, "AcceptSession reads trust");
    }
}
