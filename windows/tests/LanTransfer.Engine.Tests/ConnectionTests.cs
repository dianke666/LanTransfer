using LanTransfer.Domain;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;
using LanTransfer.Testing;
using Xunit;

namespace LanTransfer.Engine.Tests;

/// <summary>Connection 的单元测试（与 Kotlin 侧 ConnectionTest 对应）：Pending 白名单、记录层与解码错误、关闭、心跳与无响应。</summary>
public sealed class ConnectionTests
{
    private static Text TextOf(int n) => new(new MessageId(Bytes16.Of(Enumerable.Repeat((byte)n, 16).ToArray())), 1_700_000_000_000, Bytes.Of(System.Text.Encoding.UTF8.GetBytes("t" + n)));

    private static TextAck AckOf(int n) => new(new MessageId(Bytes16.Of(Enumerable.Repeat((byte)n, 16).ToArray())));

    /// <summary>只有帧头、声明载荷长度为 <paramref name="length"/> 的明文（载荷不发送）。</summary>
    private static byte[] FrameHeaderOf(MessageType type, long length) =>
        [0x4C, 0x54, (byte)type, (byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length];

    [Fact]
    public async Task Pending_delivers_whitelist_skips_heartbeat_and_rejects_first_forbidden_message()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock());
        var req = new PairRequest(Bytes.Of(Enumerable.Repeat((byte)7, 32).ToArray()));
        await t.Peer.SendAsync(req);
        await t.Peer.SendAsync(Heartbeat.Instance);
        await t.Peer.SendAsync(TextOf(1));
        await t.Peer.SendAsync(new PairCancel(PairCancelReason.User));
        Assert.Equal(new SessionResult(SessionResultCode.NotTrusted), await t.Peer.ReceiveAsync());
        Assert.Null(await t.Peer.ReceiveAsync()); // 随后关闭
        Assert.Equal(new CloseReason.PendingViolation(), await Kit.Within(t.Conn.Closed));
        Assert.Equal(new ProtocolMessage[] { req }, await t.DrainIncomingAsync());
    }

    [Fact]
    public async Task Initiator_activates_on_accepted_so_following_application_message_is_not_a_violation()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock(), Role.Initiator);
        await t.Peer.SendAsync(new SessionResult(SessionResultCode.Accepted));
        await t.Peer.SendAsync(TextOf(2));
        Assert.Equal(new SessionResult(SessionResultCode.Accepted), await t.Conn.Incoming.ReadAsync(Kit.Ct));
        Assert.Equal(TextOf(2), await t.Conn.Incoming.ReadAsync(Kit.Ct));
        Assert.IsType<ConnState.Active>(t.Conn.State.Value);
    }

    [Fact]
    public async Task Responder_activates_on_pair_complete_only_while_expecting_it()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock());
        t.Conn.ExpectPairComplete();
        await t.Peer.SendAsync(PairComplete.Instance);
        await t.Peer.SendAsync(TextOf(3));
        Assert.Equal(PairComplete.Instance, await t.Conn.Incoming.ReadAsync(Kit.Ct));
        Assert.Equal(TextOf(3), await t.Conn.Incoming.ReadAsync(Kit.Ct));
        Assert.IsType<ConnState.Active>(t.Conn.State.Value);
    }

    [Fact]
    public async Task D3_pair_complete_after_sending_a_rejection_is_a_protocol_error()
    {
        // 接收方已拒绝（或二维码无效）后，未配对的对端仍发 PAIR_COMPLETE：不能转为 Active（否则之后的帧无人读取、一直堆积）
        foreach (ProtocolMessage sent in new ProtocolMessage[] { new PairDecision(PairDecisionCode.Rejected), new QrPairResult(QrPairResultCode.TokenInvalid) })
        {
            var t = await ConnUnderTest.CreateAsync(new FakeClock());
            Assert.True(t.Conn.Enqueue(sent, Priority.Control));
            Assert.Equal(sent, await t.Peer.ReceiveAsync());
            var req = new PairRequest(Bytes.Of(Enumerable.Repeat((byte)7, 32).ToArray()));
            await t.Peer.SendAsync(req);
            await t.Peer.SendAsync(PairComplete.Instance);
            await t.Peer.SendAsync(TextOf(4));
            Assert.Equal(new CloseReason.ProtocolError("unexpected PAIR_COMPLETE"), await Kit.Within(t.Conn.Closed));
            Assert.Null(await t.Peer.ReceiveAsync());
            Assert.Equal(new ProtocolMessage[] { req }, await t.DrainIncomingAsync());
        }
    }

    [Fact]
    public async Task D3_unexpected_pair_complete_closes_with_protocol_error_and_later_messages_are_not_delivered()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock());
        var req = new PairRequest(Bytes.Of(Enumerable.Repeat((byte)7, 32).ToArray()));
        await t.Peer.SendAsync(req);
        await t.Peer.SendAsync(PairComplete.Instance);
        await t.Peer.SendAsync(TextOf(4));
        Assert.Equal(new CloseReason.ProtocolError("unexpected PAIR_COMPLETE"), await Kit.Within(t.Conn.Closed));
        Assert.Equal(new ProtocolMessage[] { req }, await t.DrainIncomingAsync());
        Assert.Null(await t.Peer.ReceiveAsync());
    }

    [Fact]
    public async Task D3_initiator_receiving_pair_complete_is_a_protocol_error()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock(), Role.Initiator);
        t.Conn.ExpectPairComplete();
        await t.Peer.SendAsync(PairComplete.Instance);
        Assert.IsType<CloseReason.ProtocolError>(await Kit.Within(t.Conn.Closed));
    }

    [Fact]
    public async Task D3_pending_inbox_is_bounded_and_heartbeats_do_not_count()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock());
        var cancel = new PairCancel(PairCancelReason.User);
        for (var i = 0; i < Connection.PendingInboxLimit; i++)
        {
            await t.Peer.SendAsync(cancel);
            await t.Peer.SendAsync(Heartbeat.Instance);
        }

        await Kit.WaitUntilAsync(() => t.Conn.FramesReceived == 2 * Connection.PendingInboxLimit, "frames");
        Assert.IsType<ConnState.Pending>(t.Conn.State.Value);
        await t.Peer.SendAsync(cancel);
        Assert.Equal(new CloseReason.ProtocolError("too many messages while pending"), await Kit.Within(t.Conn.Closed));
        Assert.Equal(Connection.PendingInboxLimit, (await t.DrainIncomingAsync()).Count);
    }

    [Fact]
    public async Task D3_active_connection_is_not_limited()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock(), Role.Initiator);
        await t.Peer.SendAsync(new SessionResult(SessionResultCode.Accepted));
        for (var i = 0; i < Connection.PendingInboxLimit * 2; i++)
        {
            await t.Peer.SendAsync(TextOf(i));
        }

        for (var i = 0; i <= Connection.PendingInboxLimit * 2; i++)
        {
            await Kit.Within(t.Conn.Incoming.ReadAsync(Kit.Ct).AsTask());
        }

        Assert.IsType<ConnState.Active>(t.Conn.State.Value);
    }

    [Fact]
    public async Task R1_pending_rejects_forbidden_type_at_header_before_payload_arrives()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock());
        await t.Peer.SendPlainAsync(FrameHeaderOf(MessageType.FileChunk, 2 * 1024 * 1024));
        Assert.Equal(new SessionResult(SessionResultCode.NotTrusted), await t.Peer.ReceiveAsync());
        Assert.Equal(new CloseReason.PendingViolation(), await Kit.Within(t.Conn.Closed));
        Assert.Empty(await t.DrainIncomingAsync());
    }

    [Fact]
    public async Task R1_pending_rejects_oversized_whitelisted_frame_at_header_and_waits_at_the_limit()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock());
        await t.Peer.SendPlainAsync(FrameHeaderOf(MessageType.PairRequest, Connection.PendingMaxPayload + 1L));
        Assert.Equal(new CloseReason.ProtocolError("frame too large while pending"), await Kit.Within(t.Conn.Closed));
        var u = await ConnUnderTest.CreateAsync(new FakeClock());
        await u.Peer.SendPlainAsync(FrameHeaderOf(MessageType.PairRequest, Connection.PendingMaxPayload));
        await Kit.Settle(200);
        Assert.IsType<ConnState.Pending>(u.Conn.State.Value);
    }

    [Fact]
    public async Task R1_active_is_not_limited_and_message_after_accepted_in_the_same_record_is_delivered()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock(), Role.Initiator);
        await t.Peer.SendPlainAsync([.. FrameEncoder.EncodeOrThrow(new SessionResult(SessionResultCode.Accepted)), .. FrameEncoder.EncodeOrThrow(TextOf(5))]);
        Assert.Equal(new SessionResult(SessionResultCode.Accepted), await t.Conn.Incoming.ReadAsync(Kit.Ct));
        Assert.Equal(TextOf(5), await t.Conn.Incoming.ReadAsync(Kit.Ct));
        Assert.IsType<ConnState.Active>(t.Conn.State.Value);
        await t.Peer.SendPlainAsync(FrameHeaderOf(MessageType.FileChunk, Connection.PendingMaxPayload + 1L));
        await Kit.Settle(200);
        Assert.IsType<ConnState.Active>(t.Conn.State.Value);
    }

    [Fact]
    public async Task R4_pair_intent_initiator_does_not_activate_on_accepted()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock(), Role.Initiator, intent: Intent.Pair);
        await t.Peer.SendAsync(new SessionResult(SessionResultCode.Accepted));
        Assert.Equal(new SessionResult(SessionResultCode.Accepted), await t.Conn.Incoming.ReadAsync(Kit.Ct));
        Assert.IsType<ConnState.Pending>(t.Conn.State.Value);
        await t.Peer.SendAsync(TextOf(6));
        Assert.Equal(new SessionResult(SessionResultCode.NotTrusted), await t.Peer.ReceiveAsync());
        Assert.Equal(new CloseReason.PendingViolation(), await Kit.Within(t.Conn.Closed));
        Assert.Empty(await t.DrainIncomingAsync());
    }

    [Fact]
    public async Task Integrity_error_keeps_earlier_messages_ignores_later_bytes_and_closes()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock());
        t.Conn.Activate();
        await t.Peer.SendAsync(TextOf(1));
        await t.Peer.SendRawAsync([0x00, 0x20, .. new byte[32]]); // 长度合法但无法解密的 record
        await t.Peer.SendAsync(TextOf(2));
        Assert.Equal(new CloseReason.IntegrityFailed(), await Kit.Within(t.Conn.Closed));
        Assert.Equal(new ProtocolMessage[] { TextOf(1) }, await t.DrainIncomingAsync());
        Assert.Null(await t.Peer.ReceiveAsync());
    }

    [Fact]
    public async Task Decode_error_keeps_earlier_messages_ignores_later_records_and_closes_with_protocol_error()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock());
        t.Conn.Activate();
        await t.Peer.SendAsync(TextOf(1));
        await t.Peer.SendPlainAsync([0x12, 0x34, 0x20, 0, 0, 0, 0]); // magic 不符
        await t.Peer.SendAsync(TextOf(2));
        Assert.IsType<CloseReason.ProtocolError>(await Kit.Within(t.Conn.Closed));
        Assert.Equal(new ProtocolMessage[] { TextOf(1) }, await t.DrainIncomingAsync());
    }

    [Fact]
    public async Task Peer_session_close_and_eof_map_to_peer_closed()
    {
        var clock = new FakeClock();
        var t = await ConnUnderTest.CreateAsync(clock);
        await t.Peer.SendAsync(new SessionClose(SessionCloseReason.AppExit));
        Assert.Equal(new CloseReason.PeerClosed(SessionCloseReason.AppExit), await Kit.Within(t.Conn.Closed));
        Assert.Equal(InterruptReason.PeerClosed, new CloseReason.PeerClosed(SessionCloseReason.AppExit).ToInterruptReason());
        Assert.Null(new CloseReason.PeerClosed(SessionCloseReason.Duplicate).ToInterruptReason());

        var t2 = await ConnUnderTest.CreateAsync(clock);
        t2.Peer.Sock.Close();
        Assert.Equal(new CloseReason.PeerClosed(null), await Kit.Within(t2.Conn.Closed));
    }

    [Fact]
    public async Task Graceful_close_writes_queued_control_messages_then_session_close_then_eof()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock());
        t.Conn.Activate();
        t.Conn.Enqueue(AckOf(0), Priority.Control);
        Assert.Equal(new CloseReason.Local(SessionCloseReason.Normal), await Kit.Within(t.Conn.CloseGracefullyAsync(SessionCloseReason.Normal)));
        Assert.False(t.Conn.Enqueue(TextOf(1), Priority.Text));
        Assert.Equal(AckOf(0), await t.Peer.ReceiveAsync());
        Assert.Equal(new SessionClose(SessionCloseReason.Normal), await t.Peer.ReceiveAsync());
        Assert.Null(await t.Peer.ReceiveAsync());
    }

    [Fact]
    public async Task Heartbeat_only_after_5s_idle_and_unresponsive_close_exactly_at_15s()
    {
        var clock = new FakeClock();
        RecordingConn? rec = null;
        var t = await ConnUnderTest.CreateAsync(clock, wrap: c => rec = new RecordingConn(c, clock));
        await Kit.AdvanceToAsync(clock, t.Conn, 4_999, () => 0);
        Assert.Empty(rec!.Writes);
        await Kit.AdvanceToAsync(clock, t.Conn, 5_000, () => 0);
        Assert.Equal(new long[] { 5_000 }, rec.Writes.Select(w => w.Time));
        Assert.Equal(Heartbeat.Instance, await t.Peer.ReceiveAsync());
        await Kit.AdvanceToAsync(clock, t.Conn, 14_999, () => 0);
        Assert.IsType<ConnState.Pending>(t.Conn.State.Value);
        Assert.Equal(new long[] { 5_000, 10_000 }, rec.Writes.Select(w => w.Time));
        await Kit.AdvanceToAsync(clock, t.Conn, 15_000, () => 0);
        Assert.Equal(new CloseReason.PeerUnresponsive(), await Kit.Within(t.Conn.Closed));
        Assert.Equal(15_000, clock.MonotonicMs());
    }

    [Fact]
    public async Task No_heartbeat_while_sending_and_peer_heartbeat_every_9s_keeps_connection()
    {
        var clock = new FakeClock();
        RecordingConn? rec = null;
        var t = await ConnUnderTest.CreateAsync(clock, wrap: c => rec = new RecordingConn(c, clock));
        t.Conn.Activate();
        for (var i = 0; i < 10; i++)
        {
            await Kit.AdvanceToAsync(clock, t.Conn, (i + 1) * 3_000L, () => t.Peer.FramesSent);
            t.Conn.Enqueue(new FileChunk(new TransferId(Bytes16.Of(new byte[16])), 0, (ulong)i, Bytes.Of([1])), Priority.Control);
            if (i % 3 == 2)
            {
                await t.Peer.SendAsync(Heartbeat.Instance);
            }

            await Kit.WaitUntilAsync(() => t.Conn.IsQuiescent(t.Peer.FramesSent), "quiescence");
        }

        Assert.Equal(Enumerable.Range(1, 10).Select(i => i * 3_000L), rec!.Writes.Select(w => w.Time));
        for (var i = 0; i < 10; i++)
        {
            Assert.IsType<FileChunk>(await t.Peer.ReceiveAsync());
        }

        Assert.IsType<ConnState.Active>(t.Conn.State.Value);
    }

    /// <summary>对端从不读取：写出一直等到连接关闭。</summary>
    private sealed class NeverReadConn(ITcpConn inner) : ITcpConn
    {
        public SocketAddr Local => inner.Local;

        public SocketAddr Remote => inner.Remote;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);

        public async ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return false;
        }

        public void Close() => inner.Close();
    }

    [Fact]
    public async Task AU_M5_backlog_over_the_cap_closes_with_peer_unresponsive_when_the_peer_never_reads()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock(), wrap: c => new NeverReadConn(c));
        t.Conn.Activate();
        var body = Bytes.Of(new byte[1024 * 1024]);
        var accepted = 0;
        for (var i = 0; i < 64; i++)
        {
            var msg = new Text(new MessageId(Bytes16.Of(Enumerable.Repeat((byte)i, 16).ToArray())), 0, body);
            if (!t.Conn.Enqueue(msg, Priority.Text))
            {
                break;
            }

            accepted++;
        }

        // 32 MiB 上限内最多容纳 31 条 1 MiB 的文字，写循环取走的一条不再计入
        Assert.InRange(accepted, 30, 32);
        Assert.Equal(new CloseReason.PeerUnresponsive(), await Kit.Within(t.Conn.Closed));
        Assert.False(t.Conn.Enqueue(TextOf(99), Priority.Text));
    }

    [Fact]
    public async Task AU_M5_a_queue_that_drains_normally_never_hits_the_cap()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock());
        t.Conn.Activate();
        var body = Bytes.Of(new byte[1024 * 1024]);
        for (var i = 0; i < 48; i++)
        {
            Assert.True(t.Conn.Enqueue(new Text(new MessageId(Bytes16.Of(Enumerable.Repeat((byte)i, 16).ToArray())), 0, body), Priority.Text));
            Assert.IsType<Text>(await t.Peer.ReceiveAsync());
        }

        Assert.IsType<ConnState.Active>(t.Conn.State.Value);
    }

    [Fact]
    public async Task AU_L2_a_message_that_cannot_be_encoded_closes_the_connection_with_a_protocol_error()
    {
        var t = await ConnUnderTest.CreateAsync(new FakeClock());
        t.Conn.Activate();
        var bad = new FileOffer(new TransferId(Bytes16.Of(new byte[16])), new ValueList<FileEntry>([new FileEntry("a\uD800.txt", 1, "text/plain")]));
        Assert.True(t.Conn.Enqueue(bad, Priority.Control));
        Assert.IsType<CloseReason.ProtocolError>(await Kit.Within(t.Conn.Closed));
    }
}
